using QuadroApp.Model.DB;
using QuadroApp.Service;
using QuadroApp.ViewModels;
using System.IO;
using System.Linq;
using Xunit;

namespace WorkflowService.Tests;

/// <summary>Klantgesprek 10/12/2026: lijsten afdrukken per leverancier en voor de inventaris.</summary>
public class PdfLijstenExporterTests
{
    private static TypeLijst L(string art, string? lev, decimal prijs = 10m) => new()
    {
        Artikelnummer = art, Levcode = art, Soort = "HOU", BreedteCm = 2.5m, PrijsPerMeter = prijs,
        VoorraadMeter = 12.3m, Leverancier = lev is null ? null : new Leverancier { Naam = lev }
    };

    [Fact]
    public void Groepeert_per_leverancier_alfabetisch_met_zonder_leverancier_achteraan()
    {
        var groepen = PdfLijstenExporter.Groepeer(new[]
        {
            L("B2", "EUR"), L("X1", null), L("A1", "CAM"), L("A2", "EUR"), L("C3", " ")
        });

        Assert.Equal(new[] { "CAM", "EUR", "Zonder leverancier" }, groepen.Select(g => g.Leverancier));
        Assert.Equal(new[] { "A2", "B2" }, groepen[1].Lijsten.Select(l => l.Artikelnummer));
        Assert.Equal(2, groepen[2].Lijsten.Count);
    }

    [Theory]
    [InlineData(12.5, "€ 12,50")]
    [InlineData(0, "geen prijs")]
    public void Prijs_per_meter_of_geen_prijs(decimal prijs, string verwacht)
        => Assert.Equal(verwacht, PdfLijstenExporter.PrijsTekst(prijs));

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("  EUR ", false, "zoekterm \"EUR\"")]
    [InlineData("", true, "gearchiveerde lijsten")]
    public void Filtertekst_bovenaan_de_afdruk(string? zoekterm, bool gearchiveerd, string? verwacht)
        => Assert.Equal(verwacht, LijstenViewModel.AfdrukFilterTekst(zoekterm, gearchiveerd));

    [Theory]
    [InlineData(LijstenAfdruk.Overzicht, "lijsten-")]
    [InlineData(LijstenAfdruk.Inventaris, "inventaris-")]
    public void Maakt_een_pdf(LijstenAfdruk soort, string prefix)
    {
        var lijsten = Enumerable.Range(1, 120).Select(i => L($"ART{i:000}", i % 3 == 0 ? "EUR" : "CAM", i % 7 == 0 ? 0m : 9.5m)).ToList();

        var map = Path.Combine(Path.GetTempPath(), "quadro-lijsten-" + System.Guid.NewGuid().ToString("N"));
        var path = new PdfLijstenExporter().Export(lijsten, soort, "zoekterm \"test\"", map);
        try
        {
            Assert.StartsWith(prefix, Path.GetFileName(path));
            Assert.True(new FileInfo(path).Length > 1000);
        }
        finally
        {
            Directory.Delete(map, true);
        }
    }
}
