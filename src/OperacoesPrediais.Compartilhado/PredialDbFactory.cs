using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace OperacoesPrediais;

public sealed class PredialDbFactory : IDesignTimeDbContextFactory<PredialDb>
{
    public PredialDb CreateDbContext(string[] args)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = "Host=localhost;Port=5432;Database=predial;Username=predial;Password=predial"
            })
            .Build();

        var options = new DbContextOptionsBuilder<PredialDb>();
        BancoExtensions.Configurar(options, config);
        return new PredialDb(options.Options);
    }
}
