using Carta.Nucleo;
using System.Text.Json.Nodes;
using Npgsql;

namespace Carta.Servidor;

/// <summary>Bases nacionais guardadas inteiras no PostGIS (IBAMA e CNFP tipo B). A carga baixa tudo em páginas do ArcGIS e troca o
/// conteúdo numa transação; as consultas devolvem GeoJSON no mesmo formato da fonte, para o avaliador tratar igual.</summary>
public static class Bases
{
    /// <summary>Até quando a carga vale; passado isso a ficha volta a consultar a fonte.</summary>
    public static readonly Dictionary<string, TimeSpan> Validade = new()
    {
        ["ibama"] = TimeSpan.FromDays(3),
        ["cnfp"] = TimeSpan.FromDays(15),
    };

    public sealed record Carga(int Registros, DateOnly? Versao, DateTimeOffset CarregadoEm);

    /// <summary>Carga vigente da base, ou null se nunca carregada, vazia ou vencida. A tabela também é conferida: num banco restaurado
    /// sem ela, o registro da carga sozinho daria por vigente uma base vazia.</summary>
    public static async Task<Carga?> Vigente(NpgsqlDataSource banco, string base_, CancellationToken ct)
    {
        // o nome da tabela vem só de constantes do código (ibama, cnfp)
        await using var cmd = banco.CreateCommand($"""
            select registros, versao, carregado_em from carta.carga
             where base = $1 and exists (select 1 from carta.{base_}_base where geom is not null)
            """);
        cmd.Parameters.AddWithValue(base_);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var c = new Carga(r.GetInt32(0), r.IsDBNull(1) ? null : DateOnly.FromDateTime(r.GetDateTime(1)),
            new DateTimeOffset(r.GetDateTime(2)));
        return c.Registros > 0 && DateTimeOffset.Now - c.CarregadoEm <= Validade[base_] ? c : null;
    }

    /// <summary>Data a mostrar na ficha ("consulta em"): o dia em que a cópia local foi baixada da fonte. A versão (no IBAMA, a
    /// alteração mais recente da base) fica só em carta.carga: é a data de um registro, não da consulta.</summary>
    public static string DataBase(Carga c) => DateOnly.FromDateTime(c.CarregadoEm.LocalDateTime).ToString("yyyy-MM-dd");

    // ---------- carga ----------

    /// <summary>Parte mínima da carga com contorno de área positiva: só esses registros cruzam com um imóvel. Conferido em 24/12/2026:
    /// o IBAMA publica 85% dos embargos com contorno, e o CNFP, 100%.</summary>
    static readonly Dictionary<string, double> MinimoComContorno = new() { ["ibama"] = 0.80, ["cnfp"] = 1 };

    /// <summary>Quanto a parte com contorno pode cair de uma carga para a outra. Só vale contra uma base de verdade (mil registros ou mais).</summary>
    const double QuedaMaxima = 0.01;

    const string IbamaServico = "https://pamgia.ibama.gov.br/server/rest/services/01_Publicacoes_Bases/adm_embargos_ibama_a/FeatureServer/0/query";
    const string CnfpServico = "https://mapas.florestal.gov.br/server/rest/services/Hosted/Cadastro_Nacional_de_Florestas_P%C3%BAblicas_Atualiza%C3%A7%C3%A3o_2024_Retificado/FeatureServer/0/query";

    public static Task<(int, DateOnly?)> CarregarIbama(NpgsqlDataSource banco, HttpClient http, CancellationToken ct) =>
        Carregar(banco, http, "ibama", IbamaServico, "1=1", "objectid," + FonteIbama.Campos, "objectid", 1000, """
            insert into carta.ibama_base (objectid, tad, documento, atributos, geom)
            select (f->'properties'->>'objectid')::bigint,
                   (f->'properties'->>'num_tad') || coalesce('-' || nullif(f->'properties'->>'serie_tad', ''), ''),
                   nullif(f->'properties'->>'cpf_cnpj_embargado', ''),
                   (f->'properties') - 'objectid',
                   (select case when st_area(p) > 0 then p end from (select st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson(nullif(f->>'geometry', 'null')), 4326)), 3)) p) x)
              from jsonb_array_elements($1::jsonb->'features') f
            on conflict (objectid) do nothing
            """, "delete from carta.ibama_base",
            // versão = última alteração publicada (dat_ult_alteracao já convertida para aaaa-mm-dd)
            "select max((atributos->>'dat_ult_alteracao')::date) from carta.ibama_base", ct);

    public static Task<(int, DateOnly?)> CarregarCnfp(NpgsqlDataSource banco, HttpClient http, CancellationToken ct) =>
        Carregar(banco, http, "cnfp", CnfpServico, "tipo='TIPO B'", FonteCnfp.Campos, "fid", 100, """
            insert into carta.cnfp_base (fid, atributos, geom)
            select (f->'properties'->>'fid')::bigint, f->'properties',
                   (select case when st_area(p) > 0 then p end from (select st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson(nullif(f->>'geometry', 'null')), 4326)), 3)) p) x)
              from jsonb_array_elements($1::jsonb->'features') f
            on conflict (fid) do nothing
            """, "delete from carta.cnfp_base", null, ct);

    /// <summary>Baixa a camada inteira em páginas, cada uma a partir da última chave recebida (com deslocamento, um
    /// registro excluído na fonte no meio da carga faria pular outro), e troca o conteúdo da tabela numa transação. Aborta e mantém
    /// a carga anterior se a fonte anunciar zero registro ou se vierem menos registros distintos que o total anunciado
    /// (contado antes e depois: vale o menor, porque a fonte pode mudar durante a carga), menos contornos que <see cref="MinimoComContorno"/>
    /// ou uma queda de contornos maior que <see cref="QuedaMaxima"/>.</summary>
    static async Task<(int, DateOnly?)> Carregar(NpgsqlDataSource banco, HttpClient http, string nome, string servico, string where,
        string campos, string ordem, int pagina, string inserir, string apagar, string? sqlVersao, CancellationToken ct)
    {
        async Task<int> Total() =>
            (await Consultar(http, servico, new() { ["where"] = where, ["returnCountOnly"] = "true", ["f"] = "json" }, ct))["count"]!.GetValue<int>();
        var total = await Total();
        // fonte em manutenção responde 200 com zero: gravar isso faria a ficha dizer "passa" sem base nenhuma
        if (total <= 0) throw new InvalidOperationException($"{nome}: a fonte anunciou {total} registros; carga abortada, base anterior mantida.");
        await using var con = await banco.OpenConnectionAsync(ct);
        await using var tx = await con.BeginTransactionAsync(ct);
        double? antes = null;
        await using (var cmd = new NpgsqlCommand($"select case when count(*) >= 1000 then count(geom)::float8 / count(*) end from carta.{nome}_base", con, tx))
            antes = await cmd.ExecuteScalarAsync(ct) as double?;
        await using (var del = new NpgsqlCommand(apagar, con, tx)) await del.ExecuteNonQueryAsync(ct);
        var gravados = 0; // conta o que entrou na tabela: página repetida pela fonte não pode completar o total no lugar da que faltou
        for (long? ultima = null; ; )
        {
            var no = await Consultar(http, servico, new()
            {
                ["where"] = ultima is { } u ? $"({where}) and {ordem} > {u}" : where, ["outFields"] = campos, ["returnGeometry"] = "true", ["outSR"] = "4326", ["f"] = "geojson",
                ["orderByFields"] = ordem, ["resultRecordCount"] = pagina.ToString(),
            }, ct);
            var feicoes = no["features"]!.AsArray();
            if (feicoes.Count == 0) break;
            foreach (var f in feicoes) FonteIbama.ConverterDatas(f!["properties"]!.AsObject());
            await using (var ins = new NpgsqlCommand(inserir, con, tx) { CommandTimeout = 300 })
            {
                ins.Parameters.AddWithValue(no.ToJsonString());
                gravados += await ins.ExecuteNonQueryAsync(ct);
            }
            var maior = feicoes.Max(f => f!["properties"]![ordem]!.GetValue<long>());
            // fonte que ignora o filtro da chave repete a mesma página para sempre, e a página vazia nunca chega
            if (maior <= ultima)
                throw new InvalidOperationException($"{nome}: a fonte repete páginas ({gravados} de {total}); carga abortada, base anterior mantida.");
            ultima = maior; // a fonte pode devolver menos que a página pedida: só para na página vazia
        }
        total = Math.Min(total, await Total());
        if (total <= 0 || gravados < total)
            throw new InvalidOperationException($"{nome}: vieram {gravados} registros distintos de {total}; carga abortada, base anterior mantida.");
        // registro sem contorno não cruza com nada: uma carga cheia deles faria a ficha dizer "passa"
        await using (var util = new NpgsqlCommand($"select count(geom) from carta.{nome}_base", con, tx))
            if (await util.ExecuteScalarAsync(ct) is not long n || n < gravados * Math.Max(MinimoComContorno[nome], (antes ?? 0) - QuedaMaxima))
                throw new InvalidOperationException($"{nome}: poucos dos {gravados} registros vieram com contorno; carga abortada, base anterior mantida.");
        DateOnly? versao = null;
        if (sqlVersao is not null)
            await using (var v = new NpgsqlCommand(sqlVersao, con, tx))
                versao = await v.ExecuteScalarAsync(ct) switch { DateOnly d => d, DateTime dt => DateOnly.FromDateTime(dt), _ => null };
        await using (var reg = new NpgsqlCommand("""
            insert into carta.carga (base, registros, versao, carregado_em) values ($1, $2, $3, now())
            on conflict (base) do update set registros = excluded.registros, versao = excluded.versao, carregado_em = now()
            """, con, tx))
        {
            reg.Parameters.AddWithValue(nome);
            reg.Parameters.AddWithValue(gravados);
            reg.Parameters.AddWithValue(versao is { } x ? x : DBNull.Value);
            await reg.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return (gravados, versao);
    }

    static async Task<JsonNode> Consultar(HttpClient http, string servico, Dictionary<string, string> p, CancellationToken ct)
    {
        for (var tentativa = 1; ; tentativa++)
        {
            try
            {
                using var resp = await http.PostAsync(servico, new FormUrlEncodedContent(p), ct);
                resp.EnsureSuccessStatusCode();
                var corpo = await resp.Content.ReadAsStringAsync(ct);
                var no = JsonNode.Parse(corpo)!;
                if (no["error"] is { } erro) throw new FonteForaException(erro["message"]?.ToString() ?? "erro na fonte");
                return no;
            }
            catch (Exception) when (tentativa < 4 && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * tentativa), ct);
            }
        }
    }

    // ---------- consulta ----------

    /// <summary>Feições (GeoJSON) da base local cuja geometria cruza o contorno (EWKB) do imóvel.</summary>
    public static async Task<JsonArray> QueCruzamImovel(NpgsqlDataSource banco, string tabela, byte[] contorno, CancellationToken ct)
    {
        // o nome da tabela vem só de constantes do código (ibama_base, cnfp_base)
        await using var cmd = banco.CreateCommand($"""
            select json_build_object('type', 'Feature', 'properties', b.atributos, 'geometry', st_asgeojson(b.geom)::json)::text
              from carta.{tabela} b where st_intersects(b.geom, st_geomfromewkb($1))
            """);
        cmd.Parameters.AddWithValue(contorno);
        var res = new JsonArray();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) res.Add(JsonNode.Parse(r.GetString(0)));
        return res;
    }

    /// <summary>Quantos embargos da base local não têm contorno que possa ser cruzado com um imóvel; null se a contagem falhar:
    /// ela só alimenta o aviso da ficha, que nesse caso sai sem o número.</summary>
    public static async Task<long?> IbamaSemContorno(NpgsqlDataSource banco, ILogger log, CancellationToken ct)
    {
        try
        {
            await using var cmd = banco.CreateCommand("select count(*) from carta.ibama_base where geom is null");
            return (long)(await cmd.ExecuteScalarAsync(ct))!;
        }
        catch (NpgsqlException e)
        {
            log.LogWarning(e, "Contagem dos embargos sem contorno falhou");
            return null;
        }
    }

    /// <summary>Embargos da base local em nome do documento (sem geometria).</summary>
    public static async Task<JsonArray> IbamaDoDocumento(NpgsqlDataSource banco, string doc, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand(
            "select json_build_object('type', 'Feature', 'properties', atributos)::text from carta.ibama_base where documento = $1");
        cmd.Parameters.AddWithValue(doc);
        var res = new JsonArray();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) res.Add(JsonNode.Parse(r.GetString(0)));
        return res;
    }
}
