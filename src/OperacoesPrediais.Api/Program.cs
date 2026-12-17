using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Trace;
using OperacoesPrediais.Api;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((_, _, configuracao) => configuracao
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console(new RenderedCompactJsonFormatter()));

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ProblemaInesperado>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<ContadorDeQueries>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddDbContext<PredialDb>((sp, options) =>
{
    BancoExtensions.Configurar(options, builder.Configuration);
    options.AddInterceptors(sp.GetRequiredService<ContadorDeQueries>());
});
builder.Services.AddScoped<CriarContratoService>();
builder.Services.AddScoped<SeletorDeRegra>();
builder.Services.AddScoped<ProcessarLoteDeCobranca>();
builder.Services.AddScoped<ConsultaUnidades>();
builder.Services.AddSingleton<VooUnico>();
builder.Services.AddSingleton<ContadorDeCarga>();

var redisLigado = BancoExtensions.Flag(builder.Configuration, "Lab:RedisEnabled", padrao: false);
if (redisLigado)
{
    var redis = builder.Configuration.GetConnectionString("Redis") ?? "localhost:6379";
    builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
        StackExchange.Redis.ConnectionMultiplexer.Connect($"{redis},abortConnect=false"));
    builder.Services.AddSingleton<ILeituraCache, CacheRedis>();
}
else
{
    builder.Services.AddSingleton<ILeituraCache, CacheEmMemoria>();
}

var consoleDeTrace = BancoExtensions.Flag(builder.Configuration, "Observabilidade:Console", padrao: false);
builder.Services.AddOpenTelemetry().WithTracing(tracing =>
{
    tracing.AddSource(Rastreio.Nome);
    tracing.AddAspNetCoreInstrumentation();
    if (consoleDeTrace)
        tracing.AddConsoleExporter();
});

var saude = builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);
saude.AddNpgSql(builder.Configuration.GetConnectionString("Postgres")!, name: "postgres", tags: ["ready"]);
var rabbit = builder.Configuration.GetSection("Rabbit").Get<OpcoesRabbit>() ?? new OpcoesRabbit();
saude.AddRabbitMQ(
    $"amqp://{rabbit.User}:{rabbit.Password}@{rabbit.Host}",
    name: "rabbitmq",
    tags: ["ready"]);

if (redisLigado)
{
    saude.AddRedis(
        builder.Configuration.GetConnectionString("Redis") ?? "localhost:6379",
        name: "redis",
        tags: ["ready"]);
}

var app = builder.Build();

await using (var escopo = app.Services.CreateAsyncScope())
{
    var db = escopo.ServiceProvider.GetRequiredService<PredialDb>();
    await BancoExtensions.PrepararAsync(db, app.Configuration, CancellationToken.None);
}

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = registro => registro.Tags.Contains("live")
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = registro => registro.Tags.Contains("ready")
});
app.MapPredial();
app.Run();
