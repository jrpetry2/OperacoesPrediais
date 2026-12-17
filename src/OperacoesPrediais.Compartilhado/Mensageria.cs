using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace OperacoesPrediais;

public static class TopologiaRabbit
{
    public const string ExchangeEventos = "predial.events";
    public const string ExchangeRetry = "predial.retry";
    public const string ExchangeDlx = "predial.dlx";
    public const string FilaCobranca = "predial.cobranca";
    public const string FilaRetry = "predial.cobranca.retry";
    public const string FilaRetry5s = "predial.cobranca.retry.5s";
    public const string FilaRetry20s = "predial.cobranca.retry.20s";
    public const string FilaRetry60s = "predial.cobranca.retry.60s";
    public const string FilaDlq = "predial.cobranca.dlq";
    public const string FilaAuditoria = "predial.auditoria";
    public const string ContratoCriado = "contrato.criado";
    public const string ContratoAtualizado = "contrato.atualizado";
    public const string CobrancaSolicitada = "cobranca.solicitada";
    public const string CobrancaRetry = "cobranca.retry";
    public const string HeaderTentativas = "x-retry-count";

    public static string FilaDaTentativa(int tentativasFeitas) => tentativasFeitas switch
    {
        <= 0 => FilaRetry5s,
        1 => FilaRetry20s,
        _ => FilaRetry60s
    };

    public static int EsperaSegundos(string fila) => fila switch
    {
        FilaRetry5s => 5,
        FilaRetry20s => 20,
        _ => 60
    };

    public static void ApagarRetryAntigo(IConnection conexao)
    {
        IModel? sonda = null;
        try
        {
            sonda = conexao.CreateModel();
            sonda.QueueDeclarePassive(FilaRetry);
            sonda.QueueDelete(FilaRetry, ifUnused: false, ifEmpty: false);
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException)
        {
            // A fila de TTL único não existe neste broker.
        }
        finally
        {
            sonda?.Dispose();
        }
    }

    public static void Declarar(IModel canal)
    {
        canal.ExchangeDeclare(ExchangeEventos, ExchangeType.Topic, durable: true, autoDelete: false);
        canal.ExchangeDeclare(ExchangeRetry, ExchangeType.Direct, durable: true, autoDelete: false);
        canal.ExchangeDeclare(ExchangeDlx, ExchangeType.Direct, durable: true, autoDelete: false);

        canal.QueueDeclare(FilaCobranca, durable: true, exclusive: false, autoDelete: false, new Dictionary<string, object>
        {
            ["x-dead-letter-exchange"] = ExchangeRetry,
            ["x-dead-letter-routing-key"] = FilaCobranca
        });
        DeclararRetry(canal, FilaRetry5s, 5_000);
        DeclararRetry(canal, FilaRetry20s, 20_000);
        DeclararRetry(canal, FilaRetry60s, 60_000);
        canal.QueueBind(FilaRetry5s, ExchangeRetry, FilaCobranca);
        canal.QueueDeclare(FilaDlq, durable: true, exclusive: false, autoDelete: false);
        canal.QueueDeclare(FilaAuditoria, durable: true, exclusive: false, autoDelete: false);

        canal.QueueBind(FilaCobranca, ExchangeEventos, ContratoCriado);
        canal.QueueBind(FilaCobranca, ExchangeEventos, CobrancaSolicitada);
        canal.QueueBind(FilaCobranca, ExchangeEventos, CobrancaRetry);
        canal.QueueBind(FilaAuditoria, ExchangeEventos, "contrato.*");
        canal.QueueBind(FilaAuditoria, ExchangeEventos, "cobranca.*");
        canal.QueueBind(FilaDlq, ExchangeDlx, FilaCobranca);
    }

    private static void DeclararRetry(IModel canal, string fila, int ttlMs)
    {
        canal.QueueDeclare(fila, durable: true, exclusive: false, autoDelete: false, new Dictionary<string, object>
        {
            ["x-message-ttl"] = ttlMs,
            ["x-dead-letter-exchange"] = ExchangeEventos,
            ["x-dead-letter-routing-key"] = CobrancaRetry
        });
        canal.QueueBind(fila, ExchangeRetry, fila);
    }
}

public sealed class OpcoesRabbit
{
    public string Host { get; set; } = "localhost";
    public string User { get; set; } = "predial";
    public string Password { get; set; } = "predial";
    public int Prefetch { get; set; } = 5;
}

public static class Rastreio
{
    public const string Nome = "OperacoesPrediais";
    public static readonly ActivitySource Fonte = new(Nome);

    public static void Injetar(IBasicProperties props, Activity? activity)
    {
        if (activity?.Id is null)
            return;

        props.Headers ??= new Dictionary<string, object>();
        props.Headers["traceparent"] = activity.Id;
    }

    public static ActivityContext Extrair(IBasicProperties props)
    {
        if (props.Headers is null || !props.Headers.TryGetValue("traceparent", out var bruto))
            return default;

        var texto = Texto(bruto);
        return ActivityContext.TryParse(texto, null, out var contexto) ? contexto : default;
    }

    public static string Texto(object? valor) => valor switch
    {
        null => "",
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        ReadOnlyMemory<byte> memoria => Encoding.UTF8.GetString(memoria.Span),
        _ => valor.ToString() ?? ""
    };

    public static int MortesNaFila(IBasicProperties props, string fila)
    {
        if (props.Headers is null || !props.Headers.TryGetValue("x-death", out var bruto) || bruto is not System.Collections.IList lista)
            return 0;

        var total = 0;
        foreach (var item in lista)
        {
            if (item is not IDictionary<string, object> mapa)
                continue;
            if (!mapa.TryGetValue("queue", out var queue) || !string.Equals(Texto(queue), fila, StringComparison.Ordinal))
                continue;
            if (mapa.TryGetValue("count", out var count))
                total += Convert.ToInt32(count);
        }

        return total;
    }

    public static int Tentativas(IBasicProperties props)
    {
        if (props.Headers is null || !props.Headers.TryGetValue(TopologiaRabbit.HeaderTentativas, out var bruto))
            return 0;

        return bruto switch
        {
            int valor => valor,
            long valor => (int)valor,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var lido) => lido,
            _ when int.TryParse(Texto(bruto), out var lido) => lido,
            _ => 0
        };
    }
}

public sealed class PublicadorRabbit(OpcoesRabbit opcoes, ILogger<PublicadorRabbit> logger) : IDisposable
{
    private readonly object _trava = new();
    private IConnection? _conexao;
    private IModel? _canal;

    public void Publicar(EventoMensagem evento)
    {
        var corpo = Encoding.UTF8.GetBytes(EventoJson.Serializar(evento));
        lock (_trava)
        {
            var canal = Canal();
            var props = canal.CreateBasicProperties();
            props.Persistent = true;
            props.ContentType = "application/json";
            props.MessageId = evento.MensagemId.ToString();
            props.CorrelationId = evento.CorrelationId;
            props.Type = evento.Tipo;

            using var activity = Rastreio.Fonte.StartActivity("publicar " + evento.Tipo, ActivityKind.Producer);
            activity?.SetTag("messaging.system", "rabbitmq");
            activity?.SetTag("messaging.destination.name", TopologiaRabbit.ExchangeEventos);
            activity?.SetTag("messaging.rabbitmq.routing_key", evento.Tipo);
            Rastreio.Injetar(props, activity);

            canal.BasicPublish(TopologiaRabbit.ExchangeEventos, evento.Tipo, props, corpo);
            canal.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
            logger.LogInformation(
                "Evento {Tipo} publicado. Mensagem {MensagemId} Correlation {CorrelationId}",
                evento.Tipo,
                evento.MensagemId,
                evento.CorrelationId);
        }
    }

    public void AgendarRetry(ReadOnlyMemory<byte> corpo, IBasicProperties origem, string fila, int tentativas)
    {
        lock (_trava)
        {
            var canal = Canal();
            var props = Copiar(canal, origem);
            props.Headers![TopologiaRabbit.HeaderTentativas] = tentativas;
            canal.BasicPublish(TopologiaRabbit.ExchangeRetry, fila, props, corpo);
            canal.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
            logger.LogInformation(
                "Mensagem {MensagemId} agendada em {Fila} por {Segundos}s.",
                origem.MessageId,
                fila,
                TopologiaRabbit.EsperaSegundos(fila));
        }
    }

    public void Estacionar(ReadOnlyMemory<byte> corpo, IBasicProperties origem)
    {
        lock (_trava)
        {
            var canal = Canal();
            var props = Copiar(canal, origem);
            props.Headers!["x-parked-reason"] = "tentativas-esgotadas";
            canal.BasicPublish(TopologiaRabbit.ExchangeDlx, TopologiaRabbit.FilaCobranca, props, corpo);
            canal.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
        }
    }

    private static IBasicProperties Copiar(IModel canal, IBasicProperties origem)
    {
        var props = canal.CreateBasicProperties();
        props.Persistent = true;
        props.ContentType = origem.ContentType;
        props.MessageId = origem.MessageId;
        props.CorrelationId = origem.CorrelationId;
        props.Type = origem.Type;
        props.Headers = origem.Headers is null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(origem.Headers);
        return props;
    }

    private IModel Canal()
    {
        if (_canal is { IsOpen: true })
            return _canal;

        _canal?.Dispose();
        _conexao?.Dispose();
        var fabrica = new ConnectionFactory
        {
            HostName = opcoes.Host,
            UserName = opcoes.User,
            Password = opcoes.Password,
            ClientProvidedName = "operacoes-prediais-publicador"
        };
        _conexao = fabrica.CreateConnection();
        TopologiaRabbit.ApagarRetryAntigo(_conexao);
        _canal = _conexao.CreateModel();
        _canal.ConfirmSelect();
        TopologiaRabbit.Declarar(_canal);
        return _canal;
    }

    public void Dispose()
    {
        _canal?.Dispose();
        _conexao?.Dispose();
    }
}
