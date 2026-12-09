using QuadroApp.Model.DB;
using QuadroApp.Service;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

public sealed class BestelbonPagineringTests
{
    [Fact]
    public async Task Twee_inlijstingen_met_afwerkingen_en_betalingen_passen_op_een_pagina()
    {
        Assert.Equal(1, await ExporteerEnTelPaginasAsync(BestelbonAfdrukVoorbeelden.Maak(2)));
    }

    [Fact]
    public async Task Lange_bestelbon_kan_op_meerdere_paginas()
    {
        Assert.True(await ExporteerEnTelPaginasAsync(BestelbonAfdrukVoorbeelden.Maak(9)) > 1);
    }

    [Fact]
    public async Task Een_uitzonderlijk_lange_inlijsting_mag_doorlopen_op_de_volgende_pagina()
    {
        var bon = BestelbonAfdrukVoorbeelden.Maak(1);
        bon.Lijnen.Single().Omschrijving = "DEMO | 30 x 40 | titel:Werk | opm:" +
            string.Join('\n', Enumerable.Repeat("Extra", 75));

        Assert.True(await ExporteerEnTelPaginasAsync(bon) > 1);
    }

    private static async Task<int> ExporteerEnTelPaginasAsync(Bestelbon bon)
    {
        var map = Path.Combine(Path.GetTempPath(), $"quadro-paginering-{Guid.NewGuid():N}");
        string? pad = null;
        try
        {
            pad = Path.Combine(map, $"Bestelbon-{bon.BestelbonNummer}.pdf");
            var resultaat = await new PdfBestelbonExporter().ExportAsync(bon, map);
            Assert.True(resultaat.Success, resultaat.Message);

            var pdf = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(pad));
            // QuestPDF schrijft de paginateller in de paginaboom van het PDF-bestand.
            var aantal = Regex.Match(pdf, @"/Type\s*/Pages\s*/Count\s*(?<aantal>\d+)");
            Assert.True(aantal.Success, "De geëxporteerde PDF bevat geen leesbare paginateller.");
            return int.Parse(aantal.Groups["aantal"].Value, CultureInfo.InvariantCulture);
        }
        finally
        {
            if (pad is not null)
                File.Delete(pad);
            if (Directory.Exists(map))
                Directory.Delete(map);
        }
    }
}
