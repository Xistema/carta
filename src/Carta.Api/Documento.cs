using System.Text.Json.Nodes;
using Npgsql;

namespace Carta.Api;

/// <summary>Consulta por CPF/CNPJ: embargos do IBAMA e Cadastro de Empregadores do MTE. O vínculo CPF/CNPJ → imóvel do CAR não é público.</summary>
public sealed class Documento(FonteIbama ibama, NpgsqlDataSource banco)
{
    public static string? Normalizar(string doc)
    {
        var d = new string(doc.Where(char.IsDigit).ToArray());
        return d.Length switch
        {
            11 when CpfValido(d) => d,
            14 when CnpjValido(d) => d,
            _ => null,
        };
    }

    /// <summary>CPF aparece como a Receita publica (***.456.789-**); CNPJ é de empresa e vai inteiro.</summary>
    public static string? Mascarar(string? d) => d switch
    {
        { Length: 11 } => $"***.{d[3..6]}.{d[6..9]}-**",
        { Length: 14 } => $"{d[..2]}.{d[2..5]}.{d[5..8]}/{d[8..12]}-{d[12..]}",
        _ => d,
    };

    public async Task<object> Consultar(string doc, CancellationToken ct)
    {
        var carga = await Bases.Vigente(banco, "ibama", ct);
        var embargos = carga is not null ? await Bases.IbamaDoDocumento(banco, doc, ct) : await ibama.DoDocumento(doc, ct);
        var lista = embargos.Select(e =>
        {
            var a = e!["properties"]!.AsObject();
            return new
            {
                tad = $"{a["num_tad"]}{(a["serie_tad"] is { } s ? "-" + s : "")}",
                dataEmbargo = a["dat_embargo"]?.ToString(),
                municipio = a["municipio"]?.ToString(),
                uf = a["uf"]?.ToString(),
                imovel = a["nome_imovel"]?.ToString(),
                infracao = a["des_infracao"]?.ToString(),
                areaEmbargadaHa = a["qtd_area_embargada"]?.GetValue<double>(),
            };
        }).OrderByDescending(e => e.dataEmbargo).ToList();
        return new
        {
            documento = Mascarar(doc),
            checagens = new object[]
            {
                new
                {
                    codigo = "embargo_ibama", titulo = "Embargos do IBAMA em nome do documento",
                    resultado = lista.Count > 0 ? "impede" : "passa",
                    detalhe = lista.Count > 0 ? $"{lista.Count} embargo(s) em nome do documento." : "Nenhum embargo do IBAMA em nome do documento.",
                    fonte = FonteIbama.Nome, link = FonteIbama.Link,
                    dataBase = carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd"),
                    evidencias = lista,
                },
                await FonteMte.Checar(banco, doc, ct),
            },
            referencia = Avaliador.Referencia,
            consultadoEm = DateTimeOffset.Now,
        };
    }

    static bool CpfValido(string c)
    {
        if (c.Distinct().Count() == 1) return false;
        int Dv(int n) { var s = 0; for (var i = 0; i < n; i++) s += (c[i] - '0') * (n + 1 - i); var r = s * 10 % 11; return r == 10 ? 0 : r; }
        return Dv(9) == c[9] - '0' && Dv(10) == c[10] - '0';
    }

    static bool CnpjValido(string c)
    {
        if (c.Distinct().Count() == 1) return false;
        int Dv(int n) { int[] p = n == 12 ? [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2] : [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
            var s = 0; for (var i = 0; i < n; i++) s += (c[i] - '0') * p[i]; var r = s % 11; return r < 2 ? 0 : 11 - r; }
        return Dv(12) == c[12] - '0' && Dv(13) == c[13] - '0';
    }
}
