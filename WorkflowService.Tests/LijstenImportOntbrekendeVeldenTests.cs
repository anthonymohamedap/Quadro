using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuadroApp.Data;
using QuadroApp.Service.Import;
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
            blad.Cell("A2").InsertData(new[] { new object[] { "DEMO-01", "DEMO", "L1", "HOU", 2.5, 5, 2, "Bestaande opmerking", 4.65 } });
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

        var resultaat = await definitie.CommitAsync(await definitie.DryRunAsync(tweede, CancellationToken.None), CancellationToken.None);
        Assert.Equal(1, resultaat.Updated);
        Assert.Equal(1, resultaat.Skipped);
        await using var db = await scope.Factory.CreateDbContextAsync();
        var lijst = await db.TypeLijsten.Include(x => x.Leverancier).SingleAsync();
        Assert.Equal("DEMO", lijst.Leverancier?.Naam);
        Assert.Equal("L1", lijst.Levcode);
        Assert.Equal("HOU", lijst.Soort);
        Assert.Equal(2.5m, lijst.BreedteCm);
        Assert.Equal(0m, lijst.VoorraadMeter);
        Assert.Equal(2m, lijst.MinimumVoorraad);
        Assert.Equal("Bestaande opmerking", lijst.Opmerking);
        Assert.Equal(4.65m, lijst.PrijsPerMeter);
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
