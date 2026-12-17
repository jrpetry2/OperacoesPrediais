using System.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace OperacoesPrediais.Api;

public sealed class ContadorDeQueries(IHttpContextAccessor http) : DbCommandInterceptor
{
    public const string Item = "predial.queries";

    public override InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
        System.Data.Common.DbCommand command,
        CommandEventData eventData,
        InterceptionResult<System.Data.Common.DbDataReader> result)
    {
        Somar();
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
        System.Data.Common.DbCommand command,
        CommandEventData eventData,
        InterceptionResult<System.Data.Common.DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Somar();
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public static int Ler(HttpContext http) =>
        http.Items[Item] as int? ?? 0;

    private void Somar()
    {
        var contexto = http.HttpContext;
        if (contexto is null)
            return;

        contexto.Items[Item] = Ler(contexto) + 1;
    }
}

public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string Header = "X-Correlation-Id";

    public async Task Invoke(HttpContext contexto)
    {
        var id = contexto.Request.Headers[Header].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(id))
            id = Guid.NewGuid().ToString("N");

        contexto.Items[Header] = id;
        contexto.Response.OnStarting(() =>
        {
            contexto.Response.Headers[Header] = id;
            contexto.Response.Headers["X-Query-Count"] = ContadorDeQueries.Ler(contexto).ToString();
            return Task.CompletedTask;
        });

        using (Serilog.Context.LogContext.PushProperty("CorrelationId", id))
        {
            Activity.Current?.SetTag("correlation.id", id);
            await next(contexto);
        }
    }
}
