using System.Text.Json;
using System.Text.Json.Nodes;

namespace Carta.Nucleo;

/// <summary>Resultado de uma checagem: passa, impede, conferir (precisa de olho humano) ou sem_dado (base ainda não carregada).</summary>
public sealed record Checagem(string Codigo, string Titulo, string Resultado, string Detalhe, string Fonte, string? Link,
    string? DataBase, JsonNode? Evidencias = null)
{
    /// <summary>A fonte não respondeu e a checagem saiu incompleta: a ficha vale poucos minutos no cache. Não aparece na resposta.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool FonteFora { get; init; }

    /// <summary>A checagem não pôde ser feita por falta de dado do imóvel (bioma não informado ou desconhecido). Não aparece na resposta.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NaoFeita { get; init; }

    /// <summary>Limite da checagem que quem lê só o resumo da ficha precisa saber. Entra no resumo; não aparece na resposta como campo.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AvisoNoResumo { get; init; }
}

public sealed record Ficha(
    string CodImovel, string Uf, string Municipio, string? Bioma, int? ModulosFiscais, decimal? AreaHa,
    string Status, string? SituacaoAnalise,
    string Resultado, string Resumo, IReadOnlyList<Checagem> Checagens, IReadOnlyList<string> NaoVerificados,
    string Referencia, DateTimeOffset ConsultadoEm)
{
    /// <summary>A ficha que o painel devolve sem chave: sem o nome do embargado, que pode ser pessoa física. Tirado na saída, e não ao
    /// gravar, para valer também nas fichas já guardadas.</summary>
    public Ficha SemNomeDoEmbargado() => this with
    {
        Checagens = Checagens.Select(c =>
        {
            if (c.Codigo != "embargo_ibama" || c.Evidencias is null) return c;
            var evid = c.Evidencias.DeepClone();
            foreach (var e in evid.AsArray()) e!.AsObject().Remove("embargado");
            return c with { Evidencias = evid };
        }).ToList(),
    };
}

public static class Json
{
    public static readonly JsonSerializerOptions Opcoes = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
