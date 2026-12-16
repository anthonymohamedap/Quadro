using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service;
using QuadroApp.Service.Interfaces;
using QuadroApp.Service.Pricing;
using System;
using System.IO;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

/// <summary>
/// De eerste opgeslagen planning kent het volgnummer toe aan dezelfde bestelbon.
/// </summary>
public class BestelbonVolgnummerTests
{
    private static BestelbonWorkflowService Sut(IDbContextFactory<AppDbContext> factory)
        => new(factory,
            new PricingService(factory, new VastePrijsInstellingen(), new PricingEngine(), NullLogger<PricingService>.Instance),
            new TestAuthService());

    private static async Task<int> SeedAsync(SqliteTestDatabase scope, int offerteNummer, OfferteStatus status = OfferteStatus.Concept)
    {
        await using var db = await scope.Factory.CreateDbContextAsync();
        var offerte = new Offerte
        {
            OfferteNummer = offerteNummer, Datum = DateTime.Today, Status = status,
            Klant = new Klant { Voornaam = "Test", Achternaam = "Quadro" },
            Regels = { new OfferteRegel { AantalStuks = 1, BreedteCm = 30, HoogteCm = 40, AfgesprokenPrijsExcl = 121m } }
        };
        db.Offertes.Add(offerte);
        await db.SaveChangesAsync();
        return offerte.Id;
    }

    private static async Task<(WerkBonWorkflowService Planning, int WerkBonId, int RegelId)> BevestigAsync(
        SqliteTestDatabase scope, BestelbonWorkflowService bestelbonWorkflow, int offerteId)
    {
        var workflow = new QuadroApp.Service.WorkflowService(scope.Factory,
            NullLogger<QuadroApp.Service.WorkflowService>.Instance, new TestToastService(), bestelbonWorkflow);
        await workflow.ChangeOfferteStatusAsync(offerteId, OfferteStatus.Goedgekeurd);

        await using var db = await scope.Factory.CreateDbContextAsync();
        var werkbon = await db.WerkBonnen.SingleAsync(w => w.OfferteId == offerteId);
        var regel = await db.OfferteRegels.SingleAsync(r => r.OfferteId == offerteId);
        return (new WerkBonWorkflowService(scope.Factory, workflow, bestelbonWorkflow), werkbon.Id, regel.Id);
    }

    [Fact]
    public async Task Bon_voor_het_akkoord_is_voorlopig_zonder_volgnummer()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var id = await SeedAsync(scope, 412);

        var bon = await Sut(scope.Factory).MaakBestelbonVanOfferteAsync(id);

        Assert.True(bon.IsVoorlopig);
        Assert.Null(bon.VolgNr);
        Assert.Equal("V412", bon.BestelbonNummer);
        Assert.Equal("voorlopig · 412", bon.NummerLabel);
    }

    [Fact]
    public async Task Bevestigen_en_opnieuw_openen_laten_de_bestelbon_voorlopig()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var sut = Sut(scope.Factory);
        var id = await SeedAsync(scope, 412, OfferteStatus.Verzonden);
        var voorlopig = await sut.MaakBestelbonVanOfferteAsync(id);

        var (_, werkBonId, _) = await BevestigAsync(scope, sut, id);
        var uitDossier = await sut.MaakBestelbonVanOfferteAsync(id);
        var uitWerkbon = await sut.MaakBestelbonVanWerkBonAsync(werkBonId);

        Assert.All(new[] { uitDossier, uitWerkbon }, bon =>
        {
            Assert.Equal(voorlopig.Id, bon.Id);
            Assert.True(bon.IsVoorlopig);
            Assert.Null(bon.VolgNr);
            Assert.Equal("voorlopig · 412", bon.NummerLabel);
        });
    }

    [Fact]
    public async Task Eerste_planning_nummert_dezelfde_bestelbon_met_besteldatum_vandaag_zonder_gat()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var sut = Sut(scope.Factory);
        var nietGepland = await SeedAsync(scope, 411, OfferteStatus.Verzonden);
        await BevestigAsync(scope, sut, nietGepland);
        var id = await SeedAsync(scope, 412, OfferteStatus.Verzonden);
        var voorlopig = await sut.MaakBestelbonVanOfferteAsync(id);
        var (planning, werkBonId, regelId) = await BevestigAsync(scope, sut, id);

        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var f = await db.Bestelbonnen.FindAsync(voorlopig.Id);
            f!.BestelbonDatum = DateTime.Today.AddDays(-5);
            await db.SaveChangesAsync();
        }

        var dag = DateTime.Today.AddDays(1);
        await planning.PlanRegelMetDagCapaciteitAsync(werkBonId, regelId, dag, 30, 480);

        await using var check = await scope.Factory.CreateDbContextAsync();
        var bon = await check.Bestelbonnen.SingleAsync(b => b.OfferteId == id);
        Assert.Equal(voorlopig.Id, bon.Id);
        Assert.False(bon.IsVoorlopig);
        Assert.Equal(1, bon.VolgNr);
        Assert.Equal($"{DateTime.Today.Year}-1", bon.BestelbonNummer);
        Assert.Equal(DateTime.Today, bon.BestelbonDatum);
        Assert.Equal(dag, (await check.WerkTaken.SingleAsync(t => t.WerkBonId == werkBonId)).GeplandVan.Date);
        Assert.True((await check.Bestelbonnen.SingleAsync(b => b.OfferteId == nietGepland)).IsVoorlopig);
    }

    /// <summary>Klantgesprek 10/12: voorschotfactuur op een voorlopige bon. De vlag "factuur gemaakt in het
    /// externe systeem" en het voorschot moeten de nummering bij de eerste planning overleven.</summary>
    [Fact]
    public async Task Externe_factuur_en_voorschot_op_voorlopige_bon_blijven_na_de_planning()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var sut = Sut(scope.Factory);
        var id = await SeedAsync(scope, 412, OfferteStatus.Verzonden);
        var voorlopig = await sut.MaakBestelbonVanOfferteAsync(id);
        var (planning, werkBonId, regelId) = await BevestigAsync(scope, sut, id);

        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var f = await db.Bestelbonnen.FindAsync(voorlopig.Id);
            f!.HeeftExterneFactuur = true;
            db.Ontvangsten.Add(new Ontvangst
            {
                Soort = OntvangstSoort.Voorschot, OfferteId = id, Datum = DateTime.Today,
                Betaalwijze = Betaalwijze.Cash, BedragIncl = 50m
            });
            await db.SaveChangesAsync();
        }

        var overzichtService = new BetalingsOverzichtService(scope.Factory);
        var voor = Assert.Single(Assert.Single((await overzichtService.GetOverzichtAsync(DateTime.Today, DateTime.Today)).Dagen).Regels);
        Assert.Equal("voorlopig · 412", voor.Bon);
        Assert.True(voor.HeeftExterneFactuur);

        await planning.PlanRegelMetDagCapaciteitAsync(werkBonId, regelId, DateTime.Today.AddDays(1), 30, 480);

        await using var check = await scope.Factory.CreateDbContextAsync();
        var bon = await check.Bestelbonnen.SingleAsync(b => b.OfferteId == id);
        Assert.False(bon.IsVoorlopig);
        Assert.True(bon.HeeftExterneFactuur);

        var dag = Assert.Single((await overzichtService.GetOverzichtAsync(DateTime.Today, DateTime.Today)).Dagen);
        var na = Assert.Single(dag.Regels);
        Assert.Equal(OntvangstSoort.Voorschot, na.Soort);
        Assert.Contains(bon.BestelbonNummer, na.Bon);
        Assert.True(na.HeeftExterneFactuur);
        Assert.Equal(50m, dag.MetExterneFactuur);
        Assert.Equal(50m, dag.Totaal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fout_bij_opslaan_laat_zowel_planning_als_definitief_nummer_ongedaan(bool blokkeerTaak)
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var sut = Sut(scope.Factory);
        var id = await SeedAsync(scope, 412, OfferteStatus.Verzonden);
        var (planning, werkBonId, regelId) = await BevestigAsync(scope, sut, id);

        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            if (db.Database.IsNpgsql())
            {
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE FUNCTION test_stop_opslaan() RETURNS trigger AS $$
                    BEGIN RAISE EXCEPTION 'Testfout bij opslaan'; END;
                    $$ LANGUAGE plpgsql;
                    """);
                if (blokkeerTaak)
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER test_stop_werktaak BEFORE INSERT ON "WerkTaken" FOR EACH ROW
                        EXECUTE FUNCTION test_stop_opslaan();
                        """);
                else
                    await db.Database.ExecuteSqlRawAsync("""
                        CREATE TRIGGER test_stop_volgnummer BEFORE UPDATE OF "VolgNr" ON "Bestelbonnen" FOR EACH ROW
                        WHEN (NEW."VolgNr" IS NOT NULL) EXECUTE FUNCTION test_stop_opslaan();
                        """);
            }
            else if (blokkeerTaak)
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER test_stop_werktaak BEFORE INSERT ON WerkTaken
                    BEGIN SELECT RAISE(ABORT, 'Testfout bij planning'); END;
                    """);
            else
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER test_stop_volgnummer BEFORE UPDATE OF VolgNr ON Bestelbonnen
                    WHEN NEW.VolgNr IS NOT NULL
                    BEGIN SELECT RAISE(ABORT, 'Testfout bij volgnummer'); END;
                    """);
        }

        await Assert.ThrowsAsync<DbUpdateException>(() => planning.PlanRegelMetDagCapaciteitAsync(
            werkBonId, regelId, DateTime.Today.AddDays(1), 30, 480));

        await using var check = await scope.Factory.CreateDbContextAsync();
        Assert.Empty(await check.WerkTaken.ToListAsync());
        Assert.Null((await check.Bestelbonnen.SingleAsync()).VolgNr);
        Assert.Null((await check.Offertes.SingleAsync()).AfhaalDatum);
    }

    [Fact]
    public async Task Eerste_planning_en_herplannen_behouden_een_bestaand_definitief_nummer()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var sut = Sut(scope.Factory);
        var id = await SeedAsync(scope, 412, OfferteStatus.Verzonden);
        var (planning, werkBonId, regelId) = await BevestigAsync(scope, sut, id);
        var oudereDatum = DateTime.Today.AddYears(-1);
        var ouderNummer = $"{oudereDatum.Year}-72";
        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var bon = await db.Bestelbonnen.SingleAsync();
            bon.Jaar = oudereDatum.Year;
            bon.VolgNr = 72;
            bon.BestelbonNummer = ouderNummer;
            bon.BestelbonDatum = oudereDatum;
            await db.SaveChangesAsync();
        }

        await planning.PlanRegelMetDagCapaciteitAsync(werkBonId, regelId, DateTime.Today.AddDays(1), 30, 480);
        await planning.PlanRegelMetDagCapaciteitAsync(werkBonId, regelId, DateTime.Today.AddDays(2), 30, 480);

        await using var check = await scope.Factory.CreateDbContextAsync();
        var bestaand = await check.Bestelbonnen.SingleAsync();
        Assert.Equal(72, bestaand.VolgNr);
        Assert.Equal(ouderNummer, bestaand.BestelbonNummer);
        Assert.Equal(oudereDatum, bestaand.BestelbonDatum);
        Assert.Equal(DateTime.Today.AddDays(2), (await check.WerkTaken.SingleAsync()).GeplandVan.Date);
    }

    [Fact]
    public async Task Voorlopige_bon_afdrukken_telt_niet_mee_voor_de_boekhouding()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var id = await SeedAsync(scope, 412);
        var bon = await Sut(scope.Factory).MaakBestelbonVanOfferteAsync(id);
        var map = Path.Combine(Path.GetTempPath(), "quadro-voorlopig-" + Guid.NewGuid().ToString("N"));
        try
        {
            var result = await new BestelbonExportService(scope.Factory, new[] { new PdfBestelbonExporter() }).AfdrukkenAsync(bon.Id, map);

            Assert.True(result.Success, result.Message);
            Assert.Equal("Bestelbon-V412.pdf", Path.GetFileName(result.BestandPad));
            await using var check = await scope.Factory.CreateDbContextAsync();
            Assert.Equal(BestelbonStatus.Draft, (await check.Bestelbonnen.SingleAsync()).Status);
        }
        finally
        {
            if (Directory.Exists(map)) Directory.Delete(map, recursive: true);
        }
    }

    private sealed class VastePrijsInstellingen : IPricingSettingsProvider
    {
        public Task<decimal> GetUurloonAsync() => Task.FromResult(60m);
        public Task<decimal> GetBtwPercentAsync() => Task.FromResult(21m);
        public Task<decimal> GetDefaultPrijsPerMeterAsync() => Task.FromResult(0m);
        public Task<decimal> GetDefaultWinstFactorAsync() => Task.FromResult(1m);
        public Task<decimal> GetDefaultAfvalPercentageAsync() => Task.FromResult(10m);
    }
}
