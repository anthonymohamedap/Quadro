using Avalonia.Controls;
using Avalonia.Interactivity;
using QuadroApp.Model.DB;

namespace QuadroApp.Views;

public partial class LijstDialog : Window
{
    private readonly TypeLijst _editCopy;

    public TypeLijst? Result { get; private set; }

    public LijstDialog()
    {
        InitializeComponent();
        _editCopy = new TypeLijst();
        DataContext = _editCopy;
    }

    public LijstDialog(TypeLijst lijst) : this()
    {
        _editCopy.Id = lijst.Id;
        _editCopy.Artikelnummer = lijst.Artikelnummer;
        _editCopy.Levcode = lijst.Levcode;
        _editCopy.Soort = lijst.Soort;
        _editCopy.Opmerking = lijst.Opmerking;
        _editCopy.BreedteCm = lijst.BreedteCm;
        _editCopy.PrijsPerMeter = lijst.PrijsPerMeter;
        _editCopy.VasteKost = lijst.VasteKost;
        _editCopy.WerkMinuten = lijst.WerkMinuten;
        _editCopy.VoorraadMeter = lijst.VoorraadMeter;
        _editCopy.MinimumVoorraad = lijst.MinimumVoorraad;
        _editCopy.InventarisKost = lijst.InventarisKost;
        _editCopy.LeverancierId = lijst.LeverancierId;
        _editCopy.LaatsteUpdate = lijst.LaatsteUpdate;
        _editCopy.Leverancier = lijst.Leverancier;
        _editCopy.WinstFactor = lijst.WinstFactor;
        _editCopy.AfvalPercentage = lijst.AfvalPercentage;
        _editCopy.GereserveerdeVoorraadMeter = lijst.GereserveerdeVoorraadMeter;
        _editCopy.InBestellingMeter = lijst.InBestellingMeter;
        _editCopy.HerbestelNiveauMeter = lijst.HerbestelNiveauMeter;
        _editCopy.IsDealer = lijst.IsDealer;
        // Velden die het venster niet toont, moeten ook mee: de kopie wordt als volledige rij
        // opgeslagen. Zonder de versie (RowVersion / PgVersie) faalde opslaan op PostgreSQL altijd
        // (WHERE xmin = 0), en zonder de andere velden werden ze leeg weggeschreven.
        _editCopy.LaatsteVoorraadCheckOp = lijst.LaatsteVoorraadCheckOp;
        _editCopy.IsGearchiveerd = lijst.IsGearchiveerd;
        _editCopy.RowVersion = lijst.RowVersion;
        _editCopy.PgVersie = lijst.PgVersie;

        // Reset DataContext zodat Avalonia de bindings opnieuw evalueert
        // (TypeLijst implementeert geen INotifyPropertyChanged)
        DataContext = null;
        DataContext = _editCopy;
    }

    private void Annuleer_Click(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close(null);
    }

    private void Opslaan_Click(object? sender, RoutedEventArgs e)
    {
        Result = _editCopy;
        Close(Result);
    }
}
