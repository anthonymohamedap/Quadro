using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service.Interfaces;
using QuadroApp.Service.Verkoop;
using System.Collections.Generic;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace QuadroApp.ViewModels;

/// <summary>Een optionele beperking van de verkooplijst tot één fase.</summary>
public sealed record VerkoopFaseFilter(VerkoopFase? Fase, string Titel);

public partial class OffertesLijstViewModel : ObservableObject, IAsyncInitializable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IOfferteNavigationService _offerteNav;
    private readonly IDialogService _dialogs;
    private readonly INavigationService _nav;
    private readonly IOfferteArchiefService _archiefService;
    private readonly IToastService _toast;
    private readonly IVerkoopOverzichtService _overzicht;
    private readonly IWerkBonWorkflowService? _werkBonWorkflow;
    private readonly IWorkflowService? _workflow;

    private List<VerkoopOverzichtRegel> _alle = new();
    public ObservableCollection<VerkoopOverzichtRegel> FilteredOffertes { get; } = new();

    private static readonly IReadOnlyList<VerkoopFaseFilter> FaseOpties = Array.AsReadOnly<VerkoopFaseFilter>(
    [
        new(null, "Alle fases"),
        new(VerkoopFase.OpenOffertes, "Open offertes"),
        new(VerkoopFase.LopendeWerkbonnen, "Lopende werkbonnen"),
        new(VerkoopFase.KlaarOmAfTeHalen, "Klaar om af te halen"),
        new(VerkoopFase.Afgerond, "Afgerond"),
        new(VerkoopFase.Geannuleerd, "Geannuleerd")
    ]);

    public IReadOnlyList<VerkoopFaseFilter> Fasefilters => FaseOpties;

    [ObservableProperty] private VerkoopFaseFilter? geselecteerdeFasefilter = FaseOpties[0];

    public bool IsLeeg => FilteredOffertes.Count == 0;

    // ── Jaar-filter ──────────────────────────────────────────────────────────
    public ObservableCollection<int> BeschikbareJaren { get; } = new();

    /// <summary>0 = alle jaren.</summary>
    [ObservableProperty] private int geselecteerdJaar = 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenPlanningCommand))]
    private VerkoopOverzichtRegel? selectedOfferte;
    [ObservableProperty] private string? zoekterm;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string? foutmelding;

    public OffertesLijstViewModel(
        IDbContextFactory<AppDbContext> dbFactory,
        IOfferteNavigationService offerteNav,
        IDialogService dialogs,
        INavigationService nav,
        IToastService toast,
        IOfferteArchiefService archiefService,
        IVerkoopOverzichtService overzicht,
        IWerkBonWorkflowService? werkBonWorkflow = null,
        IWorkflowService? workflow = null)
    {
        _werkBonWorkflow = werkBonWorkflow;
        _workflow       = workflow;
        _overzicht      = overzicht;
        _dbFactory      = dbFactory;
        _offerteNav     = offerteNav;
        _dialogs        = dialogs;
        _nav            = nav;
        _toast          = toast;
        _archiefService = archiefService;
    }

    public async Task InitializeAsync() => await LoadAsync();

    partial void OnZoektermChanged(string? value) => ApplyFilter();
    partial void OnGeselecteerdJaarChanged(int value) => ApplyFilter();
    partial void OnGeselecteerdeFasefilterChanged(VerkoopFaseFilter? value) => ApplyFilter();

    // ── Laden ────────────────────────────────────────────────────────────────

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (IsBusy) return;

        var huidigId = SelectedOfferte?.OfferteId;
        try
        {
            IsBusy = true;
            Foutmelding = null;

            var list = (await _overzicht.GetOverzichtAsync()).ToList();
            _alle = list;

            // Bouw jaar-dropdown
            var jaren = list
                .Select(o => o.Datum.Year)
                .Distinct()
                .OrderByDescending(y => y)
                .ToList();

            var huidigJaar = GeselecteerdJaar;
            BeschikbareJaren.Clear();
            BeschikbareJaren.Add(0); // "Alle jaren"
            foreach (var j in jaren) BeschikbareJaren.Add(j);
            GeselecteerdJaar = jaren.Contains(huidigJaar) ? huidigJaar : 0;

            ApplyFilter(huidigId);
        }
        catch (Exception ex)
        {
            // Fix: laadfouten waren onzichtbaar (Foutmelding was nergens gebonden).
            // Toon nu een toast, consistent met DeleteAsync.
            Foutmelding = $"Fout bij laden: {ex.Message}";
            _toast.Error($"Laden van offertes mislukt: {ex.Message}");
        }
        finally { IsBusy = false; }
    }

    private void ApplyFilter(int? huidigId = null)
    {
        var binnenJaar = _alle.AsEnumerable();
        if (GeselecteerdJaar > 0)
            binnenJaar = binnenJaar.Where(o => o.Datum.Year == GeselecteerdJaar);

        huidigId ??= SelectedOfferte?.OfferteId;
        FilteredOffertes.Clear();
        foreach (var o in Filter(binnenJaar, GeselecteerdeFasefilter?.Fase, Zoekterm))
            FilteredOffertes.Add(o);
        SelectedOfferte = huidigId.HasValue
            ? FilteredOffertes.FirstOrDefault(o => o.OfferteId == huidigId.Value)
            : null;
        OnPropertyChanged(nameof(IsLeeg));
    }

    /// <summary>Zoekt op nummer of klantnaam, binnen een fase als die gekozen is.</summary>
    public static IEnumerable<VerkoopOverzichtRegel> Filter(
        IEnumerable<VerkoopOverzichtRegel> regels, VerkoopFase? fase, string? zoekterm)
    {
        var term = zoekterm?.Trim();
        var q = fase is null ? regels : regels.Where(o => o.Fase == fase.Value);

        if (!string.IsNullOrEmpty(term))
            q = q.Where(o =>
                o.NummerTekst.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                o.OfferteNummer.ToString().Contains(term, StringComparison.OrdinalIgnoreCase) ||
                o.KlantNaam.Contains(term, StringComparison.OrdinalIgnoreCase));

        return q;
    }

    // ── Navigatie ────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task NewAsync() => await _offerteNav.NieuweVerkoopAsync();   // fix 08/11: in het dossier

    [RelayCommand(CanExecute = nameof(KanOpenen))]
    private async Task OpenAsync()
    {
        if (SelectedOfferte is null) return;
        await _offerteNav.OpenVerkoopAsync(SelectedOfferte.OfferteId);   // US-95: het dossier is de standaard
    }

    private bool KanOpenen() => SelectedOfferte is not null;

    /// <summary>Planning openen voor de werkbon van de gekozen verkoop (zelfde venster als in Werkbonnen).</summary>
    [RelayCommand(CanExecute = nameof(KanPlanningOpenen))]
    private async Task OpenPlanningAsync()
    {
        if (SelectedOfferte?.WerkBonId is not int werkBonId || _werkBonWorkflow is null || _workflow is null)
        {
            _toast.Warning("Kies eerst een verkoop met een werkbon.");
            return;
        }

        // US-92: planning als pagina; "Terug" komt terug in deze lijst met dezelfde filters.
        var lijst = this;
        await PlanningPaginaViewModel.ToonAsync(_nav, _dbFactory, _werkBonWorkflow, _toast, _workflow,
            werkBonId, () => _nav.NavigateToAsync(lijst));
    }

    private bool KanPlanningOpenen() =>
        SelectedOfferte is { WerkBonId: not null, Fase: VerkoopFase.LopendeWerkbonnen }
        && _werkBonWorkflow is not null && _workflow is not null;

    /// <summary>Werklijst van een week (US-98), opent op de huidige week.</summary>
    [RelayCommand]
    private async Task OpenWeekLijstAsync()
    {
        if (_workflow is null) return;
        var vandaag = DateTime.Today;
        var vm = new WeekWerkLijstViewModel(_dbFactory, _workflow, _toast);
        await vm.InitializeAsync(System.Globalization.ISOWeek.GetYear(vandaag), System.Globalization.ISOWeek.GetWeekOfYear(vandaag));
        var window = new QuadroApp.Views.WeekWerkLijstWindow { DataContext = vm };
        if (App.Current?.ApplicationLifetime is
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner })
            await window.ShowDialog(owner);

        // Afdrukken van de weeklijst kan verkopen op In productie zetten (US-87).
        await LoadAsync();
    }

    // ── Verwijderen = archiveren ──────────────────────────────────────────────
    // Offertes worden nooit permanent verwijderd vanuit de lijst.
    // Ze gaan naar het archief (volledige snapshot bewaard) zodat ze herstelbaar blijven.
    // Permanent verwijderen kan enkel vanuit het archief zelf.

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedOfferte is null) return;

        // Lopende verkoop (werkbon, productie, klaar of afgehaald maar nog niet betaald): eerst annuleren.
        if (!QuadroApp.Service.OfferteArchiefService.MagNaarArchief(SelectedOfferte.Fase))
        {
            await _dialogs.ShowErrorAsync("Niet naar archief",
                $"Verkoop {SelectedOfferte.NummerTekst} loopt nog. {QuadroApp.Service.OfferteArchiefService.EerstAnnulerenMelding}\n\n" +
                "Naar archief kan enkel bij een open offerte (nog geen werkbon), een geannuleerde of een afgeronde verkoop.");
            return;
        }

        var klantNaam = !string.IsNullOrWhiteSpace(SelectedOfferte.KlantNaam)
            ? SelectedOfferte.KlantNaam
            : $"verkoop {SelectedOfferte.NummerTekst}";

        var ok = await _dialogs.ConfirmAsync(
            "Offerte naar archief",
            $"'{klantNaam}' ({SelectedOfferte.NummerTekst}) verplaatsen naar het archief? " +
            $"De offerte verdwijnt uit de actieve lijst maar blijft volledig herstelbaar via Archief.");
        if (!ok) return;

        IsBusy = true;
        try
        {
            await _archiefService.ArchiveerAsync(SelectedOfferte.OfferteId);
            _toast.Success($"Verkoop {SelectedOfferte.NummerTekst} gearchiveerd.");
            IsBusy = false;   // anders slaat LoadAsync het herladen over (het scherm staat nog op 'bezig')
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _toast.Error($"Archiveren mislukt: {ex.Message}");
        }
        finally { IsBusy = false; }
    }

    // ── Archief openen ───────────────────────────────────────────────────────

    [RelayCommand]
    private async Task OpenArchiefAsync() => await _nav.NavigateToAsync<ArchiefViewModel>();

    [RelayCommand]
    private async Task GaTerugAsync() => await _nav.NavigateToAsync<HomeViewModel>();
}
