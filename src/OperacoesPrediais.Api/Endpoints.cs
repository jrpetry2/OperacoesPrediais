using System.Data;
using Microsoft.EntityFrameworkCore;

namespace OperacoesPrediais.Api;

public static class Endpoints
{
    public static void MapPredial(this WebApplication app)
    {
        app.MapGet("/", () => Results.Redirect("/swagger"));

        var v1 = app.MapGroup("/api/v1");
        v1.MapPost("/contratos", CriarContrato);
        v1.MapGet("/contratos", ListarContratos);
        v1.MapGet("/contratos/{id:guid}", ObterContrato);
        v1.MapPatch("/contratos/{id:guid}/status", AlterarStatus);
        v1.MapGet("/contratos/{id:guid}/unidades", ListarUnidades);
        v1.MapPost("/chamados", AbrirChamado);
        v1.MapPost("/cobrancas/lotes", ProcessarLote);
        v1.MapGet("/cobrancas", ListarCobrancas);
        v1.MapGet("/outbox", ListarOutbox);
        v1.MapGet("/lab/roteiro", Roteiro);
        v1.MapGet("/lab/plano-chamados-abertos", PlanoChamados);
        v1.MapPost("/lab/stampede", Stampede);
        v1.MapPost("/lab/mensagens-poison", EnfileirarPoison);

        app.MapGet("/api/v2/contratos/{id:guid}", ObterContratoV2);
    }

    private static async Task<IResult> CriarContrato(
        NovoContratoBody body,
        CriarContratoService servico,
        HttpContext http,
        CancellationToken ct)
    {
        var erros = Validar(body);
        if (erros.Count > 0)
            return Results.ValidationProblem(erros);

        var (contrato, outboxId) = await servico.Executar(new NovoContrato(
            body.Cliente!,
            body.ValorMensal,
            body.Unidades!.Select(u => (u.Codigo!, u.Bloco ?? "")).ToList(),
            Correlation(http)), ct);

        return Results.Created($"/api/v1/contratos/{contrato.Id}", new
        {
            contrato.Id,
            contrato.Cliente,
            contrato.ValorMensal,
            contrato.Status,
            outboxId,
            unidades = contrato.Unidades.Select(u => new { u.Id, u.Codigo, u.Bloco })
        });
    }

    private static async Task<IResult> ListarContratos(PredialDb db, CancellationToken ct)
    {
        var itens = await db.Contratos.AsNoTracking()
            .OrderByDescending(c => c.CriadoEm)
            .Take(20)
            .Select(c => new
            {
                c.Id,
                c.Cliente,
                c.ValorMensal,
                c.Status,
                c.CriadoEm,
                unidades = c.Unidades.Select(u => new { u.Id, u.Codigo, u.Bloco })
            })
            .ToListAsync(ct);
        return Results.Ok(itens);
    }

    private static async Task<IResult> ObterContrato(Guid id, PredialDb db, CancellationToken ct)
    {
        var contrato = await db.Contratos.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        return contrato is null
            ? Results.NotFound()
            : Results.Ok(new { contrato.Id, contrato.Cliente, contrato.ValorMensal, contrato.Status });
    }

    private static async Task<IResult> ObterContratoV2(Guid id, PredialDb db, CancellationToken ct)
    {
        var contrato = await db.Contratos.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        return contrato is null
            ? Results.NotFound()
            : Results.Ok(new
            {
                contrato.Id,
                contrato.Cliente,
                clienteNormalizado = contrato.Cliente.ToUpperInvariant(),
                contrato.ValorMensal,
                contrato.Status
            });
    }

    private static async Task<IResult> AlterarStatus(
        Guid id,
        AlterarStatusBody body,
        PredialDb db,
        ConsultaUnidades consulta,
        HttpContext http,
        CancellationToken ct)
    {
        if (body.Status is not ("Ativo" or "Inadimplente"))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["status"] = ["Use Ativo ou Inadimplente."]
            });

        var contrato = await db.Contratos.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (contrato is null)
            return Results.NotFound();

        contrato.Status = body.Status;
        var mensagemId = Guid.NewGuid();
        var correlation = Correlation(http);
        db.Outbox.Add(new OutboxMessage
        {
            Id = mensagemId,
            Tipo = TopologiaRabbit.ContratoAtualizado,
            Payload = EventoJson.Serializar(new EventoMensagem(mensagemId, TopologiaRabbit.ContratoAtualizado, id, false, correlation)),
            CorrelationId = correlation,
            CriadaEm = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        await consulta.Invalidar(id);
        return Results.Ok(new { contrato.Id, contrato.Status, outboxId = mensagemId });
    }

    private static async Task<IResult> ListarUnidades(
        Guid id,
        string? modo,
        ConsultaUnidades consulta,
        HttpContext http,
        CancellationToken ct)
    {
        var escolhido = modo ?? "projecao";
        if (escolhido is not ("projecao" or "nplus1" or "cache"))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["modo"] = ["Use projecao, nplus1 ou cache."]
            });

        var itens = await consulta.Listar(id, escolhido, ct);
        return Results.Ok(new
        {
            modo = escolhido,
            consultasAoBanco = ContadorDeQueries.Ler(http),
            itens
        });
    }

    private static async Task<IResult> AbrirChamado(NovoChamadoBody body, PredialDb db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Titulo))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["titulo"] = ["Informe o título."] });

        var existe = await db.Unidades.AnyAsync(u => u.Id == body.UnidadeId, ct);
        if (!existe)
            return Results.NotFound();

        var chamado = new Chamado
        {
            Id = Guid.NewGuid(),
            UnidadeId = body.UnidadeId,
            Titulo = body.Titulo.Trim(),
            Status = "Aberto",
            AbertoEm = DateTime.UtcNow
        };
        db.Chamados.Add(chamado);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/chamados/{chamado.Id}", new { chamado.Id, chamado.UnidadeId, chamado.Titulo, chamado.Status });
    }

    private static async Task<IResult> ProcessarLote(LoteBody body, ProcessarLoteDeCobranca lote, CancellationToken ct)
    {
        if (body.ContratoIds is null || body.ContratoIds.Count == 0)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["contratoIds"] = ["Informe ao menos um contrato."]
            });

        var paralelismo = body.Paralelismo <= 0 ? 4 : body.Paralelismo;
        if (paralelismo > 8)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["paralelismo"] = ["O teto deste laboratório é 8. DbContext não é thread-safe; cada item abre o próprio escopo."]
            });

        var resultado = await lote.Executar(body.ContratoIds, paralelismo, ct);
        return Results.Ok(resultado);
    }

    private static async Task<IResult> ListarCobrancas(PredialDb db, CancellationToken ct)
    {
        var itens = await db.Cobrancas.AsNoTracking()
            .OrderByDescending(c => c.CriadaEm)
            .Take(50)
            .Select(c => new { c.Id, c.ContratoId, c.MensagemId, c.Valor, c.Regra, c.CriadaEm })
            .ToListAsync(ct);
        return Results.Ok(itens);
    }

    private static async Task<IResult> ListarOutbox(PredialDb db, CancellationToken ct)
    {
        var itens = await db.Outbox.AsNoTracking()
            .OrderByDescending(o => o.CriadaEm)
            .Take(30)
            .Select(o => new { o.Id, o.Tipo, o.CorrelationId, o.CriadaEm, o.PublicadaEm, o.Erro })
            .ToListAsync(ct);
        return Results.Ok(itens);
    }

    private static IResult Roteiro() => Results.Ok(new object[]
    {
        new { conceito = "Validação e Problem Details", onde = "POST /api/v1/contratos sem cliente" },
        new { conceito = "Transação e outbox", onde = "POST /api/v1/contratos e depois GET /api/v1/outbox" },
        new { conceito = "Versão de API", onde = "GET /api/v1/contratos/{id} e GET /api/v2/contratos/{id}" },
        new { conceito = "N+1 versus projeção", onde = "GET /api/v1/contratos/{id}/unidades?modo=nplus1 e modo=projecao. Olhe consultasAoBanco e o header X-Query-Count." },
        new { conceito = "Índice parcial e plano", onde = "GET /api/v1/lab/plano-chamados-abertos" },
        new { conceito = "Cache e stampede", onde = "GET unidades?modo=cache e POST /api/v1/lab/stampede" },
        new { conceito = "Invalidação", onde = "PATCH /api/v1/contratos/{id}/status e leia de novo com modo=cache" },
        new { conceito = "Paralelismo com teto", onde = "POST /api/v1/cobrancas/lotes. Breakpoint em ProcessarLoteDeCobranca.Executar." },
        new { conceito = "Strategy e decorator", onde = "SeletorDeRegra.Escolher e RegraCobrancaComRastreio.Calcular. Status Inadimplente muda a regra." },
        new { conceito = "Rabbit, retry e DLQ", onde = "Suba o worker e POST /api/v1/lab/mensagens-poison. Fila predial.cobranca.dlq no management." },
        new { conceito = "Broker fora", onde = "Pare o RabbitMQ, crie um contrato e veja PublicadaEm nulo. Religue e observe o worker." },
        new { conceito = "Correlação e trace", onde = "Header X-Correlation-Id. Log da API e do worker. traceparent na mensagem." }
    });

    private static async Task<IResult> PlanoChamados(Guid? unidadeId, PredialDb db, CancellationToken ct)
    {
        var id = unidadeId ?? IdsDemo.Unidade;
        var conexao = db.Database.GetDbConnection();
        if (conexao.State != ConnectionState.Open)
            await conexao.OpenAsync(ct);

        await using var comando = conexao.CreateCommand();
        comando.CommandText = """
            EXPLAIN (ANALYZE, BUFFERS)
            SELECT id, titulo, aberto_em
            FROM chamados
            WHERE status = 'Aberto' AND unidade_id = @unidade
            ORDER BY aberto_em
            """;
        var parametro = comando.CreateParameter();
        parametro.ParameterName = "@unidade";
        parametro.Value = id;
        comando.Parameters.Add(parametro);

        var linhas = new List<string>();
        await using (var leitor = await comando.ExecuteReaderAsync(ct))
        {
            while (await leitor.ReadAsync(ct))
            {
                var partes = new string[leitor.FieldCount];
                for (var i = 0; i < leitor.FieldCount; i++)
                    partes[i] = leitor.GetValue(i)?.ToString() ?? "";
                linhas.Add(string.Join(" | ", partes));
            }
        }

        var indice = await IndiceParcial(conexao, ct);
        return Results.Ok(new
        {
            unidadeId = id,
            indiceParcial = indice,
            plano = string.Join("\n", linhas)
        });
    }

    private static async Task<string> IndiceParcial(System.Data.Common.DbConnection conexao, CancellationToken ct)
    {
        await using var comando = conexao.CreateCommand();
        comando.CommandText = "SELECT indexdef FROM pg_indexes WHERE indexname = 'ix_chamados_abertos'";
        var resultado = await comando.ExecuteScalarAsync(ct);
        return resultado?.ToString() ?? "";
    }

    private static async Task<IResult> Stampede(
        Guid? contratoId,
        IServiceScopeFactory scopes,
        ILeituraCache cache,
        ContadorDeCarga cargas,
        CancellationToken ct)
    {
        var id = contratoId ?? IdsDemo.Contrato;
        cargas.Zerar();
        await cache.Remover($"unidades:{id:N}");

        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using var scope = scopes.CreateScope();
            var consulta = scope.ServiceProvider.GetRequiredService<ConsultaUnidades>();
            await consulta.Listar(id, "cache", ct);
        }));

        return Results.Ok(new
        {
            contratoId = id,
            chamadasParalelas = 20,
            cargasNoBanco = cargas.Valor,
            leitura = "Uma carga no banco significa que o single-flight segurou a stampede neste processo. Outra instância da API não entra nessa trava."
        });
    }

    private static async Task<IResult> EnfileirarPoison(PredialDb db, HttpContext http, CancellationToken ct)
    {
        var mensagemId = Guid.NewGuid();
        var correlation = Correlation(http);
        var evento = new EventoMensagem(mensagemId, TopologiaRabbit.CobrancaSolicitada, IdsDemo.Contrato, true, correlation);
        db.Outbox.Add(new OutboxMessage
        {
            Id = mensagemId,
            Tipo = evento.Tipo,
            Payload = EventoJson.Serializar(evento),
            CorrelationId = correlation,
            CriadaEm = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return Results.Accepted($"/api/v1/outbox", new
        {
            outboxId = mensagemId,
            leitura = "O worker agenda a mensagem em filas de 5s, 20s e 60s. Na quarta entrega, estaciona em predial.cobranca.dlq."
        });
    }

    private static Dictionary<string, string[]> Validar(NovoContratoBody body)
    {
        var erros = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(body.Cliente))
            erros["cliente"] = ["Informe o cliente."];
        if (body.ValorMensal <= 0)
            erros["valorMensal"] = ["Valor mensal deve ser positivo."];
        if (body.Unidades is null || body.Unidades.Count == 0)
            erros["unidades"] = ["Inclua ao menos uma unidade."];
        else if (body.Unidades.Any(u => string.IsNullOrWhiteSpace(u.Codigo)))
            erros["unidades"] = ["Toda unidade precisa de código."];
        return erros;
    }

    private static string Correlation(HttpContext http) =>
        http.Items[CorrelationIdMiddleware.Header]?.ToString() ?? "";
}

public sealed record NovoContratoBody(string? Cliente, decimal ValorMensal, List<NovaUnidadeBody>? Unidades);
public sealed record NovaUnidadeBody(string? Codigo, string? Bloco);
public sealed record AlterarStatusBody(string? Status);
public sealed record NovoChamadoBody(Guid UnidadeId, string? Titulo);
public sealed record LoteBody(List<Guid>? ContratoIds, int Paralelismo);
