using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace QuadroApp.Service;

/// <summary>
/// US-67 — leest het ontvangstenregister voor het "overzicht betalingen".
/// <para>Bonnummer: het nummer van de bestelbon. Een voorschot hangt enkel aan de offerte; is er
/// intussen een bestelbon voor die offerte, dan wordt diens nummer getoond, anders "offerte X".
/// Winkelverkopen hebben geen bon (blanco, zoals op de oude kassa-afdruk).</para>
/// <para>Optellen gebeurt in het geheugen: SQLite kan geen SUM op decimal.</para>
/// </summary>
public sealed class BetalingsOverzichtService : IBetalingsOverzichtService
{
    private readonly IDbContextFactory<AppDbContext> _factory;

    public BetalingsOverzichtService(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    public async Task<BetalingsOverzicht> GetOverzichtAsync(DateTime van, DateTime tot)
    {
        if (tot.Date < van.Date)
            (van, tot) = (tot, van);

        var vanaf = van.Date;
        var totExclusief = tot.Date.AddDays(1);

        await using var db = await _factory.CreateDbContextAsync();

        var ontvangsten = await db.Ontvangsten.AsNoTracking()
            .Where(o => o.Datum >= vanaf && o.Datum < totExclusief)
            .Select(o => new
            {
                o.Id,
                o.Datum,
                o.Soort,
                o.Betaalwijze,
                o.BedragIncl,
                o.Omschrijving,
                o.OfferteId,
                BestelbonNummer = o.Bestelbon != null ? o.Bestelbon.BestelbonNummer : null,
                BestelbonVolgNr = o.Bestelbon != null ? o.Bestelbon.VolgNr : null,
                BestelbonJaar = o.Bestelbon != null ? (int?)o.Bestelbon.Jaar : null,
                BestelbonFactuur = o.Bestelbon != null && o.Bestelbon.HeeftExterneFactuur,
                OfferteNummer = o.Offerte != null ? (int?)o.Offerte.OfferteNummer : null
            })
            .ToListAsync();

        // Voorschotten (enkel aan een offerte gekoppeld): zoek de bestelbon van die offerte op.
        var offerteIdsZonderBon = ontvangsten
            .Where(o => o.BestelbonNummer is null && o.OfferteId.HasValue)
            .Select(o => o.OfferteId!.Value)
            .Distinct()
            .ToList();

        var bonPerOfferte = new Dictionary<int, (string Nummer, int? VolgNr, int Jaar, bool Factuur)>();
        if (offerteIdsZonderBon.Count > 0)
        {
            var bons = await db.Bestelbonnen.AsNoTracking()
                .Where(f => f.OfferteId.HasValue && offerteIdsZonderBon.Contains(f.OfferteId.Value))
                .Select(f => new { OfferteId = f.OfferteId!.Value, f.BestelbonNummer, f.VolgNr, f.Jaar, f.HeeftExterneFactuur })
                .ToListAsync();
            foreach (var b in bons)
                bonPerOfferte[b.OfferteId] = (b.BestelbonNummer, b.VolgNr, b.Jaar, b.HeeftExterneFactuur);
        }

        var regels = ontvangsten.Select(o =>
        {
            string bon = string.Empty;
            int? jaar = null;
            bool factuur = false;   // bestelbon heeft al een factuur in het externe systeem

            if (o.BestelbonNummer is not null)
            {
                bon = VerkoopNummer.Tekst(o.OfferteNummer ?? 0, o.BestelbonVolgNr is null ? null : o.BestelbonNummer);
                jaar = o.BestelbonJaar;
                factuur = o.BestelbonFactuur;
            }
            else if (o.OfferteId is int offerteId)
            {
                if (bonPerOfferte.TryGetValue(offerteId, out var b))
                {
                    bon = VerkoopNummer.Tekst(o.OfferteNummer ?? 0, b.VolgNr is null ? null : b.Nummer);
                    jaar = b.Jaar;
                    factuur = b.Factuur;
                }
                else if (o.OfferteNummer is int nr && nr > 0)
                {
                    bon = VerkoopNummer.Tekst(nr, (string?)null);   // "voorlopig · 412"
                }
            }

            return new BetalingsOverzichtRegel(
                o.Id, o.Datum, o.Soort, o.Betaalwijze, o.BedragIncl, bon, jaar, o.Omschrijving)
            { HeeftExterneFactuur = factuur };
        });

        return BetalingsOverzicht.Bouw(vanaf, tot.Date, regels);
    }
}
