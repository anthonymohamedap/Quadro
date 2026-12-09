using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Model.Import;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace QuadroApp.Service.Import;

public sealed class TypeLijstImportValidator : IImportValidator<TypeLijst>
{
    public async Task VulVoorstelAanAsync(IReadOnlyList<ImportRowResult<TypeLijst>> rijen, AppDbContext db, CancellationToken ct)
    {
        var geldigeRijen = rijen.Where(rij => rij.IsValid && rij.Parsed is not null).ToList();
        if (geldigeRijen.Count == 0)
            return;

        var bestaande = await TypeLijstImportWijzigingen.LaadActieveLijstenAsync(db, volgWijzigingen: false, ct);
        foreach (var rij in geldigeRijen)
        {
            if (bestaande.TryGetValue(rij.Parsed!.Artikelnummer.Trim(), out var lijst))
            {
                var wijzigingen = TypeLijstImportWijzigingen.Bepaal(rij, lijst, db).Select(w => w.Veld).ToList();
                rij.Voorstel = new ImportRijVoorstel(lijst.Id, wijzigingen);
            }
            else
            {
                rij.Voorstel = new ImportRijVoorstel(null, []);
            }
        }
    }

    public Task ValidateAsync(ImportRowResult<TypeLijst> row, AppDbContext db, CancellationToken ct)
    {
        if (row.Parsed is null)
        {
            row.Issues.Add(new ImportRowIssue
            {
                RowNumber = row.RowNumber,
                ColumnName = "Rij",
                Message = "Rij kon niet worden verwerkt.",
                Severity = Severity.Error
            });
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(row.Parsed.Artikelnummer))
        {
            row.Issues.Add(new ImportRowIssue
            {
                RowNumber = row.RowNumber,
                ColumnName = "Artikelnummer",
                Message = "Artikelnummer is verplicht.",
                Severity = Severity.Error
            });
        }
        else if (row.Parsed.Artikelnummer.Contains('?'))
        {
            row.Issues.Add(new ImportRowIssue
            {
                RowNumber = row.RowNumber,
                ColumnName = "Artikelnummer",
                Message = "Een artikelnummer mag geen vraagteken bevatten.",
                Severity = Severity.Error,
                RawValue = row.Parsed.Artikelnummer
            });
        }

        if (row.Parsed.BreedteCm < 0)
        {
            row.Issues.Add(new ImportRowIssue
            {
                RowNumber = row.RowNumber,
                ColumnName = "BreedteCm",
                Message = "Breedte mag niet negatief zijn.",
                Severity = Severity.Error,
                RawValue = row.Parsed.BreedteCm.ToString()
            });
        }

        return Task.CompletedTask;
    }
}
