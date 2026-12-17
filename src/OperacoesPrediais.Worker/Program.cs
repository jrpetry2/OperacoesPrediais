using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Trace;
using OperacoesPrediais.Worker;
using Serilog;
using Serilog.Formatting.Compact;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSerilog(configuracao => configuracao
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console(new RenderedCompactJsonFormatter()));

var opcoesRabbit = new OpcoesRabbit();
builder.Configuration.GetSection("Rabbit").Bind(opcoesRabbit);
builder.Services.AddSingleton(opcoesRabbit);
builder.Services.AddDbContext<PredialDb>(options => BancoExtensions.Configurar(options, builder.Configuration));
builder.Services.AddScoped<SeletorDeRegra>();
builder.Services.AddScoped<ProcessadorDeEvento>();
builder.Services.AddSingleton<PublicadorRabbit>();
builder.Services.AddHostedService<ServicoDoWorker>();

if (BancoExtensions.Flag(builder.Configuration, "Observabilidade:Console", padrao: false))
{
    builder.Services.AddOpenTelemetry().WithTracing(tracing =>
    {
        tracing.AddSource(Rastreio.Nome);
        tracing.AddConsoleExporter();
    });
}

var host = builder.Build();

await using (var escopo = host.Services.CreateAsyncScope())
{
    var db = escopo.ServiceProvider.GetRequiredService<PredialDb>();
    await BancoExtensions.PrepararAsync(db, host.Services.GetRequiredService<IConfiguration>(), CancellationToken.None);
}

await host.RunAsync();
