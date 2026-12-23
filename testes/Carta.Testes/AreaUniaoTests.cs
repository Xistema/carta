using Carta.Servidor;
using Microsoft.Extensions.DependencyInjection;

namespace Carta.Testes;

/// <summary>Total dos cruzamentos: polígonos que se sobrepõem entre si contam a área uma vez só (união no PostGIS).</summary>
[Collection("site")]
public class AreaUniaoTests(Site site)
{
    const string Cod = "XX-0000000-AREAUNIAO00000000000000000000";

    [Fact]
    public async Task Embargos_sobrepostos_contam_a_area_uma_vez()
    {
        // imóvel de 0,01 x 0,01 grau; dois embargos de 0,006 x 0,01 que se sobrepõem em 0,002 x 0,01
        await Executar("""
            insert into carta.imovel (cod_imovel, propriedades, geom) values ($1, '{}'::jsonb,
              st_multi(st_geomfromtext('POLYGON((-55 -10, -54.99 -10, -54.99 -9.99, -55 -9.99, -55 -10))', 4326)))
            on conflict (cod_imovel) do update set geom = excluded.geom
            """, Cod);
        await Executar("""
            insert into carta.embargo_ibama (num_tad, atributos, geom) values
              ('TESTE-UNIAO-A', '{}'::jsonb, st_multi(st_geomfromtext('POLYGON((-55 -10, -54.994 -10, -54.994 -9.99, -55 -9.99, -55 -10))', 4326))),
              ('TESTE-UNIAO-B', '{}'::jsonb, st_multi(st_geomfromtext('POLYGON((-54.996 -10, -54.99 -10, -54.99 -9.99, -54.996 -9.99, -54.996 -10))', 4326)))
            on conflict (num_tad) do update set geom = excluded.geom
            """);
        var av = site.Services.GetRequiredService<Avaliador>();

        var a = await av.AreaUniao("embargo_ibama", "num_tad", Cod, ["TESTE-UNIAO-A"], default);
        var b = await av.AreaUniao("embargo_ibama", "num_tad", Cod, ["TESTE-UNIAO-B"], default);
        var uniao = await av.AreaUniao("embargo_ibama", "num_tad", Cod, ["TESTE-UNIAO-A", "TESTE-UNIAO-B"], default);
        var imovel = await av.AreaUniao("embargo_ibama", "num_tad", Cod, ["TESTE-UNIAO-A", "TESTE-UNIAO-B", "inexistente"], default);

        Assert.True(a > 0 && b > 0);
        Assert.True(uniao < a + b, $"união {uniao} deveria ser menor que a soma {a + b}");
        Assert.Equal(imovel, uniao);
        // a união cobre o imóvel inteiro (as duas faixas juntas vão de -55 a -54,99)
        await using var cmd = site.Banco.CreateCommand(
            "select round((st_area(geom::geography) / 10000)::numeric, 4) from carta.imovel where cod_imovel = $1");
        cmd.Parameters.AddWithValue(Cod);
        Assert.Equal((decimal)(await cmd.ExecuteScalarAsync())!, uniao);
        Assert.Equal(0m, await av.AreaUniao("embargo_ibama", "num_tad", Cod, [], default));
    }

    async Task Executar(string sql, string? cod = null)
    {
        await using var cmd = site.Banco.CreateCommand(sql);
        if (cod is not null) cmd.Parameters.AddWithValue(cod);
        await cmd.ExecuteNonQueryAsync();
    }
}
