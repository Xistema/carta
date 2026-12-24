using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Carta.Testes;

/// <summary>Servidor de teste contra o banco carta_test do pg-dev. Nenhuma chamada sai para a internet: todo HttpClient
/// recusa ou responde o que o teste definiu em <see cref="Rede"/>.
/// Conexão: variável CARTA_BANCO_TESTE (CI) ou o arquivo ~/.config/carta/banco-teste (fora do repositório).</summary>
public sealed class Site : WebApplicationFactory<Program>, IAsyncLifetime
{
    public static readonly string Conexao = MontarConexao();
    public readonly ConcurrentQueue<string> Logs = new();
    /// <summary>Resposta simulada das fontes; null (padrão) = sem rede. Quem define volta para null no fim do teste.</summary>
    public Func<HttpRequestMessage, CancellationToken, HttpResponseMessage>? Rede { get; set; }
    public NpgsqlDataSource Banco { get; } = NpgsqlDataSource.Create(Conexao);

    /// <summary>Contorno guardado do imóvel, no formato que os cruzamentos recebem (EWKB).</summary>
    public async Task<byte[]> Contorno(string cod)
    {
        await using var cmd = Banco.CreateCommand("select st_asewkb(geom) from carta.imovel where cod_imovel = $1");
        cmd.Parameters.AddWithValue(cod);
        return (byte[])(await cmd.ExecuteScalarAsync())!;
    }

    static string MontarConexao()
    {
        if (Environment.GetEnvironmentVariable("CARTA_BANCO_TESTE") is { Length: > 0 } c) return c;
        var arq = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config/carta/banco-teste");
        if (!File.Exists(arq))
            throw new InvalidOperationException("Defina CARTA_BANCO_TESTE (conexão com o carta_test do pg-dev) para rodar os testes de rotas.");
        return File.ReadAllText(arq).Trim();
    }

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseEnvironment("Production");
        b.UseSetting("ConnectionStrings:Carta", Conexao);
        b.ConfigureLogging(l => l.AddProvider(new Coletor(Logs)));
        b.ConfigureTestServices(s =>
            s.ConfigureHttpClientDefaults(h => h.ConfigurePrimaryHttpMessageHandler(() => new RedeSimulada(this))));
    }

    /// <summary>Um embargo no meio do Atlântico: base sem nenhum contorno não vale como vigente.</summary>
    public const string EmbargoLonge = """
        insert into carta.ibama_base (objectid, tad, atributos, geom) values (-1, 'LONGE', '{"num_tad":"LONGE"}', st_multi(st_makeenvelope(-20, 0, -19.99, 0.01, 4326)));
        """;

    public async Task InitializeAsync()
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "base.sql"));
        await using (var cmd = Banco.CreateCommand(sql)) await cmd.ExecuteNonQueryAsync();
        await using var limpa = Banco.CreateCommand(
            "truncate carta.consulta, carta.chave restart identity cascade; truncate carta.ibama_base, carta.mte_empregador; " + EmbargoLonge
            + "insert into carta.carga (base, registros) values ('ibama', 1) on conflict (base) do update set registros = 1, carregado_em = now()");
        await limpa.ExecuteNonQueryAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await Banco.DisposeAsync();
        await base.DisposeAsync();
    }

    sealed class RedeSimulada(Site site) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            site.Rede is { } rede ? Task.FromResult(rede(r, ct)) : throw new HttpRequestException($"teste sem rede: {r.RequestUri?.Host}");
    }

    sealed class Coletor(ConcurrentQueue<string> fila) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoria) => new L(fila);
        public void Dispose() { }
        sealed class L(ConcurrentQueue<string> fila) : ILogger
        {
            public IDisposable? BeginScope<T>(T s) where T : notnull => null;
            public bool IsEnabled(LogLevel n) => true;
            public void Log<T>(LogLevel n, EventId id, T s, Exception? e, Func<T, Exception?, string> f) =>
                fila.Enqueue(f(s, e) + " " + e);
        }
    }
}

[CollectionDefinition("site")]
public class ColecaoSite : ICollectionFixture<Site>;
