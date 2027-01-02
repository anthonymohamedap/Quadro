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
/// Een afwerking wissen mag bestaande offertes niet raken: de afwerking, haar variant en haar prijs
/// blijven staan, ook na opnieuw opslaan. Nieuwe keuzes tonen gewiste afwerkingen niet.
/// </summary>
public class OfferteMetGewisteAfwerkingTests
{
    private sealed class GeenOfferteNavigatie : IOfferteNavigationService
    {
        public Task OpenOfferteAsync(int offerteId) => Task.CompletedTask;
        public Task NewOfferteAsync() => Task.CompletedTask;
    }

    private sealed record Ids(int Offerte, int Groep, int Optie, int Variant);

    /// <summary>Offerte met op elke plaats een afwerking met variant; daarna alle afwerkingen gewist.</summary>
    private static async Task<(Ids Ids, decimal Prijs)> SeedEnWisAsync(IDbContextFactory<QuadroApp.Data.AppDbContext> f)
    {
        AfwerkingsOptie Optie(AfwerkingsGroep g, string naam) => new()
        {
            AfwerkingsGroep = g, Naam = naam, Volgnummer = '1', VasteKost = 10m, WinstMarge = 1m,
            Varianten = { new AfwerkingsVariant { Beschrijving = "Zwart", IsStandaard = true, IsActief = true },
                          new AfwerkingsVariant { Beschrijving = "Brons", IsActief = true } }
        };

        Ids ids;
        await using (var db = await f.CreateDbContextAsync())
        {
            var groepen = new[] { ('G', "Glas"), ('P', "Passe-partout"), ('D', "Diepte"), ('O', "Opkleven"), ('R', "Rug") }
                .ToDictionary(x => x.Item1, x => new AfwerkingsGroep { Code = x.Item1, Naam = x.Item2 });
            var opties = groepen.ToDictionary(g => g.Key, g => Optie(g.Value, g.Value.Naam + " A"));
            db.AddRange(opties.Values);
            await db.SaveChangesAsync();

            AfwerkingsVariant Brons(char c) => opties[c].Varianten.Single(v => v.Beschrijving == "Brons");
            var offerte = new Offerte
            {
                OfferteNummer = 500, Datum = DateTime.Today, Status = OfferteStatus.Concept,
                Klant = new Klant { Voornaam = "Marleen", Achternaam = "Peeters" },
                Regels =
                {
                    new OfferteRegel
                    {
                        Titel = "Trouwfoto", AantalStuks = 1, BreedteCm = 50, HoogteCm = 70,
                        Glas = opties['G'], GlasVariant = Brons('G'),
                        PassePartout1 = opties['P'], PassePartout1Variant = Brons('P'),
                        PassePartout2 = opties['P'], PassePartout2Variant = Brons('P'),
                        DiepteKern = opties['D'], DiepteKernVariant = Brons('D'),
                        Opkleven = opties['O'], OpklevenVariant = Brons('O'),
                        Rug = opties['R'], RugVariant = Brons('R')
                    }
                }
            };
            db.Offertes.Add(offerte);
            await db.SaveChangesAsync();
            ids = new Ids(offerte.Id, groepen['D'].Id, opties['D'].Id, Brons('D').Id);
        }

        await Pricing(f).BerekenAsync(ids.Offerte);
        decimal prijs;
        await using (var db = await f.CreateDbContextAsync())
            prijs = await db.Offertes.Where(o => o.Id == ids.Offerte).Select(o => o.TotaalInclBtw).SingleAsync();
        Assert.True(prijs > 0m);

        var service = new AfwerkingenService(f, new TestAuthService());
        foreach (var o in await service.GetOptiesAsync(null))
            await service.DeleteOptieAsync(o);
        Assert.Empty(await service.GetOptiesAsync(null));
        return (ids, prijs);
    }

    [Fact]
    public async Task Opnieuw_opslaan_houdt_gewiste_afwerkingen_varianten_en_prijs()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var f = scope.Factory;
        var (ids, prijs) = await SeedEnWisAsync(f);

        var vm = MaakViewModel(f);
        await vm.InitializeAsync();
        await vm.LoadAsync(ids.Offerte);
        vm.SelectedRegel = vm.Regels.Single();

        // De keuzelijsten bevatten de gewiste afwerking, anders wist het scherm de keuze zelf.
        Assert.Contains(vm.SelectedDiepteNaam!, vm.DiepteNamen);
        Assert.Contains(vm.SelectedRegelDiepteVariant!, vm.DiepteVariantLijst);

        await vm.SaveCoreAsync(reloadAfterSave: true);
        await vm.SaveCoreAsync(reloadAfterSave: true);

        await using var db = await f.CreateDbContextAsync();
        var na = await db.Offertes.Include(o => o.Regels).SingleAsync(o => o.Id == ids.Offerte);
        var regel = na.Regels.Single();
        Assert.All(new[] { regel.GlasId, regel.PassePartout1Id, regel.PassePartout2Id, regel.OpklevenId, regel.RugId,
                           regel.GlasVariantId, regel.PassePartout1VariantId, regel.PassePartout2VariantId,
                           regel.OpklevenVariantId, regel.RugVariantId }, id => Assert.NotNull(id));
        Assert.Equal(ids.Optie, regel.DiepteKernId);
        Assert.Equal(ids.Variant, regel.DiepteKernVariantId);
        Assert.Equal(prijs, na.TotaalInclBtw);
    }

    [Fact]
    public async Task Herberekenen_en_afdrukken_zien_de_gewiste_afwerking()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var f = scope.Factory;
        var (ids, prijs) = await SeedEnWisAsync(f);

        await Pricing(f).BerekenAsync(ids.Offerte);

        await using var db = await f.CreateDbContextAsync();
        var na = await db.Offertes
            .Include(o => o.Regels).ThenInclude(r => r.DiepteKern)
            .Include(o => o.Regels).ThenInclude(r => r.DiepteKernVariant)
            .SingleAsync(o => o.Id == ids.Offerte);
        Assert.Equal(prijs, na.TotaalInclBtw);
        Assert.Contains("Diepte A (Brons)", na.Regels.Single().AfwerkingSamenvatting);
    }

    [Fact]
    public async Task Nieuwe_offerte_toont_geen_gewiste_afwerkingen()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var f = scope.Factory;
        await SeedEnWisAsync(f);

        var vm = MaakViewModel(f);
        await vm.InitializeAsync();
        await vm.NewAsync();

        Assert.Empty(vm.DiepteNamen);
        Assert.Empty(vm.GlasNamen);
    }

    [Fact]
    public async Task Zelfde_naam_opnieuw_gemaakt_kiest_de_nieuwe_en_laat_de_oude_regel_staan()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var f = scope.Factory;
        var (ids, _) = await SeedEnWisAsync(f);
        var service = new AfwerkingenService(f, new TestAuthService());
        var nieuw = await service.CreateNieuweOptieAsync(ids.Groep);
        nieuw.Naam = "Diepte A";
        await service.SaveOptieAsync(nieuw);

        var vm = MaakViewModel(f);
        await vm.InitializeAsync();
        await vm.LoadAsync(ids.Offerte);

        vm.SelectedRegel = vm.Regels.Single();
        Assert.Equal(ids.Optie, vm.SelectedRegelDiepte!.Id);

        vm.RegelToevoegenCommand.Execute(null);
        vm.SelectedRegel = vm.Regels.Last();
        vm.SelectedDiepteNaam = "Diepte A";

        Assert.Equal(nieuw.Id, vm.SelectedRegelDiepte!.Id);
        Assert.Equal(ids.Optie, vm.Regels.First().DiepteKernId);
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
