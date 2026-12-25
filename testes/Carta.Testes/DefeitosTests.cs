using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Carta.Servidor;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Carta.Testes;

/// <summary>Defeitos da tarefa #276, com as fontes simuladas (SICAR e INPE pela rede de teste; IBAMA pela base local).</summary>
[Collection("site")]
public class DefeitosTests(Site site) : IAsyncLifetime
{
    // dois imóveis próximos, sem divisa comum, cada um com 0,01 x 0,01 grau
    const string A = "MT-5100000-276A0000000000000000000000000001";
    const string B = "MT-5100000-276B0000000000000000000000000002";
    static readonly string QuadraA = Quadra(-57, -56.99), QuadraB = Quadra(-56.98, -56.97);
    // quadrado com uma ponta de linha solta: st_makevalid devolve GeometryCollection (polígono + linha)
    const string ComPonta = """{"type":"Polygon","coordinates":[[[-57,-10],[-56.99,-10],[-56.99,-9.99],[-56.99,-9.98],[-56.99,-9.99],[-57,-9.99],[-57,-10]]]}""";

    readonly Dictionary<string, string?> imoveis = new() { [A] = QuadraA, [B] = QuadraB };
    bool inpeFora, cnfpFora, ibamaFora;
    Action? aoChamarInpe;

    static string Quadra(double x0, double x1) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $$"""{"type":"Polygon","coordinates":[[[{{x0}},-10],[{{x1}},-10],[{{x1}},-9.99],[{{x0}},-9.99],[{{x0}},-10]]]}""");

    public async Task InitializeAsync()
    {
        await Limpar();
        await Executar("insert into carta.carga (base, registros) values ('ibama', 1) on conflict (base) do update set registros = 1, carregado_em = now()");
        site.Rede = Responder;
    }

    public async Task DisposeAsync()
    {
        site.Rede = null;
        await Limpar();
        await Executar("update carta.carga set registros = 1, carregado_em = now() where base = 'ibama'");
    }

    async Task Limpar()
    {
        await Executar("truncate carta.ibama_base; " + Site.EmbargoLonge);
        await Executar($"delete from carta.ficha where cod_imovel in ('{A}', '{B}')");
        await Executar($"delete from carta.imovel where cod_imovel in ('{A}', '{B}')");
    }

    string bioma = "\"1\"", embargadaCar = "0", outrasCar = SemOutras;
    const string SemOutras = ""","sobreposicao_area_indigena":0,"sobreposicao_unidade_conservacao":0,"sobreposicao_quilombo":0,"sobreposicao_terras_da_uniao":0""";

    HttpResponseMessage Responder(HttpRequestMessage r, CancellationToken ct)
    {
        var url = Uri.UnescapeDataString(r.RequestUri!.ToString());
        if (r.RequestUri.Host == "consulta.car.gov.br")
        {
            var cod = imoveis.Keys.Single(url.Contains);
            return Json($$$"""
                {"features":[{"type":"Feature","geometry":{{{imoveis[cod] ?? "null"}}},"properties":{"cod_imovel":"{{{cod}}}","uf":"MT",
                 "municipio":"Teste","bioma":{{{bioma}}},"modulos_rurais":1,"status_imovel":"AT","sobreposicao_area_embargada":{{{embargadaCar}}}{{{outrasCar}}}}}]}
                """);
        }
        if (r.RequestUri.Host == "terrabrasilis.dpi.inpe.br") Interlocked.Exchange(ref aoChamarInpe, null)?.Invoke();
        if (r.RequestUri.Host == "terrabrasilis.dpi.inpe.br" && inpeFora || r.RequestUri.Host == "mapas.florestal.gov.br" && cnfpFora)
            throw new HttpRequestException("fonte fora (simulada)");
        if (ibamaFora && r.RequestUri.Host.Contains("ibama")) throw new HttpRequestException("fonte fora (simulada)");
        return Json("""{"features":[]}""");
    }

    static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, Encoding.UTF8, "application/json") };

    async Task Executar(string sql)
    {
        await using var cmd = site.Banco.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    async Task<long> Contar(string sql)
    {
        await using var cmd = site.Banco.CreateCommand(sql);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    Task Embargo(long id, string tad, string geom) => Executar($$"""
        insert into carta.ibama_base (objectid, tad, atributos, geom) values ({{id}}, '{{tad}}', '{"num_tad":"{{tad}}","dat_embargo":"2024-05-10"}',
          st_multi(st_setsrid(st_geomfromgeojson('{{geom}}'), 4326)))
        """);

    HttpClient Cliente()
    {
        var c = site.CreateClient();
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
        return c;
    }

    Avaliador Avaliador() => site.Services.GetRequiredService<Avaliador>();

    static string[] Tads(string? mapa) => JsonNode.Parse(mapa!)!["features"]!.AsArray()
        .Where(f => f!["properties"]!["tipo"]!.ToString() == "embargo").Select(f => f!["properties"]!["nome"]!.ToString()).Order().ToArray();

    [Fact]
    public async Task Laudo_sai_na_primeira_chamada_com_a_ficha_fora_do_cache()
    {
        await Embargo(1, "T276-1", QuadraA);
        using var c = Cliente();
        foreach (var vez in new[] { "sem cache", "com cache" })
        {
            var r = await c.GetAsync($"/p/car/{A}/laudo.pdf");
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{vez}: {(int)r.StatusCode}");
            Assert.Equal("application/pdf", r.Content.Headers.ContentType!.MediaType);
        }
    }

    [Fact]
    public async Task Imovel_cuja_geometria_vira_colecao_ao_ser_corrigida()
    {
        imoveis[A] = ComPonta;
        var f = await Avaliador().Avaliar(A, true, default);
        Assert.True(f!.AreaHa > 100);
    }

    [Theory]
    [InlineData("ibama")]
    [InlineData("cnfp")]
    public async Task Carga_com_total_zero_mantem_a_base(string nome)
    {
        await Embargo(1, "T276-1", QuadraA);
        await Executar("""
            insert into carta.cnfp_base (fid, atributos) values (-276, '{}') on conflict (fid) do nothing;
            insert into carta.carga (base, registros, carregado_em) values ('cnfp', 276, now() - interval '60 days')
              on conflict (base) do update set registros = 276, carregado_em = excluded.carregado_em;
            update carta.carga set registros = 276 where base = 'ibama'
            """);
        try
        {
            using var http = new HttpClient(new Fixo("""{"count":0,"features":[]}"""));
            await Assert.ThrowsAsync<InvalidOperationException>(() => nome == "ibama"
                ? Bases.CarregarIbama(site.Banco, http, default) : Bases.CarregarCnfp(site.Banco, http, default));
            Assert.True(await Contar($"select count(*) from carta.{nome}_base") > 0);
            Assert.Equal(276L, await Contar($"select registros::bigint from carta.carga where base = '{nome}'"));
        }
        finally { await Executar("delete from carta.cnfp_base where fid = -276; delete from carta.carga where base = 'cnfp'"); }
    }

    sealed class Fixo(string corpo) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(Json(corpo));
    }

    [Theory]
    [InlineData("inpe")]
    [InlineData("cnfp")]
    [InlineData("ibama")]
    public async Task Ficha_com_fonte_fora_vale_so_alguns_minutos(string fora)
    {
        inpeFora = fora == "inpe"; cnfpFora = fora == "cnfp";
        if (fora == "ibama")
        {
            await Executar("update carta.carga set carregado_em = now() - interval '60 days' where base = 'ibama'");
            site.Rede = (r, ct) => r.RequestUri!.Host == "pamgia.ibama.gov.br" ? throw new HttpRequestException("fora") : Responder(r, ct);
        }
        var f = await Avaliador().Avaliar(A, false, default);
        Assert.Contains(f!.Checagens, c => c.Detalhe.Contains("indisponível agora"));
        Assert.Equal("conferir", f.Resultado); // sem a checagem, nunca "apto"
        Assert.Contains(f.NaoVerificados, t => !t.StartsWith("Cadastro de empregadores"));
        // o laudo pedido em seguida sai da mesma ficha, sem repetir as consultas às fontes
        Assert.Equal(f.ConsultadoEm, (await Avaliador().Avaliar(A, false, default))!.ConsultadoEm, TimeSpan.FromMilliseconds(1));
        Assert.Equal(1L, await Contar($"select count(*) from carta.ficha where cod_imovel = '{A}' and valida_ate between now() and now() + interval '10 minutes'"));

        // a fonte voltou: passados os minutos, a consulta sai completa e vale o dia
        inpeFora = cnfpFora = false; site.Rede = Responder;
        await Executar($"update carta.ficha set valida_ate = now() where cod_imovel = '{A}'");
        f = await Avaliador().Avaliar(A, false, default);
        Assert.DoesNotContain(f!.Checagens, c => c.Detalhe.Contains("indisponível agora"));
        Assert.Equal("apto", f.Resultado);
        Assert.Equal(1L, await Contar($"select count(*) from carta.ficha where cod_imovel = '{A}' and valida_ate > now() + interval '23 hours'"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"9\"")]
    public async Task Bioma_desconhecido_pede_conferencia_do_desmatamento(string codigo)
    {
        bioma = codigo;
        var f = await Avaliador().Avaliar(A, false, default);
        Assert.Equal("conferir", f!.Resultado);
        Assert.All(f.Checagens.Where(c => c.Codigo is "prodes" or "deter"), c => Assert.Equal("conferir", c.Resultado));
        Assert.Contains("Desmatamento (PRODES)", f.NaoVerificados);
    }

    [Fact]
    public async Task Bioma_sem_deter_publicado_continua_apto()
    {
        bioma = "\"3\"";
        var f = await Avaliador().Avaliar(A, false, default);
        Assert.Equal("apto", f!.Resultado);
        Assert.Equal("sem_dado", f.Checagens.Single(c => c.Codigo == "deter").Resultado);
    }

    [Fact]
    public async Task Embargo_apontado_so_pelo_car_pede_conferencia()
    {
        embargadaCar = "2.5";
        var f = await Avaliador().Avaliar(A, false, default);
        Assert.Equal("conferir", f!.Checagens.Single(c => c.Codigo == "embargo_ibama").Resultado);
        Assert.Equal("conferir", f.Resultado);
    }

    [Fact]
    public async Task Carga_vazia_nao_vale_como_vigente()
    {
        await Executar("update carta.carga set registros = 0, carregado_em = now() where base = 'ibama'");
        Assert.Null(await Bases.Vigente(site.Banco, "ibama", default));
    }

    [Fact]
    public async Task Ficha_guardada_pela_versao_anterior_e_refeita_e_o_mapa_traz_o_embargo()
    {
        await Embargo(1, "T276-1", QuadraA);
        await Avaliador().Avaliar(A, true, default);
        await Executar($"update carta.ficha set valida_ate = null, mapa = null where cod_imovel = '{A}'");
        await Avaliador().Avaliar(A, false, default);
        Assert.Equal(["TAD T276-1"], Tads(await Avaliador().Mapa(A, default)));
    }

    [Fact]
    public async Task Imovel_com_contorno_sem_area_nao_sai_como_sem_impedimento()
    {
        // anel que vai e volta pela mesma linha: ao ser corrigido não sobra polígono
        imoveis[A] = """{"type":"Polygon","coordinates":[[[-57,-10],[-56.99,-10],[-57,-10],[-57,-10]]]}""";
        await Embargo(1, "T276-1", QuadraA);
        var f = await Avaliador().Avaliar(A, true, default);
        Assert.Null(f!.AreaHa);
        Assert.Equal("conferir", f.Resultado);
        foreach (var c in f.Checagens.Where(c => c.Codigo is "embargo_ibama" or "prodes" or "deter" or "florestas_publicas"))
            Assert.NotEqual("passa", c.Resultado);
        Assert.Null(await Avaliador().Mapa(A, default));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"type":"Polygon","coordinates":[[[-57,-10],[-56.995,-10],[-56.99,-10],[-57,-10]]]}""")]
    public async Task Imovel_que_perde_a_geometria_nao_deixa_o_mapa_antigo(string? semArea)
    {
        await Embargo(1, "T276-1", QuadraA);
        await Avaliador().Avaliar(A, true, default);
        Assert.NotNull(await Avaliador().Mapa(A, default));
        imoveis[A] = semArea;
        await Avaliador().Avaliar(A, true, default);
        Assert.Null(await Avaliador().Mapa(A, default));
    }

    [Fact]
    public async Task Consulta_simultanea_sem_geometria_nao_esconde_o_embargo()
    {
        await Embargo(1, "T276-1", QuadraA);
        // o INPE é chamado com o contorno já guardado e antes da checagem dos embargos: a outra consulta corre inteira nesse meio
        var correu = false;
        aoChamarInpe = () =>
        {
            imoveis[A] = null;
            Task.Run(() => Avaliador().Avaliar(A, true, default)).GetAwaiter().GetResult();
            imoveis[A] = QuadraA;
            correu = true;
        };
        var ficha = await Avaliador().Avaliar(A, true, default);
        Assert.True(correu);
        Assert.Equal("impedido", ficha!.Resultado);
    }

    [Fact]
    public async Task Consulta_simultanea_com_outro_contorno_nao_esconde_o_embargo()
    {
        await Embargo(1, "T276-1", QuadraA);
        var correu = false;
        aoChamarInpe = () =>
        {
            imoveis[A] = QuadraB; // o cadastro mudou de lugar: o embargo não cruza o contorno novo
            Task.Run(() => Avaliador().Avaliar(A, true, default)).GetAwaiter().GetResult();
            imoveis[A] = QuadraA;
            correu = true;
        };
        var ficha = await Avaliador().Avaliar(A, true, default);
        Assert.True(correu);
        Assert.Equal("impede", ficha!.Checagens.Single(c => c.Codigo == "embargo_ibama").Resultado);
        Assert.Equal(["TAD T276-1"], Tads(await Avaliador().Mapa(A, default)));
    }

    const string Vizinho = """{"type":"Polygon","coordinates":[[[-56.99,-10],[-56.98,-10],[-56.98,-9.99],[-56.99,-9.99],[-56.99,-10]]]}""";

    [Theory]
    [InlineData("""{"exceededTransferLimit":true,"features":[#]}""", Vizinho)]
    [InlineData("""{"properties":{"exceededTransferLimit":true},"features":[#]}""", Vizinho)]
    [InlineData("""{"features":[#]}""", "null")]
    [InlineData("""{"features":[#]}""", """{"type":"Polygon","coordinates":[]}""")]
    public async Task Ibama_com_lista_cortada_ou_embargo_sem_contorno_nao_vira_passa(string corpo, string contorno)
    {
        // base local vencida: a consulta vai ao serviço do IBAMA
        await Executar("update carta.carga set carregado_em = now() - interval '60 days' where base = 'ibama'");
        var resposta = corpo.Replace("#", $$$"""{"type":"Feature","geometry":{{{contorno}}},"properties":{"num_tad":"T276-1"}}""");
        site.Rede = (r, ct) => r.RequestUri!.Host.Contains("ibama") ? Json(resposta) : Responder(r, ct);
        var f = await Avaliador().Avaliar(A, true, default);
        var c = f!.Checagens.Single(c => c.Codigo == "embargo_ibama");
        Assert.Equal("conferir", c.Resultado);
        Assert.True(c.FonteFora);
        Assert.Equal("conferir", f.Resultado);
    }

    [Theory]
    [InlineData("""{"features":[{"type":"Feature","geometry":null,"properties":null}]}""")]
    [InlineData("""{"features":[{"type":"Feature","geometry":null,"properties":{"uuid":"x","gid":"x","fid":1,"tipo":"TIPO B"}}]}""")]
    [InlineData("""{"features":[null]}""")]
    public async Task Feicao_malformada_conta_como_fonte_fora(string corpo)
    {
        site.Rede = (r, ct) => r.RequestUri!.Host == "consulta.car.gov.br" ? Responder(r, ct) : Json(corpo);
        var f = await Avaliador().Avaliar(A, true, default);
        foreach (var codigo in new[] { "prodes", "deter", "florestas_publicas" })
            Assert.True(f!.Checagens.Single(c => c.Codigo == codigo).FonteFora, codigo);
        Assert.Equal("conferir", f!.Resultado);
    }

    [Fact]
    public async Task Carga_com_pagina_repetida_sem_fim_aborta_e_mantem_a_base()
    {
        await Embargo(1, "T276-1", QuadraA);
        using var http = new HttpClient(new Fixo("""{"count":100,"features":[{"type":"Feature","geometry":null,"properties":{"objectid":7,"num_tad":"T276-7"}}]}"""));
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Bases.CarregarIbama(site.Banco, http, limite.Token));
        Assert.Equal(1L, await Contar("select count(*) from carta.ibama_base where objectid = 1"));
        Assert.Equal(0L, await Contar("select count(*) from carta.ibama_base where objectid = 7"));
    }

    [Fact]
    public async Task Mapa_pedido_com_a_data_da_ficha_nao_vem_de_outra_avaliacao()
    {
        await Embargo(1, "T276-1", QuadraA);
        using var c = Cliente();
        async Task<string> Em() => Uri.EscapeDataString(JsonNode.Parse(await c.GetStringAsync($"/p/car/{A}"))!["consultadoEm"]!.ToString());
        var primeira = await Em();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/p/car/{A}/mapa?em={primeira}")).StatusCode);
        Assert.Equal(primeira, await Em()); // do cache, a data é a mesma
        await Avaliador().Avaliar(A, true, default);
        Assert.Equal(HttpStatusCode.Conflict, (await c.GetAsync($"/p/car/{A}/mapa?em={primeira}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/p/car/{A}/mapa?em={await Em()}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/p/car/{A}/mapa")).StatusCode);
    }

    [Fact]
    public async Task Mapa_so_mostra_o_embargo_que_esta_na_ficha()
    {
        await Embargo(1, "T276-1", QuadraA);
        await Embargo(2, "T276-2", Quadra(-56.99, -56.985)); // só encosta na divisa de A
        var ficha = await Avaliador().Avaliar(A, true, default);
        Assert.Contains("1 embargo(s)", ficha!.Checagens.Single(c => c.Codigo == "embargo_ibama").Detalhe);
        Assert.Equal(["TAD T276-1"], Tads(await Avaliador().Mapa(A, default)));

        // base local vencida e IBAMA fora: a ficha não lista embargo, e o mapa não pode mostrar o da consulta anterior
        await Executar("update carta.carga set carregado_em = now() - interval '30 days' where base = 'ibama'");
        ibamaFora = true;
        ficha = await Avaliador().Avaliar(A, true, default);
        Assert.True(ficha!.Checagens.Single(c => c.Codigo == "embargo_ibama").FonteFora);
        Assert.Empty(Tads(await Avaliador().Mapa(A, default)));
    }

    [Fact]
    public async Task Total_embargado_nao_soma_o_que_so_encosta_na_divisa()
    {
        await Avaliador().Avaliar(A, true, default);
        // quadrados de ~1 m2 (0,0001 ha), que a ficha não lista
        static JsonNode Migalha(double x) => JsonNode.Parse(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $$"""{"type":"Polygon","coordinates":[[[{{x}},-9.995],[{{x + 0.000009}},-9.995],[{{x + 0.000009}},-9.994991],[{{x}},-9.994991],[{{x}},-9.995]]]}"""))!;
        var (areas, total, _) = await Avaliador().Cruzar(await site.Contorno(A), [
            ("T276-1", [JsonNode.Parse(Quadra(-57, -56.995))!]),
            ("T276-2", [Migalha(-56.993)]),
            ("T276-3", [Migalha(-56.992)])], "teste", default);
        Assert.Equal(areas["T276-1"], total);
    }

    [Fact]
    public async Task Renovacao_interrompida_mantem_o_mapa_da_ficha_guardada()
    {
        await Embargo(1, "T276-1", QuadraA);
        await Avaliador().Avaliar(A, true, default);
        var antes = await Avaliador().Mapa(A, default);
        Assert.Equal(["TAD T276-1"], Tads(antes));

        // a base e o contorno mudaram, e o cliente desiste depois da checagem dos embargos (o CNFP é consultado em seguida)
        await Executar("update carta.ibama_base set tad = 'T276-2', atributos = '{\"num_tad\":\"T276-2\"}' where objectid = 1");
        imoveis[A] = Quadra(-57, -56.995);
        using var fim = new CancellationTokenSource();
        site.Rede = (r, ct) =>
        {
            if (r.RequestUri!.Host != "mapas.florestal.gov.br") return Responder(r, ct);
            fim.Cancel();
            throw new TaskCanceledException("cliente desistiu");
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Avaliador().Avaliar(A, true, fim.Token));
        Assert.Equal(antes, await Avaliador().Mapa(A, default));

        // a renovação completa troca a ficha e o mapa juntos
        site.Rede = Responder;
        await Avaliador().Avaliar(A, true, default);
        Assert.Equal(["TAD T276-2"], Tads(await Avaliador().Mapa(A, default)));
    }

    [Theory]
    [InlineData("ibama")]
    [InlineData("cnfp")]
    public async Task Carga_com_registros_repetidos_mantem_a_base(string nome)
    {
        await Embargo(1, "T276-1", QuadraA);
        await Executar("""
            insert into carta.cnfp_base (fid, atributos) values (-276, '{}') on conflict (fid) do nothing;
            insert into carta.carga (base, registros, carregado_em) values ('cnfp', 276, now() - interval '60 days')
              on conflict (base) do update set registros = 276, carregado_em = excluded.carregado_em;
            update carta.carga set registros = 276 where base = 'ibama'
            """);
        try
        {
            // a fonte anuncia 2 registros e devolve duas vezes o mesmo: um embargo ficou de fora
            using var http = new HttpClient(new Paginada());
            await Assert.ThrowsAsync<InvalidOperationException>(() => nome == "ibama"
                ? Bases.CarregarIbama(site.Banco, http, default) : Bases.CarregarCnfp(site.Banco, http, default));
            Assert.Equal(276L, await Contar($"select registros::bigint from carta.carga where base = '{nome}'"));
            Assert.Equal(0L, await Contar($"select count(*) from carta.{nome}_base where {(nome == "ibama" ? "objectid" : "fid")} = 7"));
        }
        finally { await Executar("delete from carta.cnfp_base where fid in (-276, 7); delete from carta.carga where base = 'cnfp'"); }
    }

    sealed class Paginada : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var pedido = await r.Content!.ReadAsStringAsync(ct);
            if (pedido.Contains("returnCountOnly=true")) return Json("""{"count":2}""");
            return Json(!Uri.UnescapeDataString(pedido).Contains(">")
                ? """{"features":[{"type":"Feature","geometry":null,"properties":{"objectid":7,"fid":7,"num_tad":"T276-7"}}]}"""
                : """{"features":[]}""");
        }
    }

    [Theory]
    [InlineData("""{"features":[{"type":"Fea""")]
    [InlineData("""{"exceptions":[{"code":"NoApplicableCode"}]}""")]
    [InlineData("""{"features":null}""")]
    public async Task Resposta_cortada_conta_como_fonte_fora(string corpo)
    {
        // INPE, SFB e IBAMA (base local vencida): a ficha sai com as outras fontes, em vez de erro 500
        await Executar("update carta.carga set carregado_em = now() - interval '60 days' where base = 'ibama'");
        site.Rede = (r, ct) => r.RequestUri!.Host == "consulta.car.gov.br" ? Responder(r, ct) : Json(corpo);
        var f = await Avaliador().Avaliar(A, true, default);
        foreach (var codigo in new[] { "embargo_ibama", "prodes", "deter", "florestas_publicas" })
            Assert.True(f!.Checagens.Single(c => c.Codigo == codigo).FonteFora, codigo);

        // SICAR: sem o imóvel não há ficha, mas a resposta é "tente de novo"
        await Executar($"update carta.ficha set valida_ate = null where cod_imovel = '{A}'");
        site.Rede = (_, _) => Json(corpo);
        using var c = Cliente();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c.GetAsync($"/p/car/{A}")).StatusCode);
    }

    [Fact]
    public async Task Sobreposicao_minuscula_nao_aparece_como_zero()
    {
        // ~5,5 m x 5,5 m dentro do imóvel: 0,003 ha
        await Embargo(1, "T276-1", """{"type":"Polygon","coordinates":[[[-56.995,-9.995],[-56.99495,-9.995],[-56.99495,-9.99495],[-56.995,-9.99495],[-56.995,-9.995]]]}""");
        var c = (await Avaliador().Avaliar(A, true, default))!.Checagens.Single(c => c.Codigo == "embargo_ibama");
        Assert.Equal("impede", c.Resultado);
        Assert.Equal("1 embargo(s) do IBAMA sobre menos de 0,01 ha do imóvel.", c.Detalhe);
    }

    const string Linha = """{"type":"LineString","coordinates":[[-57,-10],[-56.99,-9.99]]}""";
    const string Ilegivel = """{"type":"Desconhecido","coordinates":[[0,0]]}""";
    const string SemArea = """{"type":"Polygon","coordinates":[[[-57,-10],[-56.99,-10],[-57,-10],[-57,-10]]]}""";

    [Theory]
    [InlineData(Linha)]
    [InlineData(SemArea)]
    [InlineData(Ilegivel)]
    public async Task Feicao_sem_area_nao_vira_passa(string contorno)
    {
        await Executar("update carta.carga set carregado_em = now() - interval '60 days' where base = 'ibama'");
        var corpo = $$$"""{"features":[{"type":"Feature","geometry":{{{contorno}}},"properties":{"num_tad":"T276-1","uuid":"x","gid":"x","fid":1,"tipo":"TIPO B"}}]}""";
        site.Rede = (r, ct) => r.RequestUri!.Host == "consulta.car.gov.br" ? Responder(r, ct) : Json(corpo);
        var f = await Avaliador().Avaliar(A, true, default);
        foreach (var codigo in new[] { "embargo_ibama", "prodes", "deter", "florestas_publicas" })
        {
            var c = f!.Checagens.Single(c => c.Codigo == codigo);
            Assert.True(c.Resultado == "conferir" && c.FonteFora, $"{codigo}: {c.Resultado}");
        }
    }

    [Fact]
    public async Task Feicao_sem_area_nao_esconde_o_embargo_achado()
    {
        await Executar("update carta.carga set carregado_em = now() - interval '60 days' where base = 'ibama'");
        var corpo = $$$"""{"features":[{"type":"Feature","geometry":{{{QuadraA}}},"properties":{"num_tad":"T276-1"}},{"type":"Feature","geometry":{{{Linha}}},"properties":{"num_tad":"T276-2"}}]}""";
        site.Rede = (r, ct) => r.RequestUri!.Host.Contains("ibama") ? Json(corpo) : Responder(r, ct);
        var c = (await Avaliador().Avaliar(A, true, default))!.Checagens.Single(c => c.Codigo == "embargo_ibama");
        Assert.Equal("impede", c.Resultado);
        Assert.Contains("1 embargo(s) devolvido(s) pelo IBAMA vieram com contorno sem área", c.Detalhe);
    }

    [Fact]
    public async Task Imovel_com_contorno_ilegivel_pede_conferencia()
    {
        imoveis[A] = Ilegivel;
        var f = await Avaliador().Avaliar(A, true, default);
        Assert.Equal("conferir", f!.Resultado);
        Assert.Null(f.AreaHa);
    }

    [Fact]
    public async Task Area_e_comparada_sem_arredondar()
    {
        await Avaliador().Avaliar(A, true, default);
        // ~1,3 m2 = 0,00013 ha: passa do mínimo de 0,0001, mas arredondado seria igual a ele
        static JsonNode Quadradinho(double lado) => JsonNode.Parse(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $$"""{"type":"Polygon","coordinates":[[[-56.995,-9.995],[{{-56.995 + lado}},-9.995],[{{-56.995 + lado}},{{-9.995 + lado}}],[-56.995,{{-9.995 + lado}}],[-56.995,-9.995]]]}"""))!;
        var (areas, total, _) = await Avaliador().Cruzar(await site.Contorno(A), [("X", [Quadradinho(0.0000104)])], "teste", default);
        Assert.InRange(areas["X"], 0.00012m, 0.00014m);
        Assert.Equal(areas["X"], total);
        await Embargo(1, "T276-1", Quadradinho(0.0000104).ToJsonString());
        Assert.Equal("impede", (await Avaliador().Avaliar(A, true, default))!.Checagens.Single(c => c.Codigo == "embargo_ibama").Resultado);
    }

    [Fact]
    public async Task Imovel_em_colecao_e_consultado_nas_fontes_pelo_contorno_corrigido()
    {
        await Executar("update carta.carga set carregado_em = now() - interval '60 days' where base = 'ibama'");
        imoveis[A] = $$"""{"type":"GeometryCollection","geometries":[{{QuadraA}},{{Linha}}]}""";
        var pedidos = new System.Collections.Concurrent.ConcurrentBag<string>();
        site.Rede = (r, ct) =>
        {
            if (r.Content is not null) pedidos.Add(Uri.UnescapeDataString(r.Content.ReadAsStringAsync(ct).GetAwaiter().GetResult()));
            return Responder(r, ct);
        };
        var f = await Avaliador().Avaliar(A, true, default);
        Assert.Equal("apto", f!.Resultado);
        Assert.Equal(2, pedidos.Count(p => p.Contains("\"rings\":[[[")));
        Assert.NotNull(await Avaliador().Mapa(A, default));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","sobreposicao_area_indigena":null,"sobreposicao_unidade_conservacao":"x","sobreposicao_quilombo":0""")]
    public async Task Sobreposicao_que_o_sicar_nao_informou_pede_conferencia(string campos)
    {
        outrasCar = campos;
        var f = (await Avaliador().Avaliar(A, true, default))!;
        Assert.Equal("conferir", f.Resultado);
        foreach (var codigo in new[] { "terra_indigena", "unidade_conservacao", "terras_uniao" })
            Assert.Equal("conferir", f.Checagens.Single(c => c.Codigo == codigo).Resultado);
        Assert.Equal(campos == "" ? "conferir" : "passa", f.Checagens.Single(c => c.Codigo == "quilombo").Resultado);
        Assert.Contains("Terra Indígena", f.NaoVerificados);
    }

    [Fact]
    public async Task Floresta_sem_o_tipo_nao_e_descartada_em_silencio()
    {
        var corpo = $$$"""{"features":[{"type":"Feature","geometry":{{{QuadraA}}},"properties":{"fid":1,"nome":"X"}}]}""";
        site.Rede = (r, ct) => r.RequestUri!.Host == "mapas.florestal.gov.br" ? Json(corpo) : Responder(r, ct);
        var c = (await Avaliador().Avaliar(A, true, default))!.Checagens.Single(c => c.Codigo == "florestas_publicas");
        Assert.Equal("conferir", c.Resultado);
        Assert.True(c.FonteFora);
    }

    [Fact]
    public async Task Sobreposicao_minima_do_sicar_nao_arredonda_para_zero()
    {
        embargadaCar = "0.00004";
        outrasCar = SemOutras.Replace("indigena\":0", "indigena\":0.00004");
        site.Rede = (r, ct) => r.RequestUri!.ToString().Contains("terra_indigena_imovel") ? Json("""{"features":[]}""") : Responder(r, ct);
        var f = (await Avaliador().Avaliar(A, true, default))!;
        Assert.Equal("impede", f.Checagens.Single(c => c.Codigo == "terra_indigena").Resultado);
        Assert.Equal("conferir", f.Checagens.Single(c => c.Codigo == "embargo_ibama").Resultado);
    }

    [Theory]
    [InlineData("null", "")]
    [InlineData(Linha, "")]
    [InlineData(null, ""","numberMatched":201""")]
    [InlineData(null, null)]
    public async Task Lista_de_areas_do_sicar_incompleta_e_avisada(string? contorno, string? total)
    {
        outrasCar = SemOutras.Replace("indigena\":0", "indigena\":5");
        var completa = total is null;
        var corpo = $$$"""{"features":[{"type":"Feature","geometry":{{{contorno ?? QuadraA}}},"properties":{"codigo":1,"nome":"TI Teste"}}]{{{total}}}}""";
        site.Rede = (r, ct) => r.RequestUri!.ToString().Contains("terra_indigena_imovel") ? Json(corpo) : Responder(r, ct);
        var c = (await Avaliador().Avaliar(A, true, default))!.Checagens.Single(c => c.Codigo == "terra_indigena");
        Assert.Equal("impede", c.Resultado);
        Assert.Equal(!completa, c.FonteFora);
        if (completa) Assert.Contains("TI Teste", c.Detalhe);
        else if (contorno != "null") Assert.Contains("incompleta", c.Detalhe);
    }

    [Fact]
    public async Task Area_embargada_que_o_sicar_nao_informou_nao_aparece_como_zero()
    {
        embargadaCar = "null";
        ibamaFora = true;
        await Executar("update carta.carga set carregado_em = now() - interval '60 days' where base = 'ibama'");
        foreach (var contorno in new[] { QuadraA, null })
        {
            imoveis[A] = contorno;
            var c = (await Avaliador().Avaliar(A, true, default))!.Checagens.Single(c => c.Codigo == "embargo_ibama");
            Assert.Equal("conferir", c.Resultado);
            Assert.Contains("o SICAR não informou", c.Detalhe);
        }
    }

    [Fact]
    public async Task Carga_com_registro_excluido_no_meio_nao_pula_outro()
    {
        // páginas de 2: depois da primeira, a fonte exclui o registro 1; por deslocamento, o 3 seria pulado
        using var http = new HttpClient(new Encolhe());
        await Bases.CarregarIbama(site.Banco, http, default);
        Assert.Equal(4L, await Contar("select count(*) from carta.ibama_base where objectid in (1, 2, 3, 4)"));
    }

    sealed class Encolhe : HttpMessageHandler
    {
        readonly List<int> ids = [1, 2, 3, 4];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var pedido = System.Web.HttpUtility.ParseQueryString(await r.Content!.ReadAsStringAsync(ct));
            if (pedido["returnCountOnly"] == "true") return Json($$"""{"count":{{ids.Count}}}""");
            var depois = pedido["where"]!.Split("> ") is [_, var u] ? int.Parse(u) : 0;
            var pagina = ids.Where(i => i > depois).Skip(int.Parse(pedido["resultOffset"] ?? "0")).Take(2).ToList();
            ids.Remove(1);
            return Json($$"""{"features":[{{string.Join(",", pagina.Select(i =>
                $$$"""{"type":"Feature","geometry":{{{QuadraB}}},"properties":{"objectid":{{{i}}},"num_tad":"T276-{{{i}}}"}}"""))}}]}""");
        }
    }

    [Fact]
    public async Task Area_embargada_que_o_sicar_nao_informou_pede_conferencia()
    {
        embargadaCar = "null";
        var f = (await Avaliador().Avaliar(A, true, default))!;
        Assert.Equal("conferir", f.Checagens.Single(c => c.Codigo == "embargo_ibama").Resultado);
        Assert.Contains("Área embargada pelo IBAMA", f.NaoVerificados);
    }

    [Theory]
    [InlineData(""","numberMatched":"unknown" """, "conferir")]
    [InlineData("", "conferir")]
    [InlineData(""","numberMatched":2000""", "passa")]
    public async Task Lista_cheia_do_inpe_sem_o_total_conta_como_cortada(string total, string esperado)
    {
        // as 2.000 feições são do imóvel vizinho: nenhuma cruza
        var feicoes = string.Join(",", Enumerable.Repeat($$$"""{"type":"Feature","geometry":{{{QuadraB}}},"properties":{}}""", FonteInpe.Limite));
        site.Rede = (r, ct) => r.RequestUri!.Host == "terrabrasilis.dpi.inpe.br" ? Json($$"""{"features":[{{feicoes}}]{{total}}}""") : Responder(r, ct);
        var f = (await Avaliador().Avaliar(A, true, default))!;
        Assert.Equal(esperado, f.Checagens.Single(c => c.Codigo == "prodes").Resultado);
    }

    [Fact]
    public async Task Carga_registrada_sem_a_tabela_nao_vale_como_vigente()
    {
        Assert.NotNull(await Bases.Vigente(site.Banco, "ibama", default));
        await Executar("truncate carta.ibama_base"); // banco restaurado sem a base nacional
        Assert.Null(await Bases.Vigente(site.Banco, "ibama", default));
    }

    [Fact]
    public async Task Carga_que_perde_contornos_em_relacao_a_anterior_e_recusada()
    {
        // 95% da base de antes tem contorno; a nova vem com 90%, acima do mínimo, mas em queda
        await Executar("""
            insert into carta.ibama_base (objectid, tad, atributos, geom)
            select 1000 + i, 'T276-' || i, '{}', case when i > 50 then st_multi(st_makeenvelope(-20, 0, -19.99, 0.01, 4326)) end from generate_series(1, 1000) i
            """);
        using var http = new HttpClient(new UmaPagina(Dez(9)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Bases.CarregarIbama(site.Banco, http, default));
        Assert.Equal(1001L, await Contar("select count(*) from carta.ibama_base"));
    }

    [Fact]
    public async Task Carga_em_que_falta_um_registro_e_recusada()
    {
        // 100 anunciados, 99 entregues: a página vazia veio cedo demais
        var feicoes = string.Join(",", Enumerable.Range(0, 99).Select(i =>
            $$$"""{"type":"Feature","geometry":{{{QuadraB}}},"properties":{"objectid":{{{100 + i}}},"num_tad":"T276-{{{i}}}"}}"""));
        using var http = new HttpClient(new UmaPagina(feicoes, 100));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Bases.CarregarIbama(site.Banco, http, default));
        Assert.Equal(0L, await Contar("select count(*) from carta.ibama_base where objectid >= 100"));
    }

    /// <summary>10 registros; os sem contorno alternam entre nulo e contorno sem área.</summary>
    static string Dez(int comContorno) => string.Join(",", Enumerable.Range(0, 10).Select(i => $$$"""
        {"type":"Feature","geometry":{{{(i < comContorno ? QuadraB : i % 2 == 0 ? "null" : Linha)}}},"properties":{"objectid":{{{100 + i}}},"fid":{{{100 + i}}},"num_tad":"T276-{{{i}}}","tipo":"TIPO B"}}
        """));

    [Fact]
    public async Task Embargos_sem_contorno_sao_avisados_na_ficha()
    {
        await Executar("insert into carta.ibama_base (objectid, tad, atributos) values (5, 'T276-5', '{}')");
        var c = (await Avaliador().Avaliar(A, true, default))!.Checagens.Single(c => c.Codigo == "embargo_ibama");
        Assert.Equal("passa", c.Resultado);
        Assert.Equal("Nenhum embargo do IBAMA com contorno publicado cruza o imóvel. Sem contorno publicado, 1 embargo(s) da base ficam fora "
            + "deste cruzamento: confira também pelo CPF/CNPJ do produtor.", c.Detalhe);
    }

    const string AvisoSemContorno = "Parte dos embargos do IBAMA é publicada sem contorno e não aparece neste cruzamento: confira também pelo CPF ou CNPJ do produtor.";

    /// <summary>Resumo da ficha do painel e o texto do laudo em PDF, sem espaços nem quebras (o PDF parte as linhas).</summary>
    async Task<(string Resultado, string Resumo, string Pdf)> TelaEPdf()
    {
        using var c = Cliente();
        var f = JsonNode.Parse(await c.GetStringAsync($"/p/car/{A}"))!;
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(await c.GetByteArrayAsync($"/p/car/{A}/laudo.pdf"));
        return (f["resultado"]!.ToString(), f["resumo"]!.ToString(), Junto(string.Concat(pdf.GetPages().Select(p => p.Text))));
    }

    static string Junto(string s) => string.Concat(s.Where(ch => !char.IsWhiteSpace(ch)));

    [Theory]
    [InlineData("há", true)]
    [InlineData("não há", false)]
    [InlineData("contagem indisponível", true)]
    public async Task Resumo_da_tela_e_do_pdf_avisam_dos_embargos_sem_contorno(string caso, bool avisa)
    {
        if (caso == "há") await Executar("insert into carta.ibama_base (objectid, tad, atributos) values (5, 'T276-5', '{}')");
        // sem carga vigente a consulta vai direto ao IBAMA, e não há base local em que contar
        if (caso == "contagem indisponível") await Executar("update carta.carga set registros = 0 where base = 'ibama'");
        var (resultado, resumo, pdf) = await TelaEPdf();
        Assert.Equal("apto", resultado);
        Assert.Equal("Sem impedimento nas checagens disponíveis." + (avisa ? " " + AvisoSemContorno : ""), resumo);
        Assert.Contains(Junto("Sem impedimento nas checagens disponíveis."), pdf);
        Assert.Equal(avisa, pdf.Contains(Junto(AvisoSemContorno)));
    }

    [Fact]
    public async Task Resumo_com_embargo_achado_nao_repete_o_aviso()
    {
        await Embargo(1, "T276-1", QuadraA);
        await Executar("insert into carta.ibama_base (objectid, tad, atributos) values (5, 'T276-5', '{}')");
        var (resultado, resumo, _) = await TelaEPdf();
        Assert.Equal("impedido", resultado);
        Assert.Equal("Motivo: Área embargada pelo IBAMA.", resumo);
    }

    [Fact]
    public async Task Contagem_que_falha_no_banco_nao_derruba_a_ficha()
    {
        await using var fora = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=x;Username=x;Timeout=2");
        Assert.Null(await Bases.IbamaSemContorno(fora, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default));
    }

    [Theory]
    [InlineData("ibama", 7, false)]
    [InlineData("ibama", 8, true)]
    [InlineData("cnfp", 9, false)]
    [InlineData("cnfp", 10, true)]
    public async Task Carga_so_troca_a_base_com_contornos_suficientes(string nome, int comContorno, bool troca)
    {
        await Embargo(1, "T276-1", QuadraA);
        try
        {
            using var http = new HttpClient(new UmaPagina(Dez(comContorno)));
            Task<(int, DateOnly?)> Carregar() => nome == "ibama" ? Bases.CarregarIbama(site.Banco, http, default) : Bases.CarregarCnfp(site.Banco, http, default);
            if (troca) Assert.Equal(10, (await Carregar()).Item1);
            else await Assert.ThrowsAsync<InvalidOperationException>(Carregar);
            Assert.Equal(troca ? comContorno : 0L, await Contar($"select count(geom) from carta.{nome}_base where {(nome == "ibama" ? "objectid" : "fid")} >= 100"));
        }
        finally { await Executar("delete from carta.cnfp_base where fid between 100 and 109; delete from carta.carga where base = 'cnfp'"); }
    }

    sealed class UmaPagina(string feicoes, int total = 10) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var pedido = await r.Content!.ReadAsStringAsync(ct);
            return Json(pedido.Contains("returnCountOnly=true") ? $$"""{"count":{{total}}}"""
                : !Uri.UnescapeDataString(pedido).Contains(">") ? $$"""{"features":[{{feicoes}}]}""" : """{"features":[]}""");
        }
    }

    [Fact]
    public async Task Laudo_pedido_com_a_data_da_ficha_nao_vem_de_outra_avaliacao()
    {
        using var c = Cliente();
        async Task<string> Em() => Uri.EscapeDataString(JsonNode.Parse(await c.GetStringAsync($"/p/car/{A}"))!["consultadoEm"]!.ToString());
        async Task<HttpStatusCode> Laudo(string em) => (await c.GetAsync($"/p/car/{A}/laudo.pdf?em={em}")).StatusCode;
        var primeira = await Em();
        Assert.Equal(HttpStatusCode.OK, await Laudo(primeira));
        // vencida, mas ainda a que está na tela
        await Executar($"update carta.ficha set valida_ate = now() where cod_imovel = '{A}'");
        Assert.Equal(HttpStatusCode.OK, await Laudo(primeira));
        await Avaliador().Avaliar(A, true, default);
        Assert.Equal(HttpStatusCode.Conflict, await Laudo(primeira));
        Assert.Equal(HttpStatusCode.OK, await Laudo(await Em()));
    }

    [Fact]
    public async Task Consultar_o_vizinho_nao_apaga_o_embargo_do_mapa()
    {
        // o mesmo TAD em duas feições: uma sobre cada imóvel
        await Embargo(1, "T276-V", QuadraA);
        await Embargo(2, "T276-V", QuadraB);
        await Avaliador().Avaliar(A, true, default);
        await Avaliador().Avaliar(B, true, default);
        // o contorno do embargo no mapa de A cobre o imóvel A
        var mapa = JsonNode.Parse((await Avaliador().Mapa(A, default))!)!;
        var embargo = mapa["features"]!.AsArray().Single(f => f!["properties"]!["nome"]!.ToString() == "TAD T276-V")!["geometry"]!.ToJsonString();
        await using var cmd = site.Banco.CreateCommand(
            "select st_area(st_intersection(geom, st_setsrid(st_geomfromgeojson($2), 4326))) / st_area(geom) from carta.imovel where cod_imovel = $1");
        cmd.Parameters.AddWithValue(A);
        cmd.Parameters.AddWithValue(embargo);
        Assert.Equal(1.0, (double)(await cmd.ExecuteScalarAsync())!, 3);
    }

    [Fact]
    public async Task Embargo_retirado_da_base_sai_do_mapa_na_nova_consulta()
    {
        await Embargo(1, "T276-1", QuadraA);
        await Embargo(2, "T276-2", QuadraA);
        await Avaliador().Avaliar(A, true, default);
        Assert.Equal(["TAD T276-1", "TAD T276-2"], Tads(await Avaliador().Mapa(A, default)));
        await Executar("delete from carta.ibama_base where objectid = 2");
        var f = await Avaliador().Avaliar(A, true, default);
        Assert.Equal("impede", f!.Checagens.Single(c => c.Codigo == "embargo_ibama").Resultado);
        Assert.Equal(["TAD T276-1"], Tads(await Avaliador().Mapa(A, default)));
    }

    [Fact]
    public async Task Mapa_de_imovel_sem_geometria_responde_404()
    {
        imoveis[A] = null;
        using var c = Cliente();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/p/car/{A}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/p/car/{A}/mapa")).StatusCode);
    }

    [Theory]
    [InlineData("2024-08-01", "01/08/2024")]
    [InlineData("2024-08-01Z", "01/08/2024")]
    [InlineData("2024-08-01T00:00:00Z", "01/08/2024")]
    [InlineData(null, "—")]
    [InlineData("sem data", "sem data")]
    public void Data_do_laudo_nao_muda_de_dia_com_o_fuso(string? iso, string esperado) => Assert.Equal(esperado, Laudo.Data(iso));

    [Fact]
    public async Task Consulta_cancelada_pelo_cliente_nao_e_registrada_como_fonte_fora()
    {
        using var fim = new CancellationTokenSource();
        site.Rede = (r, ct) =>
        {
            if (r.RequestUri!.Host != "terrabrasilis.dpi.inpe.br") return Responder(r, ct);
            fim.Cancel();
            throw new TaskCanceledException("cliente desistiu");
        };
        site.Logs.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Avaliador().Avaliar(A, true, fim.Token));
        Assert.DoesNotContain(site.Logs, m => m.Contains("fora ao consultar"));
    }

    [Fact]
    public async Task Renovar_so_vale_na_api_com_chave()
    {
        using var c = Cliente();
        async Task<string> Quando(string q) => JsonNode.Parse(await c.GetStringAsync($"/p/car/{A}{q}"))!["consultadoEm"]!.ToString();
        var primeira = await Quando("");
        Assert.Equal(primeira, await Quando("?renovar=true"));
    }

    [Fact]
    public async Task Cabecalho_do_cloudflare_so_vale_vindo_do_tunel_local()
    {
        async Task<int> Pedir(string origem, int i) => (await site.Server.SendAsync(h =>
        {
            h.Connection.RemoteIpAddress = IPAddress.Parse(origem);
            h.Request.Method = "GET"; h.Request.Path = "/p/car/x";
            h.Request.Headers["CF-Connecting-IP"] = $"10.27.6.{i}";
        })).Response.StatusCode;
        // de fora do túnel, trocar o cabeçalho não escapa do limite
        for (var i = 1; i <= 20; i++) Assert.Equal(400, await Pedir("203.0.113.76", i));
        Assert.Equal(429, await Pedir("203.0.113.76", 21));
        // pelo túnel (local), cada cliente tem o seu limite
        for (var i = 1; i <= 21; i++) Assert.Equal(400, await Pedir("127.0.0.1", 100 + i));
    }

    [Fact]
    public async Task Nome_do_embargado_nao_sai_no_painel_sem_chave()
    {
        const string nome = "FULANO DE TESTE";
        await Embargo(1, "T120-1", QuadraA);
        await Executar($$"""update carta.ibama_base set atributos = atributos || '{"nome_embargado":"{{nome}}"}' where objectid = 1""");
        using var c = Cliente();
        foreach (var vez in new[] { "ficha nova", "ficha guardada" })
        {
            var corpo = await c.GetStringAsync($"/p/car/{A}");
            Assert.True(corpo.Contains("T120-1"), $"{vez}: o embargo sumiu da ficha");
            Assert.False(corpo.Contains(nome) || corpo.Contains("\"embargado\""), $"{vez}: o nome do embargado saiu sem chave");
        }

        const string chave = "chave-teste-120";
        await Executar($"insert into carta.chave (nome, hash, ativa) values ('t120', encode(sha256('{chave}'), 'hex'), true)");
        c.DefaultRequestHeaders.Add("X-Api-Key", chave);
        Assert.Contains(nome, await c.GetStringAsync($"/v1/car/{A}")); // com chave, a API mantém o campo
    }
}
