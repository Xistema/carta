using Carta.Nucleo;
using System.Globalization;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Carta.Servidor;

/// <summary>Laudo em PDF da ficha: resultado, cada checagem com fonte e data da base, e as ressalvas.</summary>
public static class Laudo
{
    static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");

    static Laudo() => QuestPDF.Settings.License = LicenseType.Community;

    public static byte[] Gerar(Ficha f) => Document.Create(doc => doc.Page(pg =>
    {
        pg.Size(PageSizes.A4);
        pg.Margin(36);
        pg.DefaultTextStyle(t => t.FontSize(9.5f));

        pg.Header().Column(c =>
        {
            c.Item().Row(r =>
            {
                r.RelativeItem().Text("CARta — laudo de conformidade socioambiental").FontSize(15).Bold();
                r.ConstantItem(170).AlignRight().Text($"Emitido em {f.ConsultadoEm.ToOffset(TimeSpan.FromHours(-3)):dd/MM/yyyy HH:mm}").FontSize(8.5f);
            });
            c.Item().PaddingTop(2).Text(f.Referencia).FontSize(8.5f).FontColor(Colors.Grey.Darken1);
            c.Item().PaddingTop(6).LineHorizontal(0.6f);
        });

        pg.Content().PaddingTop(10).Column(c =>
        {
            c.Spacing(8);
            c.Item().Table(t =>
            {
                t.ColumnsDefinition(d => { d.ConstantColumn(110); d.RelativeColumn(); });
                void L(string k, string? v) { t.Cell().Text(k).Bold(); t.Cell().Text(v ?? "—"); }
                L("Imóvel (CAR)", f.CodImovel);
                L("Município / UF", $"{f.Municipio} / {f.Uf}");
                L("Bioma", f.Bioma);
                L("Área (calculada)", f.AreaHa is { } a ? a.ToString("N2", Br) + " ha" : null);
                L("Módulos fiscais", f.ModulosFiscais == 0 ? "menos de 1" : f.ModulosFiscais?.ToString());
                L("Situação do CAR", f.Status + (f.SituacaoAnalise is null ? "" : " — " + f.SituacaoAnalise));
            });

            var (cor, rotulo) = f.Resultado switch
            {
                "impedido" => (Colors.Red.Darken2, "IMPEDIDO"),
                "conferir" => (Colors.Orange.Darken2, "CONFERIR"),
                _ => (Colors.Green.Darken2, "SEM IMPEDIMENTO NAS CHECAGENS DISPONÍVEIS"),
            };
            c.Item().Border(1).BorderColor(cor).Padding(8).Column(r =>
            {
                r.Item().Text(rotulo).FontSize(13).Bold().FontColor(cor);
                r.Item().Text(f.Resumo);
            });

            c.Item().Text("Checagens").FontSize(11).Bold();
            c.Item().Table(t =>
            {
                t.ColumnsDefinition(d => { d.RelativeColumn(3); d.ConstantColumn(58); d.RelativeColumn(5); d.RelativeColumn(3); });
                foreach (var h in new[] { "Checagem", "Resultado", "Detalhe", "Fonte e data da base" })
                    t.Cell().Background(Colors.Grey.Lighten3).Padding(3).Text(h).Bold();
                foreach (var ch in f.Checagens)
                {
                    var corR = ch.Resultado switch
                    {
                        "impede" => Colors.Red.Darken2, "conferir" => Colors.Orange.Darken2,
                        "passa" => Colors.Green.Darken2, _ => Colors.Grey.Darken1,
                    };
                    t.Cell().BorderBottom(0.4f).Padding(3).Text(ch.Titulo);
                    t.Cell().BorderBottom(0.4f).Padding(3).Text(Rotulo(ch.Resultado)).Bold().FontColor(corR);
                    t.Cell().BorderBottom(0.4f).Padding(3).Column(d =>
                    {
                        d.Item().Text(ch.Detalhe);
                        if (ch.Codigo == "embargo_ibama" && ch.Evidencias is System.Text.Json.Nodes.JsonArray ev)
                            foreach (var e in ev)
                                d.Item().PaddingTop(2).Text($"TAD {e!["tad"]} · auto {e["autoInfracao"]} · embargo em {Data(e["dataEmbargo"]?.ToString())} · " +
                                                            $"{Ha(e["sobreposicaoHa"])} ha no imóvel").FontSize(8);
                        if (ch.Codigo == "florestas_publicas" && ch.Evidencias is System.Text.Json.Nodes.JsonArray fp)
                            foreach (var e in fp)
                                d.Item().PaddingTop(2).Text($"{e!["nome"]} · {e["codigo"]} · {e["categoria"]} · {e["municipio"]}/{e["uf"]} · " +
                                                            $"{Ha(e["sobreposicaoHa"])} ha no imóvel").FontSize(8);
                        if (ch.Codigo is "prodes" or "deter" && ch.Evidencias is System.Text.Json.Nodes.JsonArray inpe)
                            foreach (var e in inpe)
                                d.Item().PaddingTop(2).Text((ch.Codigo == "prodes" ? $"PRODES {e!["ano"]} · imagem de {Data(e["dataImagem"]?.ToString())}" : $"Alerta de {Data(e!["data"]?.ToString())}") +
                                                            $" · {e["classe"]} · {Ha(e["sobreposicaoHa"])} ha no imóvel").FontSize(8);
                    });
                    t.Cell().BorderBottom(0.4f).Padding(3).Text($"{ch.Fonte}\n{(ch.DataBase is null ? "" : "consulta em " + Data(ch.DataBase))}").FontSize(8);
                }
            });

            c.Item().PaddingTop(6).Text("Ressalvas").FontSize(11).Bold();
            c.Item().Text(t =>
            {
                t.Span("Laudo automático, feito com dados públicos consultados na data indicada em cada linha. ");
                t.Span("Não substitui a análise da instituição financeira nem certidões oficiais. ");
                t.Span("\"Sem dado\" significa que a checagem não foi feita, porque a base não está ligada ao CARta ou não é publicada para o bioma do imóvel: ela precisa ser feita por outro meio. ");
                t.Span("A base pública do CAR não informa o titular do imóvel: checagens por CPF/CNPJ (embargos em nome do produtor, ");
                t.Span("cadastro de empregadores do MTE) são consultadas à parte.");
            });
        });

        pg.Footer().AlignCenter().Text(t =>
        {
            t.Span("CARta · código aberto · página ").FontSize(8);
            t.CurrentPageNumber().FontSize(8);
            t.Span(" de ").FontSize(8);
            t.TotalPages().FontSize(8);
        });
    })).GeneratePdf();

    static string Rotulo(string r) => r switch
    {
        "impede" => "Impede", "conferir" => "Conferir", "passa" => "Passa", _ => "Sem dado",
    };

    // o número é decimal na ficha recém-calculada e JsonElement na que veio do cache: GetValue<double> só aceita a segunda
    static string Ha(System.Text.Json.Nodes.JsonNode? n) =>
        Regras.Hectares(n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<decimal>(out var d) ? d : 0);

    // só o dia, como a fonte publicou: converter "...Z" para o fuso local mostraria o dia anterior
    internal static string Data(string? iso) =>
        iso is { Length: >= 10 } && DateOnly.TryParseExact(iso[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : iso ?? "—";
}
