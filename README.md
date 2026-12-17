# Operações prediais

Laboratório para depurar os conceitos da vaga de Especialista de Sistemas: API .NET 8, transação com outbox, EF Core, N+1, índice parcial, paralelismo, Strategy/Decorator, RabbitMQ (confirm, prefetch, retry, dead-letter, inbox), Redis, log com correlation id e trace.

Kong fica de fora. O painel em Node.js e TypeScript só observa a API e as filas.

## Subir

O banco é o Postgres. O daemon do Docker precisa estar ligado.

```powershell
docker compose up -d
```

Depois depure **API Postgres + Worker**. O Swagger abre em http://localhost:5080/swagger. O arquivo `exercicios.http` repete as mesmas chamadas. Management do RabbitMQ: http://localhost:15672 (`predial` / `predial`).

O painel que mostra outbox, ack e DLQ sobe em outro terminal:

```powershell
cd painel
npm install
npm run dev
```

Abra http://localhost:5179. Ele chama a API em `localhost:5080` e o management em `localhost:15672`.

A primeira subida grava o condomínio de demonstração:

- contrato `11111111-1111-1111-1111-111111111111`
- unidade `22222222-2222-2222-2222-222222222222` (1500 chamados abertos)

Pare o worker, crie um contrato e olhe `GET /api/v1/outbox`: `publicadaEm` fica nulo. Religue o worker e a linha é publicada. Pare só o RabbitMQ e o worker registra a falha sem desfazer o contrato. Essa é a história do outbox.

## Onde colocar o breakpoint

| Conceito | Método | Como disparar |
| --- | --- | --- |
| Correlation id | `CorrelationIdMiddleware.Invoke` | Qualquer request. Veja o header `X-Correlation-Id` e o campo no log. |
| Validação | `Endpoints.Validar` | `POST /api/v1/contratos` sem cliente. |
| Transação + outbox | `CriarContratoService.Executar` | `POST /api/v1/contratos`. Os dois `SaveChanges` estão na mesma transação. |
| Strategy e decorator | `SeletorDeRegra.Escolher` e `RegraCobrancaComRastreio.Calcular` | `PATCH .../status` para `Inadimplente` e depois o lote ou um `contrato.criado`. |
| Paralelismo | `ProcessarLoteDeCobranca.Executar` | `POST /api/v1/cobrancas/lotes`. Cada item abre um escopo porque `DbContext` não é thread-safe. O atraso de 150 ms só existe para a concorrência aparecer. |
| N+1 | `ConsultaUnidades.NPlus1` | `GET .../unidades?modo=nplus1`. Compare `consultasAoBanco` com `modo=projecao`. |
| Cache e stampede | `ConsultaUnidades.ComCache` e `VooUnico.Executar` | `modo=cache` e `POST /api/v1/lab/stampede`. `cargasNoBanco` deve ser 1. |
| Invalidação | `Endpoints.AlterarStatus` | O PATCH apaga a chave `unidades:{id}` antes da próxima leitura. |
| Índice parcial | `Endpoints.PlanoChamados` | `GET /api/v1/lab/plano-chamados-abertos`. O plano é `EXPLAIN (ANALYZE, BUFFERS)`. |
| Publicação com confirm | `PublicadorRabbit.Publicar` | Worker ligado, crie um contrato. |
| Retry e DLQ | `ServicoDoWorker.TratarCobranca` | `POST /api/v1/lab/mensagens-poison`. As esperas são 5 s, 20 s e 60 s. Na quarta entrega a mensagem vai para `predial.cobranca.dlq`. |
| Inbox | `ProcessadorDeEvento.Processar` | A mesma mensagem entregue de novo não gera outra cobrança. |
| Trace | `Rastreio.Injetar` e o `StartActivity` do consumidor | O header `traceparent` liga a publicação ao consumo. Para despejar o trace no console, ligue `Observabilidade:Console`. |

## Topologia

Exchange `predial.events` (topic).

- `contrato.criado` e `cobranca.solicitada` entram em `predial.cobranca` e em `predial.auditoria`.
- `contrato.atualizado` entra só na auditoria (`contrato.*`). A cobrança não escuta essa chave.
- A recusa publica a mensagem em `predial.cobranca.retry.5s`, depois `.20s`, depois `.60s`, e confirma a original. Cada fila devolve em `cobranca.retry` quando o TTL acaba.
- O header `x-retry-count` conta as tentativas. Na quarta entrega, o worker publica em `predial.dlx` e confirma a original.

Prefetch do consumidor: 5. O canal do RabbitMQ não é thread-safe; ack e nack passam por um lock.

## Imagem

Na raiz do repositório:

```powershell
docker build -f src/OperacoesPrediais.Api/Dockerfile -t predial-api .
docker build -f src/OperacoesPrediais.Worker/Dockerfile -t predial-worker .
```

Para depurar, rode a infraestrutura no Compose e o processo na IDE. Breakpoint dentro do container não é o caminho deste laboratório.

O pipeline está em `.github/workflows/operacoes-prediais.yml`, na raiz do repositório. Ele sobe um Postgres e roda `dotnet test`. Os testes criam um banco próprio e não sobem RabbitMQ.

## Como contar em 15 minutos

A API grava o contrato e o evento na mesma transação. Se o broker cair, a cobrança espera na outbox. O worker publica com confirm, e o consumidor só confirma depois de gravar a inbox. Mensagem duplicada não cobra de novo. Mensagem que falha três vezes estaciona na DLQ, com esperas de 5, 20 e 60 segundos. A listagem de unidades tem uma versão ingênua (uma query por unidade) e uma projeção. O índice parcial existe para chamado aberto. O cache segura a leitura, o single-flight segura a stampede neste processo, e a troca de status apaga a chave.
