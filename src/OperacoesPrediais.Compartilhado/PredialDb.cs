using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace OperacoesPrediais;

public sealed class Contrato
{
    public Guid Id { get; set; }
    public string Cliente { get; set; } = "";
    public decimal ValorMensal { get; set; }
    public string Status { get; set; } = "Ativo";
    public DateTime CriadoEm { get; set; }
    public List<Unidade> Unidades { get; set; } = [];
}

public sealed class Unidade
{
    public Guid Id { get; set; }
    public Guid ContratoId { get; set; }
    public Contrato Contrato { get; set; } = null!;
    public string Codigo { get; set; } = "";
    public string Bloco { get; set; } = "";
    public List<Chamado> Chamados { get; set; } = [];
}

public sealed class Chamado
{
    public Guid Id { get; set; }
    public Guid UnidadeId { get; set; }
    public Unidade Unidade { get; set; } = null!;
    public string Titulo { get; set; } = "";
    public string Status { get; set; } = "Aberto";
    public DateTime AbertoEm { get; set; }
}

public sealed class Cobranca
{
    public Guid Id { get; set; }
    public Guid ContratoId { get; set; }
    public Guid? MensagemId { get; set; }
    public decimal Valor { get; set; }
    public string Regra { get; set; } = "";
    public DateTime CriadaEm { get; set; }
}

public sealed class OutboxMessage
{
    public Guid Id { get; set; }
    public string Tipo { get; set; } = "";
    public string Payload { get; set; } = "";
    public string CorrelationId { get; set; } = "";
    public DateTime CriadaEm { get; set; }
    public DateTime? PublicadaEm { get; set; }
    public string? Erro { get; set; }
}

public sealed class InboxMessage
{
    public Guid Id { get; set; }
    public Guid MensagemId { get; set; }
    public string Consumidor { get; set; } = "";
    public DateTime ProcessadaEm { get; set; }
}

public sealed class PredialDb(DbContextOptions<PredialDb> options) : DbContext(options)
{
    public DbSet<Contrato> Contratos => Set<Contrato>();
    public DbSet<Unidade> Unidades => Set<Unidade>();
    public DbSet<Chamado> Chamados => Set<Chamado>();
    public DbSet<Cobranca> Cobrancas => Set<Cobranca>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Contrato>().ToTable("contratos");
        modelBuilder.Entity<Unidade>().ToTable("unidades");
        modelBuilder.Entity<Chamado>().ToTable("chamados");
        modelBuilder.Entity<Cobranca>().ToTable("cobrancas");
        modelBuilder.Entity<OutboxMessage>().ToTable("outbox");
        modelBuilder.Entity<InboxMessage>().ToTable("inbox");

        modelBuilder.Entity<Contrato>().Property(c => c.ValorMensal).HasPrecision(12, 2);
        modelBuilder.Entity<Cobranca>().Property(c => c.Valor).HasPrecision(12, 2);
        modelBuilder.Entity<Cobranca>().HasIndex(c => c.MensagemId).IsUnique();

        modelBuilder.Entity<InboxMessage>()
            .HasIndex(i => new { i.MensagemId, i.Consumidor })
            .IsUnique();

        modelBuilder.Entity<Chamado>()
            .HasIndex(c => new { c.UnidadeId, c.AbertoEm })
            .HasFilter("\"status\" = 'Aberto'")
            .HasDatabaseName("ix_chamados_abertos");

        modelBuilder.Entity<OutboxMessage>().HasIndex(o => o.PublicadaEm);
    }
}

public static class IdsDemo
{
    public static readonly Guid Contrato = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid Unidade = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid UnidadeB = Guid.Parse("33333333-3333-3333-3333-333333333333");
    public static readonly Guid UnidadeC = Guid.Parse("44444444-4444-4444-4444-444444444444");
}

public static class BancoExtensions
{
    public static bool Flag(IConfiguration config, string chave, bool padrao)
    {
        var bruto = config[chave];
        return string.IsNullOrWhiteSpace(bruto)
            ? padrao
            : bool.TryParse(bruto, out var valor) ? valor : padrao;
    }

    public static void Configurar(DbContextOptionsBuilder options, IConfiguration config)
    {
        var conexao = config.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Defina ConnectionStrings:Postgres.");

        options.UseNpgsql(conexao, npgsql =>
            npgsql.MigrationsAssembly(typeof(PredialDb).Assembly.GetName().Name));
        options.UseSnakeCaseNamingConvention();
    }

    public static async Task PrepararAsync(PredialDb db, IConfiguration config, CancellationToken ct)
    {
        await db.Database.MigrateAsync(ct);

        if (!Flag(config, "Lab:Seed", padrao: true))
            return;

        await SemearLaboratorio.ExecutarAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("ANALYZE chamados;", ct);
    }
}
