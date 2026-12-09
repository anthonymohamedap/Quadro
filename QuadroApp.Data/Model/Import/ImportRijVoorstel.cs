using System.Collections.Generic;

namespace QuadroApp.Model.Import;

public sealed record ImportRijVoorstel(int? BestaandId, IReadOnlyList<ImportVeldWijziging> Wijzigingen);

public sealed record ImportVeldWijziging(string Veld, string? Voor, string? Na)
{
    public string Overgang => $"{Toon(Voor)} → {Toon(Na)}";

    private static string Toon(string? waarde) => string.IsNullOrEmpty(waarde) ? "—" : waarde;
}
