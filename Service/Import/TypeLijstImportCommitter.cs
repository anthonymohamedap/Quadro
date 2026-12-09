using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Model.Import;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace QuadroApp.Service.Import;

public sealed class TypeLijstImportCommitter : IImportCommitter<TypeLijst>
{
    public async Task<(int inserted, int updated, int skipped)> CommitAsync(IReadOnlyList<ImportRowResult<TypeLijst>> validRows, AppDbContext db, CancellationToken ct)
    {
        var inserted = 0;
        var updated = 0;
        var skipped = 0;

        var leveranciersByNaam = await db.Leveranciers
            .Where(l => !string.IsNullOrWhiteSpace(l.Naam))
            .ToDictionaryAsync(l => l.Naam.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase, ct);

        var existing = await TypeLijstImportWijzigingen.LaadActieveLijstenAsync(db, volgWijzigingen: true, ct);

        foreach (var row in validRows)
        {
            ct.ThrowIfCancellationRequested();

            if (row.Parsed is null)
            {
                skipped++;
                continue;
            }

            var parsed = row.Parsed;
            var artikelnummer = parsed.Artikelnummer.Trim();
            if (string.IsNullOrWhiteSpace(artikelnummer))
            {
                skipped++;
                continue;
            }

            existing.TryGetValue(artikelnummer, out var current);
            if (row.Voorstel is { } voorstel && voorstel.BestaandId != current?.Id)
                throw new ImportVoorbeeldVerouderdException(artikelnummer);

            if (current is null)
            {
                var leverancierNaam = TypeLijstImportWijzigingen.LeverancierNaam(parsed);
                parsed.Artikelnummer = artikelnummer;
                parsed.Levcode = (parsed.Levcode ?? string.Empty).Trim();
                parsed.Leverancier = leverancierNaam.Length > 0 ? ZoekLeverancier(leverancierNaam) : null;
                parsed.LaatsteUpdate = DateTime.UtcNow;
                db.TypeLijsten.Add(parsed);
                existing[artikelnummer] = parsed;
                inserted++;
                continue;
            }

            var wijzigingen = TypeLijstImportWijzigingen.Bepaal(row, current, db, ZoekLeverancier);
            if (row.Voorstel is { } getoond && !getoond.Wijzigingen.SequenceEqual(wijzigingen.Select(w => w.Veld)))
                throw new ImportVoorbeeldVerouderdException(artikelnummer);

            foreach (var wijziging in wijzigingen)
                wijziging.Toepassen();
            current.LaatsteUpdate = DateTime.UtcNow;
            updated++;
        }

        await db.SaveChangesAsync(ct);
        return (inserted, updated, skipped);

        Leverancier ZoekLeverancier(string naam)
        {
            if (leveranciersByNaam.TryGetValue(naam, out var leverancier))
                return leverancier;

            leverancier = new Leverancier { Naam = naam };
            db.Leveranciers.Add(leverancier);
            leveranciersByNaam[naam] = leverancier;
            return leverancier;
        }
    }
}
