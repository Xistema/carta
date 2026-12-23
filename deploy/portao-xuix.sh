#!/usr/bin/env bash
# Portão XUIX do CARta: acessibilidade e 390 px no PACOTE que vai ser publicado.
# Uso: deploy/portao-xuix.sh <pasta do servidor publicado>   (o publicar.sh chama depois de compilar)
# Sobe o pacote nesta máquina contra o banco de teste (CARTA_BANCO_TESTE ou ~/.config/carta/banco-teste), na porta 5398,
# confere as telas de deploy/telas-xuix.json a 1280 e 390 px e derruba o servidor no fim. A ficha consulta as fontes
# públicas de verdade (SICAR, INPE), por isso a espera é longa.
# O CARta ainda não tem tema XUIX (tema/*.json, xuix.css): a troca é visual e espera o OK do Cleverson (vídeos do InovaCAR).
# Período de adaptação (XUIX §7): --so-avisar mostra tudo e não segura; tirar quando o portão passar limpo.
set -euo pipefail
raiz="$(cd "$(dirname "$0")/.." && pwd)"
pacote="${1:?informe a pasta do servidor publicado}"
XUIX="${XUIX_REPO:-$HOME/src/xuix}"
PY="${PORTAO_PY:-$HOME/.venv-pw/bin/python}"
DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
BASE="http://127.0.0.1:5398"

[ -f "$XUIX/portao/portao.py" ] || { echo "portão XUIX: sem o repositório xuix em $XUIX" >&2; exit 2; }
if [ -z "${CARTA_BANCO_TESTE:-}" ]; then
  [ -r "$HOME/.config/carta/banco-teste" ] || { echo "portão XUIX: sem CARTA_BANCO_TESTE nem ~/.config/carta/banco-teste" >&2; exit 2; }
  CARTA_BANCO_TESTE="$(cat "$HOME/.config/carta/banco-teste")"
fi
if curl -s -o /dev/null "$BASE/"; then echo "portão XUIX: a porta 5398 já está em uso" >&2; exit 2; fi

tmp=$(mktemp -d); servidor=""
limpar() { [ -n "$servidor" ] && kill "$servidor" 2>/dev/null; rm -rf "$tmp"; }
trap limpar EXIT
( cd "$pacote" && ASPNETCORE_ENVIRONMENT=Production ASPNETCORE_URLS="$BASE" ConnectionStrings__Carta="$CARTA_BANCO_TESTE" \
    exec "$DOTNET" "$pacote/Carta.Servidor.dll" >"$tmp/servidor.log" 2>&1 ) &
servidor=$!
for _ in $(seq 1 60); do curl -sf -o /dev/null "$BASE/saude" && break; sleep 1; done
curl -sf -o /dev/null "$BASE/saude" || { echo "portão XUIX: o pacote não subiu; fim do log:" >&2; tail -20 "$tmp/servidor.log" >&2; exit 2; }

( cd "$tmp" && "$PY" -I "$XUIX/portao/portao.py" "$raiz/deploy/telas-xuix.json" --base "$BASE" --saida "$tmp/telas" --so-avisar )
