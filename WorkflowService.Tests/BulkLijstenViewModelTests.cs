using QuadroApp.Model.DB;
using QuadroApp.Validation;
using QuadroApp.ViewModels;
using System.Linq;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

public sealed class BulkLijstenViewModelTests
{
    [Fact]
    public async Task ExecuteActionAsync_werkt_meerdere_velden_bij()
    {
        var factory = DbFactoryBuilder.CreateInMemoryFactory();
        var validator = new TypeLijstValidator(factory);
        var toast = new TestToastService();

        var leverancierA = await SeedData.AddLeverancierAsync(factory, "Lev A");
        var leverancierB = await SeedData.AddLeverancierAsync(factory, "Lev B");
        var lijst1 = await SeedData.AddTypeLijstAsync(factory, "ART-001", leverancierA.Naam);
        var lijst2 = await SeedData.AddTypeLijstAsync(factory, "ART-002", leverancierA.Naam);
        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            var bestaandeLijst = await seedDb.TypeLijsten.FindAsync(lijst1.Id);
            bestaandeLijst!.InventarisKost = 48.75m;
            await seedDb.SaveChangesAsync();
        }

        var auth = new WorkflowService.Tests.TestInfrastructure.TestAuthService();
        var vm = new BulkLijstenViewModel(factory, validator, toast, auth);
        await vm.InitializeAsync();
        vm.UpdateSelectedLijsten(vm.FilteredLijsten.Where(x => x.Id == lijst1.Id || x.Id == lijst2.Id));

        vm.LeverancierVeld.Bijwerken = true;
        vm.LeverancierVeld.Waarde = leverancierB;
        vm.SoortVeld.Bijwerken = true;
        vm.SoortVeld.Waarde = "PVC";
        vm.BijwerkPrijsPerMeter = true;
        vm.GebruikPercentage = true;
        vm.PrijsWijzigingPct = 10m;
        vm.VasteKostVeld.Bijwerken = true;
        vm.VasteKostVeld.Waarde = 4.25m;
        vm.IsDealerVeld.Bijwerken = true;
        vm.IsDealerVeld.Waarde = true;

        await vm.ExecuteActionCommand.ExecuteAsync(null);

        await using var db = await factory.CreateDbContextAsync();
        var lijsten = db.TypeLijsten.Where(x => x.Id == lijst1.Id || x.Id == lijst2.Id).ToList();

        Assert.All(lijsten, lijst =>
        {
            Assert.Equal(leverancierB.Id, lijst.LeverancierId);
            Assert.Equal("PVC", lijst.Soort);
            Assert.Equal(11m, lijst.PrijsPerMeter);
            Assert.Equal(4.25m, lijst.VasteKost);
            Assert.True(lijst.IsDealer);
        });
        Assert.Equal(48.75m, lijsten.Single(l => l.Id == lijst1.Id).InventarisKost);

        Assert.Contains(toast.SuccessMessages, message => message.Contains("prijs per meter", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExecuteActionAsync_zonder_prijsrechten_wijzigt_niets()
    {
        var factory = DbFactoryBuilder.CreateInMemoryFactory();
        var validator = new TypeLijstValidator(factory);
        var toast = new TestToastService();

        var lev = await SeedData.AddLeverancierAsync(factory, "Lev A");
        var lijst = await SeedData.AddTypeLijstAsync(factory, "ART-001", lev.Naam);

        var auth = new WorkflowService.Tests.TestInfrastructure.TestAuthService { AlleRechten = false };
        var vm = new BulkLijstenViewModel(factory, validator, toast, auth);
        await vm.InitializeAsync();
        vm.UpdateSelectedLijsten(vm.FilteredLijsten.Where(x => x.Id == lijst.Id));
        vm.SoortVeld.Bijwerken = true;
        vm.SoortVeld.Waarde = "GEWIJZIGD";

        await vm.ExecuteActionCommand.ExecuteAsync(null);

        await using var db = await factory.CreateDbContextAsync();
        var na = db.TypeLijsten.Single(x => x.Id == lijst.Id);
        Assert.NotEqual("GEWIJZIGD", na.Soort); // geweigerd, ongewijzigd
    }

    [Fact]
    public async Task ExecuteActionAsync_blokkeert_dubbele_artikelnummers_in_batch()
    {
        var factory = DbFactoryBuilder.CreateInMemoryFactory();
        var validator = new TypeLijstValidator(factory);
        var toast = new TestToastService();

        var lijst1 = await SeedData.AddTypeLijstAsync(factory, "ART-100");
        var lijst2 = await SeedData.AddTypeLijstAsync(factory, "ART-200");

        var vm = new BulkLijstenViewModel(factory, validator, toast, new WorkflowService.Tests.TestInfrastructure.TestAuthService());
        await vm.InitializeAsync();
        vm.UpdateSelectedLijsten(vm.FilteredLijsten.Where(x => x.Id == lijst1.Id || x.Id == lijst2.Id));

        vm.ArtikelnummerVeld.Bijwerken = true;
        vm.ArtikelnummerVeld.Waarde = "ART-DUBBEL";

        await vm.ExecuteActionCommand.ExecuteAsync(null);

        await using var db = await factory.CreateDbContextAsync();
        var dbLijst1 = await db.TypeLijsten.FindAsync(lijst1.Id);
        var dbLijst2 = await db.TypeLijsten.FindAsync(lijst2.Id);

        Assert.Equal("ART-100", dbLijst1!.Artikelnummer);
        Assert.Equal("ART-200", dbLijst2!.Artikelnummer);
        Assert.Contains(toast.ErrorMessages, message => message.Contains("dubbele artikelnummer", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExecuteActionAsync_werkt_minimumvoorraad_bij_ondanks_ontbrekende_levcode()
    {
        var factory = DbFactoryBuilder.CreateInMemoryFactory();
        var validator = new TypeLijstValidator(factory);
        var toast = new TestToastService();

        var lijst = await SeedData.AddTypeLijstAsync(factory, "ART-300");

        await using (var db = await factory.CreateDbContextAsync())
        {
            var dbLijst = await db.TypeLijsten.FindAsync(lijst.Id);
            dbLijst!.Levcode = string.Empty;
            await db.SaveChangesAsync();
        }

        var vm = new BulkLijstenViewModel(factory, validator, toast, new WorkflowService.Tests.TestInfrastructure.TestAuthService());
        await vm.InitializeAsync();
        vm.UpdateSelectedLijsten(vm.FilteredLijsten.Where(x => x.Id == lijst.Id));

        vm.MinimumVoorraadVeld.Bijwerken = true;
        vm.MinimumVoorraadVeld.Waarde = 12.5m;

        await vm.ExecuteActionCommand.ExecuteAsync(null);

        await using var checkDb = await factory.CreateDbContextAsync();
        var bijgewerkteLijst = await checkDb.TypeLijsten.FindAsync(lijst.Id);

        Assert.NotNull(bijgewerkteLijst);
        Assert.Equal(12.5m, bijgewerkteLijst!.MinimumVoorraad);
        Assert.DoesNotContain(toast.ErrorMessages, message => message.Contains("Levcode is verplicht", System.StringComparison.OrdinalIgnoreCase));
        Assert.Contains(toast.SuccessMessages, message => message.Contains("minimumvoorraad", System.StringComparison.OrdinalIgnoreCase));
    }
}
