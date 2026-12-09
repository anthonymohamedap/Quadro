using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Model.Import;
using QuadroApp.Service.Import;
using QuadroApp.ViewModels;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

public class LijstenImportOntbrekendeVeldenTests
{
    [Fact]
    public async Task Alleen_artikelnummer_volstaat_en_een_vraagteken_blokkeert_de_rij()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var definitie = MaakDefinitie(scope.Factory);
        await using var bestand = MaakExcel(blad =>
        {
            blad.Cell("A1").Value = "Code";
            blad.Cell("A2").Value = "DEMO-01";
            blad.Cell("A3").Value = "?";
            blad.Cell("A4").Value = "DEMO-?";
        });

        var voorbeeld = await definitie.DryRunAsync(bestand, CancellationToken.None);
        Assert.Equal(1, voorbeeld.Summary.ValidRows);
        Assert.Equal(1, voorbeeld.Summary.InsertCount);
        Assert.Equal(0, voorbeeld.Summary.UpdateCount);
        Assert.All(voorbeeld.Rows.Where(rij => !rij.IsValid), rij =>
            Assert.Contains(rij.Issues, issue =>
                issue.ColumnName == "Artikelnummer" && issue.Message.Contains("vraagteken")));

        var resultaat = await definitie.CommitAsync(voorbeeld, CancellationToken.None);
        Assert.Equal(1, resultaat.Inserted);
        Assert.Equal(2, resultaat.Skipped);
        await using var db = await scope.Factory.CreateDbContextAsync();
        var lijst = await db.TypeLijsten.SingleAsync();
        Assert.Equal("DEMO-01", lijst.Artikelnummer);
        Assert.Null(lijst.LeverancierId);
        Assert.Equal(string.Empty, lijst.Levcode);
        Assert.Empty(await db.Leveranciers.ToListAsync());
    }

    [Fact]
    public async Task Herimport_behoudt_lege_velden_en_neemt_een_ingevulde_nul_over()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var definitie = MaakDefinitie(scope.Factory);
        await using var eerste = MaakExcel(blad =>
        {
            blad.Cell("A1").InsertData(new[] { new[] { "Code", "Leverancier", "Levcode", "Type", "Breedte", "Stock", "Minstock", "Opmerking1", "Inventariskost" } });
            blad.Cell("A2").InsertData(new[] { new object[] { "DEMO-01", "DEM", "L1", "HOU", 2.5, 5, 2, "Bestaande opmerking", 4.65 } });
        });
        await definitie.CommitAsync(await definitie.DryRunAsync(eerste, CancellationToken.None), CancellationToken.None);
        await using var tweede = MaakExcel(blad =>
        {
            blad.Cell("A1").Value = "Code";
            blad.Cell("B1").Value = "Stock";
            blad.Cell("A2").Value = "DEMO-01";
            blad.Cell("B2").Value = 0;
            blad.Cell("B3").Value = 5;
        });

        var voorbeeld = await definitie.DryRunAsync(tweede, CancellationToken.None);
        Assert.Equal(1, voorbeeld.Summary.UpdateCount);
        var voorstel = Assert.IsType<ImportRijVoorstel>(voorbeeld.Rows[0].Voorstel);
        Assert.NotNull(voorstel.BestaandId);
        Assert.Equal(new ImportVeldWijziging("Stock", "5", "0"), Assert.Single(voorstel.Wijzigingen));
        var excelWaarden = definitie.ToDisplayMap(voorbeeld.Rows[0].Parsed!, voorbeeld.Rows[0].IngevuldeKolommen);
        Assert.Equal("0", excelWaarden["Stock"]);
        Assert.Equal("—", excelWaarden["Breedte (cm)"]);
        Assert.Equal("—", excelWaarden["Minstock"]);
        var resultaat = await definitie.CommitAsync(voorbeeld, CancellationToken.None);
        Assert.Equal(1, resultaat.Updated);
        Assert.Equal(1, resultaat.Skipped);
        await using var db = await scope.Factory.CreateDbContextAsync();
        var lijst = await db.TypeLijsten.Include(x => x.Leverancier).SingleAsync();
        Assert.Equal("DEM", lijst.Leverancier?.Naam);
        Assert.Equal("L1", lijst.Levcode);
        Assert.Equal("HOU", lijst.Soort);
        Assert.Equal(2.5m, lijst.BreedteCm);
        Assert.Equal(0m, lijst.VoorraadMeter);
        Assert.Equal(2m, lijst.MinimumVoorraad);
        Assert.Equal("Bestaande opmerking", lijst.Opmerking);
        Assert.Equal(4.65m, lijst.PrijsPerMeter);
    }

    [Fact]
    public async Task Voorbeeld_toont_alle_veldwijzigingen_van_een_bestaande_lijst()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        await using var db = await scope.Factory.CreateDbContextAsync();
        var bestaand = new TypeLijst
        {
            Artikelnummer = "Demo-01",
            Leverancier = new Leverancier { Naam = "OUD" },
            Levcode = "L1",
            Soort = "HOU",
            BreedteCm = 2m,
            VoorraadMeter = 5m,
            MinimumVoorraad = 2m,
            Opmerking = "Eerder",
            PrijsPerMeter = 4.65m,
            VasteKost = 10m,
            GereserveerdeVoorraadMeter = 1m,
            InventarisKost = 3m
        };
        db.TypeLijsten.Add(bestaand);
        await db.SaveChangesAsync();

        await using var bestand = MaakExcel(blad =>
        {
            blad.Cell("A1").InsertData(new[]
            {
                new[] { "Code", "Leverancier", "Levcode", "Type", "Breedte", "Stock", "Minstock", "Opmerking1", "Opmerking2", "Inventariskost" }
            });
            blad.Cell("A2").InsertData(new[] { new object[] { " demo-01 ", "NIE", "L2", "ALU", 3.5, 6, 4, "Alu", "Mat", 5.754 } });
        });
        var verwachtePrijs = db.Database.IsNpgsql() ? 5.75m : 5.754m;
        var verwachtPrijslabel = db.Database.IsNpgsql() ? "€ 5,75" : "€ 5,754";
        var definitie = MaakDefinitie(scope.Factory);
        var voorbeeld = await definitie.DryRunAsync(bestand, CancellationToken.None);
        var voorstel = Assert.IsType<ImportRijVoorstel>(Assert.Single(voorbeeld.Rows).Voorstel);
        Assert.Equal(bestaand.Id, voorstel.BestaandId);
        Assert.Equal(new ImportVeldWijziging[]
        {
            new("Leverancier", "OUD", "NIE"),
            new("Levcode", "L1", "L2"),
            new("Type", "HOU", "ALU"),
            new("Breedte (cm)", "2", "3,5"),
            new("Prijs per meter", "€ 4,65", verwachtPrijslabel),
            new("Stock", "5", "6"),
            new("Minstock", "2", "4"),
            new("Opmerking", "Eerder", "Alu/Mat")
        }, voorstel.Wijzigingen);
        await definitie.CommitAsync(voorbeeld, CancellationToken.None);

        var bijgewerkt = await db.TypeLijsten.AsNoTracking().Include(lijst => lijst.Leverancier).SingleAsync();
        Assert.Equal("Demo-01", bijgewerkt.Artikelnummer);
        Assert.Equal("NIE", bijgewerkt.Leverancier?.Naam);
        Assert.Equal("L2", bijgewerkt.Levcode);
        Assert.Equal("ALU", bijgewerkt.Soort);
        Assert.Equal(3.5m, bijgewerkt.BreedteCm);
        Assert.Equal(verwachtePrijs, bijgewerkt.PrijsPerMeter);
        Assert.Equal(6m, bijgewerkt.VoorraadMeter);
        Assert.Equal(4m, bijgewerkt.MinimumVoorraad);
        Assert.Equal("Alu/Mat", bijgewerkt.Opmerking);
        Assert.Equal(10m, bijgewerkt.VasteKost);
        Assert.Equal(1m, bijgewerkt.GereserveerdeVoorraadMeter);
        Assert.Equal(3m, bijgewerkt.InventarisKost);
    }

    [Fact]
    public async Task Een_ander_bestand_kiezen_maakt_het_vorige_voorbeeld_ongeldig()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        await using var bestand = MaakExcel(blad =>
        {
            blad.Cell("A1").Value = "Code";
            blad.Cell("A2").Value = "DEMO-01";
        });
        var pad = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(pad, bestand.ToArray());
            var vm = new ImportPreviewViewModel(MaakDefinitie(scope.Factory), new TestFilePickerService(),
                new TestToastService(), NullLogger<ImportPreviewViewModel>.Instance, _ => { })
            {
                SelectedFilePath = pad
            };
            await vm.DryRunCommand.ExecuteAsync(null);
            Assert.True(vm.CanConfirm);

            vm.SelectedFilePath = pad + ".xlsx";
            Assert.False(vm.CanConfirm);
            Assert.Empty(vm.Rows);
        }
        finally
        {
            File.Delete(pad);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_vereist_een_nieuw_voorbeeld_als_een_lijst_intussen_verandert(bool bestondAl)
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        await using var db = await scope.Factory.CreateDbContextAsync();
        var intussenGewijzigd = new TypeLijst { Artikelnummer = "DEMO-02", Levcode = "", VoorraadMeter = 5m };
        if (bestondAl)
        {
            db.TypeLijsten.Add(intussenGewijzigd);
            await db.SaveChangesAsync();
        }

        await using var bestand = MaakExcel(blad =>
        {
            blad.Cell("A1").Value = "Code";
            blad.Cell("B1").Value = "Stock";
            blad.Cell("A2").Value = "DEMO-01";
            blad.Cell("A3").Value = "DEMO-02";
            blad.Cell("B3").Value = 7;
        });
        var definitie = MaakDefinitie(scope.Factory);
        var voorbeeld = await definitie.DryRunAsync(bestand, CancellationToken.None);

        if (!bestondAl)
            db.TypeLijsten.Add(intussenGewijzigd);
        intussenGewijzigd.VoorraadMeter = 6m;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<ImportVoorbeeldVerouderdException>(() => definitie.CommitAsync(voorbeeld, CancellationToken.None));
        var bewaard = await db.TypeLijsten.AsNoTracking().SingleAsync();
        Assert.Equal("DEMO-02", bewaard.Artikelnummer);
        Assert.Equal(6m, bewaard.VoorraadMeter);
    }

    private static TypeLijstImportDefinition MaakDefinitie(IDbContextFactory<AppDbContext> factory)
        => new(new ImportService(factory, new ClosedXmlExcelParser(), NullLogger<ImportService>.Instance),
            new TypeLijstExcelMap(), new TypeLijstImportValidator(), new TypeLijstImportCommitter());

    private static MemoryStream MaakExcel(Action<IXLWorksheet> vulBlad)
    {
        var stream = new MemoryStream();
        using var werkmap = new XLWorkbook();
        vulBlad(werkmap.AddWorksheet("Lijsten"));
        werkmap.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }
}
