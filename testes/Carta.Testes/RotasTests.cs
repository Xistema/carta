using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Carta.Testes;

/// <summary>Rotas de segurança: chave da API, limite do painel, entrada inválida, CPF mascarado e erro sem detalhe técnico.</summary>
[Collection("site")]
public class RotasTests(Site site)
{
    const string CarValido = "MT-5107925-DD683F5273F740C585D0B0468836F6FE";
    const string Cpf = "52998224725";

    HttpClient Cliente(string? ip = null)
    {
        var c = site.CreateClient();
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", ip ?? $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}");
        return c;
    }

    async Task<string> NovaChave(bool ativa, DateTimeOffset? expira)
    {
        var chave = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await using var cmd = site.Banco.CreateCommand("insert into carta.chave (nome, hash, ativa, expira_em) values ($1, $2, $3, $4)");
        cmd.Parameters.AddWithValue("teste-" + chave[..8]);
        cmd.Parameters.AddWithValue(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chave))));
        cmd.Parameters.AddWithValue(ativa);
        cmd.Parameters.AddWithValue(expira is { } e ? e : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
        return chave;
    }

    async Task<HttpStatusCode> ComChave(string? chave)
    {
        using var c = Cliente();
        if (chave is not null) c.DefaultRequestHeaders.Add("X-Api-Key", chave);
        return (await c.GetAsync("/v1/car/invalido")).StatusCode;
    }

    [Fact]
    public async Task V1_sem_chave_401() => Assert.Equal(HttpStatusCode.Unauthorized, await ComChave(null));

    [Fact]
    public async Task V1_chave_errada_401() => Assert.Equal(HttpStatusCode.Unauthorized, await ComChave("nao-existe"));

    [Fact]
    public async Task V1_chave_inativa_401() => Assert.Equal(HttpStatusCode.Unauthorized, await ComChave(await NovaChave(false, null)));

    [Fact]
    public async Task V1_chave_expirada_401() =>
        Assert.Equal(HttpStatusCode.Unauthorized, await ComChave(await NovaChave(true, DateTimeOffset.UtcNow.AddMinutes(-1))));

    [Fact]
    public async Task V1_chave_valida_passa_do_filtro() =>
        Assert.Equal(HttpStatusCode.BadRequest, await ComChave(await NovaChave(true, DateTimeOffset.UtcNow.AddDays(1))));

    [Fact]
    public async Task Painel_limita_20_por_minuto_por_ip()
    {
        using var c = Cliente("10.250.250.1");
        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/p/car/x")).StatusCode);
        Assert.Equal((HttpStatusCode)429, (await c.GetAsync("/p/car/x")).StatusCode);
        Assert.Contains(site.Logs, m => m.Contains("Carta limite: GET /p/car/{cod} ip=10.250.250.1"));
        using var outro = Cliente("10.250.250.2");
        Assert.Equal(HttpStatusCode.BadRequest, (await outro.GetAsync("/p/car/x")).StatusCode);
    }

    [Fact]
    public async Task Painel_ipv6_conta_pelo_prefixo_64()
    {
        for (var i = 1; i <= 20; i++)
        {
            using var c = Cliente($"2001:db8:aa:bb::{i:x}");
            Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/p/car/x")).StatusCode);
        }
        using var mesmo64 = Cliente("2001:db8:aa:bb:ffff::1");
        Assert.Equal((HttpStatusCode)429, (await mesmo64.GetAsync("/p/car/x")).StatusCode);
    }

    [Theory]
    [InlineData("/p/car/MT-123")]
    [InlineData("/p/car/%27%20or%201%3D1--")]
    [InlineData("/p/car/MT-123/laudo.pdf")]
    public async Task Entrada_invalida_400(string url)
    {
        using var c = Cliente();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync(url)).StatusCode);
    }

    static StringContent Corpo(string json) => new(json, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("{\"documento\":\"123\"}")]
    [InlineData("{\"documento\":null}")]
    [InlineData("{}")]
    [InlineData("não é json")]
    [InlineData("")]
    public async Task Documento_invalido_no_post_400(string json)
    {
        using var c = Cliente();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/p/documento", Corpo(json))).StatusCode);
    }

    [Fact]
    public async Task Documento_sem_json_400_e_grande_demais_413_sem_registrar()
    {
        using var c = Cliente();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/p/documento", new StringContent(Cpf, Encoding.UTF8, "text/plain"))).StatusCode);
        await using var conta = site.Banco.CreateCommand("select count(*) from carta.consulta");
        var antes = (long)(await conta.ExecuteScalarAsync())!;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await c.PostAsync("/p/documento", Corpo($"{{\"documento\":\"{new string('1', 5000)}\"}}"))).StatusCode);
        Assert.Equal(antes, (long)(await conta.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Documento_no_painel_nao_aceita_get()
    {
        using var c = Cliente();
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/p/documento/{Cpf}")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await c.GetAsync("/p/documento")).StatusCode);
    }

    [Fact]
    public async Task Documento_na_api_aceita_post_e_get_com_chave()
    {
        var chave = await NovaChave(true, null);
        using var c = Cliente();
        c.DefaultRequestHeaders.Add("X-Api-Key", chave);
        var post = await c.PostAsync("/v1/documento", Corpo($"{{\"documento\":\"{Cpf}\"}}"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.DoesNotContain(Cpf, await post.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/v1/documento/{Cpf}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/v1/documento", Corpo("{}"))).StatusCode);
    }

    [Fact]
    public async Task Cpf_sai_mascarado_na_resposta_no_registro_e_no_log()
    {
        using var c = Cliente();
        var r = await c.PostAsync("/p/documento", Corpo($"{{\"documento\":\"{Cpf}\"}}"));
        var corpo = await r.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("***.982.247-**", corpo);
        Assert.DoesNotContain(Cpf, corpo);

        await using var cmd = site.Banco.CreateCommand("select count(*) filter (where alvo like '%' || $1 || '%'), count(*) filter (where alvo = '***.982.247-**') from carta.consulta");
        cmd.Parameters.AddWithValue(Cpf);
        await using var l = await cmd.ExecuteReaderAsync();
        await l.ReadAsync();
        Assert.Equal(0L, l.GetInt64(0));
        Assert.True(l.GetInt64(1) >= 1);
        Assert.DoesNotContain(site.Logs, m => m.Contains(Cpf));
    }

    [Fact]
    public async Task Car_invalido_nao_grava_o_texto_digitado()
    {
        using var c = Cliente();
        await c.GetAsync($"/p/car/{Cpf}");
        await using var cmd = site.Banco.CreateCommand("select count(*) from carta.consulta where alvo like '%' || $1 || '%'");
        cmd.Parameters.AddWithValue(Cpf);
        Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Fonte_fora_responde_503_sem_detalhe_tecnico()
    {
        using var c = Cliente();
        // imóvel sem ficha guardada: na rota pública o renovar não fura o cache
        var r = await c.GetAsync($"/p/car/MT-5100000-{Guid.NewGuid():N}");
        var corpo = await r.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.DoesNotContain("detalhe", corpo);
        Assert.DoesNotContain("teste sem rede", corpo);
        Assert.Contains(site.Logs, m => m.Contains("teste sem rede"));
    }

    [Fact]
    public async Task Cabecalhos_de_seguranca()
    {
        using var c = Cliente();
        var r = await c.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("frame-ancestors 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("script-src 'self'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(r.Headers.Contains("Strict-Transport-Security"));
        Assert.True(r.Headers.Contains("Referrer-Policy"));
        var html = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain("unpkg.com", html);
        Assert.DoesNotContain("<script>", html);
    }

    [Theory]
    [InlineData("/.git/config")]
    [InlineData("/.env")]
    [InlineData("/appsettings.json")]
    [InlineData("/appsettings.Development.json")]
    public async Task Arquivos_internos_nao_sao_servidos(string url)
    {
        using var c = Cliente();
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Http_redireciona_para_https_sem_seguir_o_host()
    {
        using var c = site.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var req = new HttpRequestMessage(HttpMethod.Get, "/?car=X");
        req.Headers.Add("CF-Visitor", "{\"scheme\":\"http\"}");
        req.Headers.Host = "mal.example";
        var r = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.PermanentRedirect, r.StatusCode);
        Assert.Equal("https://carta.xistema.com.br/?car=X", r.Headers.Location!.ToString());

        var https = new HttpRequestMessage(HttpMethod.Get, "/");
        https.Headers.Add("CF-Visitor", "{\"scheme\":\"https\"}");
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(https)).StatusCode);
    }
}
