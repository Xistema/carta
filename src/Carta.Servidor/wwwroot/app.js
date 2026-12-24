const nomes = { impede: "Impede", conferir: "Conferir", passa: "Passa", sem_dado: "Sem dado" };
const rotulo = { impedido: "IMPEDIDO", conferir: "CONFERIR", apto: "APTO" };
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", '"':"&quot;", "'":"&#39;" }[c]));
const br = (n, d = 2) => n == null ? "—" : Number(n).toLocaleString("pt-BR", { maximumFractionDigits: d });
// sobreposição que conta na ficha não pode aparecer como zero (mesma regra do laudo)
const ha = (n) => n > 0 && n < 0.01 ? "menos de 0,01" : br(n);
const data = s => s ? esc(String(s).slice(0, 10).split("-").reverse().join("/")) : "";

const mapa = L.map("mapa").setView([-14, -52], 4);
L.tileLayer("https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}",
  { maxZoom: 18, attribution: "Imagens © Esri" }).addTo(mapa);
let camada = null;

async function json(url, corpo) {
  const r = await fetch(url, corpo === undefined ? undefined
    : { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(corpo) });
  const resp = await r.json().catch(() => ({}));
  if (!r.ok) throw Object.assign(new Error(resp.erro || `Erro ${r.status}`), { status: r.status });
  return resp;
}

function evidencias(c) {
  if (!c.evidencias) return "";
  return c.evidencias.map(e => {
    if (e.tad) return `<div class="ev">TAD ${esc(e.tad)}${e.autoInfracao ? " · auto " + esc(e.autoInfracao) : ""} · ${data(e.dataEmbargo)}`
      + `${e.sobreposicaoHa != null ? " · " + ha(e.sobreposicaoHa) + " ha no imóvel" : ""}${e.municipio ? " · " + esc(e.municipio) + "/" + esc(e.uf) : ""}</div>`;
    if (e.ano != null || e.data) return `<div class="ev">${e.ano != null ? "PRODES " + esc(e.ano) + " · imagem de " + data(e.dataImagem) : "Alerta de " + data(e.data)}`
      + `${e.classe ? " · " + esc(e.classe) : ""} · ${ha(e.sobreposicaoHa)} ha no imóvel</div>`;
    if (e.codigo && e.categoria) return `<div class="ev">${esc(e.nome)} · ${esc(e.codigo)} · ${esc(e.categoria)}${e.municipio ? " · " + esc(e.municipio) + "/" + esc(e.uf) : ""}`
      + ` · ${ha(e.sobreposicaoHa)} ha no imóvel</div>`;
    return `<div class="ev">${esc(e.nome || JSON.stringify(e))}</div>`;
  }).join("");
}

function linhas(checagens) {
  return checagens.map(c => `<tr><td>${esc(c.titulo)}</td><td class="${esc(c.resultado)}">${esc(nomes[c.resultado] || c.resultado)}</td>`
    + `<td>${esc(c.detalhe)}${evidencias(c)}<div class="fonte">${esc(c.fonte)}${c.dataBase ? " · " + data(c.dataBase) : ""}</div></td></tr>`).join("");
}

function desenharFicha(f, doc) {
  document.getElementById("ficha").innerHTML = `
    <dl>
      <dt>Imóvel</dt><dd class="mono">${esc(f.codImovel)}</dd>
      <dt>Município</dt><dd>${esc(f.municipio)} / ${esc(f.uf)}</dd>
      <dt>Bioma</dt><dd>${esc(f.bioma || "—")}</dd>
      <dt>Área</dt><dd>${br(f.areaHa)} ha · ${f.modulosFiscais === 0 ? "menos de 1" : br(f.modulosFiscais, 0)} módulo(s)</dd>
      <dt>Situação</dt><dd>${esc(f.status)}${f.situacaoAnalise ? " — " + esc(f.situacaoAnalise) : ""}</dd>
    </dl>
    <div class="resultado r-${esc(f.resultado)}"><b>${esc(rotulo[f.resultado] || f.resultado)}</b><div>${esc(f.resumo)}</div></div>
    <table><thead><tr><th>Checagem</th><th>Resultado</th><th>Detalhe e fonte</th></tr></thead>
      <tbody>${linhas(f.checagens)}${doc ? linhas(doc.checagens.map(c => ({ ...c, titulo: c.titulo + " (" + doc.documento + ")" }))) : ""}</tbody></table>
    <div class="acoes"><a href="/p/car/${encodeURIComponent(f.codImovel)}/laudo.pdf?em=${encodeURIComponent(f.consultadoEm)}" target="_blank">Baixar laudo em PDF</a>
      · consultado em ${new Date(f.consultadoEm).toLocaleString("pt-BR")}</div>`;
}

function desenharMapa(gj) {
  if (camada) mapa.removeLayer(camada);
  camada = null;
  if (!gj) return;
  camada = L.geoJSON(gj, {
    style: ft => ft.properties.tipo === "imovel"
      ? { color: "#ffeb3b", weight: 2, fillOpacity: 0.05 }
      : { color: "#e53935", weight: 2, fillColor: "#e53935", fillOpacity: 0.35 },
    onEachFeature: (ft, l) => l.bindTooltip(esc(ft.properties.nome))
  }).addTo(mapa);
  const feicoes = gj.features || [];
  if (!feicoes.length) return;
  const imovel = feicoes.filter(ft => ft.properties.tipo === "imovel");
  mapa.fitBounds(L.geoJSON({ type: "FeatureCollection", features: imovel.length ? imovel : feicoes }).getBounds(), { padding: [20, 20] });
}

// o mapa tem de ser da ficha que está na tela: se ela foi renovada no meio (409), busca a nova uma vez
async function mapaDaFicha(c, ficha, d) {
  const pedir = f => json(`/p/car/${c}/mapa?em=${encodeURIComponent(f.consultadoEm)}`);
  try {
    return await pedir(ficha).catch(async e => {
      if (e.status !== 409) throw e;
      const nova = await json(`/p/car/${c}`);
      desenharFicha(nova, d);
      return pedir(nova);
    });
  } catch {
    document.getElementById("erro").textContent = "Mapa indisponível para este imóvel.";
    return null;
  }
}

async function consultar(cod, doc) {
  const b = document.getElementById("b"), erro = document.getElementById("erro");
  b.disabled = true; erro.textContent = "";
  document.getElementById("ficha").innerHTML = '<p class="vazio">Consultando as bases…</p>';
  desenharMapa(null); // o contorno da consulta anterior não pode ficar ao lado da ficha nova
  try {
    const c = encodeURIComponent(cod.trim());
    const [ficha, d] = await Promise.all([json(`/p/car/${c}`),
      doc.trim() ? json("/p/documento", { documento: doc.trim() }) : Promise.resolve(null)]);
    desenharFicha(ficha, d);
    // sem mapa (imóvel sem geometria na fonte), a ficha continua na tela
    desenharMapa(await mapaDaFicha(c, ficha, d));
    history.replaceState(null, "", `?car=${c}`);  // CPF/CNPJ nunca vai para a URL (histórico, CDN)
  } catch (e) {
    erro.textContent = e.message;
    document.getElementById("ficha").innerHTML = '<p class="vazio">Sem resultado.</p>';
  } finally { b.disabled = false; }
}

document.getElementById("f").addEventListener("submit", ev => {
  ev.preventDefault();
  consultar(document.getElementById("cod").value, document.getElementById("doc").value);
});
const q = new URLSearchParams(location.search);
if (q.get("car")) {
  document.getElementById("cod").value = q.get("car");
  consultar(q.get("car"), "");  // o CPF/CNPJ não é lido da URL
}
