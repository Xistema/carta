using Carta.Nucleo;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace Carta.Servidor;

public sealed class Avaliador(NpgsqlDataSource banco, FonteCar car, FonteIbama ibama, FonteInpe inpe, FonteCnfp cnfp, ILogger<Avaliador> log)
{
    /// <summary>Embargo com até esta área dentro do imóvel só encosta na divisa: não entra na ficha nem no total.</summary>
    const decimal AreaMinimaHa = 0.0001m;

    public async Task<Ficha?> Avaliar(string cod, bool renovar, CancellationToken ct)
    {
        if (!renovar && await FichaGuardada(cod, ct) is { } guardada)
            return guardada;

        var imovel = await car.Imovel(cod, ct);
        if (imovel is null) return null;
        var p = imovel["properties"]!.AsObject();
        var geom = imovel["geometry"];
        var guardado = geom is null ? null : await GuardarImovel(cod, p, geom, ct);
        // daqui em diante só vale o contorno corrigido, inclusive nas consultas às fontes; sem área, nada cruzaria, e "não cruza"
        // não pode virar "passa"
        geom = guardado?.GeoJson;
        decimal? area = guardado?.AreaHa;
        // todos os cruzamentos usam o contorno desta avaliação: o de carta.imovel pode ser trocado por outra consulta no meio
        var contorno = guardado?.Contorno ?? [];

        var dataCar = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        // as consultas ao INPE são as mais lentas: saem em paralelo com o resto
        var bioma = Regras.Bioma(Texto(p, "bioma"));
        var prodes = ChecarInpe(cod, bioma, geom, contorno, "prodes", ct);
        var deter = ChecarInpe(cod, bioma, geom, contorno, "deter", ct);
        var noMapa = new List<(string Tad, List<JsonNode> Geoms)>();
        var checagens = new List<Checagem>
        {
            ChecarSituacao(p, dataCar),
            await ChecarEmbargos(cod, p, geom, contorno, noMapa, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_area_indigena", "terra_indigena", "Terra Indígena",
                "terra_indigena_imovel", "codigo,nome", "impede", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_unidade_conservacao", "unidade_conservacao", "Unidade de Conservação",
                "unidade_conservacao_imovel", "nome,categoria", "conferir", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_quilombo", "quilombo", "Território quilombola",
                null, null, "impede", dataCar, ct),
            await ChecarSobreposicao(cod, p, geom, contorno, area, "sobreposicao_terras_da_uniao", "terras_uniao", "Terras da União (glebas públicas federais)",
                null, null, "conferir", dataCar, ct),
            await ChecarFlorestaPublica(cod, geom, contorno, ct),
            await prodes,
            await deter,
            new("trabalho_escravo", "Cadastro de empregadores (trabalho análogo ao de escravo)", "sem_dado",
                "Depende do CPF/CNPJ do produtor: a base pública do CAR não informa o titular. Use GET /v1/documento/{cpfCnpj}.",
                "MTE — Cadastro de Empregadores", "https://www.gov.br/trabalho-e-emprego/", null),
        };

        var (resultado, resumo) = Regras.Resultado(checagens);

        var ficha = new Ficha(cod, Texto(p, "uf") ?? cod[..2], Texto(p, "municipio") ?? "", bioma,
            p["modulos_rurais"]?.GetValue<int>(), area, Texto(p, "status_imovel") ?? "", Texto(p, "situacao_analise"),
            resultado, resumo, checagens, checagens.Where(c => c.Resultado == "sem_dado" || c.FonteFora || c.NaoFeita).Select(c => c.Titulo).ToList(),
            Regras.Referencia, DateTimeOffset.Now);
        var mapa = geom is null ? null : await MontarMapa(cod, geom, noMapa, ct);
        // com fonte fora a ficha sai incompleta: guardada pelo dia, ela esconderia a volta da fonte
        await GuardarFicha(ficha, mapa, checagens.Any(c => c.FonteFora) ? Regras.ValidadeIncompleta : Regras.Validade, ct);
        return ficha;
    }

    static Checagem ChecarSituacao(JsonObject p, string data)
    {
        var s = Texto(p, "status_imovel");
        var analise = Texto(p, "situacao_analise");
        var (res, txt) = Regras.SituacaoCar(s);
        return new("situacao_car", "Situação da inscrição no CAR", res,
            txt + (analise is null ? "" : $"; análise: {analise}") + ".", FonteCar.Nome, FonteCar.Link, data);
    }

    /// <summary>Vai no resumo da ficha quando a checagem passa: sem ele, quem lê só o resumo não saberia o que ficou de fora.</summary>
    const string AvisoSemContorno = "Parte dos embargos do IBAMA é publicada sem contorno e não aparece neste cruzamento: "
        + "confira também pelo CPF ou CNPJ do produtor.";

    /// <summary>Embargos do IBAMA sobre o imóvel; os que entram na ficha vão também para <paramref name="noMapa"/>.</summary>
    async Task<Checagem> ChecarEmbargos(string cod, JsonObject p, JsonNode? geom, byte[] contorno,
        List<(string Tad, List<JsonNode> Geoms)> noMapa, CancellationToken ct)
    {
        const string titulo = "Área embargada pelo IBAMA";
        var segundoCar = Numero(p, "sobreposicao_area_embargada");
        var oCar = TemNumero(p, "sobreposicao_area_embargada")
            ? $"o CAR aponta {Regras.Hectares(segundoCar)} ha de sobreposição com área embargada"
            : "o SICAR não informou a sobreposição com área embargada";
        if (geom is null)
            return new("embargo_ibama", titulo, segundoCar > 0 ? "impede" : "conferir",
                $"Sem geometria do imóvel; {oCar}.", FonteCar.Nome, FonteCar.Link, null) { NaoFeita = true };

        // um TAD pode vir em várias feições: vale a união delas
        var porTad = new List<(string Tad, JsonObject A, List<JsonNode> Geoms)>();
        // embargos podem se sobrepor entre si: o total é a área da união, não a soma
        Cruzamento cruz;
        var carga = await Bases.Vigente(banco, "ibama", ct);
        try
        {
            var embargos = carga is not null ? await Bases.QueCruzamImovel(banco, "ibama_base", contorno, ct) : await ibama.QueCruzam(geom, ct);
            foreach (var e in embargos)
            {
                var a = e!["properties"]!.AsObject();
                var tad = Texto(a, "num_tad") + (Texto(a, "serie_tad") is { } s ? "-" + s : "");
                var item = porTad.FindIndex(x => x.Tad == tad);
                if (item < 0) { porTad.Add((tad, a, [])); item = porTad.Count - 1; }
                if (e["geometry"] is { } g) porTad[item].Geoms.Add(g);
            }
            cruz = await Cruzar(contorno, porTad.Select(x => (x.Tad, x.Geoms)).ToList(), "IBAMA", ct);
        }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "IBAMA fora ao consultar {Cod}", cod);
            return new("embargo_ibama", titulo, segundoCar > 0 ? "impede" : "conferir",
                $"Base do IBAMA indisponível agora; {oCar}.",
                FonteCar.Nome, FonteCar.Link, null) { FonteFora = true };
        }

        var evid = new JsonArray();
        foreach (var (tad, a, geoms) in porTad)
        {
            var inter = cruz.Areas.GetValueOrDefault(tad);
            if (inter <= AreaMinimaHa) continue; // só encosta na divisa
            noMapa.Add((tad, geoms));
            evid.Add(new JsonObject
            {
                ["tad"] = tad,
                ["autoInfracao"] = Texto(a, "num_auto_infracao") + (Texto(a, "serie_auto_infracao") is { } sa ? "-" + sa : ""),
                ["dataEmbargo"] = Texto(a, "dat_embargo"),
                ["infracao"] = Texto(a, "des_infracao"),
                ["processo"] = Texto(a, "num_processo"),
                ["embargado"] = Texto(a, "nome_embargado"),
                ["documento"] = DocumentoFiscal.Mascarar(Texto(a, "cpf_cnpj_embargado")),
                ["areaEmbargadaHa"] = Arredondar(Numero(a, "qtd_area_embargada")),
                ["sobreposicaoHa"] = Arredondar(inter),
            });
        }
        var dataBase = carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd");
        Checagem Fazer(string resultado, string detalhe) =>
            new("embargo_ibama", titulo, resultado, detalhe, FonteIbama.Nome, FonteIbama.Link, dataBase, evid.Count > 0 ? evid : null)
                { FonteFora = cruz.SemArea > 0 };
        var semArea = cruz.SemArea > 0 ? $" {cruz.SemArea} embargo(s) devolvido(s) pelo IBAMA vieram com contorno sem área e não puderam ser cruzados." : "";
        // parte dos embargos é publicada sem contorno (15% em 24/12/2026): nenhum cruzamento os encontra, e a ficha tem de dizer isso
        var semContorno = carga is null ? null : await Bases.IbamaSemContorno(banco, log, ct);
        var aviso = semContorno == 0 ? "" : " Sem contorno publicado, "
            + (semContorno is { } n ? $"{n.ToString("N0", Br)} embargo(s) da base ficam" : "parte dos embargos do IBAMA fica")
            + " fora deste cruzamento: confira também pelo CPF/CNPJ do produtor.";
        if (evid.Count > 0)
            return Fazer("impede", $"{evid.Count} embargo(s) do IBAMA sobre {Regras.Hectares(cruz.Total)} ha do imóvel.{semArea}{aviso}");
        // o CAR aponta embargo e o cruzamento não achou: base incompleta ou contorno diferente, alguém precisa olhar
        if (segundoCar > 0)
            return Fazer("conferir", $"O CAR aponta {Regras.Hectares(segundoCar)} ha de sobreposição com área embargada, mas nenhum embargo com contorno "
                + $"na base do IBAMA cruza o imóvel.{semArea}{aviso}");
        if (!TemNumero(p, "sobreposicao_area_embargada"))
            return Fazer("conferir", $"Nenhum embargo com contorno na base do IBAMA cruza o imóvel, mas o SICAR não informou a sobreposição com área embargada.{semArea}{aviso}")
                with { NaoFeita = true };
        return Fazer(cruz.SemArea > 0 ? "conferir" : "passa",
            (aviso == "" ? "Nenhum embargo do IBAMA cruza o imóvel." : "Nenhum embargo do IBAMA com contorno publicado cruza o imóvel.") + semArea + aviso)
            with { AvisoNoResumo = aviso == "" || cruz.SemArea > 0 ? null : AvisoSemContorno };
    }

    /// <summary>PRODES ou DETER: feições do INPE que cruzam o imóvel, com a sobreposição calculada no PostGIS.
    /// Qualquer cruzamento vira "conferir"; se a regra do MCR se aplica ao caso não é decidido aqui.</summary>
    async Task<Checagem> ChecarInpe(string cod, string? bioma, JsonNode? geom, byte[] contorno, string tipo, CancellationToken ct)
    {
        var prodes = tipo == "prodes";
        var (codigo, titulo, fonte) = prodes
            ? ("prodes", "Desmatamento (PRODES)", FonteInpe.NomeProdes)
            : ("deter", "Alertas de desmatamento (DETER)", FonteInpe.NomeDeter);
        Checagem SemDado(string motivo) => new(codigo, titulo, "sem_dado", motivo, fonte, FonteInpe.Link, null);

        var camada = prodes ? Regras.CamadaProdes(bioma) : Regras.CamadaDeter(bioma);
        if (geom is null) return SemDado("Sem geometria do imóvel para cruzar com a base do INPE.");
        // todo bioma conhecido tem PRODES: sem camada dele, não se sabe onde procurar, e a checagem não foi feita
        if (Regras.CamadaProdes(bioma) is null)
            return SemDado($"Bioma do imóvel {(bioma is null ? "não informado" : $"não reconhecido ('{bioma}')")} no CAR: {(prodes ? "o PRODES" : "o DETER")} não foi consultado.")
                with { Resultado = "conferir", NaoFeita = true };
        if (camada is null) return SemDado($"O INPE não publica o DETER para o bioma {bioma}.");

        JsonArray feicoes; bool truncado;
        Cruzamento cruz;
        try
        {
            (feicoes, truncado) = await inpe.NaCaixa(camada, Caixa.De(geom), ct);
            cruz = await Cruzar(contorno, PorFeicao(feicoes), $"INPE ({camada})", ct);
        }
        catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "INPE fora ao consultar {Camada} de {Cod}", camada, cod);
            return SemDado($"Base do INPE ({camada}) indisponível agora.") with { Resultado = "conferir", FonteFora = true };
        }

        var achados = new List<(string Ordem, JsonObject Ev)>();
        var desde = new List<JsonNode>(); // as de 2019 em diante
        for (var i = 0; i < feicoes.Count; i++)
        {
            var f = feicoes[i]!;
            var a = f["properties"]!.AsObject();
            var inter = cruz.Areas.GetValueOrDefault(i.ToString());
            if (inter <= AreaMinimaHa) continue; // só encosta na divisa
            var data = Texto(a, prodes ? "image_date" : "view_date") ?? "";
            var ev = new JsonObject();
            if (prodes)
            {
                ev["ano"] = a["year"]?.DeepClone();
                ev["classe"] = Texto(a, "class_name");
                ev["dataImagem"] = data;
                if (a["year"] is JsonValue y && y.TryGetValue<int>(out var ano) && ano >= 2019) desde.Add(f);
            }
            else
            {
                ev["data"] = data;
                ev["classe"] = Texto(a, "classname");
            }
            ev["sobreposicaoHa"] = Arredondar(inter);
            achados.Add((data, ev));
        }

        var hoje = DateTimeOffset.Now.ToString("yyyy-MM-dd");
        var semArea = cruz.SemArea > 0 ? $" {cruz.SemArea} feição(ões) vieram do INPE com contorno sem área e não puderam ser cruzadas." : "";
        if (achados.Count == 0)
            return new(codigo, titulo, truncado || cruz.SemArea > 0 ? "conferir" : "passa",
                (truncado ? $"A consulta ao INPE passou de {FonteInpe.Limite} feições na caixa do imóvel e foi cortada; sem cruzamento nas feições lidas. A conferir no MCR 2-9."
                         : prodes ? "Nenhum polígono de desmatamento do PRODES cruza o imóvel." : "Nenhum alerta do DETER cruza o imóvel.") + semArea,
                fonte, FonteInpe.Link, hoje) { FonteFora = cruz.SemArea > 0 };

        // as feições podem se sobrepor entre si: os totais são a área da união, não a soma
        var desde2019 = desde.Count > 0 ? (await Cruzar(contorno, PorFeicao(desde), $"INPE ({camada})", ct)).Total : 0;
        const int mostrar = 50;
        var recentes = achados.OrderByDescending(x => x.Ordem, StringComparer.Ordinal).ToList();
        var evid = new JsonArray();
        foreach (var x in recentes.Take(mostrar)) evid.Add(x.Ev);
        var sobre = $"{achados.Count} {(prodes ? "polígono(s) de desmatamento" : "alerta(s)")} sobre {Regras.Hectares(cruz.Total)} ha do imóvel"
            + (prodes ? $" ({Regras.Hectares(desde2019)} ha de 2019 em diante)" : "");
        var detalhe = sobre + ". A conferir no MCR 2-9."
            + (achados.Count > mostrar ? $" Lista dos {mostrar} mais recentes." : "")
            + (truncado ? $" A consulta passou de {FonteInpe.Limite} feições e foi cortada: pode haver mais." : "") + semArea;
        // a data da ficha é a da consulta ao INPE; a data de cada imagem/alerta vai nas evidências
        return new(codigo, titulo, "conferir", detalhe, fonte, FonteInpe.Link, hoje, evid) { FonteFora = cruz.SemArea > 0 };
    }

    /// <summary>Floresta pública tipo B (não destinada) do CNFP que cruza o imóvel. Qualquer cruzamento vira "conferir" (MCR 2-9);
    /// florestas tipo A (destinadas) não entram.</summary>
    async Task<Checagem> ChecarFlorestaPublica(string cod, JsonNode? geom, byte[] contorno, CancellationToken ct)
    {
        const string titulo = "Floresta Pública Não Destinada (tipo B)";
        Checagem SemDado(string motivo) => new("florestas_publicas", titulo, "sem_dado", motivo, FonteCnfp.Nome, FonteCnfp.Link, null);
        if (geom is null) return SemDado("Sem geometria do imóvel para cruzar com o Cadastro Nacional de Florestas Públicas.");

        JsonArray feicoes; bool truncado = false; Cruzamento cruz;
        var carga = await Bases.Vigente(banco, "cnfp", ct);
        try
        {
            if (carga is not null) feicoes = await Bases.QueCruzamImovel(banco, "cnfp_base", contorno, ct);
            else (feicoes, truncado) = await cnfp.QueCruzam(geom, ct);
            // a consulta já filtra o tipo; a conferência é de segurança. Sem o tipo não dá para saber se é B: descartar viraria "passa"
            if (feicoes.Any(f => Texto(f!["properties"]!.AsObject(), "tipo") is null))
                throw new FonteForaException("SFB (CNFP): floresta sem o tipo");
            feicoes = new JsonArray(feicoes.Where(f => Texto(f!["properties"]!.AsObject(), "tipo") == "TIPO B").Select(f => f!.DeepClone()).ToArray());
            cruz = await Cruzar(contorno, PorFeicao(feicoes), "SFB (CNFP)", ct);
        }
        catch (Exception e) when (e is JsonException || FonteForaException.Indisponivel(e, ct))
        {
            log.LogWarning(e, "SFB fora ao consultar o CNFP de {Cod}", cod);
            return SemDado("Base do Serviço Florestal Brasileiro (CNFP) indisponível agora.") with { Resultado = "conferir", FonteFora = true };
        }

        // data da carga (ou da consulta à fonte); a edição do cadastro vai no nome da fonte
        var dataBase = carga is not null ? Bases.DataBase(carga) : DateTimeOffset.Now.ToString("yyyy-MM-dd");
        var achados = new List<(decimal Ha, JsonObject Ev)>();
        for (var i = 0; i < feicoes.Count; i++)
        {
            var a = feicoes[i]!["properties"]!.AsObject();
            var inter = cruz.Areas.GetValueOrDefault(i.ToString());
            if (inter <= AreaMinimaHa) continue; // só encosta na divisa
            achados.Add((inter, new JsonObject
            {
                ["nome"] = Texto(a, "nome"),
                ["codigo"] = Texto(a, "codigo"),
                ["categoria"] = Texto(a, "categoria"),
                ["uf"] = Texto(a, "uf"),
                ["municipio"] = Texto(a, "municipio"),
                ["areaFlorestaHa"] = Arredondar(Numero(a, "area_ha")),
                ["sobreposicaoHa"] = Arredondar(inter),
            }));
        }
        var semArea = cruz.SemArea > 0 ? $" {cruz.SemArea} floresta(s) vieram do SFB com contorno sem área e não puderam ser cruzadas." : "";
        if (achados.Count == 0)
            return new("florestas_publicas", titulo, truncado || cruz.SemArea > 0 ? "conferir" : "passa",
                (truncado ? $"A consulta ao CNFP passou de {FonteCnfp.Limite} florestas e foi cortada; sem cruzamento nas lidas. A conferir no MCR 2-9."
                         : "Nenhuma floresta pública tipo B (sem destinação) cruza o imóvel.") + semArea,
                FonteCnfp.Nome, FonteCnfp.Link, dataBase) { FonteFora = cruz.SemArea > 0 };

        // as florestas do CNFP podem se sobrepor entre si: o total é a área da união, não a soma
        var maiores = achados.OrderByDescending(x => x.Ha).ToList();
        var evid = new JsonArray();
        foreach (var x in maiores.Take(50)) evid.Add(x.Ev);
        var nomes = string.Join(", ", maiores.Take(3).Select(x => x.Ev["nome"]?.ToString()).Where(n => n is not null).Distinct());
        var detalhe = $"{achados.Count} floresta(s) pública(s) tipo B sobre {Regras.Hectares(cruz.Total)} ha do imóvel ({nomes}"
            + (achados.Count > 3 ? ", ..." : "") + "). Floresta pública sem destinação: a conferir no MCR 2-9."
            + (truncado ? $" A consulta passou de {FonteCnfp.Limite} florestas e foi cortada: pode haver mais." : "") + semArea;
        return new("florestas_publicas", titulo, "conferir", detalhe, FonteCnfp.Nome, FonteCnfp.Link, dataBase, evid) { FonteFora = cruz.SemArea > 0 };
    }

    /// <summary>Sobreposição informada pelo SICAR. Quando a camada é pública, a interseção de cada feição é recalculada no PostGIS
    /// e vira evidência; o total continua sendo o número do SICAR, que pode passar da área do imóvel (caso Humaitá/AM: 1.047,75 ha de
    /// terras da União num imóvel de 1.026,08 ha). Nesse caso a ficha diz que é o imóvel todo, em vez de mostrar o número sem comentário.</summary>
    async Task<Checagem> ChecarSobreposicao(string cod, JsonObject p, JsonNode? geom, byte[] contorno, decimal? areaImovel, string campo,
        string codigo, string titulo, string? camada, string? campos, string seHouver, string data, CancellationToken ct)
    {
        // o SICAR publica zero quando não há sobreposição: campo ausente ou ilegível não é zero
        if (!TemNumero(p, campo))
            return new(codigo, titulo, "conferir", $"O SICAR não informou a sobreposição com {titulo.ToLowerInvariant()}: a conferir.",
                FonteCar.Nome, FonteCar.Link, data) { NaoFeita = true };
        var ha = Numero(p, campo);
        if (ha <= 0)
            return new(codigo, titulo, "passa", $"Sem sobreposição com {titulo.ToLowerInvariant()}.", FonteCar.Nome, FonteCar.Link, data);

        JsonArray? evid = null;
        var fora = false;
        var incompleta = "";
        if (camada is not null && geom is not null)
        {
            try
            {
                evid = new JsonArray();
                var (feicoes, truncado) = await car.NaCaixa(camada, campos!, Caixa.De(geom), ct);
                var cruz = await Cruzar(contorno, PorFeicao(feicoes), $"SICAR ({camada})", ct);
                // o resultado é o do SICAR; a lista das áreas é que pode estar faltando alguma
                if (truncado || cruz.SemArea > 0) (fora, incompleta) = (true, " A lista das áreas sobrepostas veio incompleta do SICAR.");
                for (var i = 0; i < feicoes.Count; i++)
                {
                    var f = feicoes[i]!;
                    var inter = cruz.Areas.GetValueOrDefault(i.ToString());
                    if (inter <= AreaMinimaHa) continue;
                    var o = new JsonObject();
                    foreach (var c in campos!.Split(','))
                        o[c] = f["properties"]![c]?.DeepClone();
                    o["sobreposicaoHa"] = Arredondar(inter);
                    evid.Add(o);
                }
            }
            catch (Exception e) when (FonteForaException.Indisponivel(e, ct))
            {
                log.LogWarning(e, "SICAR fora ao buscar {Camada} de {Cod}", camada, cod);
                evid = null;
                fora = true;
            }
        }
        var nomes = evid is { Count: > 0 }
            ? " (" + string.Join(", ", evid.Select(e => e!["nome"]?.ToString()).Where(n => n is not null)) + ")"
            : "";
        var obs = seHouver == "conferir" && codigo == "unidade_conservacao"
            ? " O impedimento depende da categoria e do domínio da unidade."
            : "";
        // folga de 0,5%: o SICAR calcula a área em outra projeção e pequenas diferenças são esperadas
        var detalhe = areaImovel is > 0 && ha > areaImovel.Value * 1.005m
            ? $"O SICAR informa {Regras.Hectares(ha)} ha sobrepostos{nomes}, mais que a área do imóvel ({Regras.Hectares(areaImovel.Value)} ha):"
              + " na prática, o imóvel inteiro." + (camada is null ? " A camada de origem não é pública, então a sobreposição não foi recalculada aqui." : "")
            : $"{Regras.Hectares(ha)} ha sobrepostos{nomes}.";
        return new(codigo, titulo, seHouver, detalhe + obs + incompleta, FonteCar.Nome, FonteCar.Link, data, evid) { FonteFora = fora };
    }

    // ---------- banco ----------

    async Task<Ficha?> FichaGuardada(string cod, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("select ficha::text from carta.ficha where cod_imovel = $1 and valida_ate > now()");
        cmd.Parameters.AddWithValue(cod);
        return await cmd.ExecuteScalarAsync(ct) is string s ? JsonSerializer.Deserialize<Ficha>(s, Json.Opcoes) : null;
    }

    /// <summary>Guarda a ficha e o mapa dela na mesma linha: um nunca muda sem o outro, mesmo com a consulta interrompida no meio
    /// ou com duas consultas do mesmo imóvel ao mesmo tempo.</summary>
    async Task GuardarFicha(Ficha f, string? mapa, TimeSpan validade, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.ficha (cod_imovel, ficha, valida_ate, mapa) values ($1, $2, now() + $3, $4)
            on conflict (cod_imovel) do update set ficha = excluded.ficha, gerada_em = now(), valida_ate = excluded.valida_ate,
                   mapa = excluded.mapa
            """);
        cmd.Parameters.AddWithValue(f.CodImovel);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(f, Json.Opcoes));
        cmd.Parameters.AddWithValue(validade);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)mapa ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Guarda o contorno do imóvel e devolve a área em hectares e o contorno já corrigido, só com polígonos (EWKB e GeoJSON); null (e nada guardado) se, corrigido, ele não tiver área.</summary>
    async Task<ImovelGuardado?> GuardarImovel(string cod, JsonObject p, JsonNode geom, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("""
            insert into carta.imovel (cod_imovel, propriedades, geom, area_ha)
            select $1, $2, g, round((st_area(g::geography) / 10000)::numeric, 4)
              from (select st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson($3), 4326)), 3))::geometry(MultiPolygon, 4326) g) x
             where round((st_area(g::geography) / 10000)::numeric, 4) > 0
            on conflict (cod_imovel) do update
               set propriedades = excluded.propriedades, geom = excluded.geom, area_ha = excluded.area_ha, buscado_em = now()
            returning area_ha, st_asewkb(geom), st_asgeojson(st_forcepolygoncw(geom), 15)
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, p.ToJsonString());
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? new(r.GetDecimal(0), r.GetFieldValue<byte[]>(1), JsonNode.Parse(r.GetString(2))!) : null;
        }
        catch (PostgresException e) when (e.SqlState == ErroDoPostgis)
        {
            log.LogWarning(e, "Contorno de {Cod} não é uma geometria válida", cod);
            return null;
        }
    }

    /// <summary>Contorno em GeoJSON com o anel de fora em sentido horário, como os serviços ArcGIS esperam.</summary>
    sealed record ImovelGuardado(decimal AreaHa, byte[] Contorno, JsonNode GeoJson);

    /// <summary>Código que o PostGIS usa para geometria que não consegue ler ou calcular (GeoJSON malformado, anel aberto).</summary>
    const string ErroDoPostgis = "XX000";

    /// <summary>Hectares do imóvel cobertos por item (sem arredondar), pela união dos que passam de AreaMinimaHa, e quantas feições
    /// não têm área depois de corrigidas: essas não cruzam com nada, então a consulta não está completa.</summary>
    internal sealed record Cruzamento(Dictionary<string, decimal> Areas, decimal Total, int SemArea);

    /// <summary>Cruza o contorno com as geometrias desta avaliação, cada item valendo a união das suas feições. Só calcula, sem
    /// gravar nem reler: outra consulta ao mesmo tempo não interfere. Geometria que o PostGIS não lê conta como fonte fora.</summary>
    internal async Task<Cruzamento> Cruzar(byte[] contorno, List<(string Item, List<JsonNode> Geoms)> itens, string fonte, CancellationToken ct)
    {
        var areas = new Dictionary<string, decimal>();
        decimal total = 0;
        var semArea = 0;
        if (itens.Count == 0) return new(areas, 0, 0);
        await using var cmd = banco.CreateCommand($"""
            with t as materialized ({SqlTads("$2")}),
            c as materialized (
              select tad, sem_area, g, coalesce(st_area(g::geography) / 10000, 0)::numeric ha
                from (select t.tad, t.sem_area, st_intersection(st_geomfromewkb($1), t.geom) g from t) x)
            select tad, ha, sem_area, (select coalesce(st_area(st_union(g)::geography) / 10000, 0)::numeric from c where ha > $3)
              from c
            """);
        cmd.Parameters.AddWithValue(contorno);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, ListaTads(itens));
        cmd.Parameters.AddWithValue(AreaMinimaHa);
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                areas[r.GetString(0)] = r.GetDecimal(1);
                semArea += (int)r.GetInt64(2);
                total = r.GetDecimal(3);
            }
        }
        catch (PostgresException e) when (e.SqlState == ErroDoPostgis)
        {
            throw new FonteForaException($"{fonte}: contorno que não é uma geometria válida ({e.MessageText})");
        }
        return new(areas, total, semArea);
    }

    /// <summary>Cada feição como um item, identificado pela posição na lista.</summary>
    static List<(string Item, List<JsonNode> Geoms)> PorFeicao(IEnumerable<JsonNode?> feicoes) =>
        feicoes.Select((f, i) => (i.ToString(), f!["geometry"] is { } g ? new List<JsonNode> { g } : [])).ToList();

    static string ListaTads(List<(string Tad, List<JsonNode> Geoms)> embargos) =>
        new JsonArray(embargos.Where(e => e.Geoms.Count > 0).Select(e => (JsonNode)new JsonObject
        {
            ["tad"] = e.Tad, ["g"] = new JsonArray(e.Geoms.Select(g => g.DeepClone()).ToArray()),
        }).ToArray()).ToJsonString();

    /// <summary>GeoJSON corrigido e só com a parte que é polígono.</summary>
    static string SqlPoligono(string geojson) =>
        $"st_multi(st_collectionextract(st_makevalid(st_setsrid(st_geomfromgeojson({geojson}), 4326)), 3))";

    /// <summary>Linhas (tad, geom, sem_area) da lista de <see cref="ListaTads"/>: cada TAD com a união das suas feições e quantas
    /// delas não têm área.</summary>
    static string SqlTads(string parametro) => $"""
        select x->>'tad' tad, u.geom, u.sem_area
          from jsonb_array_elements({parametro}::jsonb) x,
               lateral (select st_multi(st_collectionextract(st_makevalid(st_union(p.geom)), 3)) geom,
                               count(*) filter (where p.geom is null or st_area(p.geom) = 0) sem_area
                          from (select {SqlPoligono("g::text")} geom from jsonb_array_elements(x->'g') g) p) u
        """;

    /// <summary>Mapa do painel: contorno do imóvel e dos embargos listados na ficha, com as geometrias desta mesma avaliação.</summary>
    async Task<string?> MontarMapa(string cod, JsonNode geom, List<(string Tad, List<JsonNode> Geoms)> embargos, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand($"""
            with i as (select {SqlPoligono("$2")} geom), t as ({SqlTads("$3")})
            select json_build_object('type', 'FeatureCollection', 'features', json_agg(f))::text from (
              select json_build_object('type', 'Feature', 'geometry', st_asgeojson(i.geom, 6)::json,
                     'properties', json_build_object('tipo', 'imovel', 'nome', $1)) f
                from i
              union all
              select json_build_object('type', 'Feature', 'geometry', st_asgeojson(st_intersection(t.geom, st_expand(i.geom, 0.05)), 6)::json,
                     'properties', json_build_object('tipo', 'embargo', 'nome', 'TAD ' || t.tad))
                from i, t) x
            """);
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(geom.ToJsonString());
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, ListaTads(embargos));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    /// <summary>A ficha gerada em <paramref name="em"/> (o consultadoEm que ela traz), mesmo já vencida: é a que está na tela de quem
    /// pede o laudo. Null se a guardada já é outra.</summary>
    public async Task<Ficha?> FichaDe(string cod, string em, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("select ficha::text from carta.ficha where cod_imovel = $1 and ficha->>'consultadoEm' = $2");
        cmd.Parameters.AddWithValue(cod);
        cmd.Parameters.AddWithValue(em);
        return await cmd.ExecuteScalarAsync(ct) is string s ? JsonSerializer.Deserialize<Ficha>(s, Json.Opcoes) : null;
    }

    /// <summary>Mapa guardado com a ficha; null se não há ficha ou se ela saiu sem geometria.</summary>
    public async Task<string?> Mapa(string cod, CancellationToken ct) => (await MapaDaFicha(cod, null, ct)).Mapa;

    /// <summary>Mapa da ficha gerada em <paramref name="em"/> (o consultadoEm que ela traz). Se a ficha guardada já é outra, devolve
    /// OutraFicha, para o painel não mostrar o mapa de uma avaliação ao lado da ficha de outra.</summary>
    public async Task<(string? Mapa, bool OutraFicha)> MapaDaFicha(string cod, string? em, CancellationToken ct)
    {
        await using var cmd = banco.CreateCommand("select mapa, ficha->>'consultadoEm' from carta.ficha where cod_imovel = $1");
        cmd.Parameters.AddWithValue(cod);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (null, false);
        if (em is not null && (r.IsDBNull(1) || r.GetString(1) != em)) return (null, true);
        return (r.IsDBNull(0) ? null : r.GetString(0), false);
    }

    // ---------- utilitários ----------

    static string? Texto(JsonObject o, string k) => o[k] is JsonValue v && v.ToString() is { Length: > 0 } s ? s : null;
    static decimal Arredondar(decimal ha) => Math.Round(ha, 4);
    static readonly System.Globalization.CultureInfo Br = new("pt-BR");
    static bool TemNumero(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<double>(out _);
    /// <summary>O número como veio da fonte: arredondar antes da decisão faria um valor pequeno virar zero.</summary>
    static decimal Numero(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (decimal)d : 0;
}
