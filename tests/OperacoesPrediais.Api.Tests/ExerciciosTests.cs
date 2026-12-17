using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using OperacoesPrediais.Api;

namespace OperacoesPrediais.Tests;

public sealed class AmbienteDaApi : IDisposable
{
    private readonly Fabrica _fabrica = new();
    public HttpClient Client { get; }

    public AmbienteDaApi() => Client = _fabrica.CreateClient();

    public void Dispose() => _fabrica.Dispose();

    private sealed class Fabrica : WebApplicationFactory<Program>
    {
        private readonly string _banco = BancoDeTeste.Criar();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = BancoDeTeste.Conexao(_banco),
                    ["Lab:Seed"] = "true",
                    ["Lab:RedisEnabled"] = "false",
                    ["Observabilidade:Console"] = "false"
                });
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            BancoDeTeste.Apagar(_banco);
        }
    }
}

public sealed class ApiExercicios : IClassFixture<AmbienteDaApi>
{
    private readonly HttpClient _client;

    public ApiExercicios(AmbienteDaApi ambiente) => _client = ambiente.Client;

    [Fact]
    public async Task Json_ilegivel_continua_400()
    {
        var resposta = await _client.PostAsync(
            "/api/v1/contratos",
            new StringContent("{valor}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
    }

    [Fact]
    public async Task Contrato_sem_cliente_devolve_problem_details()
    {
        var resposta = await _client.PostAsJsonAsync("/api/v1/contratos", new { valorMensal = 0, unidades = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.BadRequest, resposta.StatusCode);
        var json = await resposta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("One or more validation errors occurred.", json.GetProperty("title").GetString());
        Assert.True(json.GetProperty("errors").TryGetProperty("cliente", out _));
    }

    [Fact]
    public async Task Criar_contrato_grava_outbox_na_mesma_resposta()
    {
        var resposta = await _client.PostAsJsonAsync("/api/v1/contratos", new
        {
            cliente = "Edifício Leste",
            valorMensal = 1500.5,
            unidades = new[] { new { codigo = "101", bloco = "A" } }
        });

        Assert.Equal(HttpStatusCode.Created, resposta.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(resposta.Headers.GetValues("X-Correlation-Id").Single()));
        var criado = await resposta.Content.ReadFromJsonAsync<JsonElement>();
        var id = criado.GetProperty("id").GetGuid();

        var v2 = await _client.GetFromJsonAsync<JsonElement>($"/api/v2/contratos/{id}");
        Assert.Equal("EDIFÍCIO LESTE", v2.GetProperty("clienteNormalizado").GetString());

        var outbox = await _client.GetFromJsonAsync<JsonElement>("/api/v1/outbox");
        Assert.Contains(outbox.EnumerateArray(), item => item.GetProperty("id").GetGuid() == criado.GetProperty("outboxId").GetGuid());
    }

    [Fact]
    public async Task Projecao_consulta_menos_que_nplus1()
    {
        var criado = await CriarComTresUnidades();
        var id = criado.GetProperty("id").GetGuid();
        foreach (var unidade in criado.GetProperty("unidades").EnumerateArray())
        {
            var aberto = await _client.PostAsJsonAsync("/api/v1/chamados", new
            {
                unidadeId = unidade.GetProperty("id").GetGuid(),
                titulo = "Infiltração"
            });
            Assert.Equal(HttpStatusCode.Created, aberto.StatusCode);
        }

        var nplus1 = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/contratos/{id}/unidades?modo=nplus1");
        var projecao = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/contratos/{id}/unidades?modo=projecao");

        Assert.True(nplus1.GetProperty("consultasAoBanco").GetInt32() > projecao.GetProperty("consultasAoBanco").GetInt32());
        Assert.Equal(1, projecao.GetProperty("consultasAoBanco").GetInt32());
        Assert.Equal(3, projecao.GetProperty("itens").GetArrayLength());
    }

    [Fact]
    public async Task Lote_respeita_o_teto_de_paralelismo()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var criado = await CriarComTresUnidades();
            ids.Add(criado.GetProperty("id").GetGuid());
        }

        var resposta = await _client.PostAsJsonAsync("/api/v1/cobrancas/lotes", new { contratoIds = ids, paralelismo = 2 });
        resposta.EnsureSuccessStatusCode();
        var json = await resposta.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(4, json.GetProperty("cobrancas").GetInt32());
        Assert.Equal(2, json.GetProperty("paralelismo").GetInt32());
        Assert.InRange(json.GetProperty("maxConcorrenciaObservada").GetInt32(), 2, 2);
    }

    [Fact]
    public async Task Stampede_carrega_o_banco_uma_vez()
    {
        var resposta = await _client.PostAsync("/api/v1/lab/stampede", null);
        resposta.EnsureSuccessStatusCode();
        var json = await resposta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, json.GetProperty("cargasNoBanco").GetInt32());
    }

    [Fact]
    public async Task Plano_mostra_o_indice_parcial()
    {
        var resposta = await _client.GetFromJsonAsync<JsonElement>("/api/v1/lab/plano-chamados-abertos");
        Assert.Contains("Aberto", resposta.GetProperty("indiceParcial").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("chamados", resposta.GetProperty("plano").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Health_live_responde()
    {
        var resposta = await _client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, resposta.StatusCode);
    }

    private async Task<JsonElement> CriarComTresUnidades()
    {
        var resposta = await _client.PostAsJsonAsync("/api/v1/contratos", new
        {
            cliente = "Bloco teste",
            valorMensal = 900m,
            unidades = new[]
            {
                new { codigo = "1", bloco = "A" },
                new { codigo = "2", bloco = "A" },
                new { codigo = "3", bloco = "B" }
            }
        });
        resposta.EnsureSuccessStatusCode();
        return await resposta.Content.ReadFromJsonAsync<JsonElement>();
    }
}

public sealed class RegrasETransacao
{
    [Fact]
    public void Inadimplente_aplica_multa_de_dois_por_cento()
    {
        var regra = new RegraComMulta();
        var valor = regra.Calcular(new Contrato { ValorMensal = 1000m, Status = "Inadimplente" });
        Assert.Equal(1020m, valor);
    }

    [Fact]
    public async Task Falha_antes_do_commit_desfaz_contrato_e_outbox()
    {
        await using var banco = await BancoDeTeste.AbrirVazio();
        var servico = new CriarContratoService(banco.Db);

        await Assert.ThrowsAsync<InvalidOperationException>(() => servico.Executar(
            new NovoContrato("Aurora", 10m, [("101", "A")], "corr"),
            CancellationToken.None,
            () => throw new InvalidOperationException("parar")));

        banco.Db.ChangeTracker.Clear();
        Assert.Equal(0, await banco.Db.Contratos.CountAsync());
        Assert.Equal(0, await banco.Db.Outbox.CountAsync());
    }

    [Fact]
    public async Task Inbox_impede_a_segunda_cobranca_da_mesma_mensagem()
    {
        await using var banco = await BancoDeTeste.AbrirVazio();
        var db = banco.Db;
        var contrato = new Contrato
        {
            Id = Guid.NewGuid(),
            Cliente = "Aurora",
            ValorMensal = 80m,
            Status = "Ativo",
            CriadoEm = DateTime.UtcNow
        };
        db.Contratos.Add(contrato);
        await db.SaveChangesAsync();

        var processador = new ProcessadorDeEvento(db, new SeletorDeRegra(new LoggerFalso()));
        var evento = new EventoMensagem(Guid.NewGuid(), TopologiaRabbit.ContratoCriado, contrato.Id, false, "corr");

        Assert.Equal(ResultadoConsumo.Processada, await processador.Processar(evento, mortes: 0, CancellationToken.None));
        Assert.Equal(ResultadoConsumo.Duplicada, await processador.Processar(evento, mortes: 0, CancellationToken.None));
        Assert.Equal(1, await db.Cobrancas.CountAsync());

        var poison = evento with { Falhar = true, MensagemId = Guid.NewGuid() };
        Assert.Equal(ResultadoConsumo.Reencaminhar, await processador.Processar(poison, mortes: 2, CancellationToken.None));
        Assert.Equal(ResultadoConsumo.Estacionar, await processador.Processar(poison, mortes: 3, CancellationToken.None));
        Assert.Equal(1, await db.Cobrancas.CountAsync());
    }

    private sealed class LoggerFalso : Microsoft.Extensions.Logging.ILogger<RegraCobrancaComRastreio>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => false;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}

file static class BancoDeTeste
{
    private const string Admin = "Host=localhost;Port=5432;Database=postgres;Username=predial;Password=predial";

    public static string Criar()
    {
        var nome = "predial_test_" + Guid.NewGuid().ToString("N");
        using var conexao = new NpgsqlConnection(Admin);
        conexao.Open();
        using var comando = conexao.CreateCommand();
        comando.CommandText = $"CREATE DATABASE \"{nome}\"";
        comando.ExecuteNonQuery();
        return nome;
    }

    public static string Conexao(string nome) =>
        $"Host=localhost;Port=5432;Database={nome};Username=predial;Password=predial";

    public static async Task<BancoIsolado> AbrirVazio()
    {
        var nome = Criar();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = Conexao(nome),
            ["Lab:Seed"] = "false"
        }).Build();
        var options = new DbContextOptionsBuilder<PredialDb>();
        BancoExtensions.Configurar(options, config);
        var db = new PredialDb(options.Options);
        await BancoExtensions.PrepararAsync(db, config, CancellationToken.None);
        return new BancoIsolado(nome, db);
    }

    public static void Apagar(string nome)
    {
        using var conexao = new NpgsqlConnection(Admin);
        conexao.Open();
        using (var encerrar = conexao.CreateCommand())
        {
            encerrar.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @nome AND pid <> pg_backend_pid()";
            var parametro = encerrar.CreateParameter();
            parametro.ParameterName = "nome";
            parametro.Value = nome;
            encerrar.Parameters.Add(parametro);
            using var leitor = encerrar.ExecuteReader();
            while (leitor.Read()) { }
        }

        using var apagar = conexao.CreateCommand();
        apagar.CommandText = $"DROP DATABASE IF EXISTS \"{nome}\"";
        apagar.ExecuteNonQuery();
    }
}

file sealed class BancoIsolado(string nome, PredialDb db) : IAsyncDisposable
{
    public PredialDb Db { get; } = db;

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        BancoDeTeste.Apagar(nome);
    }
}
