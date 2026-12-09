using QuadroApp.Model.DB;
using QuadroApp.Model.Import;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace QuadroApp.Service.Import;

public sealed class TypeLijstImportDefinition : IImportPreviewDefinition
{
    private static readonly CultureInfo NlBe = CultureInfo.GetCultureInfo("nl-BE");

    private readonly IImportService _importService;
    private readonly IExcelMap<TypeLijst> _map;
    private readonly IImportValidator<TypeLijst> _validator;
    private readonly IImportCommitter<TypeLijst> _committer;

    public TypeLijstImportDefinition(
        IImportService importService,
        IExcelMap<TypeLijst> map,
        IImportValidator<TypeLijst> validator,
        IImportCommitter<TypeLijst> committer)
    {
        _importService = importService;
        _map = map;
        _validator = validator;
        _committer = committer;
    }

    public string EntityName => _map.EntityName;

    public async Task<QuadroApp.Model.Import.ImportResult<object>> DryRunAsync(Stream stream, CancellationToken ct)
    {
        var result = await _importService.DryRunAsync(stream, _map, _validator, ct);
        var convertedRows = result.Rows.Select(r =>
        {
            var converted = new ImportRowResult<object>
            {
                RowNumber = r.RowNumber,
                Parsed = r.Parsed,
                IngevuldeKolommen = r.IngevuldeKolommen
            };
            converted.Issues.AddRange(r.Issues);
            return converted;
        }).ToList();

        return new QuadroApp.Model.Import.ImportResult<object>
        {
            Summary = result.Summary,
            GlobalIssues = result.GlobalIssues,
            Rows = convertedRows
        };
    }

    public async Task<ImportCommitReceipt> CommitAsync(QuadroApp.Model.Import.ImportResult<object> preview, CancellationToken ct)
    {
        var typedRows = preview.Rows.Select(r => new ImportRowResult<TypeLijst>
        {
            RowNumber = r.RowNumber,
            Parsed = r.Parsed as TypeLijst,
            IngevuldeKolommen = r.IngevuldeKolommen
        }).ToList();

        foreach (var pair in preview.Rows.Zip(typedRows))
        {
            pair.Item2.Issues.AddRange(pair.Item1.Issues);
        }

        var typedPreview = new QuadroApp.Model.Import.ImportResult<TypeLijst>
        {
            Summary = preview.Summary,
            GlobalIssues = preview.GlobalIssues,
            Rows = typedRows
        };

        return await _importService.CommitAsync(typedPreview, _committer, ct);
    }

    public IReadOnlyDictionary<string, string?> ToDisplayMap(object item)
    {
        var lijst = item as TypeLijst;
        if (lijst is null)
        {
            return new Dictionary<string, string?>();
        }

        return new Dictionary<string, string?>
        {
            ["Artikelnummer"] = lijst.Artikelnummer,
            ["Leverancier"] = lijst.Leverancier?.Naam,
            ["Levcode"] = lijst.Levcode,
            ["Type"] = lijst.Soort,
            ["Breedte (cm)"] = lijst.BreedteCm.ToString(),
            ["Prijs per meter"] = lijst.PrijsPerMeter == 0m
                ? "—"
                : $"€ {lijst.PrijsPerMeter.ToString("0.00", NlBe)}",
            ["Stock"] = lijst.VoorraadMeter.ToString(),
            ["Minstock"] = lijst.MinimumVoorraad.ToString()
        };
    }

    public string GetItemKey(object item)
    {
        var lijst = item as TypeLijst;
        return lijst is null ? string.Empty : _map.GetKey(lijst);
    }
}
