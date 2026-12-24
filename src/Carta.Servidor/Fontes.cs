using Carta.Nucleo;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Carta.Servidor;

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
        var fc = (await GetFeature("iru", Campos, $"cod_imovel='{cod}'", null, ct))["features"]!.AsArray();
        return fc.Count > 0 ? fc[0]!.AsObject() : null;
    }

    /// <summary>Feições de uma camada que cruzam o retângulo (a interseção exata é feita no PostGIS).</summary>
    public async Task<(JsonArray Feicoes, bool Truncado)> NaCaixa(string camada, string campos, Caixa c, CancellationToken ct)
    {
        var no = await GetFeature(camada, campos + ",geom", $"BBOX(geom,{c})", Limite, ct);
        return (no["features"]!.AsArray(), Resposta.Incompleta(no, Limite));
    }

    /// <summary>Máximo de feições por consulta de camada.</summary>
    public const int Limite = 200;

    async Task<JsonObject> GetFeature(string camada, string campos, string filtro, int? maximo, CancellationToken ct)
    {
        var url = "geoserver/wfs?service=WFS&version=2.0.0&request=GetFeature&outputFormat=application/json&srsName=EPSG:4326"
            + $"&typeNames=consulta_publica:{camada}&propertyName={campos}&CQL_FILTER={Uri.EscapeDataString(filtro)}"
            + (maximo is { } m ? $"&count={m}" : "");
        using var resp = await http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var corpo = await resp.Content.ReadAsStringAsync(ct);
        return Resposta.Ler(corpo, $"SICAR ({camada})", maximo is not null).No;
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
        var corpo = await resp.Content.ReadAsStringAsync(ct);
        var (no, feicoes) = Resposta.Ler(corpo, "IBAMA", geometria);
        // lista cortada: um embargo que ficou de fora viraria "nenhum embargo"
        if (Resposta.Cortada(no)) throw new FonteForaException("IBAMA: a lista de embargos veio cortada");
        foreach (var f in feicoes) ConverterDatas(f!["properties"]!.AsObject());
        return feicoes;
    }

    /// <summary>O ArcGIS publica datas (campos dat_*) em milissegundos; vira aaaa-mm-dd no fuso de Brasília.</summary>
    public static void ConverterDatas(JsonObject a)
    {
        foreach (var k in a.Select(x => x.Key).Where(k => k.StartsWith("dat_")).ToList())
            if (a[k] is JsonValue v && v.TryGetValue<long>(out var ms))
                a[k] = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromHours(-3)).ToString("yyyy-MM-dd");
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

    /// <summary>Feições da camada que cruzam o retângulo (a interseção exata é feita no PostGIS) e se a lista foi cortada em <see cref="Limite"/>.</summary>
    public async Task<(JsonArray Feicoes, bool Truncado)> NaCaixa(string camada, Caixa c, CancellationToken ct)
    {
        var url = "geoserver/ows?service=WFS&version=2.0.0&request=GetFeature&outputFormat=application/json&srsName=EPSG:4326"
            + $"&typeNames={camada}&bbox={string.Create(CultureInfo.InvariantCulture, $"{c.X1},{c.Y1},{c.X2},{c.Y2},EPSG:4326")}&count={Limite}";
        using var resp = await http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var corpo = await resp.Content.ReadAsStringAsync(ct);
        var (no, feicoes) = Resposta.Ler(corpo, $"INPE ({camada})", true);
        return (feicoes, Resposta.Incompleta(no, Limite));
    }
}

/// <summary>Cadastro Nacional de Florestas Públicas (CNFP, Serviço Florestal Brasileiro) no ArcGIS do SFB (mapas.florestal.gov.br).
/// Só as florestas tipo B (sem destinação: campo tipo = 'TIPO B', protecao = 'SEM DESTINACAO'); as tipo A (já destinadas) não entram.</summary>
public sealed class FonteCnfp(HttpClient http)
{
    public const string Nome = "SFB — Cadastro Nacional de Florestas Públicas, edição 2024 retificada em 17/07/2025, tipo B (mapas.florestal.gov.br)";
    public const string Link = "https://www.gov.br/florestal/pt-br/assuntos/cadastro-nacional-de-florestas-publicas";
    /// <summary>Máximo de florestas por consulta; se o imóvel cruzar mais, a ficha avisa.</summary>
    public const int Limite = 500;
    // item público "Cadastro Nacional de Florestas Públicas_Atualização 2024_Retificado" (conferido em 19/12/2026: 20.829 feições, 3.003 tipo B)
    const string Servico = "server/rest/services/Hosted/Cadastro_Nacional_de_Florestas_P%C3%BAblicas_Atualiza%C3%A7%C3%A3o_2024_Retificado/FeatureServer/0";
    public const string Campos = "fid,nome,codigo,categoria,classe,uf,municipio,bioma,anocriacao,area_ha,tipo";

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
        var (no, feicoes) = Resposta.Ler(corpo, "SFB (CNFP)", true);
        return (feicoes, Resposta.Cortada(no));
    }
}

/// <summary>Leitura da resposta das fontes. Página de erro, JSON cortado, erro anunciado ou falta da lista de feições = fonte fora,
/// e só a checagem dela fica sem dado.</summary>
static class Resposta
{
    /// <param name="comContorno">Consulta espacial: feição sem contorno não tem como ser cruzada, e descartá-la viraria "passa".</param>
    public static (JsonObject No, JsonArray Feicoes) Ler(string corpo, string fonte, bool comContorno = false)
    {
        JsonNode? no;
        try { no = JsonNode.Parse(corpo); }
        catch (JsonException) { throw new FonteForaException($"{fonte}: a resposta não é um JSON completo"); }
        if (no is JsonObject o && o["error"] is { } erro)
            throw new FonteForaException($"{fonte}: {(erro is JsonObject e ? e["message"] : erro)}");
        if (no is not JsonObject r || r["features"] is not JsonArray feicoes)
            throw new FonteForaException($"{fonte}: resposta sem a lista de feições");
        foreach (var f in feicoes)
        {
            if (f is not JsonObject feicao || feicao["properties"] is not JsonObject)
                throw new FonteForaException($"{fonte}: feição sem os atributos");
            if (comContorno && !(feicao["geometry"] is JsonObject g && (g["coordinates"] ?? g["geometries"]) is JsonArray { Count: > 0 }))
                throw new FonteForaException($"{fonte}: feição sem contorno");
        }
        return (r, feicoes);
    }

    /// <summary>GeoServer: a lista foi cortada no limite pedido? Ele pode responder "unknown" ou omitir o total: aí a lista cheia conta
    /// como cortada.</summary>
    public static bool Incompleta(JsonObject no, int limite)
    {
        var lidas = no["features"]!.AsArray().Count;
        return no["numberMatched"] is JsonValue v && v.TryGetValue<int>(out var n) ? n > lidas : lidas >= limite;
    }

    /// <summary>O ArcGIS avisa que cortou a lista no limite do serviço, na raiz ou em properties.</summary>
    public static bool Cortada(JsonObject no) =>
        Sim(no["exceededTransferLimit"]) || no["properties"] is JsonObject p && Sim(p["exceededTransferLimit"]);

    static bool Sim(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}

public sealed class FonteForaException(string msg) : Exception(msg)
{
    /// <summary>A fonte não respondeu (rede, tempo esgotado ou resposta fora do formato). Se foi o cliente que desistiu da consulta,
    /// o cancelamento é dele, não da fonte.</summary>
    public static bool Indisponivel(Exception e, CancellationToken cliente) =>
        e is HttpRequestException or FonteForaException or TaskCanceledException && !cliente.IsCancellationRequested;
}
