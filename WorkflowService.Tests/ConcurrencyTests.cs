using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

/// <summary>
/// US-38 — bewaakt de concurrency-hardening: het RowVersion-token op TypeLijst
/// (voorraad read-modify-write) en de unieke bestelbonnummer-constraints.
///
/// Op PostgreSQL is xmin (PgVersie) het token; op SQLite hoogt AppDbContext.SaveChangesAsync
/// RowVersion zelf op, zodat een verouderde kopie opslaan ook daar een conflict geeft.
/// (De tests draaien ook tegen PostgreSQL als QUADRO_TEST_PG gezet is, zie DbFactoryBuilder.)
/// </summary>
public class ConcurrencyTests
{
    // ── Model-metadata: bewaakt dat de wiring niet stilletjes wegvalt ──────────

    [Fact]
    public async Task TypeLijst_RowVersion_is_concurrency_token()
    {
        await using var dbScope = await DbFactoryBuilder.CreateSqliteAsync();
        await using var db = await dbScope.Factory.CreateDbContextAsync();

        var token = db.Database.IsNpgsql() ? nameof(TypeLijst.PgVersie) : nameof(TypeLijst.RowVersion);
        var prop = db.Model.FindEntityType(typeof(TypeLijst))!.FindProperty(token);

        Assert.NotNull(prop);
        Assert.True(prop!.IsConcurrencyToken, $"TypeLijst.{token} moet een concurrency-token zijn (US-38).");
    }

    [Fact]
    public async Task Verouderde_kopie_opslaan_geeft_een_conflict_op_elke_database()
    {
        // Vroeger enkel op PostgreSQL: op SQLite bleef RowVersion NULL en won de laatste stil.
        await using var dbScope = await DbFactoryBuilder.CreateSqliteAsync();
        int id;
        await using (var db = await dbScope.Factory.CreateDbContextAsync())
        {
            var lijst = new TypeLijst { Artikelnummer = "T-1", Levcode = "X", Soort = "Hout" };
            db.TypeLijsten.Add(lijst);
            await db.SaveChangesAsync();
            id = lijst.Id;
        }

        await using var a = await dbScope.Factory.CreateDbContextAsync();
        await using var b = await dbScope.Factory.CreateDbContextAsync();
        var inA = await a.TypeLijsten.SingleAsync(l => l.Id == id);
        var inB = await b.TypeLijsten.SingleAsync(l => l.Id == id);

        inA.GereserveerdeVoorraadMeter = 3m;
        await a.SaveChangesAsync();

        inB.Opmerking = "verouderde kopie";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync());
    }

    [Fact]
    public async Task Bestelbon_has_unique_indexes_on_number_fields()
    {
        await using var dbScope = await DbFactoryBuilder.CreateSqliteAsync();
        await using var db = await dbScope.Factory.CreateDbContextAsync();

        var entity = db.Model.FindEntityType(typeof(Bestelbon))!;
        var indexes = entity.GetIndexes().ToList();

        Assert.Contains(indexes, i =>
            i.IsUnique &&
            i.Properties.Count == 1 &&
            i.Properties[0].Name == nameof(Bestelbon.BestelbonNummer));

        Assert.Contains(indexes, i =>
            i.IsUnique &&
            i.Properties.Count == 2 &&
            i.Properties.Any(p => p.Name == nameof(Bestelbon.Jaar)) &&
            i.Properties.Any(p => p.Name == nameof(Bestelbon.VolgNr)));
    }

    // ── Runtime: de unieke index wordt door de database afgedwongen ────────────

    [Fact]
    public async Task Duplicate_BestelbonNummer_is_rejected()
    {
        await using var dbScope = await DbFactoryBuilder.CreateSqliteAsync();
        var factory = dbScope.Factory;

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Bestelbonnen.Add(NieuweBestelbon("2026-1", jaar: 2026, volgNr: 1));
            await db.SaveChangesAsync();
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            // Zelfde nummer, ander (Jaar, VolgNr) → alleen de BestelbonNummer-index botst.
            db.Bestelbonnen.Add(NieuweBestelbon("2026-1", jaar: 2026, volgNr: 2));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task Duplicate_Jaar_VolgNr_is_rejected()
    {
        await using var dbScope = await DbFactoryBuilder.CreateSqliteAsync();
        var factory = dbScope.Factory;

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Bestelbonnen.Add(NieuweBestelbon("2026-1", jaar: 2026, volgNr: 1));
            await db.SaveChangesAsync();
        }

        await using (var db = await factory.CreateDbContextAsync())
        {
            // Ander nummer, zelfde (Jaar, VolgNr) → de (Jaar, VolgNr)-index botst.
            db.Bestelbonnen.Add(NieuweBestelbon("2026-999", jaar: 2026, volgNr: 1));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    private static Bestelbon NieuweBestelbon(string nummer, int jaar, int volgNr) => new()
    {
        BestelbonNummer = nummer,
        Jaar = jaar,
        VolgNr = volgNr,
        DocumentType = "Bestelbon",
        KlantNaam = "Testklant",
        BestelbonDatum = new DateTime(jaar, 1, 1),
        Status = BestelbonStatus.Draft
    };
}
