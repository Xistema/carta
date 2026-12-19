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
| Terras da União (glebas federais) | SICAR | conferir |
| Embargos em nome do CPF/CNPJ | IBAMA, PAMGIA | impede |
| Floresta pública não destinada, supressão após 31/07/2019, cadastro de empregadores (MTE) | SFB, INPE, MTE | ainda **sem dado** |

## API

Chave no cabeçalho `X-Api-Key` (guardada só como hash SHA-256 em `carta.chave`).

| Rota | Devolve |
|---|---|
| `GET /v1/car/{cod}?renovar=true` | ficha JSON (cache de 24 h; `renovar` força nova consulta) |
| `GET /v1/car/{cod}/mapa` | GeoJSON do imóvel e dos embargos |
| `GET /v1/car/{cod}/laudo.pdf` | laudo em PDF |
| `GET /v1/documento/{cpfCnpj}` | embargos em nome do documento (CPF mascarado na resposta) |
| `GET /saude` | situação do serviço |

Erros: `400` código ou documento inválido; `401` sem chave; `404` imóvel inexistente na base pública; `503` fonte pública fora do ar.

O painel (`/`) usa as mesmas rotas sob `/p`, sem chave, limitado a 20 consultas por minuto por IP. Toda consulta é registrada em `carta.consulta`.

## Rodar

Requisitos: .NET 10 e PostgreSQL com PostGIS.

```bash
psql -d carta -f db/base.sql
export ConnectionStrings__Carta='Host=...;Database=carta;Username=...;Password=...'
export ASPNETCORE_URLS=http://127.0.0.1:5310
dotnet run --project src/Carta.Api --no-launch-profile
```

Criar uma chave: gere um valor aleatório e grave o SHA-256 em hexadecimal:

```sql
insert into carta.chave (nome, hash, finalidade)
values ('minha-chave', encode(sha256('VALOR'::bytea), 'hex'), 'teste');
```

## Licença

MIT. O PDF usa QuestPDF (licença Community).
