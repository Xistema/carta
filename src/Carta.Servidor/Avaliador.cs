using Carta.Nucleo;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace Carta.Servidor;

public sealed class Avaliador(NpgsqlDataSource banco, FonteCar car, FonteIbama ibama, FonteInpe inpe, FonteCnfp cnfp, ILogger<Avaliador> log)
{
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
        var guardado = geom is null ? null : await GuardarImovel(cod, p, geom, ct);
        if (guardado is null) geom = null; // contorno sem área: nada cruzaria, e "não cruza" não pode virar "passa"
        decimal? area = guardado?.AreaHa;
        // todos os cruzamentos usam o contorno desta avaliação: o de carta.imovel pode ser trocado por outra consulta no meio
        var contorno = guardado?.Contorno ?? [];

        var dataCar = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        // as consultas ao INPE são as mais lentas: saem em paralelo com o resto
        var bioma = Regras.Bioma(Texto(p, "bioma"));
        var prodes = ChecarInpe(cod, bioma, geom, contorno, "prodes", ct);
        var deter = ChecarInpe(cod, bioma, geom, contorno, "deter", ct);
        var noMapa = new List<(string Tad, List<JsonNode> Geoms)>();
        var checagens = new List<Checagem>
        {
            ChecarSituacao(p, dataCar),
            await ChecarEmbargos(cod, p, geom, contorno, noMapa, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_area_indigena", "terra_indigena", "Terra Indígena",
                "terra_indigena_imovel", "codigo,nome", "impede", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_unidade_conservacao", "unidade_conservacao", "Unidade de Conservação",
                "unidade_conservacao_imovel", "nome,categoria", "conferir", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_quilombo", "quilombo", "Território quilombola",
                null, null, "impede", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_terras_da_uniao", "terras_uniao", "Terras da União (glebas públicas federais)",
                null, null, "conferir", dataCar, ct),
            await ChecarFlorestaPublica(cod, geom, contorno, ct),
            await prodes,
            await deter,
            new("trabalho_escravo", "Cadastro de empregadores (trabalho análogo ao de escravo)", "sem_dado",
                "Depende do CPF/CNPJ do produtor: a base pública do CAR não informa o titular. Use GET /v1/documento/{cpfCnpj}.",
                "MTE — Cadastro de Empregadores", "https://www.gov.br/trabalho-e-emprego/", null),
        };

        var (resultado, resumo) = Regras.Resultado(checagens);

        var ficha = new Ficha(cod, Texto(p, "uf") ?? cod[..2], Texto(p, "municipio") ?? "", bioma,
            p["modulos_rurais"]?.GetValue<int>(), area, Texto(p, "status_imovel") ?? "", Texto(p, "situacao_analise"),
            resultado, resumo, checagens, checagens.Where(c => c.Resultado == "sem_dado" || c.FonteFora || c.NaoFeita).Select(c => c.Titulo).ToList(),
            Regras.Referencia, DateTimeOffset.Now);
        var mapa = geom is null ? null : await MontarMapa(cod, geom, noMapa, ct);
        // com fonte fora a ficha sai incompleta: guardada pelo dia, ela esconderia a volta da fonte
        await GuardarFicha(ficha, mapa, checagens.Any(c => c.FonteFora) ? Regras.ValidadeIncompleta : Regras.Validade, ct);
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

    /// <summary>Embargos do IBAMA sobre o imóvel; os que entram na ficha vão também para <paramref name="noMapa"/>.</summary>
    async Task<Checagem> ChecarEmbargos(string cod, JsonObject p, JsonNode? geom, byte[] contorno,
        List<(string Tad, List<JsonNode> Geoms)> noMapa, CancellationToken ct)
    {
        const string titulo = "Área embargada pelo IBAMA";
        var segundoCar = Numero(p, "sobreposicao_area_embargada");
        if (geom is null)
            return new("embargo_ibama", titulo, segundoCar > 0 ? "impede" : "conferir",
                $"Sem geometria do imóvel; o CAR aponta {segundoCar:0.####} ha embargados.", FonteCar.Nome, FonteCar.Link, null);

        JsonArray embargos;
        var carga = await Bases.Vigente(banco, "ibama", ct);
        try { embargos = carga is not null ? await Bases.QueCruzamImovel(banco, "ibama_base", contorno, ct) : await ibama.QueCruzam(geom, ct); }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "IBAMA fora ao consultar {Cod}", cod);
            return new("embargo_ibama", titulo, segundoCar > 0 ? "impede" : "conferir",
                $"Base do IBAMA indisponível agora; o CAR aponta {segundoCar:0.####} ha de sobreposição com área embargada.",
                FonteCar.Nome, FonteCar.Link, null) { FonteFora = true };
        }

        var evid = new JsonArray();
        // um TAD pode vir em várias feições: vale a união delas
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
        var (areas, total) = await AreasEmbargos(contorno, porTad.Select(x => (x.Tad, x.Geoms)).ToList(), ct);
        foreach (var (tad, a, geoms) in porTad)
        {
            var inter = areas.GetValueOrDefault(tad);
            if (inter <= AreaMinimaHa) continue; // só encosta na divisa
            noMapa.Add((tad, geoms));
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
        // o CAR aponta embargo e o cruzamento não achou: base incompleta ou contorno diferente, alguém precisa olhar
        if (evid.Count == 0 && segundoCar > 0)
            return new("embargo_ibama", titulo, "conferir",
                $"O CAR aponta {segundoCar:0.####} ha de sobreposição com área embargada, mas nenhum embargo da base do IBAMA cruza o imóvel.",
                FonteIbama.Nome, FonteIbama.Link, carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd"));
        return evid.Count == 0
            ? new("embargo_ibama", titulo, "passa", "Nenhum embargo do IBAMA cruza o imóvel.", FonteIbama.Nome, FonteIbama.Link,
                carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd"))
            : new("embargo_ibama", titulo, "impede",
                $"{evid.Count} embargo(s) do IBAMA sobre {Regras.Hectares(total)} ha do imóvel.", FonteIbama.Nome, FonteIbama.Link,
                carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd"), evid);
    }

    /// <summary>PRODES ou DETER: feições do INPE que cruzam o imóvel, com a sobreposição calculada no PostGIS.
    /// Qualquer cruzamento vira "conferir"; se a regra do MCR se aplica ao caso não é decidido aqui.</summary>
    async Task<Checagem> ChecarInpe(string cod, string? bioma, JsonNode? geom, byte[] contorno, string tipo, CancellationToken ct)
    {
        var prodes = tipo == "prodes";
        var (codigo, titulo, fonte) = prodes
            ? ("prodes", "Desmatamento (PRODES)", FonteInpe.NomeProdes)
            : ("deter", "Alertas de desmatamento (DETER)", FonteInpe.NomeDeter);
        Checagem SemDado(string motivo) => new(codigo, titulo, "sem_dado", motivo, fonte, FonteInpe.Link, null);

        var camada = prodes ? Regras.CamadaProdes(bioma) : Regras.CamadaDeter(bioma);
        if (geom is null) return SemDado("Sem geometria do imóvel para cruzar com a base do INPE.");
        // todo bioma conhecido tem PRODES: sem camada dele, não se sabe onde procurar, e a checagem não foi feita
        if (Regras.CamadaProdes(bioma) is null)
            return SemDado($"Bioma do imóvel {(bioma is null ? "não informado" : $"não reconhecido ('{bioma}')")} no CAR: {(prodes ? "o PRODES" : "o DETER")} não foi consultado.")
                with { Resultado = "conferir", NaoFeita = true };
        if (camada is null) return SemDado($"O INPE não publica o DETER para o bioma {bioma}.");

        JsonArray feicoes; bool truncado;
        try { (feicoes, truncado) = await inpe.NaCaixa(camada, Caixa.De(geom), ct); }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "INPE fora ao consultar {Camada} de {Cod}", camada, cod);
            return SemDado($"Base do INPE ({camada}) indisponível agora.") with { Resultado = "conferir", FonteFora = true };
        }

        var achados = new List<(string Ordem, JsonObject Ev)>();
        var chaves = new List<string>();
        var chaves2019 = new List<string>();
        foreach (var f in feicoes)
        {
            var a = f!["properties"]!.AsObject();
            var chave = camada + ":" + Texto(a, prodes ? "uuid" : "gid");
            var inter = await GuardarInpeEIntersectar(prodes ? "prodes" : "deter", contorno, chave, a, f["geometry"], ct);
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
        var total = await AreaUniao(tabelaInpe, "chave", contorno, chaves, ct);
        var desde2019 = prodes && chaves2019.Count > 0 ? await AreaUniao(tabelaInpe, "chave", contorno, chaves2019, ct) : 0;
        const int mostrar = 50;
        var recentes = achados.OrderByDescending(x => x.Ordem, StringComparer.Ordinal).ToList();
        var evid = new JsonArray();
        foreach (var x in recentes.Take(mostrar)) evid.Add(x.Ev);
        var sobre = $"{achados.Count} {(prodes ? "polígono(s) de desmatamento" : "alerta(s)")} sobre {Regras.Hectares(total)} ha do imóvel"
            + (prodes ? $" ({Regras.Hectares(desde2019)} ha de 2019 em diante)" : "");
        var detalhe = sobre + ". A conferir no MCR 2-9."
            + (achados.Count > mostrar ? $" Lista dos {mostrar} mais recentes." : "")
            + (truncado ? $" A consulta passou de {FonteInpe.Limite} feições e foi cortada: pode haver mais." : "");
        // a data da ficha é a da consulta ao INPE; a data de cada imagem/alerta vai nas evidências
        return new(codigo, titulo, "conferir", detalhe, fonte, FonteInpe.Link, hoje, evid);
    }

    /// <summary>Floresta pública tipo B (não destinada) do CNFP que cruza o imóvel. Qualquer cruzamento vira "conferir" (MCR 2-9);
    /// florestas tipo A (destinadas) não entram.</summary>
    async Task<Checagem> ChecarFlorestaPublica(string cod, JsonNode? geom, byte[] contorno, CancellationToken ct)
    {
        const string titulo = "Floresta Pública Não Destinada (tipo B)";
        Checagem SemDado(string motivo) => new("florestas_publicas", titulo, "sem_dado", motivo, FonteCnfp.Nome, FonteCnfp.Link, null);
        if (geom is null) return SemDado("Sem geometria do imóvel para cruzar com o Cadastro Nacional de Florestas Públicas.");

        JsonArray feicoes; bool truncado = false;
        var carga = await Bases.Vigente(banco, "cnfp", ct);
        try
        {
            if (carga is not null) feicoes = await Bases.QueCruzamImovel(banco, "cnfp_base", contorno, ct);
            else (feicoes, truncado) = await cnfp.QueCruzam(geom, ct);
        }
        catch (Exception e) when (e is JsonException || FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "SFB fora ao consultar o CNFP de {Cod}", cod);
            return SemDado("Base do Serviço Florestal Brasileiro (CNFP) indisponível agora.") with { Resultado = "conferir", FonteFora = true };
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
            var inter = await GuardarInpeEIntersectar("cnfp", contorno, chave, a, f["geometry"], ct);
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
        var total = await AreaUniao("cnfp", "chave", contorno, chaves, ct);
        var maiores = achados.OrderByDescending(x => x.Ha).ToList();
        var evid = new JsonArray();
        foreach (var x in maiores.Take(50)) evid.Add(x.Ev);
        var nomes = string.Join(", ", maiores.Take(3).Select(x => x.Ev["nome"]?.ToString()).Where(n => n is not null).Distinct());
        var detalhe = $"{achados.Count} floresta(s) pública(s) tipo B sobre {Regras.Hectares(total)} ha do imóvel ({nomes}"
            + (achados.Count > 3 ? ", ..." : "") + "). Floresta pública sem destinação: a conferir no MCR 2-9."
            + (truncado ? $" A consulta passou de {FonteCnfp.Limite} florestas e foi cortada: pode haver mais." : "");
        return new("florestas_publicas", titulo, "conferir", detalhe, FonteCnfp.Nome, FonteCnfp.Link, dataBase, evid);
    }

    /// <summary>Hectares do imóvel cobertos pela união das feições guardadas (sem contar duas vezes a área sobreposta).
    /// Tabela e coluna vêm só de constantes do código, nunca de entrada externa.</summary>
    internal async Task<decimal> AreaUniao(string tabela, string coluna, byte[] contorno, List<string> chaves, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand($"""
            select coalesce(round((st_area(st_union(st_intersection(st_geomfromewkb($1), c.geom))::geography) / 10000)::numeric, 4), 0)
              from carta.{tabela} c where c.{coluna} = any($2)
            """);
        cmd.Parameters.AddWithValue(contorno);
        cmd.Parameters.AddWithValue(chaves.ToArray());
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0;
    }

    /// <summary>Sobreposição informada pelo SICAR. Quando a camada é pública, a interseção de cada feição é recalculada no PostGIS
    /// e vira evidência; o total continua sendo o número do SICAR, que pode passar da área do imóvel (caso Humaitá/AM: 1.047,75 ha de
    /// terras da União num imóvel de 1.026,08 ha). Nesse caso a ficha diz que é o imóvel todo, em vez de mostrar o número sem comentário.</summary>
    async Task<Checagem> ChecarSobreposicao(string cod, JsonObject p, JsonNode? geom, byte[] contorno, decimal? areaImovel, string campo,
        string codigo, string titulo, string? camada, string? campos, string seHouver, string data, CancellationToken ct)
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
                    var inter = await Intersectar(contorno, f!["geometry"], ct);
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
            ? $"O SICAR informa {Regras.Hectares(ha)} ha sobrepostos{nomes}, mais que a área do imóvel ({Regras.Hectares(areaImovel.Value)} ha):"
              + " na prática, o imóvel inteiro." + (camada is null ? " A camada de origem não é pública, então a sobreposição não foi recalculada aqui." : "")
            : $"{Regras.Hectares(ha)} ha sobrepostos{nomes}.";
        return new(codigo, titulo, seHouver, detalhe + obs, FonteCar.Nome, FonteCar.Link, data, evid) { FonteFora = fora };
    }

    // ---------- banco ----------

    async Task<Ficha?> FichaGuardada(string cod, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("select ficha::text from carta.ficha where cod_imovel = $1 and valida_ate > now()");
        cmd.Parameters.AddWithValue(cod);
        return await cmd.ExecuteScalarAsync(ct) is string s ? JsonSerializer.Deserialize<Ficha>(s, Json.Opcoes) : null;
    }

    /// <summary>Guarda a ficha e o mapa dela na mesma linha: um nunca muda sem o outro, mesmo com a consulta interrompida no meio
    /// ou com duas consultas do mesmo imóvel ao mesmo tempo.</summary>
    async Task GuardarFicha(Ficha f, string? mapa, TimeSpan validade, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.ficha (cod_imovel, ficha, valida_ate, mapa) values ($1, $2, now() + $3, $4)
            on conflict (cod_imovel) do update set ficha = excluded.ficha, gerada_em = now(), valida_ate = excluded.valida_ate,
                   mapa = excluded.mapa
            """);
        cmd.Parameters.AddWithValue(f.CodImovel);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(f, Json.Opcoes));
        cmd.Parameters.AddWithValue(validade);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)mapa ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Guarda o contorno do imóvel e devolve a área em hectares e o contorno já corrigido (EWKB); null (e nada guardado) se, corrigido, ele não tiver área.</summary>
    async Task<ImovelGuardado?> GuardarImovel(string cod, JsonObject p, JsonNode geom, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.imovel (cod_imovel, propriedades, geom, area_ha)
            select $1, $2, g, round((st_area(g::geography) / 10000)::numeric, 4)
              from (select st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson($3), 4326)), 3))::geometry(MultiPolygon, 4326) g) x
             where round((st_area(g::geography) / 10000)::numeric, 4) > 0
            on conflict (cod_imovel) do update
               set propriedades = excluded.propriedades, geom = excluded.geom, area_ha = excluded.area_ha, buscado_em = now()
            returning area_ha, st_asewkb(geom)
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, p.ToJsonString());
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetDecimal(0), r.GetFieldValue<byte[]>(1)) : null;
    }

    sealed record ImovelGuardado(decimal AreaHa, byte[] Contorno);

    /// <summary>Hectares do contorno cobertos por cada TAD (a união das suas feições) e pela união dos que passam de
    /// AreaMinimaHa. Só calcula: o que aparece no mapa é gravado com a ficha (GuardarFicha).</summary>
    internal async Task<(Dictionary<string, decimal> PorTad, decimal Total)> AreasEmbargos(byte[] contorno,
        List<(string Tad, List<JsonNode> Geoms)> embargos, CancellationToken ct)
    {
        var porTad = new Dictionary<string, decimal>();
        decimal total = 0;
        await using var cmd = banco.CreateCommand($"""
            with t as ({SqlTads("$2")}),
            c as (
              select tad, g, coalesce(round((st_area(g::geography) / 10000)::numeric, 4), 0) ha
                from (select t.tad, st_intersection(st_geomfromewkb($1), t.geom) g from t) x)
            select tad, ha,
                   (select coalesce(round((st_area(st_union(g)::geography) / 10000)::numeric, 4), 0) from c where ha > $3)
              from c
            """);
        cmd.Parameters.AddWithValue(contorno);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, ListaTads(embargos));
        cmd.Parameters.AddWithValue(AreaMinimaHa);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) { porTad[r.GetString(0)] = r.GetDecimal(1); total = r.GetDecimal(2); }
        return (porTad, total);
    }

    static string ListaTads(List<(string Tad, List<JsonNode> Geoms)> embargos) =>
        new JsonArray(embargos.Where(e => e.Geoms.Count > 0).Select(e => (JsonNode)new JsonObject
        {
            ["tad"] = e.Tad, ["g"] = new JsonArray(e.Geoms.Select(g => g.DeepClone()).ToArray()),
        }).ToArray()).ToJsonString();

    /// <summary>GeoJSON corrigido e só com a parte que é polígono.</summary>
    static string SqlPoligono(string geojson) =>
        $"st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson({geojson}), 4326)), 3))";

    /// <summary>Linhas (tad, geom) da lista de <see cref="ListaTads"/>, cada TAD com a união das suas feições.</summary>
    static string SqlTads(string parametro) => $"""
        select x->>'tad' tad,
               (select st_multi(st_collectionextract(st_makevalid(st_union({SqlPoligono("g::text")})), 3))
                  from jsonb_array_elements(x->'g') g) geom
          from jsonb_array_elements({parametro}::jsonb) x
        """;

    /// <summary>Guarda a feição do INPE (carta.prodes ou carta.deter) e devolve os hectares do imóvel que ela cobre.</summary>
    async Task<decimal> GuardarInpeEIntersectar(string tabela, byte[] contorno, string chave, JsonObject atributos, JsonNode? geom, CancellationToken ct)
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
            select coalesce(round((st_area(st_intersection(st_geomfromewkb($4), g.g)::geography) / 10000)::numeric, 4), 0) from g
            """);
        cmd.Parameters.AddWithValue(chave);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, atributos.ToJsonString());
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        cmd.Parameters.AddWithValue(contorno);
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0;
    }

    /// <summary>Hectares do contorno cobertos pela geometria.</summary>
    async Task<decimal> Intersectar(byte[] contorno, JsonNode? geom, CancellationToken ct)
    {
        if (geom is null) return 0;
        await using var cmd = banco.CreateCommand($"""
            select coalesce(round((st_area(st_intersection(st_geomfromewkb($1), {SqlPoligono("$2")})::geography) / 10000)::numeric, 4), 0)
            """);
        cmd.Parameters.AddWithValue(contorno);
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0;
    }

    /// <summary>Mapa do painel: contorno do imóvel e dos embargos listados na ficha, com as geometrias desta mesma avaliação.</summary>
    async Task<string?> MontarMapa(string cod, JsonNode geom, List<(string Tad, List<JsonNode> Geoms)> embargos, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand($"""
            with i as (select {SqlPoligono("$2")} geom), t as ({SqlTads("$3")})
            select json_build_object('type', 'FeatureCollection', 'features', json_agg(f))::text from (
              select json_build_object('type', 'Feature', 'geometry', st_asgeojson(i.geom, 6)::json,
                     'properties', json_build_object('tipo', 'imovel', 'nome', $1)) f
                from i
              union all
              select json_build_object('type', 'Feature', 'geometry', st_asgeojson(st_intersection(t.geom, st_expand(i.geom, 0.05)), 6)::json,
                     'properties', json_build_object('tipo', 'embargo', 'nome', 'TAD ' || t.tad))
                from i, t) x
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, ListaTads(embargos));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>Mapa guardado com a ficha; null se não há ficha ou se ela saiu sem geometria.</summary>
    public async Task<string?> Mapa(string cod, CancellationToken ct) => (await MapaDaFicha(cod, null, ct)).Mapa;

    /// <summary>Mapa da ficha gerada em <paramref name="em"/> (o consultadoEm que ela traz). Se a ficha guardada já é outra, devolve
    /// OutraFicha, para o painel não mostrar o mapa de uma avaliação ao lado da ficha de outra.</summary>
    public async Task<(string? Mapa, bool OutraFicha)> MapaDaFicha(string cod, string? em, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("select mapa, ficha->>'consultadoEm' from carta.ficha where cod_imovel = $1");
        cmd.Parameters.AddWithValue(cod);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (null, false);
        if (em is not null && (r.IsDBNull(1) || r.GetString(1) != em)) return (null, true);
        return (r.IsDBNull(0) ? null : r.GetString(0), false);
    }

    // ---------- utilitários ----------

    static string? Texto(JsonObject o, string k) => o[k] is JsonValue v && v.ToString() is { Length: > 0 } s ? s : null;
    static decimal Numero(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<double>(out var d) ? Math.Round((decimal)d, 4) : 0;
}
