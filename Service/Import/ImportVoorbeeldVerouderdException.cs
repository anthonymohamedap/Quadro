using System;

namespace QuadroApp.Service.Import;

public sealed class ImportVoorbeeldVerouderdException(string artikelnummer)
    : Exception($"Lijst {artikelnummer} is gewijzigd sinds de controle. Laad het voorbeeld opnieuw.")
{
}
