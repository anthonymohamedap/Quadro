using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuadroApp.Model.DB;
using QuadroApp.Service.Import;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

/// <summary>
/// Lijstenfile van Quadro (dec 2026): de kolom "Inventariskost" is de prijs per meter,
/// en breedtes met decimalen blijven bewaard.
/// </summary>
public class LijstenImportPrijsPerMeterTests
{
    private static MemoryStream LijstenExcel(params (string Code, double Breedte, double? Prijs)[] rijen)
    {
        var ms = new MemoryStream();
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("lijsten");
            string[] h = { "Code", "Levcode", "Gebruik", "Leverancier", "Type", "Breedte", "Opmerking1", "Opmerking2", "Stock", "Minstock", "Inventariskost" };
            for (var i = 0; i < h.Length; i++) ws.Cell(1, i + 1).Value = h[i];
            for (var r = 0; r < rijen.Length; r++)
            {
                ws.Cell(r + 2, 1).Value = rijen[r].Code;
                ws.Cell(r + 2, 2).Value = "L" + r;
                ws.Cell(r + 2, 3).Value = "S";
                ws.Cell(r + 2, 4).Value = "EUR";
                ws.Cell(r + 2, 5).Value = "HOU";
                ws.Cell(r + 2, 6).Value = rijen[r].Breedte;
                ws.Cell(r + 2, 7).Value = "WORTELHOUT";
                ws.Cell(r + 2, 9).Value = 3;
                if (rijen[r].Prijs is double p) ws.Cell(r + 2, 11).Value = p;
            }
            wb.SaveAs(ms);
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public async Task Inventariskost_wordt_prijs_per_meter_en_breedte_houdt_decimalen()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var svc = new ImportService(scope.Factory, new ClosedXmlExcelParser(), NullLogger<ImportService>.Instance);
        var def = new TypeLijstImportDefinition(svc, new TypeLijstExcelMap(), new TypeLijstImportValidator(), new TypeLijstImportCommitter());

        await using var bestand = LijstenExcel(("406/9N", 1.7, 4.65), ("P15COL070", 2.5, null));
        var voorbeeld = await def.DryRunAsync(bestand, CancellationToken.None);
        Assert.All(voorbeeld.Rows, r => Assert.True(r.IsValid));
        Assert.Equal("€ 4,65", def.ToDisplayMap(voorbeeld.Rows[0].Parsed!)["Prijs per meter"]);
        Assert.Equal("—", def.ToDisplayMap(voorbeeld.Rows[1].Parsed!)["Prijs per meter"]);
        await def.CommitAsync(voorbeeld, CancellationToken.None);

        await using var db = await scope.Factory.CreateDbContextAsync();
        var a = await db.TypeLijsten.SingleAsync(t => t.Artikelnummer == "406/9N");
        Assert.Equal(4.65m, a.PrijsPerMeter);
        Assert.Equal(0m, a.InventarisKost);
        Assert.Equal(1.7m, a.BreedteCm);
        var b = await db.TypeLijsten.SingleAsync(t => t.Artikelnummer == "P15COL070");
        Assert.Equal(0m, b.PrijsPerMeter);
        Assert.Equal(2.5m, b.BreedteCm);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("nl-BE")]
    public async Task Getallen_uit_Excel_hangen_niet_af_van_de_taal_van_Windows(string cultuur)
    {
        var vorige = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultuur);
        try
        {
            await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
            var svc = new ImportService(scope.Factory, new ClosedXmlExcelParser(), NullLogger<ImportService>.Instance);
            var def = new TypeLijstImportDefinition(svc, new TypeLijstExcelMap(), new TypeLijstImportValidator(), new TypeLijstImportCommitter());

            await using var bestand = LijstenExcel(("406/9N", 2, 4.65), ("483701/5A", 1.7, 2.06));
            var voorbeeld = await def.DryRunAsync(bestand, CancellationToken.None);
            Assert.All(voorbeeld.Rows, r => Assert.True(r.IsValid));
            await def.CommitAsync(voorbeeld, CancellationToken.None);

            await using var db = await scope.Factory.CreateDbContextAsync();
            var a = await db.TypeLijsten.SingleAsync(t => t.Artikelnummer == "406/9N");
            Assert.Equal(4.65m, a.PrijsPerMeter);
            Assert.Equal(2m, a.BreedteCm);
            var b = await db.TypeLijsten.SingleAsync(t => t.Artikelnummer == "483701/5A");
            Assert.Equal(2.06m, b.PrijsPerMeter);
            Assert.Equal(1.7m, b.BreedteCm);
        }
        finally
        {
            CultureInfo.CurrentCulture = vorige;
        }
    }

    [Fact]
    public async Task Tekstcel_met_komma_wordt_als_nl_BE_gelezen()
    {
        var vorige = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
            var svc = new ImportService(scope.Factory, new ClosedXmlExcelParser(), NullLogger<ImportService>.Instance);
            var def = new TypeLijstImportDefinition(svc, new TypeLijstExcelMap(), new TypeLijstImportValidator(), new TypeLijstImportCommitter());

            await using var basis = LijstenExcel(("T1", 2, null));
            await using var bestand = new MemoryStream();
            using (var wb = new XLWorkbook(basis))
            {
                var ws = wb.Worksheet(1);
                ws.Cell(2, 6).Value = "1,7";
                ws.Cell(2, 11).Value = "4,65";
                wb.SaveAs(bestand);
            }
            bestand.Position = 0;

            await def.CommitAsync(await def.DryRunAsync(bestand, CancellationToken.None), CancellationToken.None);

            await using var db = await scope.Factory.CreateDbContextAsync();
            var t = await db.TypeLijsten.SingleAsync(x => x.Artikelnummer == "T1");
            Assert.Equal(4.65m, t.PrijsPerMeter);
            Assert.Equal(1.7m, t.BreedteCm);
        }
        finally
        {
            CultureInfo.CurrentCulture = vorige;
        }
    }

    [Fact]
    public async Task Expliciete_meterprijs_krijgt_voorrang_in_een_bestand_met_beide_kolommen()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var svc = new ImportService(scope.Factory, new ClosedXmlExcelParser(), NullLogger<ImportService>.Instance);
        var def = new TypeLijstImportDefinition(svc, new TypeLijstExcelMap(), new TypeLijstImportValidator(), new TypeLijstImportCommitter());

        await using var oudeExport = LijstenExcel(("A1", 2, 99.95));
        await using var bestand = new MemoryStream();
        using (var werkmap = new XLWorkbook(oudeExport))
        {
            var blad = werkmap.Worksheet(1);
            blad.Cell("L1").Value = "Prijs per meter";
            blad.Cell("L2").Value = 4.65;
            werkmap.SaveAs(bestand);
        }
        bestand.Position = 0;

        var voorbeeld = await def.DryRunAsync(bestand, CancellationToken.None);
        Assert.True(Assert.Single(voorbeeld.Rows).IsValid);
        await def.CommitAsync(voorbeeld, CancellationToken.None);

        await using var db = await scope.Factory.CreateDbContextAsync();
        var lijst = await db.TypeLijsten.SingleAsync();
        Assert.Equal(4.65m, lijst.PrijsPerMeter);
        Assert.Equal(0m, lijst.InventarisKost);
    }

    [Fact]
    public async Task Herimport_overschrijft_prijs_maar_lege_prijs_wist_niets()
    {
        await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
        var svc = new ImportService(scope.Factory, new ClosedXmlExcelParser(), NullLogger<ImportService>.Instance);
        var def = new TypeLijstImportDefinition(svc, new TypeLijstExcelMap(), new TypeLijstImportValidator(), new TypeLijstImportCommitter());

        await using (var eerste = LijstenExcel(("A1", 2, 5.00), ("B2", 2, 7.00)))
            await def.CommitAsync(await def.DryRunAsync(eerste, CancellationToken.None), CancellationToken.None);
        await using (var tweede = LijstenExcel(("A1", 2, 6.10), ("B2", 2, null)))
            await def.CommitAsync(await def.DryRunAsync(tweede, CancellationToken.None), CancellationToken.None);

        await using var db = await scope.Factory.CreateDbContextAsync();
        var prijzen = await db.TypeLijsten.ToDictionaryAsync(t => t.Artikelnummer, t => t.PrijsPerMeter);
        Assert.Equal(6.10m, prijzen["A1"]);
        Assert.Equal(7.00m, prijzen["B2"]);
    }
}
