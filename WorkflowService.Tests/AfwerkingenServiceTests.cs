using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service;
using QuadroApp.Validation;
using System;
using System.Linq;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

public class AfwerkingenServiceTests
{
    [Fact]
    public async Task Validator_allows_same_family_with_different_color()
    {
        var factory = CreateFactory();
        await SeedAfwerkingAsync(factory, '1', "Blauw");

        var validator = new AfwerkingsOptieValidator(factory);
        var result = await validator.ValidateCreateAsync(new AfwerkingsOptie
        {
            AfwerkingsGroepId = 1,
            Naam = "Familie 1 zwart",
            Volgnummer = '1',
            Kleur = "Zwart"
        });

        Assert.True(result.IsValid);
    }

    [Fact]
    public async Task Validator_rejects_duplicate_color_in_same_family()
    {
        var factory = CreateFactory();
        await SeedAfwerkingAsync(factory, '1', "Blauw");

        var validator = new AfwerkingsOptieValidator(factory);
        var result = await validator.ValidateCreateAsync(new AfwerkingsOptie
        {
            AfwerkingsGroepId = 1,
            Naam = "Familie 1 blauw duplicate",
            Volgnummer = '1',
            Kleur = "Blauw"
        });

        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task SaveOptieAsync_syncs_pricing_across_family_variants()
    {
        var factory = CreateFactory();
        var eersteId = await SeedAfwerkingAsync(factory, '1', "Blauw");
        var tweedeId = await SeedAfwerkingAsync(factory, '1', "Rood");

        var service = new AfwerkingenService(factory, new TestAuthService());

        await service.SaveOptieAsync(new AfwerkingsOptie
        {
            Id = eersteId,
            AfwerkingsGroepId = 1,
            Naam = "Familie 1 blauw",
            Volgnummer = '1',
            Kleur = "Blauw",
            KostprijsPerM2 = 12.5m,
            WinstMarge = 0.35m,
            AfvalPercentage = 4m,
            VasteKost = 7m,
            WerkMinuten = 20
        });

        await using var db = await factory.CreateDbContextAsync();
        var opties = await db.AfwerkingsOpties
            .Where(x => x.Id == eersteId || x.Id == tweedeId)
            .OrderBy(x => x.Kleur)
            .ToListAsync();

        Assert.Equal(2, opties.Count);
        Assert.All(opties, optie =>
        {
            Assert.Equal(12.5m, optie.KostprijsPerM2);
            Assert.Equal(0.35m, optie.WinstMarge);
            Assert.Equal(4m, optie.AfvalPercentage);
            Assert.Equal(7m, optie.VasteKost);
            Assert.Equal(20, optie.WerkMinuten);
        });
    }

    [Fact]
    public async Task Nieuwe_optie_lukt_nadat_alle_opties_verwijderd_zijn()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var groepId = await MaakGroepAsync(scope.Factory);
        var service = new AfwerkingenService(scope.Factory, new TestAuthService());

        var eerste = await service.CreateNieuweOptieAsync(groepId);
        var tweede = await service.CreateNieuweOptieAsync(groepId);
        await service.DeleteOptieAsync(eerste);
        await service.DeleteOptieAsync(tweede);

        var nieuw = await service.CreateNieuweOptieAsync(groepId);

        Assert.Equal('1', nieuw.Volgnummer);
        Assert.Equal(nieuw.Id, Assert.Single(await service.GetOptiesAsync(groepId)).Id);

        // De verwijderde opties blijven bestaan voor oude offertes.
        await using var db = await scope.Factory.CreateDbContextAsync();
        Assert.Equal(2, await db.AfwerkingsOpties.IgnoreQueryFilters().CountAsync(o => o.IsGearchiveerd));
    }

    [Fact]
    public async Task Volgnummer_van_verwijderde_optie_kan_opnieuw_gekozen_worden()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var groepId = await MaakGroepAsync(scope.Factory);
        var service = new AfwerkingenService(scope.Factory, new TestAuthService());

        var eerste = await service.CreateNieuweOptieAsync(groepId);
        var tweede = await service.CreateNieuweOptieAsync(groepId);
        await service.DeleteOptieAsync(eerste);

        tweede.Volgnummer = '1';
        await service.SaveOptieAsync(tweede);

        Assert.Equal('1', Assert.Single(await service.GetOptiesAsync(groepId)).Volgnummer);
    }

    [Fact]
    public async Task Twee_zichtbare_opties_met_zelfde_volgnummer_en_kleur_blijven_geweigerd()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var groepId = await MaakGroepAsync(scope.Factory);
        var service = new AfwerkingenService(scope.Factory, new TestAuthService());

        await service.CreateNieuweOptieAsync(groepId);
        var tweede = await service.CreateNieuweOptieAsync(groepId);

        tweede.Volgnummer = '1';
        await Assert.ThrowsAsync<DbUpdateException>(() => service.SaveOptieAsync(tweede));
    }

    [Fact]
    public async Task Volle_groep_geeft_duidelijke_melding_en_vult_een_gat_opnieuw_op()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var groepId = await MaakGroepAsync(scope.Factory);
        var service = new AfwerkingenService(scope.Factory, new TestAuthService());

        for (var i = 0; i < 20; i++)
            await service.CreateNieuweOptieAsync(groepId);

        var fout = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateNieuweOptieAsync(groepId));
        Assert.Contains("in gebruik", fout.Message);

        var vijfde = (await service.GetOptiesAsync(groepId)).Single(o => o.Volgnummer == '5');
        await service.DeleteOptieAsync(vijfde);

        Assert.Equal('5', (await service.CreateNieuweOptieAsync(groepId)).Volgnummer);
    }

    [Fact]
    public async Task Migratie_geeft_volgnummer_van_eerder_verwijderde_opties_vrij()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new PooledDbContextFactory<AppDbContext>(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var migraties = db.Database.GetMigrations().ToList();
            var index = migraties.FindIndex(m => m.EndsWith("_AfwerkingVolgnummerVrijNaArchief", StringComparison.Ordinal));
            Assert.True(index > 0, "Migratie AfwerkingVolgnummerVrijNaArchief ontbreekt.");

            var migrator = db.GetInfrastructure().GetRequiredService<IMigrator>();
            await migrator.MigrateAsync(migraties[index - 1]);
        }

        var groepId = await MaakGroepAsync(factory);
        var service = new AfwerkingenService(factory, new TestAuthService());
        await service.DeleteOptieAsync(await service.CreateNieuweOptieAsync(groepId));

        // Zo zag Veerle het: de lijst is leeg, maar nummer 1 is nog bezet.
        await Assert.ThrowsAsync<DbUpdateException>(() => service.CreateNieuweOptieAsync(groepId));

        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();

        Assert.Equal('1', (await service.CreateNieuweOptieAsync(groepId)).Volgnummer);
    }

    private static async Task<int> MaakGroepAsync(IDbContextFactory<AppDbContext> factory)
    {
        await using var db = await factory.CreateDbContextAsync();
        var groep = new AfwerkingsGroep { Code = 'D', Naam = "Diepte kern" };
        db.AfwerkingsGroepen.Add(groep);
        await db.SaveChangesAsync();
        return groep.Id;
    }

    private static IDbContextFactory<AppDbContext> CreateFactory()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        return new PooledDbContextFactory<AppDbContext>(options);
    }

    private static async Task<int> SeedAfwerkingAsync(IDbContextFactory<AppDbContext> factory, char volgnummer, string kleur)
    {
        await using var db = await factory.CreateDbContextAsync();

        if (!await db.AfwerkingsGroepen.AnyAsync(x => x.Id == 1))
        {
            db.AfwerkingsGroepen.Add(new AfwerkingsGroep
            {
                Id = 1,
                Code = 'G',
                Naam = "Glas"
            });
            await db.SaveChangesAsync();
        }

        var optie = new AfwerkingsOptie
        {
            AfwerkingsGroepId = 1,
            Naam = $"Familie {volgnummer} {kleur}",
            Volgnummer = volgnummer,
            Kleur = kleur,
            KostprijsPerM2 = 5m,
            WinstMarge = 0.25m,
            AfvalPercentage = 1m,
            VasteKost = 2m,
            WerkMinuten = 10
        };

        db.AfwerkingsOpties.Add(optie);
        await db.SaveChangesAsync();
        return optie.Id;
    }
}
