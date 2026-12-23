-- CARta: esquema do cache e do registro de consultas (idempotente). Requer PostGIS.
create extension if not exists postgis;
create schema if not exists carta;

-- imóvel do CAR como veio do WFS público (consulta.car.gov.br), com a geometria em WGS84
create table if not exists carta.imovel (
    cod_imovel   text primary key,
    propriedades jsonb not null,
    geom         geometry(MultiPolygon, 4326),
    area_ha      numeric(14,4),
    buscado_em   timestamptz not null default now()
);
create index if not exists imovel_geom on carta.imovel using gist (geom);

-- embargos do IBAMA que cruzam cada imóvel consultado (um TAD = união das feições que cruzam aquele imóvel), trocados a cada consulta
create table if not exists carta.embargo_imovel (
    cod_imovel   text not null,
    num_tad      text not null,
    atributos    jsonb not null,
    geom         geometry(MultiPolygon, 4326),
    buscado_em   timestamptz not null default now(),
    primary key (cod_imovel, num_tad)
);

-- em desuso desde a tarefa #276 (guardava só por TAD; um imóvel apagava o embargo do outro). Fica até a versão nova estar
-- firme em produção, para a volta à versão anterior continuar funcionando.
create table if not exists carta.embargo_ibama (
    num_tad      text primary key,
    atributos    jsonb not null,
    geom         geometry(MultiPolygon, 4326),
    buscado_em   timestamptz not null default now()
);
create index if not exists embargo_ibama_geom on carta.embargo_ibama using gist (geom);

-- desmatamento anual do PRODES (INPE) já visto, por camada:uuid
create table if not exists carta.prodes (
    chave        text primary key,
    atributos    jsonb not null,
    geom         geometry(MultiPolygon, 4326),
    buscado_em   timestamptz not null default now()
);
create index if not exists prodes_geom on carta.prodes using gist (geom);

-- alertas do DETER (INPE) já vistos, por camada:gid
create table if not exists carta.deter (
    chave        text primary key,
    atributos    jsonb not null,
    geom         geometry(MultiPolygon, 4326),
    buscado_em   timestamptz not null default now()
);
create index if not exists deter_geom on carta.deter using gist (geom);

-- florestas públicas tipo B (CNFP, SFB) já vistas, por "cnfp:fid"
create table if not exists carta.cnfp (
    chave        text primary key,
    atributos    jsonb not null,
    geom         geometry(MultiPolygon, 4326),
    buscado_em   timestamptz not null default now()
);
create index if not exists cnfp_geom on carta.cnfp using gist (geom);

-- ficha pronta (resposta da API), guardada por 24 h
create table if not exists carta.ficha (
    cod_imovel   text primary key,
    ficha        jsonb not null,
    gerada_em    timestamptz not null default now()
);
-- até quando a ficha vale; sem valor (gravada antes desta coluna existir) = refeita na próxima consulta
alter table carta.ficha add column if not exists valida_ate timestamptz;

-- chaves de API: só o hash SHA-256
create table if not exists carta.chave (
    id           serial primary key,
    nome         text not null unique,
    hash         text not null unique,
    finalidade   text not null default 'credito',
    ativa        boolean not null default true,
    criada_em    timestamptz not null default now()
);
-- validade opcional (chave entregue a terceiros, como a dos avaliadores do InovaCAR); sem data = não expira
alter table carta.chave add column if not exists expira_em timestamptz;

-- registro de consultas (LGPD: quem consultou o quê e quando)
create table if not exists carta.consulta (
    id           bigserial primary key,
    chave_id     int references carta.chave(id),
    origem       text not null,             -- 'api' ou 'painel'
    alvo_tipo    text not null,             -- 'car' ou 'documento'
    alvo         text not null,
    status       int not null,
    ip           text,
    quando       timestamptz not null default now()
);
create index if not exists consulta_quando on carta.consulta (quando);

-- Cadastro de Empregadores (MTE, trabalho análogo ao de escravo): carregado por `dotnet run ... -- carregar-mte`, que troca tudo
create table if not exists carta.mte_empregador (
    id                 serial primary key,
    documento          text not null,           -- só dígitos (CPF 11, CNPJ 14)
    nome               text not null,
    estabelecimento    text,
    uf                 text,
    trabalhadores      int,
    decisao_data       date,                    -- decisão administrativa de procedência
    inclusao_data      date,                    -- última inclusão no cadastro
    inclusao_texto     text,                    -- como o MTE publicou (pode ter períodos de reinclusão)
    fonte_atualizacao  date not null,           -- data da versão da lista
    carregado_em       timestamptz not null default now()
);
create index if not exists mte_empregador_documento on carta.mte_empregador (documento);
create index if not exists mte_empregador_raiz on carta.mte_empregador (left(documento, 8)) where length(documento) = 14;

-- bases nacionais baixadas inteiras pelo agendador (`carregar-ibama`, `carregar-cnfp`): a ficha consulta aqui e só vai à fonte
-- se a carga estiver velha. Cada carga troca tudo numa transação (quem consulta durante a carga vê a versão anterior).
create table if not exists carta.carga (
    base          text primary key,           -- 'ibama', 'cnfp'
    registros     int not null,
    versao        date,                       -- data da base pela fonte (IBAMA: última alteração publicada)
    carregado_em  timestamptz not null default now()
);

create table if not exists carta.ibama_base (
    objectid     bigint primary key,
    tad          text not null,               -- num_tad-serie_tad
    documento    text,                        -- cpf_cnpj_embargado (só dígitos)
    atributos    jsonb not null,
    geom         geometry(MultiPolygon, 4326)
);
create index if not exists ibama_base_geom on carta.ibama_base using gist (geom);
create index if not exists ibama_base_documento on carta.ibama_base (documento);

create table if not exists carta.cnfp_base (
    fid          bigint primary key,
    atributos    jsonb not null,
    geom         geometry(MultiPolygon, 4326)
);
create index if not exists cnfp_base_geom on carta.cnfp_base using gist (geom);
