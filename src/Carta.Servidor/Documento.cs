using Carta.Nucleo;
using System.Text.Json.Nodes;
using Npgsql;

namespace Carta.Servidor;

/// <summary>Consulta por CPF/CNPJ: embargos do IBAMA e Cadastro de Empregadores do MTE. O vínculo CPF/CNPJ → imóvel do CAR não é público.</summary>
public sealed class Documento(FonteIbama ibama, NpgsqlDataSource banco)
{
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
            documento = DocumentoFiscal.Mascarar(doc),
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
            referencia = Regras.Referencia,
            consultadoEm = DateTimeOffset.Now,
        };
    }
}
