using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace Carta.Api;

/// <summary>Resultado de uma checagem: passa, impede, conferir (precisa de olho humano) ou sem_dado (base ainda não carregada).</summary>
public sealed record Checagem(string Codigo, string Titulo, string Resultado, string Detalhe, string Fonte, string? Link,
    string? DataBase, JsonNode? Evidencias = null);

public sealed record Ficha(
    string CodImovel, string Uf, string Municipio, string? Bioma, int? ModulosFiscais, decimal? AreaHa,
    string Status, string? SituacaoAnalise,
    string Resultado, string Resumo, IReadOnlyList<Checagem> Checagens, IReadOnlyList<string> NaoVerificados,
    string Referencia, DateTimeOffset ConsultadoEm);

public sealed partial class Avaliador(NpgsqlDataSource banco, FonteCar car, FonteIbama ibama, FonteInpe inpe, FonteCnfp cnfp, ILogger<Avaliador> log)
{
    static readonly System.Globalization.CultureInfo Br = new("pt-BR");
    public static readonly TimeSpan Validade = TimeSpan.FromHours(24);

    // Referência normativa: os números dos itens ainda não foram conferidos no texto do BCB, por isso não aparecem aqui.
    public const string Referencia = "Manual de Crédito Rural (MCR), Capítulo 2, Seção 9 — impedimentos sociais, ambientais e climáticos";

    [GeneratedRegex("^[A-Z]{2}-[0-9]{7}-[0-9A-F]{32}$")]
    private static partial Regex FormatoCar();

    /// <summary>Normaliza o código do CAR (aceita com pontos e minúsculas). Null se o formato não confere.</summary>
    public static string? Normalizar(string cod)
    {
        var c = cod.Trim().ToUpperInvariant().Replace(".", "").Replace(" ", "");
        return FormatoCar().IsMatch(c) ? c : null;
    }

    public async Task<Ficha?> Avaliar(string cod, bool renovar, CancellationToken ct)
    {
        if (!renovar && await FichaGuardada(cod, ct) is { } guardada)
            return guardada;

        var imovel = await car.Imovel(cod, ct);
        if (imovel is null) return null;
        var p = imovel["properties"]!.AsObject();
        var geom = imovel["geometry"];
        decimal? area = geom is null ? null : await GuardarImovel(cod, p, geom, ct);

        var dataCar = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        // as consultas ao INPE são as mais lentas: saem em paralelo com o resto
        var bioma = Bioma(Texto(p, "bioma"));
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

        var impede = checagens.Where(c => c.Resultado == "impede").ToList();
        var conferir = checagens.Where(c => c.Resultado == "conferir").ToList();
        var (resultado, resumo) = impede.Count > 0
            ? ("impedido", "Motivo: " + string.Join("; ", impede.Select(c => c.Titulo)) + ".")
            : conferir.Count > 0
                ? ("conferir", "Sem impedimento automático; conferir: " + string.Join("; ", conferir.Select(c => c.Titulo)) + ".")
                : ("apto", "Sem impedimento nas checagens disponíveis.");

        var ficha = new Ficha(cod, Texto(p, "uf") ?? cod[..2], Texto(p, "municipio") ?? "", bioma,
            p["modulos_rurais"]?.GetValue<int>(), area, Texto(p, "status_imovel") ?? "", Texto(p, "situacao_analise"),
            resultado, resumo, checagens, checagens.Where(c => c.Resultado == "sem_dado").Select(c => c.Titulo).ToList(),
            Referencia, DateTimeOffset.Now);
        await GuardarFicha(ficha, ct);
        return ficha;
    }

    static Checagem ChecarSituacao(JsonObject p, string data)
    {
        var s = Texto(p, "status_imovel");
        var analise = Texto(p, "situacao_analise");
        var (res, txt) = s switch
        {
            "AT" => ("passa", "CAR ativo"),
            "PE" => ("conferir", "CAR pendente"),
            "SU" => ("impede", "CAR suspenso"),
            "CA" => ("impede", "CAR cancelado"),
            _ => ("conferir", $"situação '{s}' não reconhecida"),
        };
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
        catch (Exception e) when (e is HttpRequestException or FonteForaException or TaskCanceledException)
        {
            log.LogWarning(e, "IBAMA fora ao consultar {Cod}", cod);
            return new("embargo_ibama", titulo, segundoCar > 0 ? "impede" : "conferir",
                $"Base do IBAMA indisponível agora; o CAR aponta {segundoCar:0.####} ha de sobreposição com área embargada.",
                FonteCar.Nome, FonteCar.Link, null);
        }

        var evid = new JsonArray();
        decimal total = 0;
        string? maisRecente = null;
        foreach (var e in embargos)
        {
            var a = e!["properties"]!.AsObject();
            var tad = Texto(a, "num_tad") + (Texto(a, "serie_tad") is { } s ? "-" + s : "");
            var inter = await GuardarEmbargoEIntersectar(cod, tad, a, e["geometry"], ct);
            if (inter <= 0.0001m) continue; // só encosta na divisa
            total += inter;
            var alt = Texto(a, "dat_ult_alteracao");
            if (alt is not null && string.CompareOrdinal(alt, maisRecente) > 0) maisRecente = alt;
            evid.Add(new JsonObject
            {
                ["tad"] = tad,
                ["autoInfracao"] = Texto(a, "num_auto_infracao") + (Texto(a, "serie_auto_infracao") is { } sa ? "-" + sa : ""),
                ["dataEmbargo"] = Texto(a, "dat_embargo"),
                ["infracao"] = Texto(a, "des_infracao"),
                ["processo"] = Texto(a, "num_processo"),
                ["embargado"] = Texto(a, "nome_embargado"),
                ["documento"] = Documento.Mascarar(Texto(a, "cpf_cnpj_embargado")),
                ["areaEmbargadaHa"] = Numero(a, "qtd_area_embargada"),
                ["sobreposicaoHa"] = inter,
            });
        }
        return evid.Count == 0
            ? new("embargo_ibama", titulo, "passa", "Nenhum embargo do IBAMA cruza o imóvel.", FonteIbama.Nome, FonteIbama.Link,
                carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd"))
            : new("embargo_ibama", titulo, "impede",
                $"{evid.Count} embargo(s) do IBAMA sobre {total.ToString("0.##", Br)} ha do imóvel.", FonteIbama.Nome, FonteIbama.Link,
                carga is not null ? Bases.DataBase(carga) : maisRecente, evid);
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

        var camada = prodes ? FonteInpe.CamadaProdes(bioma) : FonteInpe.CamadaDeter(bioma);
        if (geom is null) return SemDado("Sem geometria do imóvel para cruzar com a base do INPE.");
        if (camada is null)
            return SemDado(bioma is null || !prodes
                ? $"O INPE não publica {(prodes ? "o PRODES" : "o DETER")} para o bioma {bioma ?? "do imóvel (não informado)"}."
                : $"Bioma '{bioma}' sem camada do PRODES.");

        JsonArray feicoes; bool truncado;
        try { (feicoes, truncado) = await inpe.NaCaixa(camada, Caixa.De(geom), ct); }
        catch (Exception e) when (e is HttpRequestException or FonteForaException or TaskCanceledException)
        {
            log.LogWarning(e, "INPE fora ao consultar {Camada} de {Cod}", camada, cod);
            return SemDado($"Base do INPE ({camada}) indisponível agora.");
        }

        var achados = new List<(string Ordem, JsonObject Ev)>();
        decimal total = 0, desde2019 = 0;
        foreach (var f in feicoes)
        {
            var a = f!["properties"]!.AsObject();
            var chave = camada + ":" + Texto(a, prodes ? "uuid" : "gid");
            var inter = await GuardarInpeEIntersectar(prodes ? "prodes" : "deter", cod, chave, a, f["geometry"], ct);
            if (inter <= 0.0001m) continue; // só encosta na divisa
            total += inter;
            var data = Texto(a, prodes ? "image_date" : "view_date") ?? "";
            var ev = new JsonObject();
            if (prodes)
            {
                ev["ano"] = a["year"]?.DeepClone();
                ev["classe"] = Texto(a, "class_name");
                ev["dataImagem"] = data;
                if (a["year"] is JsonValue y && y.TryGetValue<int>(out var ano) && ano >= 2019) desde2019 += inter;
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

        const int mostrar = 50;
        var recentes = achados.OrderByDescending(x => x.Ordem, StringComparer.Ordinal).ToList();
        var evid = new JsonArray();
        foreach (var x in recentes.Take(mostrar)) evid.Add(x.Ev);
        var sobre = $"{achados.Count} {(prodes ? "polígono(s) de desmatamento" : "alerta(s)")} sobre {total.ToString("0.##", Br)} ha do imóvel"
            + (prodes ? $" ({desde2019.ToString("0.##", Br)} ha de 2019 em diante)" : "");
        var detalhe = sobre + ". A conferir no MCR 2-9."
            + (achados.Count > mostrar ? $" Lista dos {mostrar} mais recentes." : "")
            + (truncado ? $" A consulta passou de {FonteInpe.Limite} feições e foi cortada: pode haver mais." : "");
        return new(codigo, titulo, "conferir", detalhe, fonte, FonteInpe.Link, recentes[0].Ordem is { Length: > 0 } d ? d : hoje, evid);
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
        catch (Exception e) when (e is HttpRequestException or FonteForaException or TaskCanceledException or JsonException)
        {
            log.LogWarning(e, "SFB fora ao consultar o CNFP de {Cod}", cod);
            return SemDado("Base do Serviço Florestal Brasileiro (CNFP) indisponível agora.");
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
        var total = await AreaUniao(cod, chaves, ct);
        var maiores = achados.OrderByDescending(x => x.Ha).ToList();
        var evid = new JsonArray();
        foreach (var x in maiores.Take(50)) evid.Add(x.Ev);
        var nomes = string.Join(", ", maiores.Take(3).Select(x => x.Ev["nome"]?.ToString()).Where(n => n is not null).Distinct());
        var detalhe = $"{achados.Count} floresta(s) pública(s) tipo B sobre {total.ToString("0.##", Br)} ha do imóvel ({nomes}"
            + (achados.Count > 3 ? ", ..." : "") + "). Floresta pública sem destinação: a conferir no MCR 2-9."
            + (truncado ? $" A consulta passou de {FonteCnfp.Limite} florestas e foi cortada: pode haver mais." : "");
        return new("florestas_publicas", titulo, "conferir", detalhe, FonteCnfp.Nome, FonteCnfp.Link, dataBase, evid);
    }

    async Task<decimal> AreaUniao(string cod, List<string> chaves, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            select coalesce(round((st_area(st_union(st_intersection(i.geom, c.geom))::geography) / 10000)::numeric, 4), 0)
              from carta.imovel i, carta.cnfp c where i.cod_imovel = $1 and c.chave = any($2)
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
            catch (Exception e) when (e is HttpRequestException or FonteForaException or TaskCanceledException)
            {
                log.LogWarning(e, "SICAR fora ao buscar {Camada} de {Cod}", camada, cod);
                evid = null;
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
        return new(codigo, titulo, seHouver, detalhe + obs, FonteCar.Nome, FonteCar.Link, data, evid);
    }

    // ---------- banco ----------

    async Task<Ficha?> FichaGuardada(string cod, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("select ficha::text from carta.ficha where cod_imovel = $1 and gerada_em > now() - $2");
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(Validade);
        return await cmd.ExecuteScalarAsync(ct) is string s ? JsonSerializer.Deserialize<Ficha>(s, Json.Opcoes) : null;
    }

    async Task GuardarFicha(Ficha f, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.ficha (cod_imovel, ficha) values ($1, $2)
            on conflict (cod_imovel) do update set ficha = excluded.ficha, gerada_em = now()
            """);
        cmd.Parameters.AddWithValue(f.CodImovel);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(f, Json.Opcoes));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    async Task<decimal?> GuardarImovel(string cod, JsonObject p, JsonNode geom, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.imovel (cod_imovel, propriedades, geom, area_ha)
            select $1, $2, g, round((st_area(g::geography) / 10000)::numeric, 4)
              from (select st_multi(st_makevalid(st_setsrid(st_geomfromgeojson($3), 4326)))::geometry(MultiPolygon, 4326) g) x
            on conflict (cod_imovel) do update
               set propriedades = excluded.propriedades, geom = excluded.geom, area_ha = excluded.area_ha, buscado_em = now()
            returning area_ha
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, p.ToJsonString());
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        return (decimal?)await cmd.ExecuteScalarAsync(ct);
    }

    async Task<decimal> GuardarEmbargoEIntersectar(string cod, string tad, JsonObject atributos, JsonNode? geom, CancellationToken ct)
    {
        if (geom is null) return 0;
        await using (var cmd = banco.CreateCommand("""
            insert into carta.embargo_ibama (num_tad, atributos, geom)
            values ($1, $2, st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson($3), 4326)), 3)))
            on conflict (num_tad) do update set atributos = excluded.atributos, geom = excluded.geom, buscado_em = now()
            """))
        {
            cmd.Parameters.AddWithValue(tad);
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, atributos.ToJsonString());
            cmd.Parameters.AddWithValue(geom.ToJsonString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return await Intersectar(cod, geom, ct);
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

    /// <summary>Contorno do imóvel e dos embargos guardados, para o mapa do painel.</summary>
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
                from carta.imovel i join carta.embargo_ibama e on st_intersects(e.geom, i.geom)
               where i.cod_imovel = $1) x
            """);
        cmd.Parameters.AddWithValue(cod);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    // ---------- utilitários ----------

    static string? Texto(JsonObject o, string k) => o[k] is JsonValue v && v.ToString() is { Length: > 0 } s ? s : null;
    static decimal Numero(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<double>(out var d) ? Math.Round((decimal)d, 4) : 0;

    // códigos de bioma do SICAR, conferidos por amostra em 19/12/2026: Manaus 1, Rio Verde/GO 2, Curitiba e Campinas 3,
    // Quixadá/CE 4, Bagé/RS 5, Corumbá/MS 6 (29 de 30)
    static string? Bioma(string? c) => c switch
    {
        "1" => "Amazônia", "2" => "Cerrado", "3" => "Mata Atlântica", "4" => "Caatinga", "5" => "Pampa", "6" => "Pantanal",
        null => null, _ => c,
    };
}
