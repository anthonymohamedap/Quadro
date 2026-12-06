using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Microsoft.Extensions.Logging;
using QuadroApp.Model.DB;
using QuadroApp.Service.Interfaces;
using QuadroApp.Service.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace QuadroApp.Service;

public sealed class PdfBestelbonExporter : IBestelbonExporter
{
    private const float Margin = 36;
    private const float ItemHeightEstimate = 140;
    private const float FooterReserve = 230;

    // ── Openingsuren — één plek om aan te passen ──────────────────────────────
    // Bevestigd door Veerle (mail 04/12/2026): zaterdag tot 16u, niet 17u.
    private const string OpeningsUren =
        "Di t/m Vr 10-12 & 13-18u  —  Za 10-16u doorlopend  —  Zo & Ma gesloten";

    private readonly ILogger<PdfBestelbonExporter>? _logger;

    public PdfBestelbonExporter(ILogger<PdfBestelbonExporter>? logger = null)
    {
        _logger = logger;
    }

    public ExportFormaat Formaat => ExportFormaat.Pdf;

    public Task<ExportResult> ExportAsync(Bestelbon bestelbon, string exportFolder)
    {
        Directory.CreateDirectory(exportFolder);
        var safeNumber = bestelbon.BestelbonNummer.Replace('/', '-');
        // Altijd "Bestelbon-…" (US-82/US-85; oude bonnen met een ander DocumentType zijn omgezet in US-99 fase C).
        var path = Path.Combine(exportFolder, $"Bestelbon-{safeNumber}.pdf");
        _logger?.LogInformation("PDF export map gegarandeerd: {Folder}", exportFolder);

        // Logo's laden
        var logoBytes      = LoadAsset("Assets/Quadro_logo2012_RGB.jpg");
        var hibLogoBytes   = LoadAsset("Assets/hib logo 7.4 Kb.jpg");
        var guildLogoBytes = LoadAsset("Assets/Guild Certified Framer logo 125px.png");

        // US-26: de meerprijs-lijn wordt NIET afgedrukt als aparte regel. De lijn blijft
        // in bestelbon.Lijnen zodat HerberekenTotalen de meerprijs wél meeneemt in de totalen.
        var items = bestelbon.Lijnen
            .OrderBy(x => x.Sortering)
            .Where(lijn => !lijn.Omschrijving.Equals("Meerprijs", StringComparison.OrdinalIgnoreCase))
            .Select((lijn, index) => BuildRenderItem(lijn, index + 1))
            .ToList();

        var voorschot = bestelbon.VoorschotBedrag;
        var betalingen = bestelbon.GeregistreerdeBetalingen ?? new List<Ontvangst>();
        var (teBetalenBijAfhalen, isBetaald) = BerekenTeBetalen(bestelbon);

        // Bruto (vóór korting) excl./BTW uit de lijnsommen — zo toont de bon altijd de
        // volledige excl -> BTW -> incl splitsing, ook wanneer korting van toepassing is.
        var brutoExcl = Math.Round(bestelbon.Lijnen.Sum(l => l.TotaalExcl), 2);
        var brutoBtw  = Math.Round(bestelbon.Lijnen.Sum(l => l.TotaalBtw), 2);

        var doc = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Margin(Margin);
                page.Size(PageSizes.A4);
                page.DefaultTextStyle(x => x.FontSize(11));

                page.Content().Column(col =>
                {
                    col.Spacing(5);

                    DrawHeader(col, bestelbon, logoBytes);
                    DrawKlantHeader(col, bestelbon);
                    DrawSpecialeMededeling(col, bestelbon.Opmerking);

                    float currentY = 335;   // grotere kop (logo 105 i.p.v. 70)
                    for (var i = 0; i < items.Count; i++)
                    {
                        DrawItemBlock(col, items[i], i + 1, ref currentY);
                    }

                    DrawTotals(col, brutoExcl, brutoBtw, bestelbon.TotaalInclBtw, voorschot, teBetalenBijAfhalen, bestelbon.IsBtwVrijgesteld, bestelbon.KortingPct, bestelbon.KortingBedragExcl, betalingen, isBetaald);
                    DrawSignature(col);
                });

                page.Footer().Element(c => DrawFooter(c, hibLogoBytes, guildLogoBytes));
            });
        });

        doc.GeneratePdf(path);

        if (!File.Exists(path))
        {
            _logger?.LogError("PDF export mislukt: bestand niet gevonden na generate. Verwacht pad: {Pad}", path);
            return Task.FromResult(ExportResult.Fail("PDF export mislukt: bestand niet aangemaakt."));
        }

        _logger?.LogInformation("PDF export succesvol geschreven: {Pad}", path);
        return Task.FromResult(ExportResult.Ok(path, $"Export gelukt: {path}"));
    }

    // ═══════════════════ HEADER ═══════════════════
    // US-25: logo links + bonnummer/datum rechts. De Quadro-bedrijfsgegevens
    // staan enkel nog in de footer (DrawFooter), niet meer bovenaan.
    // Feedback Veerle (04/12): kop groter, met "Quadro Inlijstatelier" naast het logo zoals op de weeklijst.
    private static void DrawHeader(ColumnDescriptor col, Bestelbon bestelbon, byte[]? logoBytes)
    {
        col.Item().Row(row =>
        {
            row.RelativeItem().AlignLeft().Column(left =>
            {
                left.Item().Row(kop =>
                {
                    if (logoBytes is not null)
                        kop.ConstantItem(95).Height(105).AlignLeft().Image(logoBytes).FitArea();
                    kop.RelativeItem().PaddingLeft(logoBytes is not null ? 12 : 0).AlignMiddle()
                        .Text("Quadro Inlijstatelier").Bold().FontSize(18);
                });
            });

            row.ConstantItem(220).AlignRight().Column(right =>
            {
                right.Spacing(2);
                if (bestelbon.IsVoorlopig)
                {
                    // Prijsvoorstel vóór het akkoord: nog geen volgnummer en nog geen besteldatum.
                    right.Item().AlignRight().Text("voorlopige bestelbon").SemiBold();
                    right.Item().AlignRight().Text($"nr. {bestelbon.NummerLabel}");
                    right.Item().AlignRight().Text($"datum {bestelbon.BestelbonDatum:dd/MM/yyyy}");
                }
                else
                {
                    right.Item().AlignRight().Text($"bestelbonnr. {bestelbon.BestelbonNummer}").SemiBold();
                    right.Item().AlignRight().Text($"besteldatum {bestelbon.BestelbonDatum:dd/MM/yyyy}");
                }
                if (bestelbon.GeplandeDatum.HasValue)
                    right.Item().AlignRight().Text($"gepland op: {bestelbon.GeplandeDatum.Value:dd/MM/yyyy}").SemiBold();
            });
        });

        col.Item().PaddingTop(2).Text(OpeningsUren).Italic().FontSize(9);
    }

    // ═══════════════════ SPECIALE MEDEDELING (Bestelbon.Opmerking) ═══════════════════
    private static void DrawSpecialeMededeling(ColumnDescriptor col, string? opmerking)
    {
        if (string.IsNullOrWhiteSpace(opmerking))
            return;

        col.Item().PaddingTop(4).PaddingBottom(4)
            .Border(0.5f).BorderColor(Colors.Grey.Lighten2)
            .Padding(8)
            .Column(block =>
            {
                block.Item().Text("SPECIALE MEDEDELING:").SemiBold().FontSize(10);
                block.Item().Text(opmerking).FontSize(10);
            });
    }

    // ═══════════════════ KLANTBLOK ═══════════════════
    // US-25: klantadres prominent (groot) net onder het logo. Bedrijfsgegevens
    // van Quadro staan enkel in de footer.
    private static void DrawKlantHeader(ColumnDescriptor col, Bestelbon bestelbon)
    {
        col.Item().PaddingTop(6).PaddingBottom(6).Column(c =>
        {
            c.Spacing(1);
            c.Item().Text(bestelbon.KlantNaam).Bold().FontSize(13);
            if (!string.IsNullOrWhiteSpace(bestelbon.KlantAdres))
                foreach (var regel in bestelbon.KlantAdres.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    c.Item().Text(regel).FontSize(11);
            if (!string.IsNullOrWhiteSpace(bestelbon.KlantBtwNummer))
                c.Item().Text($"BTW: {bestelbon.KlantBtwNummer}").FontSize(11);
            if (!string.IsNullOrWhiteSpace(bestelbon.AangenomenDoorInitialen))
                c.Item().Text($"initialen: {bestelbon.AangenomenDoorInitialen}").FontSize(10);
        });
    }

    // ═══════════════════ ITEM BLOK ═══════════════════
    private static void DrawItemBlock(ColumnDescriptor col, RenderItem item, int index, ref float currentY)
    {
        if (currentY + ItemHeightEstimate > PageSizes.A4.Height - FooterReserve)
        {
            col.Item().PageBreak();
            currentY = 120;
        }

        col.Item().Border(1).BorderColor(Colors.Grey.Lighten2).Padding(6).Column(block =>
        {
            block.Spacing(2);

            // Titel: gebruik Titel als beschikbaar, anders artikelnummer.
            // US-20: toon het werkelijke AantalStuks (niet de volgordeteller 'index').
            block.Item().Text($"{item.AantalStuks:0.##} stuk in te lijsten : {item.Title}").SemiBold();

            // US-24: de regelopmerking komt op een eigen, cursieve regel ONDER de titel
            // (niet meer op dezelfde regel naast de titel).
            if (!string.IsNullOrWhiteSpace(item.RegelOpmerking))
                block.Item().Text(item.RegelOpmerking).FontSize(10).Italic();

            // Als er een custom titel is, toon artikelnummer apart
            if (!string.IsNullOrWhiteSpace(item.Titel) && !string.IsNullOrWhiteSpace(item.LijstCode))
                block.Item().Text($"lijst: {item.LijstCode}").FontSize(10);

            // Afmetingen
            var metaLine1 = JoinMeta(
                item.BreedteCm is null ? null : $"breedte : {item.BreedteCm:0.##} cm",
                string.IsNullOrWhiteSpace(item.LijstCode) || !string.IsNullOrWhiteSpace(item.Titel)
                    ? null : $"lijst : {item.LijstCode}",
                string.IsNullOrWhiteSpace(item.Inleg1) ? null : $"inleg 1: {item.Inleg1}");
            if (!string.IsNullOrWhiteSpace(metaLine1))
                block.Item().Text(metaLine1);

            var metaLine2 = JoinMeta(
                item.HoogteCm is null ? null : $"hoogte : {item.HoogteCm:0.##} cm",
                null,
                string.IsNullOrWhiteSpace(item.Inleg2) ? null : $"inleg 2: {item.Inleg2}");
            if (!string.IsNullOrWhiteSpace(metaLine2))
                block.Item().Text(metaLine2);

            // TypeLijst opmerking — altijd boven afwerkingen
            if (!string.IsNullOrWhiteSpace(item.LijstOpmerking))
                block.Item().Text($"    lijst opmerking: {item.LijstOpmerking}").Italic().FontSize(10);

            // Afwerkingen — 2-kolom raster (eerste helft links, tweede helft rechts)
            if (item.Afwerkingen.Count > 0)
            {
                block.Item().Text("Afwerkingen:").FontSize(10).SemiBold();

                var afw   = item.Afwerkingen;
                var half  = (afw.Count + 1) / 2;
                var left  = afw.Take(half).ToList();
                var right = afw.Skip(half).ToList();

                block.Item().Row(row =>
                {
                    row.RelativeItem().Column(col =>
                    {
                        col.Spacing(1);
                        foreach (var a in left)
                            col.Item().Text($"\u2022 {a}").FontSize(10);
                    });
                    row.RelativeItem().Column(col =>
                    {
                        col.Spacing(1);
                        foreach (var a in right)
                            col.Item().Text($"\u2022 {a}").FontSize(10);
                    });
                });
            }

            // Operatie-regels (backward compat voor oude data)
            foreach (var operation in item.OperationLines)
                block.Item().Text(operation);

            // Afhaal datum per werkstuk
            if (!string.IsNullOrWhiteSpace(item.AfhalenOp))
                block.Item().Text($"afhalen op: {item.AfhalenOp}").SemiBold().FontSize(10);

            // US-63: korting op deze inlijsting — bruto prijs + kortingregel, daarna de nettoprijs.
            // ItemTotal is al NA korting; het bruto-bedrag wordt teruggerekend uit het %.
            if (item.KortingPct is > 0m and < 100m)
            {
                var bruto = Math.Round(item.ItemTotal * 100m / (100m - item.KortingPct.Value), 2);
                var korting = bruto - item.ItemTotal;
                block.Item().PaddingTop(2).Row(r =>
                {
                    r.RelativeItem().AlignRight().Text("prijs").FontSize(10);
                    r.ConstantItem(130).AlignRight().Text(Eur(bruto)).FontSize(10);
                });
                block.Item().Row(r =>
                {
                    r.RelativeItem().AlignRight()
                        .Text($"korting {item.KortingPct.Value.ToString("0.##", CultureInfo.InvariantCulture)}%")
                        .FontSize(10).FontColor(Colors.Red.Darken2);
                    r.ConstantItem(130).AlignRight().Text($"- {Eur(korting)}")
                        .FontSize(10).FontColor(Colors.Red.Darken2);
                });
            }

            // Prijs rechts
            block.Item().PaddingTop(2).Row(r =>
            {
                r.RelativeItem();
                r.ConstantItem(130).AlignRight().Text(Eur(item.ItemTotal)).SemiBold();
            });
        });

        col.Item().PaddingBottom(3);
        currentY += ItemHeightEstimate;
    }

    // ═══════════════════ TOTALEN ═══════════════════
    // Eén vaste opbouw: altijd de excl -> BTW -> incl splitsing; bij korting komt onder
    // het incl-subtotaal de kortingregel + nieuw totaal; bij een voorschot wordt dat van
    // het totaal afgetrokken. Onderaan altijd "Te betalen". (kortingBedragIncl = incl-bedrag, US-28.)
    /// <summary>US-73 — wat er nog te betalen is: totaal − voorschot − geregistreerde betalingen
    /// (nooit negatief). Betaald = niets meer open én er is iets betaald, of de bestelbon staat op
    /// <see cref="BestelbonStatus.Betaald"/> (ook oude bonnen die zonder betalingsregels betaald werden).</summary>
    public static (decimal TeBetalen, bool IsBetaald) BerekenTeBetalen(Bestelbon bestelbon)
    {
        var betaald = (bestelbon.GeregistreerdeBetalingen ?? new List<Ontvangst>()).Sum(b => b.BedragIncl);
        var rest = Math.Max(0m, Math.Round(bestelbon.TotaalInclBtw - bestelbon.VoorschotBedrag - betaald, 2));

        if (bestelbon.Status == BestelbonStatus.Betaald)
            return (0m, true);

        var isBetaald = rest == 0m && (betaald > 0m || bestelbon.VoorschotBedrag > 0m);
        return (rest, isBetaald);
    }

    private static void DrawTotals(ColumnDescriptor col, decimal brutoExcl, decimal brutoBtw, decimal totaalIncl, decimal voorschot, decimal teBetalen, bool isBtwVrijgesteld, decimal kortingPct = 0m, decimal kortingBedragIncl = 0m,
        IReadOnlyList<Ontvangst>? betalingen = null, bool isBetaald = false)
    {
        var heeftKorting = kortingPct > 0m && kortingBedragIncl > 0m;
        var brutoIncl = Math.Round(brutoExcl + brutoBtw, 2);

        col.Item().PaddingTop(6).Column(totaalCol =>
        {
            totaalCol.Spacing(2);

            // Altijd: de excl -> incl splitsing
            totaalCol.Item().Row(r =>
            {
                r.RelativeItem().Text("Subtotaal (excl. BTW)");
                r.ConstantItem(130).AlignRight().Text(Eur(brutoExcl));
            });

            if (!isBtwVrijgesteld)
            {
                totaalCol.Item().Row(r =>
                {
                    r.RelativeItem().Text("BTW (21%)");
                    r.ConstantItem(130).AlignRight().Text(Eur(brutoBtw));
                });
            }

            // Bij korting: incl-subtotaal + kortingregel (korting op incl-bedrag).
            if (heeftKorting)
            {
                totaalCol.Item().Row(r =>
                {
                    r.RelativeItem().Text("Subtotaal (incl. BTW)");
                    r.ConstantItem(130).AlignRight().Text(Eur(brutoIncl));
                });
                totaalCol.Item().Row(r =>
                {
                    r.RelativeItem().Text($"Korting {kortingPct.ToString("0.##", CultureInfo.InvariantCulture)}%")
                        .FontColor(Colors.Red.Darken2);
                    r.ConstantItem(130).AlignRight().Text($"- {Eur(kortingBedragIncl)}")
                        .FontColor(Colors.Red.Darken2);
                });
            }

            // Altijd: eindtotaal incl. BTW
            totaalCol.Item().Row(r =>
            {
                r.RelativeItem().Text("Totaal (incl. BTW)").SemiBold();
                r.ConstantItem(130).AlignRight().Text(Eur(totaalIncl)).SemiBold();
            });

            // Voorschot (reeds betaald) — alleen indien aanwezig
            if (voorschot > 0)
            {
                totaalCol.Item().PaddingTop(4).Row(r =>
                {
                    r.RelativeItem().Text("Voorschot betaald");
                    r.ConstantItem(130).AlignRight().Text($"- {Eur(voorschot)}");
                });
            }

            // US-73: elke geregistreerde betaling (datum + betaalwijze)
            foreach (var b in betalingen ?? Array.Empty<Ontvangst>())
            {
                totaalCol.Item().Row(r =>
                {
                    r.RelativeItem().Text($"Betaald {b.Datum:dd/MM/yyyy} ({b.Betaalwijze.Label()})");
                    r.ConstantItem(130).AlignRight().Text($"- {Eur(b.BedragIncl)}");
                });
            }

            // Te betalen (na voorschot en betalingen) — of "Betaald" als er niets meer openstaat
            totaalCol.Item().PaddingTop(6).Row(r =>
            {
                if (isBetaald)
                {
                    r.RelativeItem().Text("Betaald").SemiBold().FontSize(13).FontColor(Colors.Green.Darken2);
                    r.ConstantItem(160).AlignRight().Text(Eur(0m)).SemiBold().FontSize(13).FontColor(Colors.Green.Darken2);
                }
                else
                {
                    r.RelativeItem().Text("Te betalen bij afhalen").SemiBold().FontSize(13);
                    r.ConstantItem(160).AlignRight().Text(Eur(teBetalen)).SemiBold().FontSize(13);
                }
            });
        });
    }

    private static void DrawSignature(ColumnDescriptor col)
    {
        col.Item().PaddingTop(10).Text("VOOR AKKOORD : ______________________");
    }

    // ═══════════════════ FOOTER met logo's ═══════════════════
    private static void DrawFooter(IContainer container, byte[]? hibLogo, byte[]? guildLogo)
    {
        container.Column(col =>
        {
            // Logo-rij onderaan — guild (Commended Framer) links, hib rechts
            if (hibLogo is not null || guildLogo is not null)
            {
                col.Item().PaddingBottom(6).Row(row =>
                {
                    row.RelativeItem();
                    if (guildLogo is not null)
                        row.ConstantItem(55).Height(45).Image(guildLogo).FitArea();
                    row.ConstantItem(14);
                    if (hibLogo is not null)
                        row.ConstantItem(55).Height(45).Image(hibLogo).FitArea();
                    row.RelativeItem();
                });
            }

            col.Item().AlignCenter().Text("Liersesteenweg 64 - 3200 Aarschot - T 016 57 08 72 - kaders@quadro.be - www.quadro.be").FontSize(9);
            col.Item().AlignCenter().Text("BTW BE 0636 525 975 - BE28 7343 0100 1820 - BIC KREDBEBB").FontSize(9);
            col.Item().AlignCenter().Text(OpeningsUren).FontSize(9);
        });
    }

    // ═══════════════════ BuildRenderItem — tagged parsing ═══════════════════
    private static RenderItem BuildRenderItem(BestelbonLijn lijn, int index, string? afhalenOp = null)
    {
        var parts = lijn.Omschrijving
            .Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        var artikelnummer = parts.ElementAtOrDefault(0);
        var dimsPart      = parts.ElementAtOrDefault(1);

        // Afmetingen parsen
        decimal? breedte = null;
        decimal? hoogte = null;

        if (!string.IsNullOrWhiteSpace(dimsPart))
        {
            var match = Regex.Match(dimsPart, @"(?<w>\d+(?:[\.,]\d+)?)\s*x\s*(?<h>\d+(?:[\.,]\d+)?)", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                if (decimal.TryParse(match.Groups["w"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var b))
                    breedte = b;
                if (decimal.TryParse(match.Groups["h"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var h))
                    hoogte = h;
            }
        }

        // Tagged segmenten (vanaf index 2) uitpakken
        var afwerkingen = new List<string>();
        string? titel = null;
        string? regelOpmerking = null;
        string? lijstOpmerking = null;
        string? regelAfhaalOp = null;
        decimal? regelKortingPct = null;
        string? regelInleg = null;
        var operations = new List<string>();

        var knownTags = new[] { "titel:", "glas:", "pp1:", "pp2:", "diepte:", "opkleven:", "rug:", "lijst_opm:", "opm:", "afhaal:", "korting:", "inleg:" };
        var tagLabels = new Dictionary<string, string>
        {
            ["glas:"]     = "Glas",
            ["pp1:"]      = "Passe-partout 1",
            ["pp2:"]      = "Passe-partout 2",
            ["diepte:"]   = "Dieptekern",
            ["opkleven:"] = "Opkleven",
            ["rug:"]      = "Rug"
        };

        foreach (var part in parts.Skip(2))
        {
            if (string.IsNullOrWhiteSpace(part)) continue;

            var matchedTag = knownTags.FirstOrDefault(t => part.StartsWith(t, StringComparison.OrdinalIgnoreCase));
            if (matchedTag is not null)
            {
                var value = part[matchedTag.Length..].Trim();
                if (string.IsNullOrWhiteSpace(value)) continue;

                if (matchedTag == "titel:")
                    titel = value;
                else if (matchedTag == "opm:")
                    regelOpmerking = value;
                else if (matchedTag == "lijst_opm:")
                    lijstOpmerking = value;
                else if (matchedTag == "inleg:")
                    regelInleg = value;   // US-71
                else if (matchedTag == "korting:")
                {
                    // US-63: korting in % op deze inlijsting
                    if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var pct) && pct > 0m)
                        regelKortingPct = pct;
                }
                else if (matchedTag == "afhaal:")
                {
                    // Parse ISO date yyyy-MM-dd → dd/MM/yyyy display
                    if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var d))
                        regelAfhaalOp = d.ToString("dd/MM/yyyy");
                    else
                        regelAfhaalOp = value;
                }
                else if (tagLabels.TryGetValue(matchedTag, out var label))
                    afwerkingen.Add($"{label}: {value}");
            }
            else
            {
                // Backward-compat: untagged segment → operation line
                operations.Add(part);
            }
        }

        // "Lijstwerk volgens bestelbon." fallback removed — not needed on bestelbon.

        // US-68/US-80: standaardkader-lijn: "Standaardkader <naam – omschrijving>"; de afmeting
        // (indien ingegeven) staat achter de markering en is hierboven al uitgelezen.
        var isStandaardkader = BestelbonWorkflowService.IsStandaardkaderSegment(dimsPart);
        if (isStandaardkader && !string.IsNullOrWhiteSpace(artikelnummer))
            artikelnummer = $"Standaardkader {artikelnummer}";

        // Titel-logica: als Titel ingevuld → gebruik die, anders artikelnummer
        var displayTitle = !string.IsNullOrWhiteSpace(titel)
            ? titel
            : !string.IsNullOrWhiteSpace(artikelnummer) ? artikelnummer : $"Werkstuk {index}";

        // Per-regel AfhaalDatum heeft voorrang op bestelbon-niveau datum
        var effectiefAfhalen = regelAfhaalOp ?? afhalenOp;

        return new RenderItem(
            Title: displayTitle,
            AantalStuks: lijn.Aantal,
            BreedteCm: breedte,
            HoogteCm: hoogte,
            AfwCode: null,
            // standaardkader zonder eigen titel: de naam staat al in de titel → geen dubbele "lijst"-regel
            LijstCode: isStandaardkader && string.IsNullOrWhiteSpace(titel) ? null : artikelnummer,
            Inleg1: regelInleg,   // US-71
            Inleg2: null,
            OperationLines: operations,
            Afwerkingen: afwerkingen,
            RegelOpmerking: regelOpmerking,
            LijstOpmerking: lijstOpmerking,
            Titel: titel,
            AfhalenOp: effectiefAfhalen,
            ItemTotal: lijn.TotaalIncl,
            KortingPct: regelKortingPct);
    }

    // ═══════════════════ Helpers ═══════════════════
    private static byte[]? LoadAsset(string relativePath)
    {
        // Probeer eerst relatief aan app-directory (bin/Debug/net9.0/)
        var basePath = Path.Combine(AppContext.BaseDirectory, relativePath);
        if (File.Exists(basePath))
            return File.ReadAllBytes(basePath);

        // Fallback: relatief aan working directory
        var cwdPath = Path.GetFullPath(relativePath);
        if (File.Exists(cwdPath))
            return File.ReadAllBytes(cwdPath);

        // Fallback: relatief aan project root (2-3 niveaus omhoog)
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 5; i++)
        {
            dir = Path.GetDirectoryName(dir);
            if (dir is null) break;
            var candidate = Path.Combine(dir, relativePath);
            if (File.Exists(candidate))
                return File.ReadAllBytes(candidate);
        }

        return null;
    }

    private static string JoinMeta(string? left, string? middle, string? right)
        => string.Join("      ", new[] { left, middle, right }.Where(x => !string.IsNullOrWhiteSpace(x))!);

    private static string Eur(decimal value) => $"\u20ac {value.ToString("0.00", CultureInfo.InvariantCulture)}";

    private sealed record RenderItem(
        string Title,
        decimal AantalStuks,
        decimal? BreedteCm,
        decimal? HoogteCm,
        string? AfwCode,
        string? LijstCode,
        string? Inleg1,
        string? Inleg2,
        IReadOnlyList<string> OperationLines,
        IReadOnlyList<string> Afwerkingen,
        string? RegelOpmerking,
        string? LijstOpmerking,
        string? Titel,
        string? AfhalenOp,
        decimal ItemTotal,
        decimal? KortingPct = null);
}
