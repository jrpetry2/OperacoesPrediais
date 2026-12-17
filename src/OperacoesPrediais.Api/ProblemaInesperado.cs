using Microsoft.AspNetCore.Diagnostics;

namespace OperacoesPrediais.Api;

public sealed class ProblemaInesperado(ILogger<ProblemaInesperado> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        if (exception is BadHttpRequestException requisicao)
        {
            logger.LogWarning("Corpo rejeitado em {Metodo} {Caminho}", http.Request.Method, http.Request.Path);
            await Results.Problem(
                title: "Requisição inválida",
                detail: "O corpo não pôde ser lido.",
                statusCode: requisicao.StatusCode).ExecuteAsync(http);
            return true;
        }

        logger.LogError(exception, "Falha não tratada em {Metodo} {Caminho}", http.Request.Method, http.Request.Path);
        await Results.Problem(
            title: "Falha inesperada",
            detail: "O detalhe ficou no log. A resposta não devolve a exceção.",
            statusCode: StatusCodes.Status500InternalServerError).ExecuteAsync(http);
        return true;
    }
}
