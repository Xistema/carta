using System.Text.RegularExpressions;

namespace Carta.Nucleo;

/// <summary>Código do imóvel no CAR: UF-1234567-32 caracteres hexadecimais.</summary>
public static partial class CodigoCar
{
    [GeneratedRegex("^[A-Z]{2}-[0-9]{7}-[0-9A-F]{32}$")]
    private static partial Regex Formato();

    /// <summary>Normaliza o código do CAR (aceita com pontos e minúsculas). Null se o formato não confere.</summary>
    public static string? Normalizar(string cod)
    {
        var c = cod.Trim().ToUpperInvariant().Replace(".", "").Replace(" ", "");
        return Formato().IsMatch(c) ? c : null;
    }
}

/// <summary>CPF ou CNPJ do produtor.</summary>
public static class DocumentoFiscal
{
    /// <summary>Só os dígitos, se for CPF ou CNPJ com dígitos verificadores certos; senão null.</summary>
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
    /// Só os dígitos contam (a fonte pode mandar formatado); texto com dígitos fora de 11/14 não sai em claro.
    public static string? Mascarar(string? texto)
    {
        if (texto is null) return null;
        var d = new string(texto.Where(char.IsAsciiDigit).ToArray());
        return d.Length switch
        {
            11 => $"***.{d[3..6]}.{d[6..9]}-**",
            14 => $"{d[..2]}.{d[2..5]}.{d[5..8]}/{d[8..12]}-{d[12..]}",
            0 => texto,
            _ => "***",
        };
    }

    /// <summary>Para log e registro: CPF mascarado, CNPJ inteiro, qualquer outro texto vira só o tamanho (pode ser um CPF digitado errado).</summary>
    public static string ParaRegistro(string texto) =>
        Normalizar(texto) is { } n ? Mascarar(n)! : $"invalido({texto.Length})";

    public static bool CpfValido(string c)
    {
        if (c.Length != 11 || !c.All(char.IsAsciiDigit) || c.Distinct().Count() == 1) return false;
        int Dv(int n) { var s = 0; for (var i = 0; i < n; i++) s += (c[i] - '0') * (n + 1 - i); var r = s * 10 % 11; return r == 10 ? 0 : r; }
        return Dv(9) == c[9] - '0' && Dv(10) == c[10] - '0';
    }

    public static bool CnpjValido(string c)
    {
        if (c.Length != 14 || !c.All(char.IsAsciiDigit) || c.Distinct().Count() == 1) return false;
        int Dv(int n) { int[] p = n == 12 ? [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2] : [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
            var s = 0; for (var i = 0; i < n; i++) s += (c[i] - '0') * p[i]; var r = s % 11; return r < 2 ? 0 : 11 - r; }
        return Dv(12) == c[12] - '0' && Dv(13) == c[13] - '0';
    }
}
