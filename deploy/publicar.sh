#!/usr/bin/env bash
# Publica o CARta no CT do servidor (atalho ssh "carta", root): testes, revisão do Neon, portão XUIX (só avisa), backup do
# banco no próprio CT, troca de /opt/carta/atual (a versão de antes fica em /opt/carta/anterior), unidades systemd do
# repositório (deploy/*.service, *.timer), reinício e teste de saúde; sem resposta, volta sozinho à anterior.
# Configuração e segredos: /etc/carta/servidor.env (só no CT; nunca no Git).
# Uso: deploy/publicar.sh [--ensaio] [BASE]
#   BASE = commit em produção (padrão: o gravado em /opt/carta/atual/VERSAO; na primeira publicação neste formato, informe-o)
#   --ensaio = faz tudo o que é local (testes, Neon, compilação, portão) e só CONFERE o CT, sem backup, cópia nem reinício.
# O esquema (db/base.sql) NÃO é aplicado sozinho: se mudou desde BASE, aplique-o à mão e rode com CARTA_SQL_CONFERIDO=1.
# Na 1ª publicação neste formato, /opt/carta/anterior guarda os binários antigos (Carta.Api.dll): a volta automática
# dela funciona, mas a "anterior" só serve para uma volta manual a partir da 2ª publicação.
# Produção só com OK do Cleverson.
set -euo pipefail
umask 022
raiz="$(cd "$(dirname "$0")/.." && pwd)"
CT="${CARTA_CT:-carta}"
PORTA="${CARTA_PORTA:-5310}"
DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
NEON="${NEON:-$HOME/bin/revisar-neon}"   # local único da revisão (padrão de 22/12)
cd "$raiz"

ensaio=0
[ "${1:-}" = "--ensaio" ] && { ensaio=1; shift; }

[ -z "$(git status --porcelain)" ] || { echo "há mudanças sem commit; publique só o que está no Git" >&2; exit 1; }
alvo=$(git rev-parse HEAD)
base="${1:-$(ssh -o ConnectTimeout=10 "$CT" cat /opt/carta/atual/VERSAO 2>/dev/null || true)}"
[ -n "$base" ] || { echo "sem /opt/carta/atual/VERSAO no CT (primeira publicação neste formato?): deploy/publicar.sh [--ensaio] <BASE>" >&2; exit 1; }
git cat-file -e "$base^{commit}" || { echo "commit base $base não existe aqui (git fetch?)" >&2; exit 1; }
echo "publicando ${base:0:7}..${alvo:0:7}$([ $ensaio = 1 ] && echo ' (ENSAIO: nada muda no CT)')"

if [ -n "$(git diff --name-only "$base" "$alvo" -- db/)" ] && [ "${CARTA_SQL_CONFERIDO:-}" != 1 ]; then
  echo "o esquema (db/) mudou desde ${base:0:7}: aplique-o no CT e rode com CARTA_SQL_CONFERIDO=1" >&2
  [ $ensaio = 1 ] || exit 1
fi

# 0. conferência do CT (só leitura)
falta=$(ssh -o ConnectTimeout=10 "$CT" "
  [ -r /etc/carta/servidor.env ] || echo '/etc/carta/servidor.env'
  id carta >/dev/null 2>&1 || echo 'usuário carta'
  command -v dotnet >/dev/null || echo 'dotnet'
  for u in carta-ibama carta-cnfp carta-mte; do [ \"\$(systemctl is-active \$u 2>/dev/null)\" = activating ] && echo \"carga \$u rodando agora (espere terminar)\"; done
  true
" 2>&1) || falta="sem acesso ao CT $CT: $falta"
if [ -n "$(tr -d '[:space:]' <<<"$falta")" ]; then
  echo "CT não está pronto:" >&2
  sed '/^$/d; s/^/  falta: /' <<<"$falta" >&2
  [ $ensaio = 1 ] || exit 1
fi

# 1. testes (rotas e segurança contra o carta_test do pg-dev: sem banco de teste não publica) — com ~/bin/trava-banco (regra 23/12: um teste por vez no carta_test)
if [[ -z "${CARTA_BANCO_TESTE:-}" && -r "$HOME/.config/carta/banco-teste" ]]; then
  CARTA_BANCO_TESTE="$(cat "$HOME/.config/carta/banco-teste")"; export CARTA_BANCO_TESTE
fi
[ -n "${CARTA_BANCO_TESTE:-}" ] || { echo "sem CARTA_BANCO_TESTE: os testes de rotas e de segurança não rodariam; não publica" >&2; exit 1; }
"$DOTNET" build "$raiz/Carta.slnx" --nologo -v q
"$HOME/bin/trava-banco" carta_test "$DOTNET" test "$raiz/Carta.slnx" --no-build --nologo -v q

# 2. revisão do Neon (máx. 2 rodadas por publicação). Crítico segura; "fora do formato" = sem revisão = não publica
rc=0; saida_neon=$("$NEON" --repo "$raiz" "$base" "$alvo") || rc=$?
echo "$saida_neon"
case $rc in
  0) ;;
  1) echo "Neon achou problema crítico: não publica" >&2; exit 1 ;;
  *) echo "Neon sem revisão (código $rc: vazia, fora do formato ou indisponível): não publica" >&2; exit 1 ;;
esac

# 3. compila e monta o pacote (servidor + unidades systemd)
rel=$(date +%Y%m%d_%H%M%S)
saida="${TMPDIR:-/tmp}/carta-publicar-$rel"
"$DOTNET" publish "$raiz/src/Carta.Servidor" -c Release -r linux-x64 --self-contained false -o "$saida/servidor" --nologo -v q
rm -f "$saida"/servidor/web.config "$saida"/servidor/appsettings.Development.json
echo "$alvo" > "$saida/servidor/VERSAO"
# JS/CSS com a versão no endereço: o Cloudflare guarda arquivo estático por 4 h (padrão de publicação)
sed -i -E "s#(href|src)=\"/(app\.(css|js))\"#\1=\"/\2?v=${alvo:0:7}\"#" "$saida/servidor/wwwroot/index.html"
grep -q "app.js?v=${alvo:0:7}" "$saida/servidor/wwwroot/index.html" || { echo "não marcou a versão no index.html" >&2; exit 1; }
mkdir -p "$saida/unidades" && cp "$raiz"/deploy/*.service "$raiz"/deploy/*.timer "$saida/unidades/"

# 4. portão XUIX (período de adaptação: só avisa)
"$raiz/deploy/portao-xuix.sh" "$saida/servidor" || echo "portão XUIX não rodou (código $?): siga só se for falha do ambiente" >&2

if [ $ensaio = 1 ]; then
  echo "ENSAIO concluído: testes e Neon ok, pacote em $saida ($(du -sh "$saida" | cut -f1)). Nada mudou no CT."
  exit 0
fi

# 5. backup, troca, unidades e saúde (volta à anterior se não responder)
rsync -a --chmod=D755,F644 "$saida/" "$CT:/root/carta-$rel/"
ssh "$CT" "rel=$rel alvo=${alvo:0:7} porta=$PORTA bash -s" <<'REMOTO'
set -e
pacote=/root/carta-$rel; guarda=/root/carta-antes-$rel
mkdir -p $guarda/unidades /var/backups/carta
cp -a /etc/systemd/system/carta*.service /etc/systemd/system/carta*.timer $guarda/unidades/

# backup do banco (sem as bases nacionais nem o registro das cargas: restaurado sozinho, ele daria por vigente uma base vazia) e só os 10 últimos
runuser -u postgres -- pg_dump -Fc --exclude-table-data=carta.ibama_base --exclude-table-data=carta.cnfp_base --exclude-table-data=carta.carga carta \
  > /var/backups/carta/carta-$rel.dump
ls -1t /var/backups/carta/carta-*.dump | tail -n +11 | xargs -r rm -f

# formato antigo (binários soltos em /opt/carta): guarda a pasta inteira para a volta
plano=0
if [ -f /opt/carta/Carta.Api.dll ]; then
  plano=1; mv /opt/carta /opt/carta-plano-$rel; mkdir -p /opt/carta/anterior
  cp -a /opt/carta-plano-$rel/. /opt/carta/anterior/
else
  mkdir -p /opt/carta/atual /opt/carta/anterior
  rsync -a --delete /opt/carta/atual/ /opt/carta/anterior/
fi
mkdir -p /opt/carta/atual
rsync -a --delete $pacote/servidor/ /opt/carta/atual/ && chown -R root:root /opt/carta/atual
install -m 644 $pacote/unidades/* /etc/systemd/system/
systemctl daemon-reload

saude() {
  for i in $(seq 1 40); do curl -sf -o /dev/null "http://127.0.0.1:$porta/saude" && break; sleep 1; done
  curl -sf -o /dev/null "http://127.0.0.1:$porta/saude" && curl -sf "http://127.0.0.1:$porta/" | grep -q 'app.js'
}
systemctl restart carta
if ! saude; then
  echo 'o servidor não respondeu; voltando à versão anterior' >&2
  cp -a $guarda/unidades/. /etc/systemd/system/
  if [ $plano = 1 ]; then rm -rf /opt/carta && mv /opt/carta-plano-$rel /opt/carta
  else rsync -a --delete /opt/carta/anterior/ /opt/carta/atual/; fi
  systemctl daemon-reload && systemctl restart carta
  exit 1
fi
for t in carta-ibama carta-cnfp carta-mte; do systemctl enable -q --now $t.timer; done
rm -rf $pacote
[ $plano = 1 ] && rm -rf /opt/carta-plano-$rel
echo "publicado: $rel $alvo"
REMOTO
rm -rf "$saida"
