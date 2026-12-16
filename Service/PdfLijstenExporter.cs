using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using QuadroApp.Model.DB;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace QuadroApp.Service;

/// <summary>Welke lijst er afgedrukt wordt vanuit het lijstenscherm (klantgesprek 10/12/2026).</summary>
public enum LijstenAfdruk
{
    /// <summary>Lijstenoverzicht: artikel, leverancier, soort, breedte, prijs per meter, opmerking.</summary>
    Overzicht,

    /// <summary>Inventarislijst: voorraad volgens Quadro en een lege kolom "Geteld" om in te vullen.</summary>
    Inventaris
}

/// <summary>
/// A4 PDF van de (gefilterde) lijsten, gegroepeerd per leverancier, bv. "alle lijsten van Eurolijsten"
/// of een telblad voor de inventaris. Zelfde QuestPDF-aanpak als <see cref="PdfKlantenlijstExporter"/>.
/// </summary>
public sealed class PdfLijstenExporter
{
    private static readonly CultureInfo Nl = CultureInfo.GetCultureInfo("nl-BE");

    /// <param name="folder">Standaard Documenten › QuadroApp › Lijsten.</param>
    public string Export(IReadOnlyList<TypeLijst> lijsten, LijstenAfdruk soort, string? filterOmschrijving = null, string? folder = null)
    {
        folder ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "QuadroApp", "Lijsten");
        Directory.CreateDirectory(folder);

        var naam = soort == LijstenAfdruk.Inventaris ? "inventaris" : "lijsten";
        var path = Path.Combine(folder, $"{naam}-{DateTime.Now:yyyyMMdd-HHmmss}.pdf");

        var logoBytes = LoadAsset("Assets/Quadro_logo2012_RGB.jpg");
        var groepen = Groepeer(lijsten);
        var titel = soort == LijstenAfdruk.Inventaris ? "Inventarislijst" : "Lijstenoverzicht";

        var doc = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Margin(30);
                page.Size(PageSizes.A4);
                page.DefaultTextStyle(x => x.FontSize(8.5f).FontFamily("Arial"));

                page.Header().Element(c => DrawHeader(c, logoBytes, titel, lijsten.Count, filterOmschrijving));

                page.Content().Column(col =>
                {
                    if (groepen.Count == 0)
                    {
                        col.Item().PaddingTop(20).AlignCenter()
                            .Text("Geen lijsten gevonden.").Italic().FontColor(Colors.Grey.Medium);
                        return;
                    }

                    foreach (var (leverancier, rijen) in groepen)
                    {
                        col.Item().PaddingTop(8).PaddingBottom(2)
                            .Text($"{leverancier}  ({rijen.Count})").Bold().FontSize(10);
                        col.Item().Element(c => DrawTabel(c, rijen, soort));
                    }
                });

                page.Footer().Element(DrawFooter);
            });
        });

        doc.GeneratePdf(path);
        return path;
    }

    /// <summary>Per leverancier (alfabetisch, "Zonder leverancier" achteraan), binnen een leverancier op artikelnummer.</summary>
    public static List<(string Leverancier, List<TypeLijst> Lijsten)> Groepeer(IEnumerable<TypeLijst> lijsten) =>
        lijsten
            .GroupBy(l => string.IsNullOrWhiteSpace(l.Leverancier?.Naam) ? null : l.Leverancier!.Naam.Trim())
            .OrderBy(g => g.Key is null)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key ?? "Zonder leverancier",
                g.OrderBy(l => l.Artikelnummer, StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();

    /// <summary>"€ 12,50" of "geen prijs" wanneer er geen prijs per meter is ingevuld.</summary>
    public static string PrijsTekst(decimal prijsPerMeter) =>
        prijsPerMeter > 0m ? prijsPerMeter.ToString("€ #,##0.00", Nl) : "geen prijs";

    public static string MeterTekst(decimal meter) => meter.ToString("#,##0.0", Nl);

    private static void DrawHeader(IContainer container, byte[]? logoBytes, string titel, int aantal, string? filter)
    {
        container.Column(col =>
        {
            col.Item().Row(row =>
            {
                if (logoBytes is not null)
                    row.ConstantItem(90).Height(42).Image(logoBytes).FitArea();
                else
                    row.ConstantItem(90);

                row.RelativeItem().PaddingLeft(12).Column(mid =>
                {
                    mid.Item().Text("QUADRO INLIJSTATELIER").Bold().FontSize(13);
                    mid.Item().Text("Liersesteenweg 64 — 3200 Aarschot").FontSize(9);
                });

                row.ConstantItem(170).AlignRight().Column(right =>
                {
                    right.Item().AlignRight().Text(titel).Bold().FontSize(12);
                    right.Item().AlignRight().Text($"Afgedrukt op: {DateTime.Today:dd/MM/yyyy}").FontSize(9).FontColor(Colors.Grey.Medium);
                    right.Item().AlignRight().Text($"{aantal} lijst(en)").FontSize(9).FontColor(Colors.Grey.Medium);
                });
            });

            if (!string.IsNullOrWhiteSpace(filter))
                col.Item().PaddingTop(2).Text($"Filter: {filter}").Italic().FontSize(9).FontColor(Colors.Grey.Darken1);

            col.Item().PaddingTop(4).LineHorizontal(1).LineColor(Colors.Grey.Lighten2);
        });
    }

    private static void DrawTabel(IContainer container, List<TypeLijst> rijen, LijstenAfdruk soort)
    {
        container.Table(table =>
        {
            var inventaris = soort == LijstenAfdruk.Inventaris;
            table.ColumnsDefinition(c =>
            {
                c.RelativeColumn(1.4f);   // artikelnummer
                c.RelativeColumn(1.2f);   // levcode
                c.RelativeColumn(0.7f);   // soort
                c.RelativeColumn(0.7f);   // breedte
                if (inventaris)
                {
                    c.RelativeColumn(0.9f);   // voorraad
                    c.RelativeColumn(0.8f);   // minimum
                    c.RelativeColumn(1.1f);   // geteld
                    c.RelativeColumn(2.0f);   // opmerking
                }
                else
                {
                    c.RelativeColumn(1.0f);   // prijs per meter
                    c.RelativeColumn(2.6f);   // opmerking
                }
            });

            table.Header(h =>
            {
                void Kop(string t, bool rechts = false)
                {
                    var cel = h.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten1).PaddingBottom(2);
                    if (t == "Opmerking") cel = cel.PaddingLeft(6);
                    (rechts ? cel.AlignRight() : cel).Text(t).Bold();
                }
                Kop("Artikelnr."); Kop("Levcode"); Kop("Soort"); Kop("Breedte", true);
                if (inventaris) { Kop("Voorraad m", true); Kop("Min. m", true); Kop("Geteld m", true); Kop("Opmerking"); }
                else { Kop("Prijs / m", true); Kop("Opmerking"); }
            });

            foreach (var l in rijen)
            {
                IContainer Cel(IContainer c) => c.BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten3).PaddingVertical(inventaris ? 5 : 2.5f);

                table.Cell().Element(Cel).Text(l.Artikelnummer);
                table.Cell().Element(Cel).Text(l.Levcode ?? "");
                table.Cell().Element(Cel).Text(l.Soort ?? "");
                table.Cell().Element(Cel).AlignRight().Text($"{l.BreedteCm.ToString("0.##", Nl)} cm");
                if (inventaris)
                {
                    table.Cell().Element(Cel).AlignRight().Text(MeterTekst(l.VoorraadMeter));
                    table.Cell().Element(Cel).AlignRight().Text(l.MinimumVoorraad > 0 ? MeterTekst(l.MinimumVoorraad) : "");
                    table.Cell().Element(Cel).PaddingLeft(10).AlignBottom().LineHorizontal(0.5f).LineColor(Colors.Grey.Medium);
                    table.Cell().Element(Cel).PaddingLeft(6).Text(l.Opmerking ?? "").FontColor(Colors.Grey.Darken2);
                }
                else
                {
                    var prijs = table.Cell().Element(Cel).AlignRight().Text(PrijsTekst(l.PrijsPerMeter));
                    if (l.PrijsPerMeter <= 0m) prijs.Italic().FontColor(Colors.Red.Darken1);
                    table.Cell().Element(Cel).PaddingLeft(6).Text(l.Opmerking ?? "").FontColor(Colors.Grey.Darken2);
                }
            }
        });
    }

    private static void DrawFooter(IContainer container)
    {
        container.Column(col =>
        {
            col.Item().LineHorizontal(0.5f).LineColor(Colors.Grey.Lighten2);
            col.Item().PaddingTop(4).Row(row =>
            {
                row.RelativeItem().AlignLeft()
                    .Text("Liersesteenweg 64 - 3200 Aarschot - T 016 57 08 72 - kaders@quadro.be")
                    .FontSize(8).FontColor(Colors.Grey.Medium);
                row.ConstantItem(60).AlignRight().Text(text =>
                {
                    text.Span("Pagina ").FontSize(8).FontColor(Colors.Grey.Medium);
                    text.CurrentPageNumber().FontSize(8).FontColor(Colors.Grey.Medium);
                    text.Span(" / ").FontSize(8).FontColor(Colors.Grey.Medium);
                    text.TotalPages().FontSize(8).FontColor(Colors.Grey.Medium);
                });
            });
        });
    }

    private static byte[]? LoadAsset(string relativePath)
    {
        var basePath = Path.Combine(AppContext.BaseDirectory, relativePath);
        if (File.Exists(basePath)) return File.ReadAllBytes(basePath);

        var cwdPath = Path.GetFullPath(relativePath);
        if (File.Exists(cwdPath)) return File.ReadAllBytes(cwdPath);

        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 5; i++)
        {
            dir = Path.GetDirectoryName(dir);
            if (dir is null) break;
            var candidate = Path.Combine(dir, relativePath);
            if (File.Exists(candidate)) return File.ReadAllBytes(candidate);
        }

        return null;
    }
}
