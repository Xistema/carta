using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Carta.Api;

/// <summary>WFS público do SICAR (consulta.car.gov.br/geoserver, espaço consulta_publica). Não documentado oficialmente: consultas
/// pontuais, uma por imóvel, sempre com cache.</summary>
public sealed class FonteCar(HttpClient http)
{
    public const string Nome = "SICAR — consulta pública (WFS consulta.car.gov.br)";
    public const string Link = "https://consulta.car.gov.br/";

    const string Campos = "cod_imovel,uf,municipio,bioma,temas_ambientais,modulos_rurais,sobreposicao_area_indigena,"
        + "sobreposicao_unidade_conservacao,sobreposicao_quilombo,sobreposicao_area_embargada,sobreposicao_terras_da_uniao,"
        + "tipo_imovel,situacao_analise,status_imovel,geom";

    /// <summary>Imóvel pelo código do CAR (UF-IBGE7-32 hex). Null se não existe na base pública.</summary>
    public async Task<JsonObject?> Imovel(string cod, CancellationToken ct)
    {
        var fc = await GetFeature("iru", Campos, $"cod_imovel='{cod}'", null, ct);
        return fc.Count > 0 ? fc[0]!.AsObject() : null;
    }

    /// <summary>Feições de uma camada que cruzam o retângulo (a interseção exata é feita no PostGIS).</summary>
    public Task<JsonArray> NaCaixa(string camada, string campos, Caixa c, CancellationToken ct) =>
        GetFeature(camada, campos + ",geom", $"BBOX(geom,{c})", 200, ct);

    async Task<JsonArray> GetFeature(string camada, string campos, string filtro, int? maximo, CancellationToken ct)
    {
        var url = "geoserver/wfs?service=WFS&version=2.0.0&request=GetFeature&outputFormat=application/json&srsName=EPSG:4326"
            + $"&typeNames=consulta_publica:{camada}&propertyName={campos}&CQL_FILTER={Uri.EscapeDataString(filtro)}"
            + (maximo is { } m ? $"&count={m}" : "");
        using var resp = await http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var corpo = await resp.Content.ReadAsStringAsync(ct);
        if (!corpo.TrimStart().StartsWith('{'))
            throw new FonteForaException($"SICAR respondeu algo que não é JSON na camada {camada}");
        return JsonNode.Parse(corpo)!["features"]!.AsArray();
    }
}

/// <summary>Embargos do IBAMA publicados no PAMGIA (ArcGIS FeatureServer adm_embargos_ibama_a).</summary>
public sealed class FonteIbama(HttpClient http)
{
    public const string Nome = "IBAMA — áreas embargadas (PAMGIA, adm_embargos_ibama_a)";
    public const string Link = "https://pamgia.ibama.gov.br/";
    const string Caminho = "server/rest/services/01_Publicacoes_Bases/adm_embargos_ibama_a/FeatureServer/0/query";
    public const string Campos = "num_tad,serie_tad,uf,municipio,nome_imovel,num_auto_infracao,serie_auto_infracao,des_infracao,"
        + "dat_embargo,dat_ult_alteracao,qtd_area_embargada,sit_desmatamento,num_processo,cpf_cnpj_embargado,nome_embargado";

    /// <summary>Embargos cuja área cruza o polígono (GeoJSON em WGS84). Devolve GeoJSON com a geometria de cada embargo.</summary>
    public Task<JsonArray> QueCruzam(JsonNode geometria, CancellationToken ct)
    {
        var aneis = new JsonArray();
        foreach (var poligono in geometria["type"]!.GetValue<string>() == "Polygon"
                     ? new JsonArray(geometria["coordinates"]!.DeepClone())
                     : geometria["coordinates"]!.AsArray())
            foreach (var anel in poligono!.AsArray())
                aneis.Add(anel!.DeepClone());
        var esri = new JsonObject { ["rings"] = aneis, ["spatialReference"] = new JsonObject { ["wkid"] = 4326 } };
        return Consultar(new()
        {
            ["geometry"] = esri.ToJsonString(),
            ["geometryType"] = "esriGeometryPolygon",
            ["inSR"] = "4326",
            ["spatialRel"] = "esriSpatialRelIntersects",
            ["where"] = "1=1",
        }, true, ct);
    }

    /// <summary>Embargos em nome do CPF/CNPJ (só dígitos, como o IBAMA publica).</summary>
    public Task<JsonArray> DoDocumento(string doc, CancellationToken ct) =>
        Consultar(new() { ["where"] = $"cpf_cnpj_embargado='{doc}'" }, false, ct);

    async Task<JsonArray> Consultar(Dictionary<string, string> p, bool geometria, CancellationToken ct)
    {
        p["outFields"] = Campos;
        p["returnGeometry"] = geometria ? "true" : "false";
        p["outSR"] = "4326";
        p["f"] = "geojson";
        using var resp = await http.PostAsync(Caminho, new FormUrlEncodedContent(p), ct);
        resp.EnsureSuccessStatusCode();
        var no = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))!;
        if (no["error"] is { } erro)
            throw new FonteForaException($"IBAMA: {erro["message"]}");
        var feicoes = no["features"]!.AsArray();
        foreach (var f in feicoes)
        {
            var a = f!["properties"]!.AsObject();
            foreach (var k in a.Select(x => x.Key).Where(k => k.StartsWith("dat_")).ToList())
                if (a[k] is JsonValue v && v.TryGetValue<long>(out var ms))
                    a[k] = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromHours(-3)).ToString("yyyy-MM-dd");
        }
        return feicoes;
    }
}

/// <summary>PRODES (desmatamento anual) e DETER (alertas) do INPE, publicados no GeoServer do TerraBrasilis (WFS, ows). Uma camada de
/// PRODES por bioma; o DETER só existe para Amazônia e Cerrado.</summary>
public sealed class FonteInpe(HttpClient http)
{
    public const string Link = "https://terrabrasilis.dpi.inpe.br/";
    public const string NomeProdes = "INPE — PRODES, desmatamento anual (TerraBrasilis)";
    public const string NomeDeter = "INPE — DETER, alertas de desmatamento (TerraBrasilis)";
    /// <summary>Máximo de feições por consulta; se a caixa do imóvel tiver mais, o resultado vem truncado e a ficha avisa.</summary>
    public const int Limite = 2000;

    // nomes conferidos no GetCapabilities de 19/12/2026
    static readonly Dictionary<string, string> Prodes = new()
    {
        ["Amazônia"] = "prodes-amazon-nb:yearly_deforestation_biome",
        ["Cerrado"] = "prodes-cerrado-nb:yearly_deforestation",
        ["Mata Atlântica"] = "prodes-mata-atlantica-nb:yearly_deforestation",
        ["Caatinga"] = "prodes-caatinga-nb:yearly_deforestation",
        ["Pampa"] = "prodes-pampa-nb:yearly_deforestation",
        ["Pantanal"] = "prodes-pantanal-nb:yearly_deforestation",
    };
    static readonly Dictionary<string, string> Deter = new()
    {
        ["Amazônia"] = "deter-amz:deter_amz",
        ["Cerrado"] = "deter-cerrado-nb:deter_cerrado",
    };

    public static string? CamadaProdes(string? bioma) => bioma is not null && Prodes.TryGetValue(bioma, out var c) ? c : null;
    public static string? CamadaDeter(string? bioma) => bioma is not null && Deter.TryGetValue(bioma, out var c) ? c : null;

    /// <summary>Feições da camada que cruzam o retângulo (a interseção exata é feita no PostGIS) e se a lista foi cortada em <see cref="Limite"/>.</summary>
    public async Task<(JsonArray Feicoes, bool Truncado)> NaCaixa(string camada, Caixa c, CancellationToken ct)
    {
        var url = "geoserver/ows?service=WFS&version=2.0.0&request=GetFeature&outputFormat=application/json&srsName=EPSG:4326"
            + $"&typeNames={camada}&bbox={string.Create(CultureInfo.InvariantCulture, $"{c.X1},{c.Y1},{c.X2},{c.Y2},EPSG:4326")}&count={Limite}";
        using var resp = await http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var corpo = await resp.Content.ReadAsStringAsync(ct);
        if (!corpo.TrimStart().StartsWith('{'))
            throw new FonteForaException($"INPE respondeu algo que não é JSON na camada {camada}");
        var no = JsonNode.Parse(corpo)!;
        var feicoes = no["features"]!.AsArray();
        var casadas = no["numberMatched"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : feicoes.Count;
        return (feicoes, casadas > feicoes.Count);
    }
}

/// <summary>Cadastro Nacional de Florestas Públicas (CNFP, Serviço Florestal Brasileiro) no ArcGIS do SFB (mapas.florestal.gov.br).
/// Só as florestas tipo B (sem destinação: campo tipo = 'TIPO B', protecao = 'SEM DESTINACAO'); as tipo A (já destinadas) não entram.</summary>
public sealed class FonteCnfp(HttpClient http)
{
    public const string Nome = "SFB — Cadastro Nacional de Florestas Públicas, tipo B (mapas.florestal.gov.br)";
    public const string Link = "https://www.gov.br/florestal/pt-br/assuntos/cadastro-nacional-de-florestas-publicas";
    /// <summary>Máximo de florestas por consulta; se o imóvel cruzar mais, a ficha avisa.</summary>
    public const int Limite = 500;
    // item público "Cadastro Nacional de Florestas Públicas_Atualização 2024_Retificado" (conferido em 19/12/2026: 20.829 feições, 3.003 tipo B)
    const string Servico = "server/rest/services/Hosted/Cadastro_Nacional_de_Florestas_P%C3%BAblicas_Atualiza%C3%A7%C3%A3o_2024_Retificado/FeatureServer/0";
    public const string Campos = "fid,nome,codigo,categoria,classe,uf,municipio,bioma,anocriacao,area_ha,tipo";

    string? _dataBase;

    /// <summary>Florestas tipo B que cruzam o polígono (GeoJSON em WGS84) e se a lista foi cortada em <see cref="Limite"/>.</summary>
    public async Task<(JsonArray Feicoes, bool Truncado)> QueCruzam(JsonNode geometria, CancellationToken ct)
    {
        var aneis = new JsonArray();
        foreach (var poligono in geometria["type"]!.GetValue<string>() == "Polygon"
                     ? new JsonArray(geometria["coordinates"]!.DeepClone())
                     : geometria["coordinates"]!.AsArray())
            foreach (var anel in poligono!.AsArray())
                aneis.Add(anel!.DeepClone());
        var esri = new JsonObject { ["rings"] = aneis, ["spatialReference"] = new JsonObject { ["wkid"] = 4326 } };
        using var resp = await http.PostAsync(Servico + "/query", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["where"] = "tipo='TIPO B'",
            ["geometry"] = esri.ToJsonString(),
            ["geometryType"] = "esriGeometryPolygon",
            ["inSR"] = "4326",
            ["spatialRel"] = "esriSpatialRelIntersects",
            ["outFields"] = Campos,
            ["returnGeometry"] = "true",
            ["outSR"] = "4326",
            ["resultRecordCount"] = Limite.ToString(),
            ["f"] = "geojson",
        }), ct);
        resp.EnsureSuccessStatusCode();
        var corpo = await resp.Content.ReadAsStringAsync(ct);
        if (!corpo.TrimStart().StartsWith('{'))
            throw new FonteForaException("SFB respondeu algo que não é JSON no CNFP");
        var no = JsonNode.Parse(corpo)!;
        if (no["error"] is { } erro)
            throw new FonteForaException($"SFB: {erro["message"]}");
        var truncado = no["exceededTransferLimit"] is JsonValue v && v.TryGetValue<bool>(out var b) && b
                       || no["properties"]?["exceededTransferLimit"] is JsonValue v2 && v2.TryGetValue<bool>(out var b2) && b2;
        return (no["features"]!.AsArray(), truncado);
    }

    /// <summary>Data da última edição da camada (a base do CNFP não traz data por feição). Guardada em memória.</summary>
    public async Task<string?> DataBase(CancellationToken ct)
    {
        if (_dataBase is not null) return _dataBase;
        try
        {
            using var resp = await http.GetAsync(Servico + "?f=json", ct);
            resp.EnsureSuccessStatusCode();
            var ms = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))!["editingInfo"]?["lastEditDate"];
            if (ms is JsonValue v && v.TryGetValue<long>(out var t))
                _dataBase = DateTimeOffset.FromUnixTimeMilliseconds(t).ToOffset(TimeSpan.FromHours(-3)).ToString("yyyy-MM-dd");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { }
        return _dataBase;
    }
}

public readonly record struct Caixa(double X1, double Y1, double X2, double Y2)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{X1},{Y1},{X2},{Y2},'EPSG:4326'");

    public static Caixa De(JsonNode geometria)
    {
        double x1 = 180, y1 = 90, x2 = -180, y2 = -90;
        void Visitar(JsonNode n)
        {
            var a = n.AsArray();
            if (a.Count >= 2 && a[0] is JsonValue)
            {
                var x = a[0]!.GetValue<double>(); var y = a[1]!.GetValue<double>();
                x1 = Math.Min(x1, x); x2 = Math.Max(x2, x); y1 = Math.Min(y1, y); y2 = Math.Max(y2, y);
            }
            else foreach (var f in a) Visitar(f!);
        }
        Visitar(geometria["coordinates"]!);
        return new(x1, y1, x2, y2);
    }
}

public sealed class FonteForaException(string msg) : Exception(msg);

public static class Json
{
    public static readonly JsonSerializerOptions Opcoes = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
