# CARta

Consulta dos impedimentos socioambientais do crédito rural (Manual de Crédito Rural, Capítulo 2, Seção 9) a partir do código do imóvel no CAR. Devolve uma ficha (`apto`, `conferir` ou `impedido`), o mapa do imóvel com as sobreposições e um laudo em PDF. Usa somente dados públicos.

Protótipo. O resultado **não substitui** a análise da instituição financeira nem as certidões oficiais.

## O que é checado

| Checagem | Fonte | Efeito |
|---|---|---|
| Situação da inscrição no CAR | SICAR, WFS público (`consulta_publica:iru`) | cancelado/suspenso impede; pendente pede conferência |
| Área embargada pelo IBAMA (interseção geométrica) | IBAMA, PAMGIA (`adm_embargos_ibama_a`) | impede |
| Terra indígena | SICAR (sobreposição informada) | impede |
| Unidade de conservação | SICAR | conferir |
| Território quilombola | SICAR | impede |
| Terras da União (glebas federais) | SICAR (número informado; a camada `glebas_publicas_federais` vem vazia no WFS público e não dá para recalcular) | conferir; se o SICAR informar mais que a área do imóvel, a ficha diz que é o imóvel inteiro |
| Embargos em nome do CPF/CNPJ | IBAMA, PAMGIA | impede |
| Desmatamento anual (interseção geométrica, com ano e hectares sobrepostos) | INPE, PRODES (TerraBrasilis, WFS `geoserver/ows`; `yearly_deforestation` de cada bioma) | conferir ("a conferir no MCR 2-9"; não decide vedação) |
| Alertas de desmatamento (data, classe e hectares sobrepostos) | INPE, DETER (TerraBrasilis; `deter-amz:deter_amz` e `deter-cerrado-nb:deter_cerrado`) | conferir; só Amazônia e Cerrado, nos outros biomas **sem dado** |
| Cadastro de empregadores (trabalho análogo ao de escravo, "lista suja") | MTE, lista oficial em gov.br carregada em `carta.mte_empregador` | impede se o CPF/CNPJ consta (CNPJ também pela raiz, com aviso); passa citando a versão da lista; sem dado se a lista não foi carregada ou se a consulta é só pelo CAR (a base do CAR não informa o titular) |
| Floresta pública não destinada (tipo B) | SFB, Cadastro Nacional de Florestas Públicas (ArcGIS `mapas.florestal.gov.br`, item "CNFP Atualização 2024 Retificado", camada com `tipo = 'TIPO B'`, ou seja `protecao = 'SEM DESTINACAO'`) | conferir ("a conferir no MCR 2-9", com nome, código, categoria e hectares sobrepostos); sem cruzamento passa; base fora do ar = conferir. Floresta tipo A (já destinada) não entra |

CNFP: as florestas tipo B ficam numa cópia local (`carta.cnfp_base`), recarregada toda semana (domingo, `deploy/carta-cnfp.timer`) e válida por 15 dias. Sem cópia válida, a consulta manda o polígono do imóvel ao ArcGIS do SFB (no máximo 500 florestas por consulta; se passar, a ficha avisa). A interseção exata é feita no PostGIS e o total sobreposto é a área da união (as florestas do cadastro podem se sobrepor entre si). A edição do cadastro (2024, retificada em 17/07/2025) vem no nome da fonte; a data da ficha é a da cópia ou, na consulta direta, a do dia. Há edições mais novas (2025 e 2025_2) só como shapefile para baixar, ainda não ligadas.

Checagem que não pôde ser feita (INPE, SFB ou IBAMA fora do ar, ou bioma não informado ou desconhecido) sai "conferir", e o imóvel nunca fica "apto" por falta dela. O mesmo vale quando o CAR aponta embargo e nenhum da base do IBAMA cruza o imóvel.

O IBAMA publica parte dos embargos sem contorno, e esses não têm como ser cruzados com o imóvel. Quando a checagem de embargo passa, ela continua "passa", mas o resumo da ficha (tela, API e laudo) avisa disso e manda conferir também pelo CPF ou CNPJ do produtor. O aviso só não sai se todos os embargos da base local tiverem contorno.

PRODES e DETER: a camada vem do bioma informado pelo SICAR; busca por caixa (BBOX) do imóvel, no máximo 2000 feições por consulta (se passar, a ficha avisa), e a interseção exata é feita no PostGIS. Sem cruzamento = passa; base do INPE fora do ar = conferir. A ficha lista as 50 ocorrências mais recentes.

Data de cada checagem ("consulta em" no laudo): o dia em que a fonte foi consultada; nas bases guardadas no PostGIS, o dia em que a cópia foi baixada. A data de cada embargo, imagem do PRODES ou alerta do DETER vai nas evidências. O laudo sai com `Cache-Control: no-store` (o Cloudflare guarda `.pdf` por padrão).

## API

Chave no cabeçalho `X-Api-Key` (guardada só como hash SHA-256 em `carta.chave`).

| Rota | Devolve |
|---|---|
| `GET /v1/car/{cod}?renovar=true` | ficha JSON (cache de 24 h; `renovar` força nova consulta; ficha com fonte fora do ar vale só 5 minutos) |
| `GET /v1/car/{cod}/mapa?em={consultadoEm}` | GeoJSON do imóvel e dos embargos (`em` é opcional: com ele, `409` se a ficha guardada já é outra) |
| `GET /v1/car/{cod}/laudo.pdf?em={consultadoEm}` | laudo em PDF (`em` é opcional: com ele, `409` se a ficha guardada já é outra; sem ele, vencida a ficha, o laudo sai de uma nova consulta) |
| `POST /v1/documento` (corpo `{"documento":"..."}`; o `GET /v1/documento/{cpfCnpj}` segue por compatibilidade) | embargos do IBAMA e Cadastro de Empregadores do MTE em nome do documento (CPF mascarado na resposta) |
| `GET /saude` | situação do serviço |

Erros: `400` código ou documento inválido; `401` sem chave; `404` imóvel inexistente na base pública; `503` fonte pública fora do ar.

O painel (`/`) usa as mesmas rotas sob `/p`, sem chave, limitado a 20 consultas por minuto por IP. A ficha do painel não traz o nome do embargado (`embargado`, nas evidências do embargo do IBAMA), que só sai na API com chave. Toda consulta é registrada em `carta.consulta`.

## Rodar

Requisitos: .NET 10 e PostgreSQL com PostGIS.

```bash
psql -d carta -f db/base.sql
export ConnectionStrings__Carta='Host=...;Database=carta;Username=...;Password=...'
export ASPNETCORE_URLS=http://127.0.0.1:5310
dotnet run --project src/Carta.Servidor --no-launch-profile
```

Cadastro de empregadores do MTE (carga inicial e a cada atualização da lista, que o MTE publica algumas vezes por ano; sem a carga a checagem sai "sem dado"). Baixa o `.csv` e o `.txt` (só para a data da versão) de gov.br, não precisa de `pdftotext`, e troca o conteúdo de `carta.mte_empregador` numa transação:

```bash
dotnet run --project src/Carta.Servidor --no-launch-profile -- carregar-mte
```

Bases nacionais guardadas no PostGIS (a ficha consulta a cópia local e só vai à fonte se a carga tiver vencido: IBAMA 3 dias, CNFP 15 dias). Cada comando baixa a camada inteira em páginas do ArcGIS e troca o conteúdo numa transação; se vierem menos registros que o total anunciado, contornos de menos (mínimo de 80% no IBAMA e 100% no CNFP) ou uma queda de mais de 1 ponto percentual na parte com contorno, aborta e mantém a carga anterior:

```bash
dotnet run --project src/Carta.Servidor --no-launch-profile -- carregar-ibama   # embargos do IBAMA (PAMGIA), ~92 mil áreas; diário
dotnet run --project src/Carta.Servidor --no-launch-profile -- carregar-cnfp    # florestas públicas tipo B (SFB), ~3 mil; semanal
```

CAR, PRODES e DETER continuam sob demanda (por imóvel, com cache): as bases nacionais são grandes demais para a cópia inteira no MVP.

Criar uma chave: gere um valor aleatório e grave o SHA-256 em hexadecimal:

```sql
insert into carta.chave (nome, hash, finalidade)
values ('minha-chave', encode(sha256('VALOR'::bytea), 'hex'), 'teste');
-- chave para terceiros: com validade
-- update carta.chave set expira_em = '2027-06-30 23:59-03' where nome = 'minha-chave';
```

## Licença

O código do CARta é MIT. O laudo em PDF usa a biblioteca QuestPDF, que tem licença própria, e aqui é usada na licença Community.

**Órgão público que for instalar o CARta:** a licença Community do QuestPDF não vale para órgãos e entidades públicas (exceto instituições de ensino) nem para empresas de capital aberto, seja qual for a receita (`LICENSE.md` do pacote 2026.9.2). O órgão precisa de uma licença paga do QuestPDF em seu nome ou trocar a biblioteca do laudo, que está só em `src/Carta.Servidor/Laudo.cs`. A ficha, o mapa e a API não dependem dela.
