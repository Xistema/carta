using Carta.Nucleo;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Carta.Servidor;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;

// CARta: consulta pontual de conformidade socioambiental de imóvel rural (CAR) para crédito e fiscalização.
// API com chave (X-Api-Key) em /v1; painel de demonstração em / (rotas /p, sem chave, com limite por IP).
var builder = WebApplication.CreateBuilder(args);
// o log de cada requisição traz a URL, e /documento/{cpf} levaria o CPF inteiro: fica desligado mesmo sem appsettings
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddSingleton(NpgsqlDataSource.Create(Conexao(builder)));
builder.Services.AddHttpClient<FonteCar>(h =>
{
    h.BaseAddress = new Uri("https://consulta.car.gov.br/");
    h.Timeout = TimeSpan.FromSeconds(20);
    h.DefaultRequestHeaders.UserAgent.ParseAdd("CARta/0.1");
});
builder.Services.AddHttpClient<FonteIbama>(h =>
{
    h.BaseAddress = new Uri("https://pamgia.ibama.gov.br/");
    h.Timeout = TimeSpan.FromSeconds(20);
    h.DefaultRequestHeaders.UserAgent.ParseAdd("CARta/0.1");
});
builder.Services.AddHttpClient<FonteInpe>(h =>
{
    h.BaseAddress = new Uri("https://terrabrasilis.dpi.inpe.br/");
    h.Timeout = TimeSpan.FromSeconds(30);
    h.DefaultRequestHeaders.UserAgent.ParseAdd("CARta/0.1");
});
builder.Services.AddHttpClient<FonteCnfp>(h =>
{
    h.BaseAddress = new Uri("https://mapas.florestal.gov.br/");
    h.Timeout = TimeSpan.FromSeconds(30);
    h.DefaultRequestHeaders.UserAgent.ParseAdd("CARta/0.1");
});
builder.Services.AddTransient<Avaliador>();
builder.Services.AddTransient<Documento>();


// carga da lista do MTE (rodar de tempos em tempos): dotnet run --project src/Carta.Servidor --no-launch-profile -- carregar-mte
if (args.Contains("carregar-mte"))
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 CARta/0.1");
    var (n, versao) = await FonteMte.Carregar(NpgsqlDataSource.Create(Conexao(builder)), http, CancellationToken.None);
    Console.WriteLine($"MTE: {n} empregadores carregados (lista atualizada em {versao:dd/MM/yyyy}).");
    return;
}

// carga das bases nacionais (agendador): ... -- carregar-ibama | carregar-cnfp
if (args.FirstOrDefault(a => a is "carregar-ibama" or "carregar-cnfp") is { } comando)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("CARta/0.1");
    var banco = NpgsqlDataSource.Create(Conexao(builder));
    var inicio = DateTime.Now;
    var (n, versao) = comando == "carregar-ibama"
        ? await Bases.CarregarIbama(banco, http, CancellationToken.None)
        : await Bases.CarregarCnfp(banco, http, CancellationToken.None);
    Console.WriteLine($"{comando}: {n} registros em {(DateTime.Now - inicio).TotalSeconds:0} s"
        + (versao is { } v ? $" (última alteração na fonte: {v:dd/MM/yyyy})." : "."));
    return;
}

var app = builder.Build();

// erro não previsto: registra no log e devolve mensagem genérica, sem detalhe técnico
app.UseExceptionHandler(e => e.Run(async http =>
{
    var erro = http.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Carta").LogError(erro,
        "Erro não previsto em {Rota} (origem {Origem}, chave {Chave})", Rota(http), http.Items["origem"] ?? "-", http.Items["chave_id"] ?? "-");
    http.Response.StatusCode = 500;
    await http.Response.WriteAsJsonAsync(new { erro = "Erro interno. Tente de novo em alguns minutos." });
}));

// HTTPS obrigatório (checklist item 4): o túnel do Cloudflare entrega http:// e https:// iguais; o CF-Visitor diz qual foi.
// O destino é fixo (nunca o Host da requisição), para não virar redirecionamento aberto.
app.Use(async (http, next) =>
{
    if (http.Request.Headers["CF-Visitor"].ToString().Contains("\"scheme\":\"http\""))
    {
        http.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
        http.Response.Headers.Location = "https://carta.xistema.com.br" + http.Request.Path + http.Request.QueryString;
        return;
    }
    await next();
});

// cabeçalhos de segurança (checklist item 14); o mapa usa as imagens de satélite da Esri
app.Use(async (http, next) =>
{
    var h = http.Response.Headers;
    h["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    h["Permissions-Policy"] = "geolocation=(), camera=(), microphone=()";
    h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: https://server.arcgisonline.com; "
        + "style-src 'self'; script-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/saude", async (NpgsqlDataSource banco) =>
{
    await using var cmd = banco.CreateCommand("select count(*) from carta.imovel");
    return Results.Ok(new { ok = true, imoveisEmCache = (long)(await cmd.ExecuteScalarAsync())!, versao = "0.1" });
});

// ---------- API com chave ----------
var v1 = app.MapGroup("/v1");
v1.AddEndpointFilter(async (ctx, next) =>
{
    var http = ctx.HttpContext;
    var chave = http.Request.Headers["X-Api-Key"].ToString();
    if (string.IsNullOrEmpty(chave)) return Results.Json(new { erro = "Informe a chave no cabeçalho X-Api-Key." }, statusCode: 401);
    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chave)));
    var banco = http.RequestServices.GetRequiredService<NpgsqlDataSource>();
    await using var cmd = banco.CreateCommand("select id from carta.chave where hash = $1 and ativa and (expira_em is null or expira_em > now())");
    cmd.Parameters.AddWithValue(hash);
    if (await cmd.ExecuteScalarAsync() is not int id) return Results.Json(new { erro = "Chave inválida." }, statusCode: 401);
    http.Items["chave_id"] = id;
    http.Items["origem"] = "api";
    return await next(ctx);
});
MapearConsultas(v1, comGetDocumento: true);

// ---------- painel (sem chave, 20 consultas por minuto por IP) ----------
var limites = new ConcurrentDictionary<string, (DateTime Janela, int N)>();
var p = app.MapGroup("/p");
p.AddEndpointFilter(async (ctx, next) =>
{
    var ip = ChaveDoLimite(IpDe(ctx.HttpContext));
    var agora = DateTime.UtcNow;
    // limpeza: janelas vencidas saem quando o dicionário cresce
    if (limites.Count > 10_000)
        foreach (var (k, v) in limites)
            if (agora - v.Janela > TimeSpan.FromMinutes(1)) limites.TryRemove(k, out _);
    var l = limites.AddOrUpdate(ip, _ => (agora, 1),
        (_, v) => agora - v.Janela > TimeSpan.FromMinutes(1) ? (agora, 1) : (v.Janela, v.N + 1));
    if (l.N > 20)
    {
        // a Vigia conta estas linhas (rajada = 20 ou mais em 15 min); ip é a chave do limite (IPv4 ou prefixo /64)
        Log(ctx.HttpContext).LogWarning("Carta limite: {Rota} ip={Ip}", Rota(ctx.HttpContext), ip);
        return Results.Json(new { erro = "Muitas consultas: aguarde um minuto." }, statusCode: 429);
    }
    ctx.HttpContext.Items["origem"] = "painel";
    return await next(ctx);
});
MapearConsultas(p, comGetDocumento: false);

app.Run();

// comGetDocumento: só o /v1 mantém o GET com o documento na URL (compatibilidade); o painel (/p) só aceita POST
static void MapearConsultas(RouteGroupBuilder g, bool comGetDocumento)
{
    g.MapGet("/car/{cod}", async (string cod, bool? renovar, HttpContext http, Avaliador av, NpgsqlDataSource banco, CancellationToken ct) =>
    {
        if (CodigoCar.Normalizar(cod) is not { } c)
            return await Registrar(http, banco, "car", "invalido",
                Results.BadRequest(new { erro = "Código do CAR inválido (formato UF-1234567-32 caracteres hexadecimais)." }), 400);
        try
        {
            // renovar fura o cache e refaz todas as consultas às fontes: só na API com chave
            var f = await av.Avaliar(c, renovar == true && http.Items["origem"] as string == "api", ct);
            return f is null
                ? await Registrar(http, banco, "car", c, Results.NotFound(new { erro = "Imóvel não encontrado na base pública do CAR." }), 404)
                : await Registrar(http, banco, "car", c,
                    // o nome do embargado só sai na API com chave
                    Results.Json(http.Items["origem"] as string == "api" ? f : f.SemNomeDoEmbargado(), Json.Opcoes), 200);
        }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            Log(http).LogWarning(e, "Fonte fora em {Rota} (origem {Origem}, chave {Chave})", Rota(http), http.Items["origem"], http.Items["chave_id"] ?? "-");
            return await Registrar(http, banco, "car", c, Results.Json(new
            {
                erro = "A base pública do CAR não respondeu agora. Tente de novo em alguns minutos.",
            }, statusCode: 503), 503);
        }
    });

    g.MapGet("/car/{cod}/mapa", async (string cod, string? em, Avaliador av, CancellationToken ct) =>
    {
        var (gj, outraFicha) = CodigoCar.Normalizar(cod) is { } c ? await av.MapaDaFicha(c, em, ct) : (null, false);
        return outraFicha ? Results.Conflict(new { erro = "A ficha deste imóvel foi renovada. Consulte de novo." })
            : gj is not null ? Results.Text(gj, "application/geo+json")
            : Results.NotFound(new { erro = "Consulte o imóvel antes de pedir o mapa." });
    });

    g.MapGet("/car/{cod}/laudo.pdf", async (string cod, string? em, HttpContext http, Avaliador av, NpgsqlDataSource banco, CancellationToken ct) =>
    {
        if (CodigoCar.Normalizar(cod) is not { } c) return Results.BadRequest(new { erro = "Código do CAR inválido." });
        try
        {
            // com em (o consultadoEm da ficha na tela), o laudo é o daquela ficha ou nenhum: nunca o de outra avaliação
            var f = em is null ? await av.Avaliar(c, false, ct) : await av.FichaDe(c, em, ct);
            if (f is null && em is not null)
                return Results.Conflict(new { erro = "A ficha deste imóvel foi renovada. Consulte de novo." });
            if (f is null) return Results.NotFound(new { erro = "Imóvel não encontrado na base pública do CAR." });
            await Registrar(http, banco, "laudo", c, Results.Ok(), 200);
            // o Cloudflare guarda .pdf em cache por padrão: sem isto, o laudo sai velho mesmo depois de renovar a ficha
            http.Response.Headers.CacheControl = "no-store";
            return Results.File(Laudo.Gerar(f), "application/pdf", $"laudo-{c}.pdf");
        }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            Log(http).LogWarning(e, "Fonte fora em {Rota} (origem {Origem}, chave {Chave})", Rota(http), http.Items["origem"], http.Items["chave_id"] ?? "-");
            return Results.Json(new { erro = "A base pública do CAR não respondeu agora." }, statusCode: 503);
        }
    });

    // o documento vai no corpo (POST) para não ficar em URL, histórico, log de proxy nem CDN
    g.MapPost("/documento", async (HttpContext http, Documento d, NpgsqlDataSource banco, CancellationToken ct) =>
    {
        // o corpo legítimo é {"documento":"..."}: 1 KB sobra
        const int Limite = 1024;
        if (http.Request.ContentLength > Limite) return Results.Json(new { erro = "Pedido grande demais." }, statusCode: 413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } lim) lim.MaxRequestBodySize = Limite;
        PedidoDocumento? pedido = null;
        try { pedido = await http.Request.ReadFromJsonAsync<PedidoDocumento>(ct); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        // corpo grande demais (413) ou malformado na leitura: responde o código do Kestrel e não registra consulta
        catch (BadHttpRequestException e)
        {
            return Results.Json(new { erro = e.StatusCode == 413 ? "Pedido grande demais." : "Pedido inválido." }, statusCode: e.StatusCode);
        }
        return await ConsultarDocumento(pedido?.Documento ?? "", http, d, banco, ct);
    });

    if (comGetDocumento)
        g.MapGet("/documento/{doc}", (string doc, HttpContext http, Documento d, NpgsqlDataSource banco, CancellationToken ct) =>
            ConsultarDocumento(doc, http, d, banco, ct));
}

static async Task<IResult> ConsultarDocumento(string doc, HttpContext http, Documento d, NpgsqlDataSource banco, CancellationToken ct)
{
    if (DocumentoFiscal.Normalizar(doc) is not { } n)
        return await Registrar(http, banco, "documento", "invalido", Results.BadRequest(new { erro = "CPF ou CNPJ inválido." }), 400);
    var alvo = DocumentoFiscal.Mascarar(n)!;
    try { return await Registrar(http, banco, "documento", alvo, Results.Json(await d.Consultar(n, ct), Json.Opcoes), 200); }
    catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
    {
        Log(http).LogWarning(e, "Fonte fora em {Rota} (origem {Origem}, chave {Chave})", Rota(http), http.Items["origem"], http.Items["chave_id"] ?? "-");
        return await Registrar(http, banco, "documento", alvo,
            Results.Json(new { erro = "A base do IBAMA não respondeu agora." }, statusCode: 503), 503);
    }
}

// registro de consultas (LGPD): CPF vai mascarado
static async Task<IResult> Registrar(HttpContext http, NpgsqlDataSource banco, string tipo, string alvo, IResult r, int status)
{
    await using var cmd = banco.CreateCommand(
        "insert into carta.consulta (chave_id, origem, alvo_tipo, alvo, status, ip) values ($1, $2, $3, $4, $5, $6)");
    cmd.Parameters.AddWithValue(http.Items["chave_id"] is int id ? id : DBNull.Value);
    cmd.Parameters.AddWithValue(http.Items["origem"] as string ?? "api");
    cmd.Parameters.AddWithValue(tipo);
    cmd.Parameters.AddWithValue(alvo.Length > 80 ? alvo[..80] : alvo);
    cmd.Parameters.AddWithValue(status);
    cmd.Parameters.AddWithValue((object?)IpDe(http) ?? DBNull.Value);
    await cmd.ExecuteNonQueryAsync();
    return r;
}

// IP do cliente: o túnel do Cloudflare (nesta máquina) manda o original em CF-Connecting-IP; de outra origem o cabeçalho não vale
static string? IpDe(HttpContext http) =>
    (http.Connection.RemoteIpAddress is not { } origem || IPAddress.IsLoopback(origem))
    && http.Request.Headers["CF-Connecting-IP"].FirstOrDefault() is { Length: > 0 } cf && IPAddress.TryParse(cf, out var ip)
        ? ip.ToString()
        : http.Connection.RemoteIpAddress?.ToString();

// limite do painel: IPv4 pelo endereço; IPv6 pelo prefixo /64 (um cliente costuma ter o /64 inteiro)
static string ChaveDoLimite(string? ip)
{
    if (ip is null || !IPAddress.TryParse(ip, out var a)) return "?";
    if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
    if (a.AddressFamily != AddressFamily.InterNetworkV6) return a.ToString();
    var b = a.GetAddressBytes();
    Array.Clear(b, 8, 8);
    return new IPAddress(b) + "/64";
}

// rota sem o valor consultado: o CPF/CNPJ não vai para o log
static string Rota(HttpContext http) =>
    (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText is { } padrao ? $"{http.Request.Method} {padrao}" : http.Request.Method;

// conexão obrigatória fora do desenvolvimento: sem ConnectionStrings__Carta o serviço não sobe (nada de valor padrão em produção)
static string Conexao(WebApplicationBuilder b) =>
    b.Configuration.GetConnectionString("Carta") is { Length: > 0 } c ? c
    : b.Environment.IsDevelopment() ? "Host=/var/run/postgresql;Database=carta;Username=carta"
    : throw new InvalidOperationException("Falta ConnectionStrings__Carta (/etc/carta/servidor.env).");

static ILogger Log(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Carta");

/// <summary>Corpo do POST /documento.</summary>
record PedidoDocumento(string? Documento);
