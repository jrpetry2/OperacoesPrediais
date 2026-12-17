import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import * as esbuild from "esbuild";

const porta = Number(process.env.PAINEL_PORTA ?? 5179);
const api = process.env.PREDIAL_API ?? "http://localhost:5080";
const rabbit = process.env.PREDIAL_RABBIT ?? "http://localhost:15672";
const autorizacao = "Basic " + Buffer.from("predial:predial").toString("base64");
const nomesDasFilas = [
  "predial.cobranca",
  "predial.cobranca.retry.5s",
  "predial.cobranca.retry.20s",
  "predial.cobranca.retry.60s",
  "predial.cobranca.dlq",
  "predial.auditoria"
];

const raiz = dirname(fileURLToPath(import.meta.url));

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

const servidor = createServer(async (req, res) => {
  try {
    const url = new URL(req.url ?? "/", "http://localhost");
    if (req.method === "GET" && url.pathname === "/") {
      res.writeHead(200, { "content-type": "text/html; charset=utf-8" });
      res.end(readFileSync(join(raiz, "../public/index.html")));
      return;
    }
    if (req.method === "GET" && url.pathname === "/app.js") {
      const script = await javascriptDoCliente();
      res.writeHead(200, { "content-type": "text/javascript; charset=utf-8" });
      res.end(script);
      return;
    }
    if (req.method === "GET" && url.pathname === "/api/painel") {
      const corpo = await montarPainel();
      json(res, 200, corpo);
      return;
    }
    if (url.pathname.startsWith("/api/v1") || url.pathname.startsWith("/api/v2") || url.pathname.startsWith("/health")) {
      await encaminhar(req, res, url.pathname + url.search);
      return;
    }
    res.writeHead(404);
    res.end();
  } catch (erro) {
    json(res, 500, { erro: erro instanceof Error ? erro.message : "falha no painel" });
  }
});

servidor.listen(porta, () => {
  console.log(`Painel em http://localhost:${porta}`);
});

async function javascriptDoCliente(): Promise<string> {
  const resultado = await esbuild.build({
    entryPoints: [join(raiz, "cliente.ts")],
    bundle: true,
    write: false,
    format: "iife",
    target: "es2020",
    platform: "browser"
  });
  return resultado.outputFiles[0].text;
}

async function montarPainel() {
  const [apiParte, filas] = await Promise.all([lerApi(), lerFilas()]);
  return {
    ...apiParte,
    rabbitOk: filas.every(fila => fila.erro === null),
    filas
  };
}

async function lerApi() {
  try {
    const [outboxResposta, cobrancasResposta] = await Promise.all([
      fetch(api + "/api/v1/outbox"),
      fetch(api + "/api/v1/cobrancas")
    ]);
    if (!outboxResposta.ok || !cobrancasResposta.ok) {
      return {
        apiOk: false,
        apiErro: `API respondeu ${outboxResposta.status} / ${cobrancasResposta.status}`,
        outbox: [],
        cobrancas: []
      };
    }
    return {
      apiOk: true,
      apiErro: null as string | null,
      outbox: await outboxResposta.json(),
      cobrancas: await cobrancasResposta.json()
    };
  } catch (erro) {
    return {
      apiOk: false,
      apiErro: erro instanceof Error ? erro.message : "API fora do ar",
      outbox: [],
      cobrancas: []
    };
  }
}

async function lerFilas(): Promise<Fila[]> {
  return Promise.all(nomesDasFilas.map(lerFila));
}

async function lerFila(nome: string): Promise<Fila> {
  const vazia: Fila = {
    nome,
    mensagens: 0,
    prontas: 0,
    naoConfirmadas: 0,
    consumidores: 0,
    publicadas: 0,
    entregues: 0,
    confirmadas: 0,
    erro: null
  };
  try {
    const resposta = await fetch(`${rabbit}/api/queues/%2F/${encodeURIComponent(nome)}`, {
      headers: { Authorization: autorizacao }
    });
    if (!resposta.ok) {
      return { ...vazia, erro: `HTTP ${resposta.status}` };
    }
    const json = await resposta.json() as {
      messages?: number;
      messages_ready?: number;
      messages_unacknowledged?: number;
      consumers?: number;
      message_stats?: { publish?: number; deliver_get?: number; ack?: number };
    };
    return {
      nome,
      mensagens: json.messages ?? 0,
      prontas: json.messages_ready ?? 0,
      naoConfirmadas: json.messages_unacknowledged ?? 0,
      consumidores: json.consumers ?? 0,
      publicadas: json.message_stats?.publish ?? 0,
      entregues: json.message_stats?.deliver_get ?? 0,
      confirmadas: json.message_stats?.ack ?? 0,
      erro: null
    };
  } catch (erro) {
    return { ...vazia, erro: erro instanceof Error ? erro.message : "RabbitMQ fora do ar" };
  }
}

async function encaminhar(req: IncomingMessage, res: ServerResponse, caminho: string) {
  const metodo = req.method ?? "GET";
  const pedacos: Buffer[] = [];
  for await (const pedaco of req) pedacos.push(Buffer.from(pedaco));
  const corpo = Buffer.concat(pedacos);
  const headers: Record<string, string> = {};
  const correlacao = req.headers["x-correlation-id"];
  if (typeof correlacao === "string" && correlacao.length > 0) headers["x-correlation-id"] = correlacao;
  if (corpo.length > 0) headers["content-type"] = "application/json";

  const resposta = await fetch(api + caminho, {
    method: metodo,
    headers,
    body: metodo === "GET" || metodo === "HEAD" || corpo.length === 0 ? undefined : corpo
  });
  const texto = await resposta.text();
  const saida: Record<string, string> = {
    "content-type": resposta.headers.get("content-type") ?? "application/json"
  };
  const consultas = resposta.headers.get("x-query-count");
  const correlacaoResposta = resposta.headers.get("x-correlation-id");
  if (consultas) saida["x-query-count"] = consultas;
  if (correlacaoResposta) saida["x-correlation-id"] = correlacaoResposta;
  res.writeHead(resposta.status, saida);
  res.end(texto);
}

function json(res: ServerResponse, status: number, corpo: unknown) {
  res.writeHead(status, { "content-type": "application/json; charset=utf-8" });
  res.end(JSON.stringify(corpo));
}
