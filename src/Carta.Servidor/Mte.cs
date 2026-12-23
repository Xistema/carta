using Carta.Nucleo;
using Npgsql;

namespace Carta.Servidor;

/// <summary>Cadastro de Empregadores que tenham submetido trabalhadores a condições análogas à de escravo (MTE, "lista suja").
/// A lista oficial é baixada pelo comando <c>carregar-mte</c> e gravada em <c>carta.mte_empregador</c>; o arquivo não é versionado.</summary>
public static class FonteMte
{
    public const string Nome = "MTE — Cadastro de Empregadores (trabalho análogo ao de escravo)";
    public const string Link = "https://www.gov.br/trabalho-e-emprego/pt-br/assuntos/inspecao-do-trabalho/areas-de-atuacao/combate-ao-trabalho-escravo-e-analogo-ao-de-escravo";
    // a planilha .xlsx e o .csv têm as mesmas colunas; o .csv é lido sem dependências. A versão da lista só aparece no .txt.
    public const string UrlCsv = "https://www.gov.br/trabalho-e-emprego/pt-br/assuntos/inspecao-do-trabalho/areas-de-atuacao/cadastro_de_empregadores.csv";
    public const string UrlTxt = "https://www.gov.br/trabalho-e-emprego/pt-br/assuntos/inspecao-do-trabalho/areas-de-atuacao/cadastro_de_empregadores.txt";

    /// <summary>Baixa a lista, troca o conteúdo da tabela numa transação e devolve (linhas, versão da lista).</summary>
    public static async Task<(int Linhas, DateOnly Versao)> Carregar(NpgsqlDataSource banco, HttpClient http, CancellationToken ct)
    {
        var csv = ListaMte.Decodificar(await http.GetByteArrayAsync(UrlCsv, ct));
        var versao = ListaMte.Versao(ListaMte.Decodificar(await http.GetByteArrayAsync(UrlTxt, ct)));
        var linhas = ListaMte.LerCsv(csv);
        if (linhas.Count < 50) throw new InvalidOperationException($"Lista do MTE com só {linhas.Count} linhas: abortado, tabela mantida.");
        return (await Gravar(banco, linhas, versao, ct), versao);
    }

    public static async Task<int> Gravar(NpgsqlDataSource banco, IReadOnlyList<ListaMte.Linha> linhas, DateOnly versao, CancellationToken ct)
    {
        await using var con = await banco.OpenConnectionAsync(ct);
        await using var tx = await con.BeginTransactionAsync(ct);
        await using (var del = new NpgsqlCommand("delete from carta.mte_empregador", con, tx)) await del.ExecuteNonQueryAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "insert into carta.mte_empregador (documento, nome, estabelecimento, uf, trabalhadores, decisao_data, inclusao_data, inclusao_texto, fonte_atualizacao) "
            + "values ($1,$2,$3,$4,$5,$6,$7,$8,$9)", con, tx);
        foreach (var l in linhas)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue(l.Documento);
            cmd.Parameters.AddWithValue(l.Nome);
            cmd.Parameters.AddWithValue((object?)l.Estabelecimento ?? DBNull.Value);
            cmd.Parameters.AddWithValue((object?)l.Uf ?? DBNull.Value);
            cmd.Parameters.AddWithValue(l.Trabalhadores is { } t ? t : DBNull.Value);
            cmd.Parameters.AddWithValue(l.DecisaoData is { } d ? d : DBNull.Value);
            cmd.Parameters.AddWithValue(l.InclusaoData is { } i ? i : DBNull.Value);
            cmd.Parameters.AddWithValue((object?)l.InclusaoTexto ?? DBNull.Value);
            cmd.Parameters.AddWithValue(versao);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return linhas.Count;
    }

    /// <summary>Cruza o documento com a lista. CNPJ também pela raiz (8 primeiros dígitos).</summary>
    public static async Task<object> Checar(NpgsqlDataSource banco, string doc, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand(
            "select documento, nome, estabelecimento, uf, trabalhadores, inclusao_data, inclusao_texto, fonte_atualizacao, "
            + "(select count(*) from carta.mte_empregador) as total "
            + "from carta.mte_empregador where documento = $1 or ($2 and length(documento) = 14 and left(documento, 8) = $3) "
            + "order by (documento = $1) desc, inclusao_data desc nulls last");
        cmd.Parameters.AddWithValue(doc);
        cmd.Parameters.AddWithValue(doc.Length == 14);
        cmd.Parameters.AddWithValue(doc.Length == 14 ? doc[..8] : "");
        var achados = new List<(string Doc, string Nome, string? Estab, string? Uf, int? Trab, DateOnly? Incl, string? InclTxt, DateOnly Versao)>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                achados.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : DateOnly.FromDateTime(r.GetDateTime(5)),
                    r.IsDBNull(6) ? null : r.GetString(6), DateOnly.FromDateTime(r.GetDateTime(7))));
        DateOnly? versao = achados.Count > 0 ? achados[0].Versao : null;
        if (versao is null)
        {
            await using var v = banco.CreateCommand("select max(fonte_atualizacao) from carta.mte_empregador");
            versao = await v.ExecuteScalarAsync(ct) is DateOnly dt ? dt : null;
        }
        const string codigo = "trabalho_escravo", titulo = "Cadastro de empregadores (trabalho análogo ao de escravo)";
        if (versao is null)
            return new
            {
                codigo, titulo, resultado = "sem_dado", detalhe = "Lista do MTE ainda não carregada no CARta.", fonte = Nome, link = Link,
            };
        var vtxt = versao.Value.ToString("dd/MM/yyyy");
        var dataBase = versao.Value.ToString("yyyy-MM-dd");
        if (achados.Count == 0)
            return new
            {
                codigo, titulo, resultado = "passa", detalhe = $"Documento fora do Cadastro de Empregadores do MTE (lista atualizada em {vtxt}).",
                fonte = Nome, link = Link, dataBase,
            };
        var evidencias = achados.Select(a =>
        {
            var raiz = a.Doc != doc;
            return new
            {
                nome = $"{a.Nome}{(a.Estab is null ? "" : " — " + a.Estab)} · incluído em {(a.Incl is { } i ? i.ToString("dd/MM/yyyy") : "?")}"
                       + (raiz ? $" · CNPJ {DocumentoFiscal.Mascarar(a.Doc)} (mesma raiz)" : ""),
                documento = DocumentoFiscal.Mascarar(a.Doc), empregador = a.Nome, estabelecimento = a.Estab, uf = a.Uf, trabalhadores = a.Trab,
                inclusaoData = a.Incl?.ToString("yyyy-MM-dd"), inclusao = a.InclTxt, bateuPelaRaiz = raiz,
            };
        }).ToList();
        var exatos = achados.Count(a => a.Doc == doc);
        var detalhe = exatos > 0
            ? $"{exatos} registro(s) do documento no Cadastro de Empregadores do MTE (lista atualizada em {vtxt})."
            : $"Sem o mesmo CNPJ, mas {achados.Count} registro(s) de outro estabelecimento da mesma raiz ({doc[..8]}) no Cadastro de Empregadores do MTE (lista atualizada em {vtxt}). Bateu só pela raiz: conferir se é o mesmo grupo.";
        if (exatos > 0 && exatos < achados.Count) detalhe += $" Há também {achados.Count - exatos} da mesma raiz.";
        return new { codigo, titulo, resultado = "impede", detalhe, fonte = Nome, link = Link, dataBase, evidencias };
    }
}
