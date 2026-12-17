using Microsoft.EntityFrameworkCore;

namespace OperacoesPrediais;

public static class SemearLaboratorio
{
    public static async Task ExecutarAsync(PredialDb db, CancellationToken ct)
    {
        if (await db.Contratos.AnyAsync(c => c.Id == IdsDemo.Contrato, ct))
            return;

        var agora = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var contrato = new Contrato
        {
            Id = IdsDemo.Contrato,
            Cliente = "Condomínio Aurora",
            ValorMensal = 3200m,
            Status = "Ativo",
            CriadoEm = agora,
            Unidades =
            [
                new Unidade { Id = IdsDemo.Unidade, Codigo = "101", Bloco = "A" },
                new Unidade { Id = IdsDemo.UnidadeB, Codigo = "102", Bloco = "A" },
                new Unidade { Id = IdsDemo.UnidadeC, Codigo = "201", Bloco = "B" }
            ]
        };

        db.Contratos.Add(contrato);

        for (var i = 0; i < 1500; i++)
        {
            db.Chamados.Add(new Chamado
            {
                Id = Guid.NewGuid(),
                UnidadeId = IdsDemo.Unidade,
                Titulo = i % 2 == 0 ? "Vazamento" : "Portão",
                Status = "Aberto",
                AbertoEm = agora.AddMinutes(i)
            });
        }

        for (var i = 0; i < 200; i++)
        {
            db.Chamados.Add(new Chamado
            {
                Id = Guid.NewGuid(),
                UnidadeId = IdsDemo.Unidade,
                Titulo = "Encerrado na seed",
                Status = "Encerrado",
                AbertoEm = agora.AddMinutes(-i)
            });
        }

        for (var i = 0; i < 5; i++)
        {
            db.Chamados.Add(new Chamado
            {
                Id = Guid.NewGuid(),
                UnidadeId = IdsDemo.UnidadeB,
                Titulo = "Lâmpada",
                Status = "Aberto",
                AbertoEm = agora.AddHours(i)
            });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
        }
    }
}
