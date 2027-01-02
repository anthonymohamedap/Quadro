using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Model.Import;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace QuadroApp.Service.Import;

internal static class TypeLijstImportWijzigingen
{
    private static readonly CultureInfo NlBe = CultureInfo.GetCultureInfo("nl-BE");

    public static Task<Dictionary<string, TypeLijst>> LaadActieveLijstenAsync(
        AppDbContext db, bool volgWijzigingen, CancellationToken ct)
    {
        var lijsten = volgWijzigingen ? db.TypeLijsten.AsTracking() : db.TypeLijsten.AsNoTracking();
        return lijsten.Include(lijst => lijst.Leverancier)
            .Where(lijst => !lijst.IsGearchiveerd && !string.IsNullOrWhiteSpace(lijst.Artikelnummer))
            .ToDictionaryAsync(lijst => lijst.Artikelnummer.Trim(), StringComparer.OrdinalIgnoreCase, ct);
    }

    public static string LeverancierNaam(TypeLijst lijst) =>
        (lijst.Leverancier?.Naam ?? string.Empty).Trim().ToUpperInvariant();

    public static IReadOnlyList<(ImportVeldWijziging Veld, Action Toepassen)> Bepaal(
        ImportRowResult<TypeLijst> rij, TypeLijst huidig, AppDbContext db, Func<string, Leverancier>? zoekLeverancier = null)
    {
        var excel = rij.Parsed!;
        var wijzigingen = new List<(ImportVeldWijziging Veld, Action Toepassen)>();
        var leverancierNaam = LeverancierNaam(excel);
        var vorigeLeverancier = huidig.Leverancier?.Naam;
        var type = db.Database.IsNpgsql() ? db.Model.FindEntityType(typeof(TypeLijst)) : null;

        VoegToe(leverancierNaam.Length > 0 &&
                !string.Equals(vorigeLeverancier?.Trim(), leverancierNaam, StringComparison.OrdinalIgnoreCase),
            "Leverancier", vorigeLeverancier, leverancierNaam,
            () =>
            {
                if (zoekLeverancier is not null)
                    huidig.Leverancier = zoekLeverancier(leverancierNaam);
            });

        var levcode = (excel.Levcode ?? string.Empty).Trim();
        VoegToe(rij.IsIngevuld(nameof(TypeLijst.Levcode)), "Levcode",
            huidig.Levcode, levcode, () => huidig.Levcode = levcode);
        VoegToe(rij.IsIngevuld(nameof(TypeLijst.Soort)), "Type",
            huidig.Soort, excel.Soort, () => huidig.Soort = excel.Soort);
        var breedte = OpslagWaarde(nameof(TypeLijst.BreedteCm), excel.BreedteCm);
        VoegToe(rij.IsIngevuld(nameof(TypeLijst.BreedteCm)), "Breedte (cm)",
            huidig.BreedteCm, breedte, () => huidig.BreedteCm = breedte);
        var prijs = OpslagWaarde(nameof(TypeLijst.PrijsPerMeter), excel.PrijsPerMeter);
        VoegToe(excel.PrijsPerMeter > 0m, "Prijs per meter",
            huidig.PrijsPerMeter, prijs, () => huidig.PrijsPerMeter = prijs,
            bedrag => $"€ {bedrag.ToString("0.00##########################", NlBe)}");
        var voorraad = OpslagWaarde(nameof(TypeLijst.VoorraadMeter), excel.VoorraadMeter);
        VoegToe(rij.IsIngevuld(nameof(TypeLijst.VoorraadMeter)), "Stock",
            huidig.VoorraadMeter, voorraad, () => huidig.VoorraadMeter = voorraad);
        var minimum = OpslagWaarde(nameof(TypeLijst.MinimumVoorraad), excel.MinimumVoorraad);
        VoegToe(rij.IsIngevuld(nameof(TypeLijst.MinimumVoorraad)), "Minstock",
            huidig.MinimumVoorraad, minimum, () => huidig.MinimumVoorraad = minimum);
        VoegToe(rij.IsIngevuld("Opmerking1") || rij.IsIngevuld("Opmerking2"), "Opmerking",
            huidig.Opmerking, excel.Opmerking, () => huidig.Opmerking = excel.Opmerking);

        return wijzigingen;

        decimal OpslagWaarde(string eigenschap, decimal waarde) => type?.FindProperty(eigenschap)?.GetScale() is int schaal
            ? Math.Round(waarde, schaal, MidpointRounding.AwayFromZero)
            : waarde;

        void VoegToe<T>(bool bijwerken, string veld, T voor, T na, Action toepassen, Func<T, string?>? format = null)
        {
            if (!bijwerken || EqualityComparer<T>.Default.Equals(voor, na))
                return;

            var toon = format ?? (waarde => waarde is decimal getal
                ? getal.ToString("0.############################", NlBe)
                : Convert.ToString(waarde, NlBe));
            wijzigingen.Add((new ImportVeldWijziging(veld, toon(voor), toon(na)), toepassen));
        }
    }
}
