using Carta.Nucleo;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace Carta.Servidor;

public sealed class Avaliador(NpgsqlDataSource banco, FonteCar car, FonteIbama ibama, FonteInpe inpe, FonteCnfp cnfp, ILogger<Avaliador> log)
{
    static readonly System.Globalization.CultureInfo Br = new("pt-BR");
    /// <summary>Embargo com até esta área dentro do imóvel só encosta na divisa: não entra na ficha nem no total.</summary>
    const decimal AreaMinimaHa = 0.0001m;

    public async Task<Ficha?> Avaliar(string cod, bool renovar, CancellationToken ct)
    {
        if (!renovar && await FichaGuardada(cod, ct) is { } guardada)
            return guardada;

        var imovel = await car.Imovel(cod, ct);
        if (imovel is null) return null;
        var p = imovel["properties"]!.AsObject();
        var geom = imovel["geometry"];
        decimal? area = geom is null ? null : await GuardarImovel(cod, p, geom, ct);
        if (area is null)
        {
            geom = null; // contorno sem área: nada cruzaria, e "não cruza" não pode virar "passa"
            await EsquecerImovel(cod, ct); // senão o mapa mostraria o contorno e os embargos de uma consulta antiga
        }

        var dataCar = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        // as consultas ao INPE são as mais lentas: saem em paralelo com o resto
        var bioma = Regras.Bioma(Texto(p, "bioma"));
        var prodes = ChecarInpe(cod, bioma, geom, "prodes", ct);
        var deter = ChecarInpe(cod, bioma, geom, "deter", ct);
        var checagens = new List<Checagem>
        {
            ChecarSituacao(p, dataCar),
            await ChecarEmbargos(cod, p, geom, ct),
            await ChecarSobreposicao(cod, p, geom, area, "sobreposicao_area_indigena", "terra_indigena", "Terra Indígena",
                "terra_indigena_imovel", "codigo,nome", "impede", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, area, "sobreposicao_unidade_conservacao", "unidade_conservacao", "Unidade de Conservação",
                "unidade_conservacao_imovel", "nome,categoria", "conferir", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, area, "sobreposicao_quilombo", "quilombo", "Território quilombola",
                null, null, "impede", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, area, "sobreposicao_terras_da_uniao", "terras_uniao", "Terras da União (glebas públicas federais)",
                null, null, "conferir", dataCar, ct),
            await ChecarFlorestaPublica(cod, geom, ct),
            await prodes,
            await deter,
            new("trabalho_escravo", "Cadastro de empregadores (trabalho análogo ao de escravo)", "sem_dado",
                "Depende do CPF/CNPJ do produtor: a base pública do CAR não informa o titular. Use GET /v1/documento/{cpfCnpj}.",
                "MTE — Cadastro de Empregadores", "https://www.gov.br/trabalho-e-emprego/", null),
        };

        var (resultado, resumo) = Regras.Resultado(checagens);

        var ficha = new Ficha(cod, Texto(p, "uf") ?? cod[..2], Texto(p, "municipio") ?? "", bioma,
            p["modulos_rurais"]?.GetValue<int>(), area, Texto(p, "status_imovel") ?? "", Texto(p, "situacao_analise"),
            resultado, resumo, checagens, checagens.Where(c => c.Resultado == "sem_dado").Select(c => c.Titulo).ToList(),
            Regras.Referencia, DateTimeOffset.Now);
        // com fonte fora a ficha sai incompleta: guardada pelo dia, ela esconderia a volta da fonte
        await GuardarFicha(ficha, checagens.Any(c => c.FonteFora) ? Regras.ValidadeIncompleta : Regras.Validade, ct);
        return ficha;
    }

    static Checagem ChecarSituacao(JsonObject p, string data)
    {
        var s = Texto(p, "status_imovel");
        var analise = Texto(p, "situacao_analise");
        var (res, txt) = Regras.SituacaoCar(s);
        return new("situacao_car", "Situação da inscrição no CAR", res,
            txt + (analise is null ? "" : $"; análise: {analise}") + ".", FonteCar.Nome, FonteCar.Link, data);
    }

    async Task<Checagem> ChecarEmbargos(string cod, JsonObject p, JsonNode? geom, CancellationToken ct)
    {
        const string titulo = "Área embargada pelo IBAMA";
        var segundoCar = Numero(p, "sobreposicao_area_embargada");
        if (geom is null)
            return new("embargo_ibama", titulo, segundoCar > 0 ? "impede" : "conferir",
                $"Sem geometria do imóvel; o CAR aponta {segundoCar:0.####} ha embargados.", FonteCar.Nome, FonteCar.Link, null);

        JsonArray embargos;
        var carga = await Bases.Vigente(banco, "ibama", ct);
        try { embargos = carga is not null ? await Bases.QueCruzamImovel(banco, "ibama_base", cod, ct) : await ibama.QueCruzam(geom, ct); }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "IBAMA fora ao consultar {Cod}", cod);
            return new("embargo_ibama", titulo, segundoCar > 0 ? "impede" : "conferir",
                $"Base do IBAMA indisponível agora; o CAR aponta {segundoCar:0.####} ha de sobreposição com área embargada.",
                FonteCar.Nome, FonteCar.Link, null) { FonteFora = true };
        }

        var evid = new JsonArray();
        // um TAD pode vir em várias feições: guarda a união delas sob o TAD, senão a última sobrescreveria as outras
        var porTad = new List<(string Tad, JsonObject A, List<JsonNode> Geoms)>();
        foreach (var e in embargos)
        {
            var a = e!["properties"]!.AsObject();
            var tad = Texto(a, "num_tad") + (Texto(a, "serie_tad") is { } s ? "-" + s : "");
            var item = porTad.FindIndex(x => x.Tad == tad);
            if (item < 0) { porTad.Add((tad, a, [])); item = porTad.Count - 1; }
            if (e["geometry"] is { } g) porTad[item].Geoms.Add(g);
        }
        // embargos podem se sobrepor entre si: o total é a área da união, não a soma
        var (areas, total) = await GuardarEmbargos(cod, porTad, ct);
        foreach (var (tad, a, _) in porTad)
        {
            var inter = areas.GetValueOrDefault(tad);
            if (inter <= AreaMinimaHa) continue; // só encosta na divisa
            evid.Add(new JsonObject
            {
                ["tad"] = tad,
                ["autoInfracao"] = Texto(a, "num_auto_infracao") + (Texto(a, "serie_auto_infracao") is { } sa ? "-" + sa : ""),
                ["dataEmbargo"] = Texto(a, "dat_embargo"),
                ["infracao"] = Texto(a, "des_infracao"),
                ["processo"] = Texto(a, "num_processo"),
                ["embargado"] = Texto(a, "nome_embargado"),
                ["documento"] = DocumentoFiscal.Mascarar(Texto(a, "cpf_cnpj_embargado")),
                ["areaEmbargadaHa"] = Numero(a, "qtd_area_embargada"),
                ["sobreposicaoHa"] = inter,
            });
        }
        return evid.Count == 0
            ? new("embargo_ibama", titulo, "passa", "Nenhum embargo do IBAMA cruza o imóvel.", FonteIbama.Nome, FonteIbama.Link,
                carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd"))
            : new("embargo_ibama", titulo, "impede",
                $"{evid.Count} embargo(s) do IBAMA sobre {total.ToString("0.##", Br)} ha do imóvel.", FonteIbama.Nome, FonteIbama.Link,
                carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd"), evid);
    }

    /// <summary>PRODES ou DETER: feições do INPE que cruzam o imóvel, com a sobreposição calculada no PostGIS.
    /// Qualquer cruzamento vira "conferir"; se a regra do MCR se aplica ao caso não é decidido aqui.</summary>
    async Task<Checagem> ChecarInpe(string cod, string? bioma, JsonNode? geom, string tipo, CancellationToken ct)
    {
        var prodes = tipo == "prodes";
        var (codigo, titulo, fonte) = prodes
            ? ("prodes", "Desmatamento (PRODES)", FonteInpe.NomeProdes)
            : ("deter", "Alertas de desmatamento (DETER)", FonteInpe.NomeDeter);
        Checagem SemDado(string motivo) => new(codigo, titulo, "sem_dado", motivo, fonte, FonteInpe.Link, null);

        var camada = prodes ? Regras.CamadaProdes(bioma) : Regras.CamadaDeter(bioma);
        if (geom is null) return SemDado("Sem geometria do imóvel para cruzar com a base do INPE.");
        if (camada is null)
            return SemDado(bioma is null || !prodes
                ? $"O INPE não publica {(prodes ? "o PRODES" : "o DETER")} para o bioma {bioma ?? "do imóvel (não informado)"}."
                : $"Bioma '{bioma}' sem camada do PRODES.");

        JsonArray feicoes; bool truncado;
        try { (feicoes, truncado) = await inpe.NaCaixa(camada, Caixa.De(geom), ct); }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "INPE fora ao consultar {Camada} de {Cod}", camada, cod);
            return SemDado($"Base do INPE ({camada}) indisponível agora.") with { FonteFora = true };
        }

        var achados = new List<(string Ordem, JsonObject Ev)>();
        var chaves = new List<string>();
        var chaves2019 = new List<string>();
        foreach (var f in feicoes)
        {
            var a = f!["properties"]!.AsObject();
            var chave = camada + ":" + Texto(a, prodes ? "uuid" : "gid");
            var inter = await GuardarInpeEIntersectar(prodes ? "prodes" : "deter", cod, chave, a, f["geometry"], ct);
            if (inter <= 0.0001m) continue; // só encosta na divisa
            chaves.Add(chave);
            var data = Texto(a, prodes ? "image_date" : "view_date") ?? "";
            var ev = new JsonObject();
            if (prodes)
            {
                ev["ano"] = a["year"]?.DeepClone();
                ev["classe"] = Texto(a, "class_name");
                ev["dataImagem"] = data;
                if (a["year"] is JsonValue y && y.TryGetValue<int>(out var ano) && ano >= 2019) chaves2019.Add(chave);
            }
            else
            {
                ev["data"] = data;
                ev["classe"] = Texto(a, "classname");
            }
            ev["sobreposicaoHa"] = inter;
            achados.Add((data, ev));
        }

        var hoje = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        if (achados.Count == 0)
            return new(codigo, titulo, truncado ? "conferir" : "passa",
                truncado ? $"A consulta ao INPE passou de {FonteInpe.Limite} feições na caixa do imóvel e foi cortada; sem cruzamento nas feições lidas. A conferir no MCR 2-9."
                         : prodes ? "Nenhum polígono de desmatamento do PRODES cruza o imóvel." : "Nenhum alerta do DETER cruza o imóvel.",
                fonte, FonteInpe.Link, hoje);

        // as feições podem se sobrepor entre si: os totais são a área da união, não a soma
        var tabelaInpe = prodes ? "prodes" : "deter";
        var total = await AreaUniao(tabelaInpe, "chave", cod, chaves, ct);
        var desde2019 = prodes && chaves2019.Count > 0 ? await AreaUniao(tabelaInpe, "chave", cod, chaves2019, ct) : 0;
        const int mostrar = 50;
        var recentes = achados.OrderByDescending(x => x.Ordem, StringComparer.Ordinal).ToList();
        var evid = new JsonArray();
        foreach (var x in recentes.Take(mostrar)) evid.Add(x.Ev);
        var sobre = $"{achados.Count} {(prodes ? "polígono(s) de desmatamento" : "alerta(s)")} sobre {total.ToString("0.##", Br)} ha do imóvel"
            + (prodes ? $" ({desde2019.ToString("0.##", Br)} ha de 2019 em diante)" : "");
        var detalhe = sobre + ". A conferir no MCR 2-9."
            + (achados.Count > mostrar ? $" Lista dos {mostrar} mais recentes." : "")
            + (truncado ? $" A consulta passou de {FonteInpe.Limite} feições e foi cortada: pode haver mais." : "");
        // a data da ficha é a da consulta ao INPE; a data de cada imagem/alerta vai nas evidências
        return new(codigo, titulo, "conferir", detalhe, fonte, FonteInpe.Link, hoje, evid);
    }

    /// <summary>Floresta pública tipo B (não destinada) do CNFP que cruza o imóvel. Qualquer cruzamento vira "conferir" (MCR 2-9);
    /// florestas tipo A (destinadas) não entram.</summary>
    async Task<Checagem> ChecarFlorestaPublica(string cod, JsonNode? geom, CancellationToken ct)
    {
        const string titulo = "Floresta Pública Não Destinada (tipo B)";
        Checagem SemDado(string motivo) => new("florestas_publicas", titulo, "sem_dado", motivo, FonteCnfp.Nome, FonteCnfp.Link, null);
        if (geom is null) return SemDado("Sem geometria do imóvel para cruzar com o Cadastro Nacional de Florestas Públicas.");

        JsonArray feicoes; bool truncado = false;
        var carga = await Bases.Vigente(banco, "cnfp", ct);
        try
        {
            if (carga is not null) feicoes = await Bases.QueCruzamImovel(banco, "cnfp_base", cod, ct);
            else (feicoes, truncado) = await cnfp.QueCruzam(geom, ct);
        }
        catch (Exception e) when (e is JsonException || FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "SFB fora ao consultar o CNFP de {Cod}", cod);
            return SemDado("Base do Serviço Florestal Brasileiro (CNFP) indisponível agora.") with { FonteFora = true };
        }

        // data da carga (ou da consulta à fonte); a edição do cadastro vai no nome da fonte
        var dataBase = carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd");
        var achados = new List<(decimal Ha, JsonObject Ev)>();
        var chaves = new List<string>();
        foreach (var f in feicoes)
        {
            var a = f!["properties"]!.AsObject();
            if (Texto(a, "tipo") != "TIPO B") continue; // a consulta já filtra; a conferência é de segurança
            var chave = "cnfp:" + Texto(a, "fid");
            var inter = await GuardarInpeEIntersectar("cnfp", cod, chave, a, f["geometry"], ct);
            if (inter <= 0.0001m) continue; // só encosta na divisa
            chaves.Add(chave);
            achados.Add((inter, new JsonObject
            {
                ["nome"] = Texto(a, "nome"),
                ["codigo"] = Texto(a, "codigo"),
                ["categoria"] = Texto(a, "categoria"),
                ["uf"] = Texto(a, "uf"),
                ["municipio"] = Texto(a, "municipio"),
                ["areaFlorestaHa"] = Numero(a, "area_ha"),
                ["sobreposicaoHa"] = inter,
            }));
        }
        if (achados.Count == 0)
            return new("florestas_publicas", titulo, truncado ? "conferir" : "passa",
                truncado ? $"A consulta ao CNFP passou de {FonteCnfp.Limite} florestas e foi cortada; sem cruzamento nas lidas. A conferir no MCR 2-9."
                         : "Nenhuma floresta pública tipo B (sem destinação) cruza o imóvel.",
                FonteCnfp.Nome, FonteCnfp.Link, dataBase);

        // as florestas do CNFP podem se sobrepor entre si: o total é a área da união, não a soma
        var total = await AreaUniao("cnfp", "chave", cod, chaves, ct);
        var maiores = achados.OrderByDescending(x => x.Ha).ToList();
        var evid = new JsonArray();
        foreach (var x in maiores.Take(50)) evid.Add(x.Ev);
        var nomes = string.Join(", ", maiores.Take(3).Select(x => x.Ev["nome"]?.ToString()).Where(n => n is not null).Distinct());
        var detalhe = $"{achados.Count} floresta(s) pública(s) tipo B sobre {total.ToString("0.##", Br)} ha do imóvel ({nomes}"
            + (achados.Count > 3 ? ", ..." : "") + "). Floresta pública sem destinação: a conferir no MCR 2-9."
            + (truncado ? $" A consulta passou de {FonteCnfp.Limite} florestas e foi cortada: pode haver mais." : "");
        return new("florestas_publicas", titulo, "conferir", detalhe, FonteCnfp.Nome, FonteCnfp.Link, dataBase, evid);
    }

    /// <summary>Hectares do imóvel cobertos pela união das feições guardadas (sem contar duas vezes a área sobreposta).
    /// Tabela e coluna vêm só de constantes do código, nunca de entrada externa.</summary>
    internal async Task<decimal> AreaUniao(string tabela, string coluna, string cod, List<string> chaves, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand($"""
            select coalesce(round((st_area(st_union(st_intersection(i.geom, c.geom))::geography) / 10000)::numeric, 4), 0)
              from carta.imovel i, carta.{tabela} c where i.cod_imovel = $1 and c.{coluna} = any($2)
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(chaves.ToArray());
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0;
    }

    /// <summary>Sobreposição informada pelo SICAR. Quando a camada é pública, a interseção de cada feição é recalculada no PostGIS
    /// e vira evidência; o total continua sendo o número do SICAR, que pode passar da área do imóvel (caso Humaitá/AM: 1.047,75 ha de
    /// terras da União num imóvel de 1.026,08 ha). Nesse caso a ficha diz que é o imóvel todo, em vez de mostrar o número sem comentário.</summary>
    async Task<Checagem> ChecarSobreposicao(string cod, JsonObject p, JsonNode? geom, decimal? areaImovel, string campo, string codigo,
        string titulo, string? camada, string? campos, string seHouver, string data, CancellationToken ct)
    {
        var ha = Numero(p, campo);
        if (ha <= 0)
            return new(codigo, titulo, "passa", $"Sem sobreposição com {titulo.ToLowerInvariant()}.", FonteCar.Nome, FonteCar.Link, data);

        JsonArray? evid = null;
        var fora = false;
        if (camada is not null && geom is not null)
        {
            try
            {
                evid = new JsonArray();
                foreach (var f in await car.NaCaixa(camada, campos!, Caixa.De(geom), ct))
                {
                    var inter = await Intersectar(cod, f!["geometry"], ct);
                    if (inter <= 0.0001m) continue;
                    var o = new JsonObject();
                    foreach (var c in campos!.Split(','))
                        o[c] = f["properties"]![c]?.DeepClone();
                    o["sobreposicaoHa"] = inter;
                    evid.Add(o);
                }
            }
            catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
            {
                log.LogWarning(e, "SICAR fora ao buscar {Camada} de {Cod}", camada, cod);
                evid = null;
                fora = true;
            }
        }
        var nomes = evid is { Count: > 0 }
            ? " (" + string.Join(", ", evid.Select(e => e!["nome"]?.ToString()).Where(n => n is not null)) + ")"
            : "";
        var obs = seHouver == "conferir" && codigo == "unidade_conservacao"
            ? " O impedimento depende da categoria e do domínio da unidade."
            : "";
        // folga de 0,5%: o SICAR calcula a área em outra projeção e pequenas diferenças são esperadas
        var detalhe = areaImovel is > 0 && ha > areaImovel.Value * 1.005m
            ? $"O SICAR informa {ha.ToString("0.##", Br)} ha sobrepostos{nomes}, mais que a área do imóvel ({areaImovel.Value.ToString("0.##", Br)} ha):"
              + " na prática, o imóvel inteiro." + (camada is null ? " A camada de origem não é pública, então a sobreposição não foi recalculada aqui." : "")
            : $"{ha.ToString("0.##", Br)} ha sobrepostos{nomes}.";
        return new(codigo, titulo, seHouver, detalhe + obs, FonteCar.Nome, FonteCar.Link, data, evid) { FonteFora = fora };
    }

    // ---------- banco ----------

    async Task<Ficha?> FichaGuardada(string cod, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("select ficha::text from carta.ficha where cod_imovel = $1 and valida_ate > now()");
        cmd.Parameters.AddWithValue(cod);
        return await cmd.ExecuteScalarAsync(ct) is string s ? JsonSerializer.Deserialize<Ficha>(s, Json.Opcoes) : null;
    }

    async Task GuardarFicha(Ficha f, TimeSpan validade, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.ficha (cod_imovel, ficha, valida_ate) values ($1, $2, now() + $3)
            on conflict (cod_imovel) do update set ficha = excluded.ficha, gerada_em = now(), valida_ate = excluded.valida_ate
            """);
        cmd.Parameters.AddWithValue(f.CodImovel);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(f, Json.Opcoes));
        cmd.Parameters.AddWithValue(validade);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Guarda o contorno do imóvel e devolve a área em hectares; null (e nada guardado) se, corrigido, ele não tiver área.</summary>
    async Task<decimal?> GuardarImovel(string cod, JsonObject p, JsonNode geom, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.imovel (cod_imovel, propriedades, geom, area_ha)
            select $1, $2, g, round((st_area(g::geography) / 10000)::numeric, 4)
              from (select st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson($3), 4326)), 3))::geometry(MultiPolygon, 4326) g) x
             where round((st_area(g::geography) / 10000)::numeric, 4) > 0
            on conflict (cod_imovel) do update
               set propriedades = excluded.propriedades, geom = excluded.geom, area_ha = excluded.area_ha, buscado_em = now()
            returning area_ha
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, p.ToJsonString());
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        return (decimal?)await cmd.ExecuteScalarAsync(ct);
    }

    async Task EsquecerImovel(string cod, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            with e as (delete from carta.embargo_imovel where cod_imovel = $1)
            delete from carta.imovel where cod_imovel = $1
            """);
        cmd.Parameters.AddWithValue(cod);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Troca os embargos guardados do imóvel pelos da consulta atual (um TAD = a união das suas feições) e devolve os hectares
    /// do imóvel cobertos por cada TAD e pela união dos que passam de AreaMinimaHa. A chave é (imóvel, TAD): a consulta só traz as feições que cruzam este
    /// imóvel, e guardar só pelo TAD deixaria a consulta de um imóvel apagar o embargo de outro. As áreas saem das geometrias
    /// recebidas, sem reler a tabela (carta.embargo_imovel, criada em db/base.sql).</summary>
    internal async Task<(Dictionary<string, decimal> PorTad, decimal Total)> GuardarEmbargos(string cod,
        IReadOnlyCollection<(string Tad, JsonObject A, List<JsonNode> Geoms)> embargos, CancellationToken ct)
    {
        var lista = new JsonArray(embargos.Where(e => e.Geoms.Count > 0).Select(e => (JsonNode)new JsonObject
        {
            ["tad"] = e.Tad, ["a"] = e.A.DeepClone(), ["g"] = new JsonArray(e.Geoms.Select(g => g.DeepClone()).ToArray()),
        }).ToArray());
        await using var con = await banco.OpenConnectionAsync(ct);
        await using var tx = await con.BeginTransactionAsync(ct);
        // duas consultas do mesmo imóvel ao mesmo tempo: uma troca por vez
        await using (var del = new NpgsqlCommand("select pg_advisory_xact_lock(hashtext($1))", con, tx))
        {
            del.Parameters.AddWithValue(cod);
            await del.ExecuteNonQueryAsync(ct);
            del.CommandText = "delete from carta.embargo_imovel where cod_imovel = $1";
            await del.ExecuteNonQueryAsync(ct);
        }
        var porTad = new Dictionary<string, decimal>();
        decimal total = 0;
        if (lista.Count > 0)
        {
            await using var cmd = new NpgsqlCommand("""
                with t as (
                  select x->>'tad' tad, x->'a' a,
                         (select st_multi(st_collectionextract(st_makevalid(st_union(
                                   st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson(g::text), 4326)), 3))), 3))
                            from jsonb_array_elements(x->'g') g) geom
                    from jsonb_array_elements($2::jsonb) x),
                ins as (
                  insert into carta.embargo_imovel (cod_imovel, num_tad, atributos, geom) select $1, tad, a, geom from t),
                c as (
                  select tad, g, coalesce(round((st_area(g::geography) / 10000)::numeric, 4), 0) ha
                    from (select t.tad, st_intersection(i.geom, t.geom) g from carta.imovel i, t where i.cod_imovel = $1) x)
                select tad, ha,
                       (select coalesce(round((st_area(st_union(g)::geography) / 10000)::numeric, 4), 0) from c where ha > $3)
                  from c
                """, con, tx);
            cmd.Parameters.AddWithValue(cod);
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, lista.ToJsonString());
            cmd.Parameters.AddWithValue(AreaMinimaHa);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { porTad[r.GetString(0)] = r.GetDecimal(1); total = r.GetDecimal(2); }
        }
        await tx.CommitAsync(ct);
        return (porTad, total);
    }

    /// <summary>Guarda a feição do INPE (carta.prodes ou carta.deter) e devolve os hectares do imóvel que ela cobre.</summary>
    async Task<decimal> GuardarInpeEIntersectar(string tabela, string cod, string chave, JsonObject atributos, JsonNode? geom, CancellationToken ct)
    {
        if (geom is null) return 0;
        // o nome da tabela vem só de constantes do código (prodes, deter, cnfp), nunca de entrada externa
        await using var cmd = banco.CreateCommand($"""
            with g as (select st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson($3), 4326)), 3)) g),
            ins as (
              insert into carta.{tabela} (chave, atributos, geom)
              select $1, $2, g from g
              on conflict (chave) do update set atributos = excluded.atributos, geom = excluded.geom, buscado_em = now()
            )
            select coalesce(round((st_area(st_intersection(i.geom, g.g)::geography) / 10000)::numeric, 4), 0)
              from carta.imovel i, g where i.cod_imovel = $4
            """);
        cmd.Parameters.AddWithValue(chave);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, atributos.ToJsonString());
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        cmd.Parameters.AddWithValue(cod);
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0;
    }

    /// <summary>Hectares do imóvel (já guardado) cobertos pela geometria.</summary>
    async Task<decimal> Intersectar(string cod, JsonNode? geom, CancellationToken ct)
    {
        if (geom is null) return 0;
        await using var cmd = banco.CreateCommand("""
            select coalesce(round((st_area(st_intersection(i.geom,
                     st_makevalid(st_setsrid(st_geomfromgeojson($2), 4326)))::geography) / 10000)::numeric, 4), 0)
              from carta.imovel i where i.cod_imovel = $1
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0;
    }

    /// <summary>Contorno do imóvel e dos embargos guardados, para o mapa do painel; null se o imóvel não foi guardado (não
    /// consultado ou sem geometria na fonte).</summary>
    public async Task<string?> Mapa(string cod, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            select json_build_object('type', 'FeatureCollection', 'features', json_agg(f))::text from (
              select json_build_object('type', 'Feature', 'geometry', st_asgeojson(i.geom, 6)::json,
                     'properties', json_build_object('tipo', 'imovel', 'nome', i.cod_imovel)) f
                from carta.imovel i where i.cod_imovel = $1
              union all
              select json_build_object('type', 'Feature', 'geometry', st_asgeojson(st_intersection(e.geom, st_expand(i.geom, 0.05)), 6)::json,
                     'properties', json_build_object('tipo', 'embargo', 'nome', 'TAD ' || e.num_tad))
                from carta.imovel i join carta.embargo_imovel e on e.cod_imovel = i.cod_imovel and st_intersects(e.geom, i.geom)
               where i.cod_imovel = $1) x
            having count(*) > 0
            """);
        cmd.Parameters.AddWithValue(cod);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    // ---------- utilitários ----------

    static string? Texto(JsonObject o, string k) => o[k] is JsonValue v && v.ToString() is { Length: > 0 } s ? s : null;
    static decimal Numero(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<double>(out var d) ? Math.Round((decimal)d, 4) : 0;
}
