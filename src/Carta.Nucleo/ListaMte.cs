using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Carta.Nucleo;

/// <summary>Leitura da lista oficial do Cadastro de Empregadores do MTE ("lista suja"): CSV e data de versão. Sem banco nem HTTP.</summary>
public static partial class ListaMte
{
    public sealed record Linha(string Documento, string Nome, string? Estabelecimento, string? Uf, int? Trabalhadores,
        DateOnly? DecisaoData, DateOnly? InclusaoData, string? InclusaoTexto);

    /// <summary>O MTE publica em Windows-1252; aceita UTF-8 se um dia mudar.</summary>
    public static string Decodificar(byte[] b)
    {
        try { return new UTF8Encoding(false, true).GetString(b).TrimStart('﻿'); }
        catch (DecoderFallbackException) { return CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(b); }
    }

    /// <summary>"Cadastro atualizado em 10/12/2026." no cabeçalho do .txt.</summary>
    public static DateOnly Versao(string txt)
    {
        var m = VersaoRx().Match(txt[..Math.Min(txt.Length, 2000)]);
        if (!m.Success || !DateOnly.TryParseExact(m.Groups[1].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var v))
            throw new InvalidOperationException("Não achei a data de atualização no cabeçalho da lista do MTE.");
        return v;
    }

    [GeneratedRegex(@"Cadastro atualizado em (\d{2}/\d{2}/\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex VersaoRx();

    /// <summary>Colunas: ID;Ano;UF;Empregador;CNPJ/CPF;Estabelecimento;Trabalhadores;CNAE;Decisão administrativa;Inclusão.
    /// A inclusão pode vir como períodos ("06/10/2025 a 05/02/2026, 19/08/2026"): vale a última data, o texto original fica guardado.</summary>
    public static List<Linha> LerCsv(string csv)
    {
        var res = new List<Linha>();
        foreach (var c in Registros(csv).Skip(1))
        {
            if (c.Count < 10) continue;
            var doc = new string(c[4].Where(char.IsDigit).ToArray());
            if (doc.Length is not (11 or 14)) continue;
            var datas = DataRx().Matches(c[9]).Select(m => Data(m.Value)).Where(d => d is not null).ToList();
            res.Add(new Linha(doc, c[3].Trim(), Nulo(c[5]), Nulo(c[2]),
                int.TryParse(c[6].Trim(), out var t) ? t : null, Data(c[8].Trim()), datas.LastOrDefault(), Nulo(c[9])));
        }
        return res;
    }

    [GeneratedRegex(@"\d{2}/\d{2}/\d{4}")]
    private static partial Regex DataRx();

    static string? Nulo(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    static DateOnly? Data(string s) =>
        DateOnly.TryParseExact(s, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>CSV com ponto e vírgula, aspas opcionais e quebra de linha CRLF.</summary>
    public static IEnumerable<List<string>> Registros(string csv)
    {
        var campo = new StringBuilder();
        var reg = new List<string>();
        var aspas = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var ch = csv[i];
            if (aspas)
            {
                if (ch == '"' && i + 1 < csv.Length && csv[i + 1] == '"') { campo.Append('"'); i++; }
                else if (ch == '"') aspas = false;
                else campo.Append(ch);
            }
            else if (ch == '"') aspas = true;
            else if (ch == ';') { reg.Add(campo.ToString()); campo.Clear(); }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++;
                reg.Add(campo.ToString()); campo.Clear();
                if (reg.Count > 1 || reg[0].Length > 0) yield return reg;
                reg = [];
            }
            else campo.Append(ch);
        }
        if (campo.Length > 0 || reg.Count > 0) { reg.Add(campo.ToString()); yield return reg; }
    }
}
