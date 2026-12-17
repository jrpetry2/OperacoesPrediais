using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace OperacoesPrediais.Api;

public sealed record NovoContrato(
    string Cliente,
    decimal ValorMensal,
    IReadOnlyList<(string Codigo, string Bloco)> Unidades,
    string CorrelationId);

public sealed class CriarContratoService(PredialDb db)
{
    public async Task<(Contrato Contrato, Guid OutboxId)> Executar(
        NovoContrato comando,
        CancellationToken ct,
        Func<Task>? antesDoCommit = null)
    {
        await using var transacao = await db.Database.BeginTransactionAsync(ct);
        var contrato = new Contrato
        {
            Id = Guid.NewGuid(),
            Cliente = comando.Cliente.Trim(),
            ValorMensal = comando.ValorMensal,
            Status = "Ativo",
            CriadoEm = DateTime.UtcNow,
            Unidades = comando.Unidades.Select(u => new Unidade
            {
                Id = Guid.NewGuid(),
                Codigo = u.Codigo.Trim(),
                Bloco = u.Bloco.Trim()
            }).ToList()
        };
        db.Contratos.Add(contrato);
        await db.SaveChangesAsync(ct);

        var outboxId = Guid.NewGuid();
        var evento = new EventoMensagem(outboxId, TopologiaRabbit.ContratoCriado, contrato.Id, false, comando.CorrelationId);
        db.Outbox.Add(new OutboxMessage
        {
            Id = outboxId,
            Tipo = evento.Tipo,
            Payload = EventoJson.Serializar(evento),
            CorrelationId = comando.CorrelationId,
            CriadaEm = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);

        if (antesDoCommit is not null)
            await antesDoCommit();

        await transacao.CommitAsync(ct);
        return (contrato, outboxId);
    }
}

public sealed record UnidadeResumo(Guid Id, string Codigo, string Bloco, int ChamadosAbertos);

public sealed class ContadorDeCarga
{
    private int _valor;
    public int Valor => _valor;
    public void Somar() => Interlocked.Increment(ref _valor);
    public void Zerar() => Interlocked.Exchange(ref _valor, 0);
}

public interface ILeituraCache
{
    Task<T?> Obter<T>(string chave);
    Task Gravar<T>(string chave, T valor, TimeSpan validade);
    Task Remover(string chave);
}

public sealed class CacheEmMemoria : ILeituraCache
{
    private readonly ConcurrentDictionary<string, (string Json, DateTime Expira)> _itens = new();

    public Task<T?> Obter<T>(string chave)
    {
        if (_itens.TryGetValue(chave, out var item) && item.Expira > DateTime.UtcNow)
            return Task.FromResult(JsonSerializer.Deserialize<T>(item.Json, EventoJson.Opcoes));

        _itens.TryRemove(chave, out _);
        return Task.FromResult<T?>(default);
    }

    public Task Gravar<T>(string chave, T valor, TimeSpan validade)
    {
        _itens[chave] = (JsonSerializer.Serialize(valor, EventoJson.Opcoes), DateTime.UtcNow.Add(validade));
        return Task.CompletedTask;
    }

    public Task Remover(string chave)
    {
        _itens.TryRemove(chave, out _);
        return Task.CompletedTask;
    }
}

public sealed class CacheRedis(IConnectionMultiplexer redis, ILogger<CacheRedis> logger) : ILeituraCache
{
    public async Task<T?> Obter<T>(string chave)
    {
        try
        {
            var valor = await redis.GetDatabase().StringGetAsync(chave);
            return valor.IsNullOrEmpty
                ? default
                : JsonSerializer.Deserialize<T>(valor.ToString(), EventoJson.Opcoes);
        }
        catch (RedisException ex)
        {
            logger.LogWarning(ex, "Redis indisponível na leitura de {Chave}. A consulta segue no banco.", chave);
            return default;
        }
    }

    public async Task Gravar<T>(string chave, T valor, TimeSpan validade)
    {
        try
        {
            await redis.GetDatabase().StringSetAsync(
                chave,
                JsonSerializer.Serialize(valor, EventoJson.Opcoes),
                validade);
        }
        catch (RedisException ex)
        {
            logger.LogWarning(ex, "Redis indisponível na gravação de {Chave}.", chave);
        }
    }

    public async Task Remover(string chave)
    {
        try
        {
            await redis.GetDatabase().KeyDeleteAsync(chave);
        }
        catch (RedisException ex)
        {
            logger.LogWarning(ex, "Redis indisponível ao invalidar {Chave}.", chave);
        }
    }
}

public sealed class VooUnico
{
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _voos = new();

    public async Task<T> Executar<T>(string chave, Func<Task<T>> fabrica)
    {
        var lazy = _voos.GetOrAdd(
            chave,
            _ => new Lazy<Task<object>>(async () => (object)(await fabrica())!, LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return (T)await lazy.Value;
        }
        finally
        {
            _voos.TryRemove(chave, out _);
        }
    }
}

public sealed class ConsultaUnidades(PredialDb db, ILeituraCache cache, VooUnico voo, ContadorDeCarga cargas)
{
    public async Task<IReadOnlyList<UnidadeResumo>> Listar(Guid contratoId, string modo, CancellationToken ct)
    {
        if (modo == "nplus1")
            return await NPlus1(contratoId, ct);
        if (modo == "cache")
            return await ComCache(contratoId, ct);
        return await Projecao(contratoId, ct);
    }

    public Task Invalidar(Guid contratoId) => cache.Remover(Chave(contratoId));

    private async Task<List<UnidadeResumo>> ComCache(Guid contratoId, CancellationToken ct)
    {
        var chave = Chave(contratoId);
        return await voo.Executar(chave, async () =>
        {
            await Task.Delay(30, ct);
            var salvo = await cache.Obter<List<UnidadeResumo>>(chave);
            if (salvo is not null)
                return salvo;

            var fresco = await Projecao(contratoId, ct);
            await cache.Gravar(chave, fresco, TimeSpan.FromSeconds(60));
            return fresco;
        });
    }

    private async Task<List<UnidadeResumo>> Projecao(Guid contratoId, CancellationToken ct)
    {
        cargas.Somar();
        return await db.Unidades
            .Where(u => u.ContratoId == contratoId)
            .Select(u => new UnidadeResumo(
                u.Id,
                u.Codigo,
                u.Bloco,
                u.Chamados.Count(c => c.Status == "Aberto")))
            .ToListAsync(ct);
    }

    private async Task<List<UnidadeResumo>> NPlus1(Guid contratoId, CancellationToken ct)
    {
        var unidades = await db.Unidades.Where(u => u.ContratoId == contratoId).ToListAsync(ct);
        var lista = new List<UnidadeResumo>(unidades.Count);
        foreach (var unidade in unidades)
        {
            var abertos = await db.Chamados.CountAsync(
                c => c.UnidadeId == unidade.Id && c.Status == "Aberto",
                ct);
            lista.Add(new UnidadeResumo(unidade.Id, unidade.Codigo, unidade.Bloco, abertos));
        }

        return lista;
    }

    private static string Chave(Guid contratoId) => $"unidades:{contratoId:N}";
}

public sealed record ResultadoLote(int Cobrancas, int MaxConcorrenciaObservada, int Paralelismo);

public sealed class ProcessarLoteDeCobranca(IServiceScopeFactory scopes)
{
    public async Task<ResultadoLote> Executar(IReadOnlyList<Guid> contratoIds, int paralelismo, CancellationToken ct)
    {
        var emVoo = 0;
        var maximo = 0;
        var criadas = 0;

        await Parallel.ForEachAsync(
            contratoIds,
            new ParallelOptions { MaxDegreeOfParallelism = paralelismo, CancellationToken = ct },
            async (id, token) =>
            {
                var atual = Interlocked.Increment(ref emVoo);
                AtualizarMaximo(ref maximo, atual);
                try
                {
                    await Task.Delay(150, token);
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<PredialDb>();
                    var seletor = scope.ServiceProvider.GetRequiredService<SeletorDeRegra>();
                    var contrato = await db.Contratos.FirstAsync(c => c.Id == id, token);
                    var regra = seletor.Escolher(contrato);
                    db.Cobrancas.Add(new Cobranca
                    {
                        Id = Guid.NewGuid(),
                        ContratoId = id,
                        Valor = regra.Calcular(contrato),
                        Regra = regra.Nome,
                        CriadaEm = DateTime.UtcNow
                    });
                    await db.SaveChangesAsync(token);
                    Interlocked.Increment(ref criadas);
                }
                finally
                {
                    Interlocked.Decrement(ref emVoo);
                }
            });

        return new ResultadoLote(criadas, maximo, paralelismo);
    }

    private static void AtualizarMaximo(ref int maximo, int atual)
    {
        int lido;
        while (atual > (lido = maximo))
        {
            if (Interlocked.CompareExchange(ref maximo, atual, lido) == lido)
                return;
        }
    }
}
