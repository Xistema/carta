using System.Text.Json.Nodes;
using Carta.Nucleo;

namespace Carta.Testes;

public class CodigoCarTests
{
    [Theory]
    [InlineData("MT-5107925-DD683F5273F740C585D0B0468836F6FE", "MT-5107925-DD683F5273F740C585D0B0468836F6FE")]
    [InlineData(" mt-5107925-dd68.3f5273f740c585d0b0468836f6fe ", "MT-5107925-DD683F5273F740C585D0B0468836F6FE")]
    public void Normaliza_codigo_valido(string entrada, string esperado) => Assert.Equal(esperado, CodigoCar.Normalizar(entrada));

    [Theory]
    [InlineData("")]
    [InlineData("MT-510792-DD683F5273F740C585D0B0468836F6FE")]       // 6 dígitos
    [InlineData("MT-5107925-DD683F5273F740C585D0B0468836F6FG")]      // G não é hexadecimal
    [InlineData("12345678909")]
    [InlineData("MT-5107925-DD683F5273F740C585D0B0468836F6FE'--")]
    public void Recusa_codigo_invalido(string entrada) => Assert.Null(CodigoCar.Normalizar(entrada));
}

public class DocumentoFiscalTests
{
    [Theory]
    [InlineData("529.982.247-25", "52998224725")]
    [InlineData("04.680.054/0001-04", "04680054000104")]
    public void Aceita_documento_valido(string entrada, string esperado) => Assert.Equal(esperado, DocumentoFiscal.Normalizar(entrada));

    [Theory]
    [InlineData("529.982.247-24")]   // dígito errado
    [InlineData("111.111.111-11")]   // repetido
    [InlineData("04.680.054/0001-05")]
    [InlineData("1234")]
    public void Recusa_documento_invalido(string entrada) => Assert.Null(DocumentoFiscal.Normalizar(entrada));

    [Fact]
    public void Mascara_cpf_como_a_receita() => Assert.Equal("***.982.247-**", DocumentoFiscal.Mascarar("52998224725"));

    [Fact]
    public void Cnpj_sai_inteiro_formatado() => Assert.Equal("04.680.054/0001-04", DocumentoFiscal.Mascarar("04680054000104"));

    [Theory]
    [InlineData("529.982.247-25", "***.982.247-**")]
    [InlineData(" 529 982 247 25 ", "***.982.247-**")]
    [InlineData("5299822472", "***")]
    [InlineData("sem documento", "sem documento")]
    public void Mascara_cpf_formatado_ou_estranho_nunca_sai_em_claro(string entrada, string esperado) =>
        Assert.Equal(esperado, DocumentoFiscal.Mascarar(entrada));

    [Fact]
    public void Registro_nunca_leva_cpf_inteiro()
    {
        Assert.Equal("***.982.247-**", DocumentoFiscal.ParaRegistro("529.982.247-25"));
        Assert.Equal("invalido(11)", DocumentoFiscal.ParaRegistro("52998224724"));
    }
}

public class RegrasTests
{
    static Checagem C(string resultado, string titulo = "x") => new("c", titulo, resultado, "", "f", null, null);

    [Theory]
    [InlineData("AT", "passa")]
    [InlineData("PE", "conferir")]
    [InlineData("SU", "impede")]
    [InlineData("CA", "impede")]
    [InlineData("ZZ", "conferir")]
    [InlineData(null, "conferir")]
    public void Situacao_do_car(string? status, string esperado) => Assert.Equal(esperado, Regras.SituacaoCar(status).Resultado);

    [Fact]
    public void Um_impede_basta_para_impedir()
    {
        var (r, resumo) = Regras.Resultado([C("passa"), C("conferir", "UC"), C("impede", "Embargo")]);
        Assert.Equal("impedido", r);
        Assert.Contains("Embargo", resumo);
        Assert.DoesNotContain("UC", resumo);
    }

    [Fact]
    public void Conferir_sem_impede_pede_conferencia() => Assert.Equal("conferir", Regras.Resultado([C("passa"), C("conferir")]).Resultado);

    [Fact]
    public void Sem_dado_nao_muda_o_resultado() => Assert.Equal("apto", Regras.Resultado([C("passa"), C("sem_dado")]).Resultado);

    [Theory]
    [InlineData("1", "Amazônia")]
    [InlineData("2", "Cerrado")]
    [InlineData("6", "Pantanal")]
    [InlineData(null, null)]
    public void Bioma_pelo_codigo_do_sicar(string? cod, string? esperado) => Assert.Equal(esperado, Regras.Bioma(cod));

    [Fact]
    public void Deter_so_amazonia_e_cerrado()
    {
        Assert.NotNull(Regras.CamadaDeter("Cerrado"));
        Assert.Null(Regras.CamadaDeter("Pampa"));
        Assert.NotNull(Regras.CamadaProdes("Pampa"));
        Assert.Null(Regras.CamadaProdes(null));
    }

    [Fact]
    public void Caixa_envolve_multipoligono()
    {
        var g = JsonNode.Parse("""{"type":"MultiPolygon","coordinates":[[[[-55,-12],[-54,-12],[-54,-11],[-55,-12]]],[[[-56,-13],[-55.5,-13],[-56,-12.5],[-56,-13]]]]}""")!;
        Assert.Equal(new Caixa(-56, -13, -54, -11), Caixa.De(g));
    }
}

public class ListaMteTests
{
    const string Csv = "ID;Ano;UF;Empregador;CNPJ/CPF;Estabelecimento;Trabalhadores;CNAE;Decisão;Inclusão\r\n"
        + "1;2025;MT;Fazenda \"Boa\" Ltda;04.680.054/0001-04;\"Faz; Sede\";12;0151;10/01/2025;\"06/10/2025 a 05/02/2026, 19/08/2026\"\r\n"
        + "2;2025;PA;Sem documento;;;3;0151;;01/02/2025\r\n"
        + "3;2024;GO;Fulano;529.982.247-25;;;0151;;\r\n";

    [Fact]
    public void Le_csv_com_aspas_e_reinclusao()
    {
        var l = ListaMte.LerCsv(Csv);
        Assert.Equal(2, l.Count);
        Assert.Equal("04680054000104", l[0].Documento);
        Assert.Equal("Faz; Sede", l[0].Estabelecimento);
        Assert.Equal(12, l[0].Trabalhadores);
        Assert.Equal(new DateOnly(2026, 8, 19), l[0].InclusaoData);
        Assert.Equal("52998224725", l[1].Documento);
        Assert.Null(l[1].InclusaoData);
    }

    [Fact]
    public void Versao_vem_do_cabecalho() =>
        Assert.Equal(new DateOnly(2026, 12, 10), ListaMte.Versao("Cadastro de Empregadores\nCadastro atualizado em 10/12/2026.\n"));

    [Fact]
    public void Sem_versao_aborta() => Assert.Throws<InvalidOperationException>(() => ListaMte.Versao("sem data"));

    [Fact]
    public void Decodifica_windows_1252() =>
        Assert.Equal("Inclusão", ListaMte.Decodificar([0x49, 0x6E, 0x63, 0x6C, 0x75, 0x73, 0xE3, 0x6F]));
}
