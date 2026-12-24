using System.Text.Json.Nodes;
using Carta.Servidor;
using Microsoft.Extensions.DependencyInjection;

namespace Carta.Testes;

/// <summary>Total dos cruzamentos: polígonos que se sobrepõem entre si contam a área uma vez só (união no PostGIS).</summary>
[Collection("site")]
public class AreaUniaoTests(Site site)
{
    const string Cod = "XX-0000000-AREAUNIAO00000000000000000000";

    [Fact]
    public async Task Feicoes_sobrepostas_contam_a_area_uma_vez()
    {
        // imóvel de 0,01 x 0,01 grau; duas feições de 0,006 x 0,01 que se sobrepõem em 0,002 x 0,01
        await Executar("""
            insert into carta.imovel (cod_imovel, propriedades, geom) values ($1, '{}'::jsonb,
              st_multi(st_geomfromtext('POLYGON((-55 -10, -54.99 -10, -54.99 -9.99, -55 -9.99, -55 -10))', 4326)))
            on conflict (cod_imovel) do update set geom = excluded.geom
            """, Cod);
        await Executar("""
            insert into carta.prodes (chave, atributos, geom) values
              ('TESTE-UNIAO-A', '{}'::jsonb, st_multi(st_geomfromtext('POLYGON((-55 -10, -54.994 -10, -54.994 -9.99, -55 -9.99, -55 -10))', 4326))),
              ('TESTE-UNIAO-B', '{}'::jsonb, st_multi(st_geomfromtext('POLYGON((-54.996 -10, -54.99 -10, -54.99 -9.99, -54.996 -9.99, -54.996 -10))', 4326)))
            on conflict (chave) do update set geom = excluded.geom
            """);
        var av = site.Services.GetRequiredService<Avaliador>();
        var contorno = await site.Contorno(Cod);

        var a = await av.AreaUniao("prodes", "chave", contorno, ["TESTE-UNIAO-A"], default);
        var b = await av.AreaUniao("prodes", "chave", contorno, ["TESTE-UNIAO-B"], default);
        var uniao = await av.AreaUniao("prodes", "chave", contorno, ["TESTE-UNIAO-A", "TESTE-UNIAO-B"], default);
        var imovel = await av.AreaUniao("prodes", "chave", contorno, ["TESTE-UNIAO-A", "TESTE-UNIAO-B", "inexistente"], default);

        Assert.True(a > 0 && b > 0);
        Assert.True(uniao < a + b, $"união {uniao} deveria ser menor que a soma {a + b}");
        Assert.Equal(imovel, uniao);
        // a união cobre o imóvel inteiro (as duas faixas juntas vão de -55 a -54,99)
        await using var cmd = site.Banco.CreateCommand(
            "select round((st_area(geom::geography) / 10000)::numeric, 4) from carta.imovel where cod_imovel = $1");
        cmd.Parameters.AddWithValue(Cod);
        Assert.Equal((decimal)(await cmd.ExecuteScalarAsync())!, uniao);
        Assert.Equal(0m, await av.AreaUniao("prodes", "chave", contorno, [], default));
    }

    [Fact]
    public async Task Tad_em_varias_feicoes_vale_a_uniao_delas()
    {
        await Executar("""
            insert into carta.imovel (cod_imovel, propriedades, geom) values ($1, '{}'::jsonb,
              st_multi(st_geomfromtext('POLYGON((-55 -10, -54.99 -10, -54.99 -9.99, -55 -9.99, -55 -10))', 4326)))
            on conflict (cod_imovel) do update set geom = excluded.geom
            """, Cod);
        static JsonNode Faixa(double x0, double x1) => JsonNode.Parse(
            $$"""{"type":"Polygon","coordinates":[[[{{x0}},-10],[{{x1}},-10],[{{x1}},-9.99],[{{x0}},-9.99],[{{x0}},-10]]]}""")!;
        var av = site.Services.GetRequiredService<Avaliador>();
        var contorno = await site.Contorno(Cod);

        // um TAD em duas feições (sobrepostas em 0,002 grau) que juntas cobrem o imóvel inteiro, e outro TAD por cima da primeira
        var (areas, total) = await av.AreasEmbargos(contorno, [
            ("TESTE-UNIAO-MULTI", [Faixa(-55, -54.994), Faixa(-54.996, -54.99)]),
            ("TESTE-UNIAO-PARTE", [Faixa(-55, -54.994)]),
            ("TESTE-UNIAO-VAZIO", [])], default);
        await using var cmd = site.Banco.CreateCommand(
            "select round((st_area(geom::geography) / 10000)::numeric, 4) from carta.imovel where cod_imovel = $1");
        cmd.Parameters.AddWithValue(Cod);
        var imovel = (decimal)(await cmd.ExecuteScalarAsync())!;
        Assert.Equal(imovel, areas["TESTE-UNIAO-MULTI"]);
        Assert.InRange(areas["TESTE-UNIAO-PARTE"], imovel * 0.59m, imovel * 0.61m);
        Assert.False(areas.ContainsKey("TESTE-UNIAO-VAZIO"));
        Assert.Equal(imovel, total); // sem contar duas vezes a área comum aos dois
        Assert.Equal(0m, (await av.AreasEmbargos(contorno, [], default)).Total);
    }

    async Task Executar(string sql, string? cod = null)
    {
        await using var cmd = site.Banco.CreateCommand(sql);
        if (cod is not null) cmd.Parameters.AddWithValue(cod);
        await cmd.ExecuteNonQueryAsync();
    }
}
