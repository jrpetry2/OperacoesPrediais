type Fila = {
  nome: string;
  mensagens: number;
  prontas: number;
  naoConfirmadas: number;
  consumidores: number;
  publicadas: number;
  entregues: number;
  confirmadas: number;
  erro: string | null;
};

type Outbox = {
  id: string;
  tipo: string;
  correlationId: string;
  criadaEm: string;
  publicadaEm: string | null;
  erro: string | null;
};

type Cobranca = {
  id: string;
  contratoId: string;
  mensagemId: string | null;
  valor: number;
  regra: string;
  criadaEm: string;
};

type Painel = {
  apiOk: boolean;
  apiErro: string | null;
  rabbitOk: boolean;
  filas: Fila[];
  outbox: Outbox[];
  cobrancas: Cobranca[];
};

type Unidade = { id: string; codigo: string; bloco: string };
type Contrato = {
  id: string;
  cliente: string;
  valorMensal: number;
  status: string;
  criadoEm: string;
  unidades: Unidade[];
};

const statusEl = document.querySelector<HTMLElement>("#status")!;
const avisoEl = document.querySelector<HTMLElement>("#aviso")!;
const filasEl = document.querySelector<HTMLElement>("#filas")!;
const outboxEl = document.querySelector<HTMLElement>("#outbox")!;
const cobrancasEl = document.querySelector<HTMLElement>("#cobrancas")!;
const linhaEl = document.querySelector<HTMLOListElement>("#linha")!;
const listaEl = document.querySelector<HTMLElement>("#lista-contratos")!;
const painelContrato = document.querySelector<HTMLElement>("#painel-contrato")!;
const tituloContrato = document.querySelector<HTMLElement>("#titulo-contrato")!;
const detalheContrato = document.querySelector<HTMLElement>("#detalhe-contrato")!;
const selectUnidade = document.querySelector<HTMLSelectElement>("#unidade-chamado")!;
const erroContrato = document.querySelector<HTMLElement>("#erro-contrato")!;
const resultadoVersao = document.querySelector<HTMLElement>("#resultado-versao")!;
const resultadoUnidades = document.querySelector<HTMLElement>("#resultado-unidades")!;
const resultadoLote = document.querySelector<HTMLElement>("#resultado-lote")!;
const resultadoPlano = document.querySelector<HTMLElement>("#resultado-plano")!;
const formContrato = document.querySelector<HTMLFormElement>("#form-contrato")!;
const unidadesForm = document.querySelector<HTMLElement>("#unidades")!;

let anterior: Painel | null = null;
let contratos: Contrato[] = [];
let selecionado: string | null = null;
let rapidoAte = 0;

const rotulos: Record<string, string> = {
  "predial.cobranca": "Cobrança",
  "predial.cobranca.retry.5s": "Retry 5 s",
  "predial.cobranca.retry.20s": "Retry 20 s",
  "predial.cobranca.retry.60s": "Retry 60 s",
  "predial.cobranca.dlq": "DLQ",
  "predial.auditoria": "Auditoria"
};

formContrato.addEventListener("submit", (evento) => {
  evento.preventDefault();
  void criarContrato();
});
document.querySelector("#mais-unidade")!.addEventListener("click", () => adicionarUnidade());
unidadesForm.addEventListener("click", (evento) => {
  const alvo = evento.target as HTMLElement;
  if (!alvo.classList.contains("remover")) return;
  const linha = alvo.closest(".par");
  if (unidadesForm.querySelectorAll(".par").length === 1) return;
  linha?.remove();
});
document.querySelector("#status-inadimplente")!.addEventListener("click", () => void mudarStatus("Inadimplente"));
document.querySelector("#status-ativo")!.addEventListener("click", () => void mudarStatus("Ativo"));
document.querySelector("#versao")!.addEventListener("click", () => void compararVersoes());
document.querySelectorAll<HTMLButtonElement>("[data-modo]").forEach((botao) => {
  botao.addEventListener("click", () => void listarUnidades(botao.dataset.modo!));
});
document.querySelector("#stampede")!.addEventListener("click", () => void stampede());
document.querySelector<HTMLFormElement>("#form-chamado")!.addEventListener("submit", (evento) => {
  evento.preventDefault();
  void abrirChamado();
});
document.querySelector<HTMLFormElement>("#form-lote")!.addEventListener("submit", (evento) => {
  evento.preventDefault();
  void cobrarLote();
});
document.querySelector("#poison")!.addEventListener("click", () => void enviarPoison());
document.querySelector("#plano")!.addEventListener("click", () => void plano());

void ciclo();

async function ciclo() {
  await Promise.all([atualizar(), carregarContratos()]);
  window.setTimeout(() => void ciclo(), Date.now() < rapidoAte ? 400 : 1000);
}

async function atualizar() {
  const resposta = await fetch("/api/painel");
  const painel = await resposta.json() as Painel;
  desenhar(painel);
  if (anterior) observar(anterior, painel);
  anterior = painel;
}

async function carregarContratos() {
  const resposta = await fetch("/api/v1/contratos");
  if (resposta.ok) {
    const lista = await resposta.json() as unknown;
    if (Array.isArray(lista)) {
      contratos = lista as Contrato[];
      if (!selecionado || !contratos.some(item => item.id === selecionado)) {
        selecionado = contratos[0]?.id ?? null;
      }
    }
  }
  desenharLista();
  desenharSelecionado();
  if (contratos.length === 0) {
    const aviso = document.createElement("p");
    aviso.className = "dica";
    aviso.textContent = resposta.ok
      ? "Nenhum contrato ainda."
      : "Pare o debug da API e suba de novo para a lista vir do Postgres.";
    listaEl.append(aviso);
  }
}

function desenhar(painel: Painel) {
  statusEl.textContent = painel.apiOk
    ? "API no ar"
    : `API fora do ar. ${painel.apiErro ?? "Suba o perfil API Postgres."}`;
  statusEl.className = painel.apiOk ? "ok" : "falha";

  const cobranca = painel.filas.find(fila => fila.nome === "predial.cobranca");
  if (!painel.rabbitOk) {
    avisoEl.hidden = false;
    avisoEl.textContent = "RabbitMQ management não respondeu em localhost:15672.";
  } else if (cobranca && cobranca.consumidores === 0) {
    avisoEl.hidden = false;
    avisoEl.textContent = "Nenhum consumidor em predial.cobranca. Suba o worker para a mensagem sair da fila.";
  } else {
    avisoEl.hidden = true;
  }

  filasEl.replaceChildren(...painel.filas.map(cartao));
  outboxEl.replaceChildren(...painel.outbox.map(linhaOutbox));
  cobrancasEl.replaceChildren(...painel.cobrancas.map(linhaCobranca));
}

function desenharLista() {
  listaEl.replaceChildren(...contratos.map((contrato) => {
    const botao = document.createElement("button");
    botao.type = "button";
    botao.className = contrato.id === selecionado ? "contrato escolhido" : "contrato secundario";
    botao.textContent = `${contrato.cliente} · ${contrato.status} · ${moeda(contrato.valorMensal)}`;
    botao.addEventListener("click", () => {
      selecionado = contrato.id;
      resultadoVersao.textContent = "";
      resultadoUnidades.textContent = "";
      resultadoLote.textContent = "";
      desenharLista();
      desenharSelecionado();
    });
    return botao;
  }));
}

function desenharSelecionado() {
  const contrato = contratos.find(item => item.id === selecionado);
  painelContrato.hidden = !contrato;
  if (!contrato) return;
  tituloContrato.textContent = contrato.cliente;
  detalheContrato.textContent = `${contrato.status} · ${moeda(contrato.valorMensal)} · ${curto(contrato.id)}`;
  const atual = selectUnidade.value;
  selectUnidade.replaceChildren(...contrato.unidades.map((unidade) => {
    const opcao = document.createElement("option");
    opcao.value = unidade.id;
    opcao.textContent = `${unidade.codigo} bloco ${unidade.bloco || "—"}`;
    return opcao;
  }));
  if ([...selectUnidade.options].some(opcao => opcao.value === atual)) selectUnidade.value = atual;
}

function adicionarUnidade() {
  const linha = unidadesForm.querySelector(".par")!.cloneNode(true) as HTMLElement;
  linha.querySelectorAll("input").forEach((campo) => { campo.value = ""; });
  unidadesForm.append(linha);
}

async function criarContrato() {
  erroContrato.textContent = "";
  const unidades = [...unidadesForm.querySelectorAll<HTMLElement>(".par")].map((linha) => ({
    codigo: linha.querySelector<HTMLInputElement>("[name=codigo]")!.value,
    bloco: linha.querySelector<HTMLInputElement>("[name=bloco]")!.value
  }));
  const resposta = await chamar("/api/v1/contratos", {
    method: "POST",
    body: JSON.stringify({
      cliente: valorInput("#cliente"),
      valorMensal: Number(valorInput("#valor")),
      unidades
    })
  });
  if (!resposta.ok) {
    erroContrato.textContent = textoErro(resposta.json);
    return;
  }
  const criado = resposta.json as {
    id?: string;
    outboxId?: string;
    cliente?: string;
    valorMensal?: number;
    status?: string;
    unidades?: Unidade[];
  };
  if (criado.id && !contratos.some(item => item.id === criado.id)) {
    contratos.unshift({
      id: criado.id,
      cliente: criado.cliente ?? valorInput("#cliente"),
      valorMensal: criado.valorMensal ?? Number(valorInput("#valor")),
      status: criado.status ?? "Ativo",
      criadoEm: new Date().toISOString(),
      unidades: criado.unidades ?? []
    });
  }
  selecionado = criado.id ?? selecionado;
  passo(`Contrato ${criado.cliente ?? ""} criado. Outbox ${curto(criado.outboxId)}.`);
  rapidoAte = Date.now() + 8000;
  await carregarContratos();
}

async function mudarStatus(status: string) {
  if (!selecionado) return;
  const resposta = await chamar(`/api/v1/contratos/${selecionado}/status`, {
    method: "PATCH",
    body: JSON.stringify({ status })
  });
  if (!resposta.ok) {
    passo(textoErro(resposta.json));
    return;
  }
  const json = resposta.json as { outboxId?: string };
  const atual = contratos.find(item => item.id === selecionado);
  if (atual) atual.status = status;
  passo(`Status ${status}. Outbox contrato.atualizado ${curto(json.outboxId)}. A cobrança não escuta essa chave.`);
  await carregarContratos();
}

async function compararVersoes() {
  if (!selecionado) return;
  const [v1, v2] = await Promise.all([
    chamar(`/api/v1/contratos/${selecionado}`),
    chamar(`/api/v2/contratos/${selecionado}`)
  ]);
  resultadoVersao.textContent = `v1\n${JSON.stringify(v1.json, null, 2)}\n\nv2\n${JSON.stringify(v2.json, null, 2)}`;
}

async function listarUnidades(modo: string) {
  if (!selecionado) return;
  const resposta = await chamar(`/api/v1/contratos/${selecionado}/unidades?modo=${modo}`);
  const consultas = resposta.headers.get("x-query-count");
  resultadoUnidades.textContent = `modo ${modo} · header X-Query-Count ${consultas ?? "—"}\n${JSON.stringify(resposta.json, null, 2)}`;
}

async function stampede() {
  if (!selecionado) return;
  const resposta = await chamar(`/api/v1/lab/stampede?contratoId=${selecionado}`, { method: "POST" });
  resultadoUnidades.textContent = JSON.stringify(resposta.json, null, 2);
  passo("Stampede: vinte leituras ao mesmo tempo. cargasNoBanco 1 significa que o single-flight segurou.");
}

async function abrirChamado() {
  const resposta = await chamar("/api/v1/chamados", {
    method: "POST",
    body: JSON.stringify({
      unidadeId: selectUnidade.value,
      titulo: valorInput("#titulo-chamado")
    })
  });
  if (!resposta.ok) {
    passo(textoErro(resposta.json));
    return;
  }
  passo(`Chamado aberto na unidade ${curto(selectUnidade.value)}.`);
}

async function cobrarLote() {
  if (!selecionado) return;
  const paralelismo = Number(valorInput("#paralelismo"));
  const resposta = await chamar("/api/v1/cobrancas/lotes", {
    method: "POST",
    body: JSON.stringify({ contratoIds: [selecionado], paralelismo })
  });
  resultadoLote.textContent = resposta.ok
    ? JSON.stringify(resposta.json, null, 2)
    : textoErro(resposta.json);
  if (resposta.ok) passo(`Lote com paralelismo ${paralelismo}. A cobrança do lote não passa pela outbox.`);
}

async function enviarPoison() {
  const resposta = await chamar("/api/v1/lab/mensagens-poison", { method: "POST" });
  const json = resposta.json as { outboxId?: string };
  if (!resposta.ok) {
    passo(textoErro(resposta.json));
    return;
  }
  passo(`Poison ${curto(json.outboxId)} gravado. Esperas de 5 s, 20 s e 60 s, depois a DLQ.`);
  rapidoAte = Date.now() + 20000;
}

async function plano() {
  const unidade = selectUnidade.value;
  const caminho = unidade
    ? `/api/v1/lab/plano-chamados-abertos?unidadeId=${unidade}`
    : "/api/v1/lab/plano-chamados-abertos";
  const resposta = await chamar(caminho);
  resultadoPlano.textContent = typeof resposta.json === "object" && resposta.json && "plano" in resposta.json
    ? `${(resposta.json as { indiceParcial?: string }).indiceParcial ?? ""}\n\n${(resposta.json as { plano?: string }).plano ?? ""}`
    : textoErro(resposta.json);
}

async function chamar(caminho: string, init: RequestInit = {}) {
  const headers = new Headers(init.headers);
  if (init.body) headers.set("content-type", "application/json");
  headers.set("x-correlation-id", valorInput("#correlacao") || "painel");
  const resposta = await fetch(caminho, { ...init, headers });
  const texto = await resposta.text();
  let json: unknown = null;
  if (texto) {
    try { json = JSON.parse(texto); } catch { json = { title: texto }; }
  }
  return { ok: resposta.ok, status: resposta.status, json, headers: resposta.headers };
}

function textoErro(json: unknown): string {
  if (!json || typeof json !== "object") return "A API recusou.";
  const corpo = json as { title?: string; errors?: Record<string, string[]> };
  if (corpo.errors) {
    return Object.entries(corpo.errors).map(([campo, msgs]) => `${campo}: ${msgs.join(" ")}`).join(" · ");
  }
  return corpo.title ?? "A API recusou.";
}

function cartao(fila: Fila): HTMLElement {
  const artigo = document.createElement("article");
  artigo.className = fila.prontas > 0 ? "fila cheia" : "fila";
  const titulo = document.createElement("h2");
  titulo.textContent = rotulos[fila.nome] ?? fila.nome;
  const nome = document.createElement("p");
  nome.className = "nome";
  nome.textContent = fila.nome;
  artigo.append(titulo, nome);
  if (fila.erro) {
    const erro = document.createElement("p");
    erro.textContent = fila.erro;
    artigo.append(erro);
    return artigo;
  }
  artigo.append(metrica("Prontas", fila.prontas), metrica("Sem ack", fila.naoConfirmadas), metrica("Consumidores", fila.consumidores), metrica("Acks", fila.confirmadas));
  return artigo;
}

function metrica(rotulo: string, valor: number): HTMLElement {
  const p = document.createElement("p");
  const forte = document.createElement("strong");
  forte.textContent = String(valor);
  p.append(rotulo + " ", forte);
  return p;
}

function linhaOutbox(item: Outbox): HTMLElement {
  const tr = document.createElement("tr");
  tr.append(
    celula(curto(item.id)),
    celula(item.tipo),
    celula(item.publicadaEm ? "publicada" : "aguardando worker"),
    celula(item.correlationId),
    celula(hora(item.criadaEm))
  );
  tr.className = item.publicadaEm ? "feita" : "pendente";
  return tr;
}

function linhaCobranca(item: Cobranca): HTMLElement {
  const tr = document.createElement("tr");
  tr.append(
    celula(curto(item.mensagemId)),
    celula(item.regra),
    celula(moeda(item.valor)),
    celula(hora(item.criadaEm))
  );
  return tr;
}

function celula(texto: string): HTMLElement {
  const td = document.createElement("td");
  td.textContent = texto;
  return td;
}

function observar(antes: Painel, agora: Painel) {
  const publicadasAntes = new Map(antes.outbox.map(item => [item.id, item.publicadaEm]));
  for (const item of agora.outbox) {
    if (!publicadasAntes.has(item.id)) {
      passo(`API gravou ${item.tipo} na outbox ${curto(item.id)}.`);
    } else if (!publicadasAntes.get(item.id) && item.publicadaEm) {
      passo(`Worker publicou ${curto(item.id)} e o broker confirmou.`);
    }
  }

  const cobrancasAntes = new Set(antes.cobrancas.map(item => item.id));
  for (const item of agora.cobrancas) {
    if (!cobrancasAntes.has(item.id)) {
      passo(`Cobrança ${item.regra} de ${curto(item.mensagemId)} gravada. O ack vem depois desse commit.`);
    }
  }

  for (const fila of agora.filas) {
    const previa = antes.filas.find(item => item.nome === fila.nome);
    if (!previa || previa.erro || fila.erro) continue;
    if (fila.confirmadas > previa.confirmadas) {
      passo(`${fila.nome}: ack ${previa.confirmadas} → ${fila.confirmadas}.`);
    }
    if (fila.nome.startsWith("predial.cobranca.retry.") && fila.prontas > previa.prontas) {
      passo(`Mensagem recusada entrou em ${fila.nome}.`);
    }
    if (fila.nome === "predial.cobranca.dlq" && fila.mensagens > previa.mensagens) {
      passo("Terceira morte: a cópia ficou em predial.cobranca.dlq.");
    }
  }
}

function passo(texto: string) {
  const li = document.createElement("li");
  const quando = document.createElement("time");
  quando.textContent = new Date().toLocaleTimeString("pt-BR");
  li.append(quando, document.createTextNode(" " + texto));
  linhaEl.prepend(li);
  while (linhaEl.children.length > 16) linhaEl.lastElementChild?.remove();
}

function valorInput(seletor: string): string {
  return document.querySelector<HTMLInputElement>(seletor)?.value.trim() ?? "";
}

function curto(id: string | null | undefined): string {
  if (!id) return "—";
  return id.slice(0, 8);
}

function hora(iso: string): string {
  return new Date(iso).toLocaleTimeString("pt-BR");
}

function moeda(valor: number): string {
  return valor.toLocaleString("pt-BR", { style: "currency", currency: "BRL" });
}
