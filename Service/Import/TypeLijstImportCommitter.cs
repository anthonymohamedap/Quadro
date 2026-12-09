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
            .ToDictionaryAsync(l => l.Naam.Trim().ToUpper(), StringComparer.OrdinalIgnoreCase, ct);

        var existing = await db.TypeLijsten
            .AsTracking()
            .Include(t => t.Leverancier)
            .Where(t => !string.IsNullOrWhiteSpace(t.Artikelnummer))
            .ToDictionaryAsync(t => t.Artikelnummer.Trim(), StringComparer.OrdinalIgnoreCase, ct);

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

            var leverancierNaam = NormalizeLeverancierNaam(parsed.Leverancier?.Naam);
            Leverancier? leverancier = null;
            if (leverancierNaam.Length > 0 && !leveranciersByNaam.TryGetValue(leverancierNaam, out leverancier))
            {
                leverancier = new Leverancier { Naam = leverancierNaam };
                db.Leveranciers.Add(leverancier);
                leveranciersByNaam[leverancierNaam] = leverancier;
            }

            if (!existing.TryGetValue(artikelnummer, out var current))
            {
                parsed.Artikelnummer = artikelnummer;
                parsed.Levcode = (parsed.Levcode ?? string.Empty).Trim();
                parsed.Leverancier = leverancier;
                parsed.LaatsteUpdate = DateTime.UtcNow;
                db.TypeLijsten.Add(parsed);
                existing[artikelnummer] = parsed;
                inserted++;
                continue;
            }

            if (leverancier is not null) current.Leverancier = leverancier;
            if (row.IsIngevuld(nameof(TypeLijst.Levcode))) current.Levcode = (parsed.Levcode ?? string.Empty).Trim();
            if (row.IsIngevuld(nameof(TypeLijst.BreedteCm))) current.BreedteCm = parsed.BreedteCm;
            if (row.IsIngevuld(nameof(TypeLijst.Soort))) current.Soort = parsed.Soort;
            if (row.IsIngevuld("Opmerking1") || row.IsIngevuld("Opmerking2")) current.Opmerking = parsed.Opmerking;
            if (row.IsIngevuld(nameof(TypeLijst.VoorraadMeter))) current.VoorraadMeter = parsed.VoorraadMeter;
            if (row.IsIngevuld(nameof(TypeLijst.MinimumVoorraad))) current.MinimumVoorraad = parsed.MinimumVoorraad;
            // Alleen een positieve prijs uit het bestand vervangt de bestaande prijs.
            if (parsed.PrijsPerMeter > 0m) current.PrijsPerMeter = parsed.PrijsPerMeter;
            current.LaatsteUpdate = DateTime.UtcNow;
            updated++;
        }

        await db.SaveChangesAsync(ct);
        return (inserted, updated, skipped);
    }

    private static string NormalizeLeverancierNaam(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToUpperInvariant();
}
