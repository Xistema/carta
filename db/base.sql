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

-- embargos do IBAMA (PAMGIA) já vistos, por número do TAD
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

-- ficha pronta (resposta da API), guardada por 24 h
create table if not exists carta.ficha (
    cod_imovel   text primary key,
    ficha        jsonb not null,
    gerada_em    timestamptz not null default now()
);

-- chaves de API: só o hash SHA-256
create table if not exists carta.chave (
    id           serial primary key,
    nome         text not null unique,
    hash         text not null unique,
    finalidade   text not null default 'credito',
    ativa        boolean not null default true,
    criada_em    timestamptz not null default now()
);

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
