using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OperacoesPrediais.Worker;

public sealed class ServicoDoWorker(
    IServiceScopeFactory scopes,
    PublicadorRabbit publicador,
    OpcoesRabbit opcoes,
    ILogger<ServicoDoWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RodarAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Worker sem broker ou com falha de canal. Nova tentativa em 5s.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task RodarAsync(CancellationToken stoppingToken)
    {
        var fabrica = new ConnectionFactory
        {
            HostName = opcoes.Host,
            UserName = opcoes.User,
            Password = opcoes.Password,
            DispatchConsumersAsync = true,
            ClientProvidedName = "operacoes-prediais-worker"
        };

        using var conexao = fabrica.CreateConnection();
        TopologiaRabbit.ApagarRetryAntigo(conexao);
        using var canalCobranca = conexao.CreateModel();
        using var canalAuditoria = conexao.CreateModel();
        TopologiaRabbit.Declarar(canalCobranca);
        canalCobranca.BasicQos(0, (ushort)Math.Clamp(opcoes.Prefetch, 1, 50), global: false);
        canalAuditoria.BasicQos(0, (ushort)Math.Clamp(opcoes.Prefetch, 1, 50), global: false);

        var travaCobranca = new object();
        var travaAuditoria = new object();
        var cobranca = new AsyncEventingBasicConsumer(canalCobranca);
        cobranca.Received += (_, entrega) => TratarCobranca(canalCobranca, travaCobranca, entrega, stoppingToken);
        canalCobranca.BasicConsume(TopologiaRabbit.FilaCobranca, autoAck: false, cobranca);

        var auditoria = new AsyncEventingBasicConsumer(canalAuditoria);
        auditoria.Received += (_, entrega) =>
        {
            logger.LogInformation(
                "Auditoria recebeu {Tipo} mensagem {MensagemId}",
                entrega.BasicProperties.Type,
                entrega.BasicProperties.MessageId);
            lock (travaAuditoria)
                canalAuditoria.BasicAck(entrega.DeliveryTag, multiple: false);
            return Task.CompletedTask;
        };
        canalAuditoria.BasicConsume(TopologiaRabbit.FilaAuditoria, autoAck: false, auditoria);

        logger.LogInformation(
            "Consumindo {Fila} com prefetch {Prefetch}. Retry em 5s, 20s e 60s. DLQ na quarta entrega.",
            TopologiaRabbit.FilaCobranca,
            opcoes.Prefetch);

        while (!stoppingToken.IsCancellationRequested && conexao.IsOpen)
        {
            await DespacharOutbox(stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private async Task DespacharOutbox(CancellationToken ct)
    {
        using var escopo = scopes.CreateScope();
        var db = escopo.ServiceProvider.GetRequiredService<PredialDb>();
        var pendentes = await db.Outbox
            .Where(o => o.PublicadaEm == null)
            .OrderBy(o => o.CriadaEm)
            .Take(20)
            .ToListAsync(ct);

        foreach (var item in pendentes)
        {
            var evento = EventoJson.Ler(item.Payload);
            if (evento is null)
            {
                item.Erro = "Payload inválido.";
                item.PublicadaEm = DateTime.UtcNow;
                continue;
            }

            try
            {
                publicador.Publicar(evento);
                item.PublicadaEm = DateTime.UtcNow;
                item.Erro = null;
            }
            catch (Exception ex)
            {
                item.Erro = ex.Message;
                logger.LogWarning(ex, "Outbox {OutboxId} continua pendente. O commit da API não foi desfeito.", item.Id);
                break;
            }
        }

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);
    }

    private async Task TratarCobranca(IModel canal, object trava, BasicDeliverEventArgs entrega, CancellationToken ct)
    {
        try
        {
            var json = Encoding.UTF8.GetString(entrega.Body.Span);
            var evento = EventoJson.Ler(json);
            if (evento is null)
            {
                Ack(canal, trava, entrega.DeliveryTag);
                return;
            }

            var tentativas = Rastreio.Tentativas(entrega.BasicProperties);
            var pai = Rastreio.Extrair(entrega.BasicProperties);
            using var activity = Rastreio.Fonte.StartActivity(
                "consumir " + evento.Tipo,
                ActivityKind.Consumer,
                pai);
            activity?.SetTag("messaging.system", "rabbitmq");
            activity?.SetTag("messaging.message.id", evento.MensagemId);
            activity?.SetTag("correlation.id", evento.CorrelationId);

            using var escopoLog = Serilog.Context.LogContext.PushProperty("CorrelationId", evento.CorrelationId);
            using var escopo = scopes.CreateScope();
            var processador = escopo.ServiceProvider.GetRequiredService<ProcessadorDeEvento>();
            var resultado = await processador.Processar(evento, tentativas, ct);

            switch (resultado)
            {
                case ResultadoConsumo.Reencaminhar:
                    var fila = TopologiaRabbit.FilaDaTentativa(tentativas);
                    logger.LogInformation(
                        "Mensagem {MensagemId} recusada. Tentativa {Tentativa}. Espera {Segundos}s.",
                        evento.MensagemId,
                        tentativas + 1,
                        TopologiaRabbit.EsperaSegundos(fila));
                    publicador.AgendarRetry(entrega.Body, entrega.BasicProperties, fila, tentativas + 1);
                    Ack(canal, trava, entrega.DeliveryTag);
                    break;
                case ResultadoConsumo.Estacionar:
                    logger.LogWarning(
                        "Mensagem {MensagemId} esgotou as tentativas. Breakpoint natural da DLQ.",
                        evento.MensagemId);
                    publicador.Estacionar(entrega.Body, entrega.BasicProperties);
                    Ack(canal, trava, entrega.DeliveryTag);
                    break;
                case ResultadoConsumo.Duplicada:
                    logger.LogInformation("Mensagem {MensagemId} já estava na inbox.", evento.MensagemId);
                    Ack(canal, trava, entrega.DeliveryTag);
                    break;
                default:
                    logger.LogInformation("Mensagem {MensagemId} processada.", evento.MensagemId);
                    Ack(canal, trava, entrega.DeliveryTag);
                    break;
            }
        }
        catch (Exception ex)
        {
            var tentativas = Rastreio.Tentativas(entrega.BasicProperties);
            logger.LogError(ex, "Falha ao consumir a mensagem {MensagemId}. Tentativa {Tentativa}.", entrega.BasicProperties.MessageId, tentativas);
            try
            {
                if (tentativas >= 3)
                    publicador.Estacionar(entrega.Body, entrega.BasicProperties);
                else
                {
                    var fila = TopologiaRabbit.FilaDaTentativa(tentativas);
                    publicador.AgendarRetry(entrega.Body, entrega.BasicProperties, fila, tentativas + 1);
                }
                Ack(canal, trava, entrega.DeliveryTag);
            }
            catch (Exception agendamento)
            {
                logger.LogError(agendamento, "Não foi possível agendar o retry. A mensagem volta pelo dead-letter de 5s.");
                Nack(canal, trava, entrega.DeliveryTag);
            }
        }
    }

    private static void Ack(IModel canal, object trava, ulong tag)
    {
        lock (trava)
            canal.BasicAck(tag, multiple: false);
    }

    private static void Nack(IModel canal, object trava, ulong tag)
    {
        lock (trava)
            canal.BasicNack(tag, multiple: false, requeue: false);
    }
}
