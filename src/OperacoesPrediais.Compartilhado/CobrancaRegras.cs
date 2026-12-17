using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace OperacoesPrediais;

public interface IRegraCobranca
{
    string Nome { get; }
    decimal Calcular(Contrato contrato);
}

public sealed class RegraMensal : IRegraCobranca
{
    public string Nome => "mensal";
    public decimal Calcular(Contrato contrato) => contrato.ValorMensal;
}

public sealed class RegraComMulta : IRegraCobranca
{
    public string Nome => "mensal-com-multa";

    public decimal Calcular(Contrato contrato) =>
        decimal.Round(contrato.ValorMensal * 1.02m, 2, MidpointRounding.AwayFromZero);
}

public sealed class RegraCobrancaComRastreio(IRegraCobranca inner, ILogger logger) : IRegraCobranca
{
    public string Nome => inner.Nome;

    public decimal Calcular(Contrato contrato)
    {
        var valor = inner.Calcular(contrato);
        logger.LogInformation(
            "Regra {Regra} calculou {Valor} para o contrato {ContratoId}",
            inner.Nome,
            valor,
            contrato.Id);
        return valor;
    }
}

public sealed class SeletorDeRegra(ILogger<RegraCobrancaComRastreio> logger)
{
    public IRegraCobranca Escolher(Contrato contrato)
    {
        IRegraCobranca regra = contrato.Status == "Inadimplente"
            ? new RegraComMulta()
            : new RegraMensal();
        return new RegraCobrancaComRastreio(regra, logger);
    }
}

public enum ResultadoConsumo
{
    Processada,
    Duplicada,
    Reencaminhar,
    Estacionar
}

public sealed record EventoMensagem(
    Guid MensagemId,
    string Tipo,
    Guid ContratoId,
    bool Falhar,
    string CorrelationId);

public sealed class ProcessadorDeEvento(PredialDb db, SeletorDeRegra seletor)
{
    public const string Consumidor = "cobranca";

    public async Task<ResultadoConsumo> Processar(EventoMensagem evento, int mortes, CancellationToken ct)
    {
        if (evento.Falhar)
            return mortes >= 3 ? ResultadoConsumo.Estacionar : ResultadoConsumo.Reencaminhar;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var jaProcessada = await db.Inbox.AnyAsync(
            i => i.MensagemId == evento.MensagemId && i.Consumidor == Consumidor,
            ct);
        if (jaProcessada)
        {
            await tx.CommitAsync(ct);
            return ResultadoConsumo.Duplicada;
        }

        if (evento.Tipo is TopologiaRabbit.ContratoCriado or TopologiaRabbit.CobrancaSolicitada)
        {
            var contrato = await db.Contratos.FirstAsync(c => c.Id == evento.ContratoId, ct);
            var regra = seletor.Escolher(contrato);
            db.Cobrancas.Add(new Cobranca
            {
                Id = Guid.NewGuid(),
                ContratoId = contrato.Id,
                MensagemId = evento.MensagemId,
                Valor = regra.Calcular(contrato),
                Regra = regra.Nome,
                CriadaEm = DateTime.UtcNow
            });
        }

        db.Inbox.Add(new InboxMessage
        {
            Id = Guid.NewGuid(),
            MensagemId = evento.MensagemId,
            Consumidor = Consumidor,
            ProcessadaEm = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ResultadoConsumo.Processada;
    }
}

public static class EventoJson
{
    public static readonly JsonSerializerOptions Opcoes = new(JsonSerializerDefaults.Web);

    public static string Serializar(EventoMensagem evento) =>
        JsonSerializer.Serialize(evento, Opcoes);

    public static EventoMensagem? Ler(string payload) =>
        JsonSerializer.Deserialize<EventoMensagem>(payload, Opcoes);
}
