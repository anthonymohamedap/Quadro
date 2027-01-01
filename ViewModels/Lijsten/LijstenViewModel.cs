using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service.Import;
using QuadroApp.Service.Interfaces;
using QuadroApp.Validation;
using QuadroApp.Views;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace QuadroApp.ViewModels;

public partial class LijstenViewModel : ObservableObject, IAsyncInitializable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly INavigationService _nav;
    private readonly IDialogService _dialogs;
    private readonly ILijstDialogService _lijstDialog;
    private readonly TypeLijstImportDefinition _typeLijstImportDefinition;
    private readonly ICrudValidator<TypeLijst> _validator;
    private readonly IToastService _toast;

    [ObservableProperty]
    private string? leverancierZoekterm;

    [ObservableProperty]
    private ObservableCollection<Leverancier> gefilterdeLeveranciers = new();

    [ObservableProperty]
    private ObservableCollection<TypeLijst> lijsten = new();

    [ObservableProperty]
    private ObservableCollection<TypeLijst> filteredLijsten = new();

    [ObservableProperty]
    private List<Leverancier> leveranciers = new();

    [ObservableProperty]
    private Leverancier? selectedLeverancier;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(TerugzettenCommand))]
    [NotifyCanExecuteChangedFor(nameof(DefinitiefVerwijderenCommand))]
    private TypeLijst? geselecteerdeLijst;

    /// <summary>Afspraak 19/11/2026: gearchiveerde lijsten tonen, terugzetten of definitief verwijderen.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TerugzettenCommand))]
    [NotifyCanExecuteChangedFor(nameof(DefinitiefVerwijderenCommand))]
    private bool toonGearchiveerd;

    /// <summary>Het vinkje "Toon gearchiveerde" enkel voor wie lijsten mag archiveren.</summary>
    public bool MagArchiefBeheren => _auth.HeeftPermissie(QuadroApp.Service.Security.Permissie.LijstVerwijderen);

    private QuadroApp.Service.ArchiefBeheerService ArchiefBeheer => new(_dbFactory, _auth);

    [ObservableProperty] private bool isDetailOpen;
    [ObservableProperty] private string zoekterm = string.Empty;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string? foutmelding;

    [ObservableProperty] private ObservableCollection<TypeLijst> pagedLijsten = new();
    [ObservableProperty] private ObservableCollection<TypeLijst> selectedLijsten = new();
    [ObservableProperty] private int currentPage = 1;
    [ObservableProperty] private int pageSize = 10;

    public TypeLijst? Selected => GeselecteerdeLijst;

    public int TotalPages
    {
        get
        {
            var count = FilteredLijsten?.Count ?? 0;
            if (count == 0) return 1;
            return (int)Math.Ceiling(count / (double)PageSize);
        }
    }

    public bool CanPrevPage => CurrentPage > 1;
    public bool CanNextPage => CurrentPage < TotalPages;
    public int AantalLijsten => FilteredLijsten?.Count ?? 0;

    public IRelayCommand PrevPageCommand { get; }
    public IRelayCommand NextPageCommand { get; }

    public LijstenViewModel(
        IDbContextFactory<AppDbContext> dbFactory,
        INavigationService nav,
        IDialogService dialogs,
        ILijstDialogService lijstDialog,
        TypeLijstImportDefinition typeLijstImportDefinition,
        ICrudValidator<TypeLijst> validator,
        IToastService toast,
        IAuthService auth)
    {
        _auth = auth;
        MagPrijzenWijzigen = _auth.HeeftPermissie(QuadroApp.Service.Security.Permissie.PrijzenWijzigen);
        _dbFactory = dbFactory;
        _nav = nav;
        _dialogs = dialogs;
        _lijstDialog = lijstDialog;
        _typeLijstImportDefinition = typeLijstImportDefinition;
        _validator = validator;
        _toast = toast;

        PrevPageCommand = new RelayCommand(
            execute: () =>
            {
                if (!CanPrevPage) return;
                CurrentPage--;
                UpdatePagedLijsten();
            },
            canExecute: () => CanPrevPage
        );

        NextPageCommand = new RelayCommand(
            execute: () =>
            {
                if (!CanNextPage) return;
                CurrentPage++;
                UpdatePagedLijsten();
            },
            canExecute: () => CanNextPage
        );
    }

    public async Task InitializeAsync() => await LoadAsync();

    partial void OnZoektermChanged(string value) => ApplyFilter();

    partial void OnGeselecteerdeLijstChanged(TypeLijst? value)
    {
        // In de lijst met gearchiveerde lijsten opent er geen bewerkpaneel.
        IsDetailOpen = value is not null && !ToonGearchiveerd;
        SyncSelectedLeverancierFromLijst();
    }

    partial void OnFilteredLijstenChanged(ObservableCollection<TypeLijst> value)
    {
        CurrentPage = 1;
        UpdatePagedLijsten();
        OnPropertyChanged(nameof(AantalLijsten));
        OnPropertyChanged(nameof(TotalPages));
        NotifyPagingCanExecute();
    }

    partial void OnPageSizeChanged(int value)
    {
        if (value <= 0) PageSize = 10;
        CurrentPage = 1;
        UpdatePagedLijsten();
        OnPropertyChanged(nameof(TotalPages));
        NotifyPagingCanExecute();
    }

    partial void OnCurrentPageChanged(int value)
    {
        if (CurrentPage < 1) CurrentPage = 1;
        if (CurrentPage > TotalPages) CurrentPage = TotalPages;

        UpdatePagedLijsten();
        NotifyPagingCanExecute();
    }

    partial void OnSelectedLeverancierChanged(Leverancier? value)
    {
        if (GeselecteerdeLijst is null)
        {
            return;
        }

        if (value is null)
        {
            return;
        }

        GeselecteerdeLijst.Leverancier = value;
        GeselecteerdeLijst.LeverancierId = value.Id;
    }

    partial void OnLeverancierZoektermChanged(string? value) => FilterLeveranciers();

    private void NotifyPagingCanExecute()
    {
        (PrevPageCommand as RelayCommand)?.NotifyCanExecuteChanged();
        (NextPageCommand as RelayCommand)?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanPrevPage));
        OnPropertyChanged(nameof(CanNextPage));
    }

    private void UpdatePagedLijsten()
    {
        if (CurrentPage < 1) CurrentPage = 1;
        if (CurrentPage > TotalPages) CurrentPage = TotalPages;

        var skip = (CurrentPage - 1) * PageSize;
        var page = FilteredLijsten.Skip(skip).Take(PageSize).ToList();
        PagedLijsten = new ObservableCollection<TypeLijst>(page);

        OnPropertyChanged(nameof(TotalPages));
        NotifyPagingCanExecute();
    }

    private void SyncSelectedLeverancierFromLijst()
    {
        if (GeselecteerdeLijst is null)
        {
            SelectedLeverancier = null;
            return;
        }

        var id = GeselecteerdeLijst.LeverancierId;
        if (id > 0)
        {
            SelectedLeverancier = Leveranciers.FirstOrDefault(l => l.Id == id);
            return;
        }

        var naam = (GeselecteerdeLijst.Leverancier?.Naam ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(naam))
        {
            SelectedLeverancier = Leveranciers.FirstOrDefault(l =>
                string.Equals(l.Naam, naam, StringComparison.OrdinalIgnoreCase));
        }
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (IsBusy) return;

        try
        {
            IsBusy = true;
            Foutmelding = null;

            await using var db = await _dbFactory.CreateDbContextAsync();

            Leveranciers = await db.Leveranciers
                .AsNoTracking()
                .OrderBy(l => l.Naam)
                .ToListAsync();

            var lijstenData = ToonGearchiveerd
                ? await ArchiefBeheer.GearchiveerdeLijstenAsync()
                : await db.TypeLijsten
                    .Where(t => !t.IsGearchiveerd)
                    .Include(t => t.Leverancier)
                    .AsNoTracking()
                    .OrderBy(t => t.Artikelnummer)
                    .ToListAsync();

            Lijsten = new ObservableCollection<TypeLijst>(lijstenData);
            GefilterdeLeveranciers = new ObservableCollection<Leverancier>(Leveranciers);

            ApplyFilter();
            SyncSelectedLeverancierFromLijst();
            UpdatePagedLijsten();
        }
        catch (Exception ex)
        {
            Foutmelding = $"Fout bij laden lijsten: {ex.Message}";
            await _dialogs.ShowErrorAsync("Laden mislukt", Foutmelding);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Action? OnTerug { get; set; }

    [RelayCommand]
    private async Task GaTerugAsync()
    {
        if (OnTerug is not null)
            OnTerug();
        else
            await _nav.NavigateToAsync<HomeViewModel>();
    }

    [RelayCommand]
    private void Nieuw()
    {
        var nieuwe = new TypeLijst { LaatsteUpdate = DateTime.UtcNow };
        GeselecteerdeLijst = nieuwe;
        SelectedLeverancier = null;
        IsDetailOpen = true;
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    // ── Klantgesprek 10/12/2026: de zichtbare (gefilterde) lijsten afdrukken, bv. alle lijsten van één leverancier ──
    [RelayCommand]
    private Task AfdrukkenOverzichtAsync() => AfdrukkenAsync(QuadroApp.Service.LijstenAfdruk.Overzicht);

    [RelayCommand]
    private Task AfdrukkenInventarisAsync() => AfdrukkenAsync(QuadroApp.Service.LijstenAfdruk.Inventaris);

    /// <summary>"zoekterm "EUR"" of null zonder zoekterm; gearchiveerde lijsten staan er apart bij.</summary>
    public static string? AfdrukFilterTekst(string? zoekterm, bool gearchiveerd)
    {
        var delen = new List<string>();
        if (!string.IsNullOrWhiteSpace(zoekterm)) delen.Add($"zoekterm \"{zoekterm.Trim()}\"");
        if (gearchiveerd) delen.Add("gearchiveerde lijsten");
        return delen.Count == 0 ? null : string.Join(", ", delen);
    }

    private async Task AfdrukkenAsync(QuadroApp.Service.LijstenAfdruk soort)
    {
        if (IsBusy) return;
        if (FilteredLijsten.Count == 0)
        {
            _toast.Warning("Geen lijsten om af te drukken.");
            return;
        }

        try
        {
            IsBusy = true;
            var lijsten = FilteredLijsten.ToList();
            var filter = AfdrukFilterTekst(Zoekterm, ToonGearchiveerd);
            var path = await Task.Run(() => new QuadroApp.Service.PdfLijstenExporter().Export(lijsten, soort, filter));

            if (!System.IO.File.Exists(path))
            {
                _toast.Error("PDF kon niet aangemaakt worden.");
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast.Error($"Afdrukken mislukt: {ex.InnerException?.Message ?? ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnToonGearchiveerdChanged(bool value)
    {
        GeselecteerdeLijst = null;
        IsDetailOpen = false;
        _ = LoadAsync();
    }

    private bool CanArchiefActie() => ToonGearchiveerd && GeselecteerdeLijst is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanArchiefActie))]
    private async Task TerugzettenAsync()
    {
        if (GeselecteerdeLijst is not { } lijst) return;
        try
        {
            await ArchiefBeheer.ZetLijstTerugAsync(lijst.Id);
            _toast.Success($"Lijst {lijst.Artikelnummer} staat weer bij de lijsten.");
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Terugzetten mislukt", ex.GetBaseException().Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanArchiefActie))]
    private async Task DefinitiefVerwijderenAsync()
    {
        if (GeselecteerdeLijst is not { } lijst) return;
        try
        {
            var reden = await ArchiefBeheer.WaaromLijstNietWegAsync(lijst.Id);
            if (reden is not null)
            {
                await _dialogs.ShowErrorAsync("Definitief verwijderen kan niet", reden);
                return;
            }
            var ok = await _dialogs.ConfirmAsync("Lijst definitief verwijderen",
                $"Lijst {lijst.Artikelnummer} definitief verwijderen? Dit kan niet ongedaan gemaakt worden.");
            if (!ok) return;

            await ArchiefBeheer.VerwijderLijstDefinitiefAsync(lijst.Id);
            _toast.Success($"Lijst {lijst.Artikelnummer} is definitief verwijderd.");
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Verwijderen mislukt", ex.GetBaseException().Message);
        }
    }

    private bool CanEdit() => GeselecteerdeLijst is not null;
    private bool CanDelete() => GeselecteerdeLijst is not null;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task EditAsync()
    {
        if (GeselecteerdeLijst is null) return;

        try
        {
            var ok = await _lijstDialog.EditAsync(GeselecteerdeLijst);
            if (ok is null) return;

            await SaveAsync();
        }
        catch (Exception ex)
        {
            Foutmelding = $"Bewerken mislukt: {ex.Message}";
            await _dialogs.ShowErrorAsync("Bewerken mislukt", Foutmelding);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (GeselecteerdeLijst is null) return;

        // US-32: lijst bewerken omvat prijsvelden -> rol-afhankelijk
        if (!_auth.HeeftPermissie(QuadroApp.Service.Security.Permissie.PrijzenWijzigen))
        {
            _toast.Warning("Onvoldoende rechten om lijsten (incl. prijzen) te wijzigen.");
            return;
        }

        try
        {
            IsBusy = true;
            Foutmelding = null;

            GeselecteerdeLijst.LeverancierId = SelectedLeverancier?.Id ?? GeselecteerdeLijst.LeverancierId;
            GeselecteerdeLijst.Artikelnummer = (GeselecteerdeLijst.Artikelnummer ?? string.Empty).Trim();
            GeselecteerdeLijst.Soort = (GeselecteerdeLijst.Soort ?? string.Empty).Trim();
            GeselecteerdeLijst.LaatsteUpdate = DateTime.UtcNow;

            bool isNieuw = GeselecteerdeLijst.Id == 0;

            var vr = isNieuw
                ? await _validator.ValidateCreateAsync(GeselecteerdeLijst)
                : await _validator.ValidateUpdateAsync(GeselecteerdeLijst);

            var warn = vr.WarningText();
            if (!string.IsNullOrWhiteSpace(warn)) _toast.Warning(warn);

            if (!vr.IsValid)
            {
                _toast.Error(vr.ErrorText());
                return;
            }

            await using var db = await _dbFactory.CreateDbContextAsync();

            if (isNieuw)
            {
                var leverancier = GeselecteerdeLijst.Leverancier;
                GeselecteerdeLijst.Leverancier = null!;
                db.TypeLijsten.Add(GeselecteerdeLijst);
                await db.SaveChangesAsync();
                GeselecteerdeLijst.Leverancier = leverancier;
            }
            else
            {
                var leverancier = GeselecteerdeLijst.Leverancier;
                GeselecteerdeLijst.Leverancier = null!;
                db.TypeLijsten.Attach(GeselecteerdeLijst);
                db.Entry(GeselecteerdeLijst).State = EntityState.Modified;
                await db.SaveChangesAsync();
                GeselecteerdeLijst.Leverancier = leverancier;
            }

            if (GeselecteerdeLijst.VoorraadMeter < GeselecteerdeLijst.MinimumVoorraad)
            {
                _toast.Warning($"Voorraad bijna op voor lijst {GeselecteerdeLijst.Artikelnummer}");
            }

            _toast.Success("Lijst opgeslagen.");
            IsBusy = false;   // anders slaat LoadAsync het herladen over (het scherm staat nog op 'bezig')
            await LoadAsync();

            IsDetailOpen = false;
            GeselecteerdeLijst = null;
        }
        catch (Exception ex) when (QuadroApp.Service.Concurrency.ConcurrencyUx.Melding(ex) is { } conflict)
        {
            // REL-03: iemand anders wijzigde deze lijst intussen — nette melding + herladen.
            Foutmelding = conflict;
            _toast.Warning(conflict);
            IsBusy = false;   // anders slaat LoadAsync het herladen over (het scherm staat nog op 'bezig')
            await LoadAsync();
        }
        catch (Exception ex)
        {
            var msg = ex.InnerException?.Message ?? ex.Message;
            Foutmelding = $"Opslaan mislukt: {msg}";
            _toast.Error(Foutmelding);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ImportExcelAsync()
    {
        try
        {
            if (IsBusy) return;
            IsBusy = true;

            var ok = await _dialogs.ShowUnifiedImportPreviewAsync(_typeLijstImportDefinition);
            if (!ok)
            {
                return;
            }

            IsBusy = false;   // anders slaat LoadAsync het herladen over (het scherm staat nog op 'bezig')
            await LoadAsync();
            _toast.Success("Import van lijsten voltooid.");
        }
        catch (Exception ex)
        {
            var msg = ex.InnerException?.Message ?? ex.Message;
            Foutmelding = $"Import mislukt: {msg}";
            _toast.Error(Foutmelding);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private readonly IAuthService _auth;

    /// <summary>UI-hint: verberg prijs-/bewerkacties voor wie geen rechten heeft (guard blijft in SaveAsync).</summary>
    public bool MagPrijzenWijzigen { get; }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (GeselecteerdeLijst is null)
            return;

        // US-32: rol-afhankelijke actie
        if (!_auth.HeeftPermissie(QuadroApp.Service.Security.Permissie.LijstVerwijderen))
        {
            _toast.Warning("Onvoldoende rechten om lijsten te archiveren.");
            return;
        }

        var ok = await _dialogs.ConfirmAsync(
            "Lijst archiveren",
            $"Ben je zeker dat je lijst '{GeselecteerdeLijst.Artikelnummer}' wil archiveren?\n\n" +
            "De lijst wordt verborgen maar bestaande offertes en bestellingen blijven intact.");

        if (!ok) return;

        try
        {
            IsBusy = true;
            Foutmelding = null;

            await using var db = await _dbFactory.CreateDbContextAsync();

            // Soft delete: vlag zetten i.p.v. record verwijderen.
            // De Restrict FK op LeverancierBestelLijn.TypeLijstId blokkeert
            // geen enkel probleem meer — er wordt niets verwijderd uit de DB.
            var dbLijst = await db.TypeLijsten.FindAsync(GeselecteerdeLijst.Id);
            if (dbLijst is null) return;

            dbLijst.IsGearchiveerd = true;
            await db.SaveChangesAsync();

            IsBusy = false;   // anders slaat LoadAsync het herladen over (het scherm staat nog op 'bezig')
            await LoadAsync();

            IsDetailOpen = false;
            GeselecteerdeLijst = null;
        }
        catch (Exception ex)
        {
            Foutmelding = $"Archiveren mislukt: {ex.Message}";
            await _dialogs.ShowErrorAsync("Archiveren mislukt", Foutmelding);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyFilter()
    {
        if (Lijsten.Count == 0)
        {
            FilteredLijsten = new ObservableCollection<TypeLijst>();
            return;
        }

        if (string.IsNullOrWhiteSpace(Zoekterm))
        {
            FilteredLijsten = new ObservableCollection<TypeLijst>(Lijsten);
            return;
        }

        var term = Zoekterm.Trim().ToLowerInvariant();
        var filtered = Lijsten.Where(l =>
            (l.Artikelnummer ?? string.Empty).ToLowerInvariant().Contains(term) ||
            (l.Leverancier?.Naam ?? string.Empty).ToLowerInvariant().Contains(term));

        FilteredLijsten = new ObservableCollection<TypeLijst>(filtered);
    }

    private void FilterLeveranciers()
    {
        if (Leveranciers is null) return;

        IEnumerable<Leverancier> filtered;

        if (string.IsNullOrWhiteSpace(LeverancierZoekterm))
        {
            filtered = Leveranciers;
        }
        else
        {
            var term = LeverancierZoekterm.Trim().ToLowerInvariant();
            filtered = Leveranciers.Where(l =>
                (l.Naam ?? string.Empty).ToLowerInvariant().Contains(term));
        }

        var list = filtered.ToList();

        if (SelectedLeverancier is not null && list.All(x => x.Id != SelectedLeverancier.Id))
            list.Insert(0, SelectedLeverancier);

        GefilterdeLeveranciers = new ObservableCollection<Leverancier>(list);
    }

    public void UpdateSelectedLijsten(IEnumerable<TypeLijst> selectedItems)
    {
        SelectedLijsten.Clear();
        foreach (var item in selectedItems.DistinctBy(x => x.Id))
        {
            SelectedLijsten.Add(item);
        }
    }

    [RelayCommand]
    private async Task BulkPrijsUpdateAsync()
    {
        var vm = new BulkLijstenViewModel(_dbFactory, _validator, _toast, _auth)
        {
            RefreshRequested = async () => await LoadAsync()
        };
        await vm.InitializeAsync();

        var window = new BulkLijstenWindow
        {
            DataContext = vm
        };

        vm.RequestClose = confirmed => window.Close(confirmed);

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            window.Show();
            return;
        }

        var owner = desktop.MainWindow;
        if (owner is null)
        {
            window.Show();
            return;
        }

        _ = await window.ShowDialog<bool>(owner);
    }
}
