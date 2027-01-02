using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuadroApp.Model.DB;
using QuadroApp.Service;
using QuadroApp.Service.Interfaces;
using QuadroApp.Service.Pricing;
using QuadroApp.Validation;
using QuadroApp.ViewModels;
using System;
using System.Linq;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

/// <summary>
/// Een lijst of standaardkader wissen mag bestaande offertes niet raken: de keuze en de prijs
/// blijven staan, ook na opnieuw opslaan. Nieuwe keuzes tonen gewiste lijsten en kaders niet.
/// </summary>
public class OfferteMetGewisteLijstTests
{
    private sealed class GeenOfferteNavigatie : IOfferteNavigationService
    {
        public Task OpenOfferteAsync(int offerteId) => Task.CompletedTask;
        public Task NewOfferteAsync() => Task.CompletedTask;
    }

    private sealed record Ids(int Offerte, int Lijst, int Inleg, int Kader);

    /// <summary>Offerte met een lijst, een inleg en een standaardkader; daarna alle drie gewist.</summary>
    private static async Task<(Ids Ids, decimal Prijs)> SeedEnWisAsync(IDbContextFactory<QuadroApp.Data.AppDbContext> f)
    {
        Ids ids;
        await using (var db = await f.CreateDbContextAsync())
        {
            foreach (var c in "GPDOR")
                db.AfwerkingsGroepen.Add(new AfwerkingsGroep { Code = c, Naam = c.ToString() });
            var lev = new Leverancier { Naam = "ICO" };
            TypeLijst Lijst(string nr, decimal prijs) => new()
                { Artikelnummer = nr, Levcode = nr, Leverancier = lev, BreedteCm = 3, Soort = "HOU", PrijsPerMeter = prijs };
            var lijst = Lijst("L-1", 20m);
            var inleg = Lijst("I-1", 8m);
            var kader = new KantKlaarKader { Naam = "C2", PrijsPerStukExcl = 35m };
            var offerte = new Offerte
            {
                OfferteNummer = 500, Datum = DateTime.Today, Status = OfferteStatus.Concept,
                Klant = new Klant { Voornaam = "Marleen", Achternaam = "Peeters" },
                Regels =
                {
                    new OfferteRegel { Titel = "Trouwfoto", AantalStuks = 1, BreedteCm = 50, HoogteCm = 70,
                                       TypeLijst = lijst, InlegTypeLijst = inleg, InlegBreedteCm = 48, InlegHoogteCm = 68 },
                    new OfferteRegel { Titel = "Poster", AantalStuks = 1, BreedteCm = 30, HoogteCm = 40, KantKlaarKader = kader }
                }
            };
            db.Offertes.Add(offerte);
            await db.SaveChangesAsync();
            ids = new Ids(offerte.Id, lijst.Id, inleg.Id, kader.Id);
        }

        await Pricing(f).BerekenAsync(ids.Offerte);
        await using (var db = await f.CreateDbContextAsync())
        {
            var prijs = await db.Offertes.Where(o => o.Id == ids.Offerte).Select(o => o.TotaalInclBtw).SingleAsync();
            Assert.True(prijs > 0m);

            foreach (var l in await db.TypeLijsten.ToListAsync()) l.IsGearchiveerd = true;
            foreach (var k in await db.KantKlaarKaders.ToListAsync()) k.IsGearchiveerd = true;
            await db.SaveChangesAsync();
            return (ids, prijs);
        }
    }

    [Fact]
    public async Task Opnieuw_opslaan_houdt_gewiste_lijst_inleg_kader_en_prijs()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var f = scope.Factory;
        var (ids, prijs) = await SeedEnWisAsync(f);

        var vm = MaakViewModel(f);
        await vm.InitializeAsync();
        await vm.LoadAsync(ids.Offerte);
        vm.SelectedRegel = vm.Regels.First();
        await vm.SaveCoreAsync(reloadAfterSave: true);
        await vm.SaveCoreAsync(reloadAfterSave: true);
        await Pricing(f).BerekenAsync(ids.Offerte);

        await using var db = await f.CreateDbContextAsync();
        var na = await db.Offertes.Include(o => o.Regels).SingleAsync(o => o.Id == ids.Offerte);
        var regels = na.Regels.OrderBy(r => r.Id).ToList();
        Assert.Equal((prijs, (int?)ids.Lijst, (int?)ids.Inleg, (int?)ids.Kader),
            (na.TotaalInclBtw, regels[0].TypeLijstId, regels[0].InlegTypeLijstId, regels[1].KantKlaarKaderId));
    }

    [Fact]
    public async Task Herberekenen_en_afdrukken_zien_de_gewiste_lijst_en_het_kader()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var f = scope.Factory;
        var (ids, prijs) = await SeedEnWisAsync(f);

        await Pricing(f).BerekenAsync(ids.Offerte);

        await using var db = await f.CreateDbContextAsync();
        var na = await db.Offertes
            .Include(o => o.Regels).ThenInclude(r => r.TypeLijst)
            .Include(o => o.Regels).ThenInclude(r => r.InlegTypeLijst)
            .Include(o => o.Regels).ThenInclude(r => r.KantKlaarKader)
            .SingleAsync(o => o.Id == ids.Offerte);
        var regels = na.Regels.OrderBy(r => r.Id).ToList();
        Assert.Equal((prijs, "L-1", "I-1", "C2"),
            (na.TotaalInclBtw, regels[0].TypeLijst?.Artikelnummer, regels[0].InlegTypeLijst?.Artikelnummer, regels[1].KantKlaarKader?.Naam));
    }

    [Fact]
    public async Task Nieuwe_offerte_toont_geen_gewiste_lijsten_of_kaders()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var f = scope.Factory;
        await SeedEnWisAsync(f);

        var vm = MaakViewModel(f);
        await vm.InitializeAsync();
        await vm.NewAsync();

        Assert.Empty(vm.GefilterdeTypeLijsten);
        Assert.Empty(vm.GefilterdeInlegTypeLijsten);
        Assert.Empty(vm.GefilterdeKantKlaarKaders);
    }

    private static PricingService Pricing(IDbContextFactory<QuadroApp.Data.AppDbContext> f) =>
        new(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);

    private static OfferteViewModel MaakViewModel(IDbContextFactory<QuadroApp.Data.AppDbContext> f)
    {
        var toast = new TestToastService();
        var auth = new TestAuthService();
        var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast);
        var pricing = new PricingService(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);
        var bestelbonWf = new BestelbonWorkflowService(f, pricing, auth);
        return new OfferteViewModel(f, new TestNavigationService(), new TestDialogService(), pricing,
            new OfferteWorkflowService(f, wf), new WerkBonWorkflowService(f, wf), wf, bestelbonWf,
            new BestelbonExportService(f, Array.Empty<IBestelbonExporter>()), new TestFilePickerService(),
            new OfferteValidator(f), toast, new KlantValidator(f), new KlantDialogService(),
            new OntvangstService(f, auth, bestelbonWf), new TestPathOpener(), new GeenOfferteNavigatie(), auth);
    }
}
