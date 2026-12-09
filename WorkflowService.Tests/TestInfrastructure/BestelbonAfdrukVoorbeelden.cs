using QuadroApp.Model.DB;
using System;

namespace WorkflowService.Tests.TestInfrastructure;

public static class BestelbonAfdrukVoorbeelden
{
    public static Bestelbon Maak(int aantalInlijstingen)
    {
        var bon = new Bestelbon
        {
            Jaar = 2026,
            VolgNr = aantalInlijstingen,
            BestelbonNummer = $"DEMO-{aantalInlijstingen:00}",
            BestelbonDatum = new DateTime(2026, 10, 26),
            KlantNaam = "Test Quadro",
            Status = BestelbonStatus.KlaarVoorExport,
            VoorschotBedrag = 100m,
            GeregistreerdeBetalingen =
            [
                new Ontvangst { Datum = new DateTime(2026, 11, 5), Betaalwijze = Betaalwijze.Cash, BedragIncl = 200m },
                new Ontvangst { Datum = new DateTime(2026, 11, 5), Betaalwijze = Betaalwijze.Bancontact, BedragIncl = 524.75m }
            ]
        };

        for (var index = 0; index < aantalInlijstingen; index++)
        {
            var metAfwerkingen = index % 2 == 1;
            var omschrijving = metAfwerkingen
                ? "DEMO-ZILVER | 40 x 50 | titel:Groepsfoto kinderen | lijst_opm:KLASSIEK ZILVER | glas:Ontspiegeld glas UV70 2 mm | pp1:Passe-partout mi-teintes | pp2:Passe-partout Ragmat Museum Solids – Ragmat 1125 Shetland | opkleven:Opkleven zuurvrij | rug:MDF 3 mm"
                : "DEMO-WENGE | 30 x 40 | titel:Schilderij op paneel landschap | lijst_opm:LOFT WENGE | inleg:DEMO-INLEG";
            var incl = metAfwerkingen ? 402.76m : 421.99m;
            var excl = Math.Round(incl / 1.21m, 2);
            bon.Lijnen.Add(new BestelbonLijn
            {
                Sortering = index,
                Omschrijving = omschrijving + " | afhaal:31/10/2026 | korting:10",
                Aantal = 1m,
                TotaalExcl = excl,
                TotaalBtw = incl - excl,
                TotaalIncl = incl
            });
            bon.TotaalInclBtw += incl;
        }

        return bon;
    }
}
