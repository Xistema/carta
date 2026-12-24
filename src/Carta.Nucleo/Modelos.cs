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
}

public sealed record Ficha(
    string CodImovel, string Uf, string Municipio, string? Bioma, int? ModulosFiscais, decimal? AreaHa,
    string Status, string? SituacaoAnalise,
    string Resultado, string Resumo, IReadOnlyList<Checagem> Checagens, IReadOnlyList<string> NaoVerificados,
    string Referencia, DateTimeOffset ConsultadoEm);

public static class Json
{
    public static readonly JsonSerializerOptions Opcoes = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
