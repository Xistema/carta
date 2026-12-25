using System.Globalization;
using System.Text.Json.Nodes;

namespace Carta.Nucleo;

/// <summary>Regras da ficha: como cada situação vira passa/conferir/impede e como as checagens viram o resultado do imóvel.</summary>
public static class Regras
{
    // Referência normativa: os números dos itens ainda não foram conferidos no texto do BCB, por isso não aparecem aqui.
    public const string Referencia = "Manual de Crédito Rural (MCR), Capítulo 2, Seção 9 — impedimentos sociais, ambientais e climáticos";

    /// <summary>Tempo que a ficha fica guardada antes de consultar as fontes de novo.</summary>
    public static readonly TimeSpan Validade = TimeSpan.FromHours(24);
    /// <summary>Validade da ficha feita com alguma fonte fora do ar: o bastante para o laudo sair igual à tela e não repetir as consultas.</summary>
    public static readonly TimeSpan ValidadeIncompleta = TimeSpan.FromMinutes(5);

    /// <summary>Área para leitura, com até duas casas. Uma sobreposição menor que isso não pode aparecer como zero: ela conta na ficha.</summary>
    public static string Hectares(decimal ha) => ha is > 0 and < 0.01m ? "menos de 0,01" : ha.ToString("0.##", Br);
    static readonly CultureInfo Br = new("pt-BR");

    /// <summary>Situação da inscrição no CAR (campo status_imovel do SICAR).</summary>
    public static (string Resultado, string Texto) SituacaoCar(string? status) => status switch
    {
        "AT" => ("passa", "CAR ativo"),
        "PE" => ("conferir", "CAR pendente"),
        "SU" => ("impede", "CAR suspenso"),
        "CA" => ("impede", "CAR cancelado"),
        _ => ("conferir", $"situação '{status}' não reconhecida"),
    };

    /// <summary>Algum "impede" torna o imóvel impedido; sem impedimento, algum "conferir" pede conferência; senão, apto.
    /// "sem_dado" não muda o resultado (aparece em NaoVerificados). Os avisos das checagens vão no fim do resumo e também não o mudam.</summary>
    public static (string Resultado, string Resumo) Resultado(IReadOnlyCollection<Checagem> checagens)
    {
        var impede = checagens.Where(c => c.Resultado == "impede").ToList();
        var conferir = checagens.Where(c => c.Resultado == "conferir").ToList();
        var (resultado, resumo) = impede.Count > 0
            ? ("impedido", "Motivo: " + string.Join("; ", impede.Select(c => c.Titulo)) + ".")
            : conferir.Count > 0
                ? ("conferir", "Sem impedimento automático; conferir: " + string.Join("; ", conferir.Select(c => c.Titulo)) + ".")
                : ("apto", "Sem impedimento nas checagens disponíveis.");
        return (resultado, string.Join(" ", checagens.Select(c => c.AvisoNoResumo).OfType<string>().Prepend(resumo)));
    }

    // códigos de bioma do SICAR, conferidos por amostra em 19/12/2026: Manaus 1, Rio Verde/GO 2, Curitiba e Campinas 3,
    // Quixadá/CE 4, Bagé/RS 5, Corumbá/MS 6 (29 de 30)
    public static string? Bioma(string? c) => c switch
    {
        "1" => "Amazônia", "2" => "Cerrado", "3" => "Mata Atlântica", "4" => "Caatinga", "5" => "Pampa", "6" => "Pantanal",
        null => null, _ => c,
    };

    // nomes das camadas do TerraBrasilis conferidos no GetCapabilities de 19/12/2026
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

    /// <summary>Camada do PRODES do bioma; null se o bioma não tem.</summary>
    public static string? CamadaProdes(string? bioma) => bioma is not null && Prodes.TryGetValue(bioma, out var c) ? c : null;
    /// <summary>Camada do DETER do bioma; só Amazônia e Cerrado têm.</summary>
    public static string? CamadaDeter(string? bioma) => bioma is not null && Deter.TryGetValue(bioma, out var c) ? c : null;
}

/// <summary>Retângulo envolvente de uma geometria GeoJSON (longitude/latitude).</summary>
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
