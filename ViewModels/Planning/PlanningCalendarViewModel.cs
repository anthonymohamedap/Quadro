using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model;
using QuadroApp.Model.DB;
using QuadroApp.Service.Toast;
using QuadroApp.Service.Interfaces;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace QuadroApp.ViewModels;

public partial class PlanningCalendarViewModel : AsyncViewModelBase
{
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly IWerkBonWorkflowService _workflow;
    private readonly IToastService _toast;
    private readonly IWorkflowService _statusWorkflow;

    private const int CapaciteitMinuten = 8 * 60;

    // ───────── UITVOERING VM ─────────

    public PlanningUitvoeringViewModel Uitvoering { get; }

    // Injecteer vanuit de code-behind om een PlanningTijdDialog te tonen.
    // Wordt doorgestuurd naar de uitvoering VM.
    public Func<PlanningTijdDialogViewModel, Task<bool>>? ShowTijdDialogAsync
    {
        set => Uitvoering.ShowTijdDialogAsync = value;
    }

    // Forwarding commands — AXAML en code-behind refereren rechtstreeks aan de calendar VM.
    public IAsyncRelayCommand PlanGeselecteerdeRegelsCommand  => Uitvoering.PlanGeselecteerdeRegelsCommand;
    public IAsyncRelayCommand PlanPerRegelCommand             => Uitvoering.PlanPerRegelCommand;
    public IAsyncRelayCommand<WerkTaak> HerplanTaakCommand   => Uitvoering.HerplanTaakCommand;
    public IAsyncRelayCommand<WerkTaak> VerwijderTaakCommand => Uitvoering.VerwijderTaakCommand;

    // US-49 — drag & drop: één regel op een dag laten vallen (aangeroepen vanuit code-behind).
    public Task PlanRegelOpDatumAsync(int regelId, DateTime datum) => Uitvoering.PlanRegelOpDatumAsync(regelId, datum);

    [ObservableProperty] private DayRow? selectedDayRow;
    [ObservableProperty] private int selectedWeekNr;
    [ObservableProperty] private ObservableCollection<DayRow> weekDayRows = new();

    // US-49 Fase A — dashboard-KPI's (berekend in LoadAsync; read-only presentatie, geen businesslogica).
    [ObservableProperty] private string kpiUtilVandaag = "–";
    [ObservableProperty] private string kpiUtilWeek = "–";
    [ObservableProperty] private int kpiOpenWerkbonnen;
    [ObservableProperty] private int kpiBlokdagen;
    [ObservableProperty] private string kpiBeschikbareUren = "–";

    // US-49 Fase C — dag- en week-samenvatting (berekend in de laad-methodes).
    [ObservableProperty] private string dagGeplandLabel = "0u 0m";
    [ObservableProperty] private string dagVrijLabel = "–";
    [ObservableProperty] private string weekGeplandLabel = "0u 0m";
    [ObservableProperty] private string weekUtilLabel = "0%";

    public IRelayCommand PrevMonthCommand { get; }
    public IRelayCommand NextMonthCommand { get; }
    public IRelayCommand TodayCommand { get; }
    public IAsyncRelayCommand OpenWeekWerkLijstCommand { get; }
    public ReadOnlyObservableCollection<ToastMessage> ToastMessages { get; }

    // ───────── ACTIEVE WERKBON ─────────

    private int _werkBonId;
    public int WerkBonId
    {
        get => _werkBonId;
        private set
        {
            _werkBonId = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HeeftWerkBon));
            OnPropertyChanged(nameof(GeenWerkBon));
            Uitvoering.WerkBonId = value;
        }
    }

    public bool HeeftWerkBon => WerkBonId != 0;
    public bool GeenWerkBon => WerkBonId == 0;

    public PlanningCalendarViewModel(
        IDbContextFactory<AppDbContext> factory,
        IWerkBonWorkflowService workflow,
        IToastService toast,
        IWorkflowService statusWorkflow)
        : base(toast)
    {
        _factory = factory;
        _workflow = workflow;
        _toast = toast;
        _statusWorkflow = statusWorkflow;

        ToastMessages = toast.Messages;

        Uitvoering = new PlanningUitvoeringViewModel(
            factory, workflow, toast,
            RefreshAsync,
            IsDagGeblokkeerd);
        Uitvoering.SelectedDate = SelectedDate;

        PrevMonthCommand = new RelayCommand(PrevMonth);
        NextMonthCommand = new RelayCommand(NextMonth);
        TodayCommand = new RelayCommand(SetToday);
        OpenWeekWerkLijstCommand = new AsyncRelayCommand(OpenWeekWerkLijstAsync);

        UpdateMonthTitle();
    }

    // ───────── OPEN WEEKLIJST ─────────

    private async Task OpenWeekWerkLijstAsync()
    {
        var weekNr = ISOWeek.GetWeekOfYear(SelectedDate);
        var year = SelectedDate.Year;

        var vm = new WeekWerkLijstViewModel(_factory, _statusWorkflow, _toast);
        await vm.InitializeAsync(year, weekNr);

        var win = new QuadroApp.Views.WeekWerkLijstWindow { DataContext = vm };

        if (App.Current?.ApplicationLifetime is
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            var owner = desktop.MainWindow;
            if (owner is null) return;
            await win.ShowDialog(owner);
        }
    }

    // ───────── HEADER ─────────

    private int _year = DateTime.Today.Year;
    public int Year
    {
        get => _year;
        set { SetProperty(ref _year, value); UpdateMonthTitle(); RunAsync(LoadAsync); }
    }

    private int _month = DateTime.Today.Month;
    public int Month
    {
        get => _month;
        set { SetProperty(ref _month, value); UpdateMonthTitle(); RunAsync(LoadAsync); }
    }

    private string _monthTitle = "";
    public string MonthTitle
    {
        get => _monthTitle;
        set => SetProperty(ref _monthTitle, value);
    }

    // Nederlandse cultuur voor maand-/dagnamen in de kalender (voluit geschreven, NL).
    private static readonly CultureInfo Nl = CultureInfo.GetCultureInfo("nl-BE");

    /// <summary>US-80 — "Standaardkader C2 – omschrijving" of het artikelnummer van de lijst.</summary>
    private static string? LijstOfKader(OfferteRegel r)
        => r.KantKlaarKader is not null ? r.StandaardkaderLabel : r.TypeLijst?.Artikelnummer;

    private static string Capitalize(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0], Nl) + s.Substring(1);

    private void UpdateMonthTitle() =>
        MonthTitle = Capitalize(new DateTime(Year, Month, 1).ToString("MMMM yyyy", Nl));

    private void PrevMonth()
    {
        var d = new DateTime(Year, Month, 1).AddMonths(-1);
        Year = d.Year; Month = d.Month;
    }

    private void NextMonth()
    {
        var d = new DateTime(Year, Month, 1).AddMonths(1);
        Year = d.Year; Month = d.Month;
    }

    private void SetToday()
    {
        var t = DateTime.Today;
        Year = t.Year; Month = t.Month;
        SelectedDate = t;
    }

    // Voluit geschreven, Nederlandse dagnamen, maandag-eerst (maandag … zondag).
    public List<string> WeekHeaders =>
        Nl.DateTimeFormat.DayNames
            .Skip(1)
            .Concat(new[] { Nl.DateTimeFormat.DayNames[0] })
            .Select(Capitalize)
            .ToList();

    // ───────── SELECTED DAG ─────────

    [ObservableProperty]
    private DateTime selectedDate = DateTime.Today;

    /// <summary>Geselecteerde dag voluit in het Nederlands (bv. "Vrijdag 20 juni 2026").</summary>
    public string SelectedDateLang => Capitalize(SelectedDate.ToString("dddd dd MMMM yyyy", Nl));

    partial void OnSelectedDayRowChanged(DayRow? value)
    {
        if (value is null) return;
        SelectedDate = value.Datum;
    }

    partial void OnSelectedDateChanged(DateTime value)
    {
        SelectedWeekNr = ISOWeek.GetWeekOfYear(value);
        OnPropertyChanged(nameof(SelectedDateLang));
        BuildWeekDayRows();
        UpdateTileSelection(value);
        RunAsync(LoadTakenVanDagAsync);
        RunAsync(() => LoadWeekRowsAsync(SelectedWeekNr));
        OnPropertyChanged(nameof(IsGeselecteerdeDagGeblokkeerd));
        OnPropertyChanged(nameof(BlokkeerDagButtonText));
        OnPropertyChanged(nameof(GeselecteerdeDagRedenTekst));
        Uitvoering.SelectedDate = value;
    }

    // ───────── TILE SELECTION ─────────
    // Alleen status; de selectie-styling (gele rand) zit in AXAML.

    private void UpdateTileSelection(DateTime selectedDate)
    {
        foreach (var tile in MonthDays)
            tile.IsSelected = tile.Date.Date == selectedDate.Date;
    }

    // ───────── REGELS VAN WERKBON ─────────

    [ObservableProperty]
    private ObservableCollection<RegelPlanItem> regelsVanWerkBon = new();

    public async Task InitializeGlobalAsync()
    {
        WerkBonId = 0;
        RegelsVanWerkBon = new ObservableCollection<RegelPlanItem>();
        Uitvoering.RegelsVanWerkBon = RegelsVanWerkBon;
        await LoadAsync();
        await LoadTakenVanDagAsync();
        await LoadWeekRowsAsync(ISOWeek.GetWeekOfYear(SelectedDate));
    }

    public async Task InitializeAsync(int werkBonId)
    {
        WerkBonId = werkBonId;
        await LoadRegelsVanWerkBonAsync();
        await LoadAsync();
        SelectedWeekNr = ISOWeek.GetWeekOfYear(SelectedDate);
        BuildWeekDayRows();
        await LoadWeekRowsAsync(SelectedWeekNr);
        await LoadTakenVanDagAsync();
    }

    private void BuildWeekDayRows()
    {
        var filtered = DayRows
            .Where(d => d.WeekNr == SelectedWeekNr)
            .OrderBy(d => d.Datum)
            .ToList();
        WeekDayRows = new ObservableCollection<DayRow>(filtered);
    }

    private async Task LoadRegelsVanWerkBonAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();

        var offerteId = await db.WerkBonnen
            .Where(w => w.Id == WerkBonId)
            .Select(w => w.OfferteId)
            .FirstAsync();

        var regels = await db.OfferteRegels
            .Include(r => r.TypeLijst)
            .Include(r => r.KantKlaarKader)   // US-80
            .Where(r => r.OfferteId == offerteId)
            .ToListAsync();

        RegelsVanWerkBon = new ObservableCollection<RegelPlanItem>(
            regels.Select(r => new RegelPlanItem
            {
                RegelId = r.Id,
                Label = $"{r.AantalStuks}x {r.BreedteCm}×{r.HoogteCm} — {LijstOfKader(r) ?? "?"}",
                Titel = string.IsNullOrWhiteSpace(r.Titel) ? "Inlijsting" : r.Titel!,
                Afmeting = $"{r.AantalStuks}× {r.BreedteCm:0.#}×{r.HoogteCm:0.#} cm",
                LijstLabel = r.KantKlaarKader is not null
                    ? r.StandaardkaderLabel   // US-80 (P6: was "Geen lijst gekozen")
                    : r.TypeLijst is null
                        ? "Geen lijst gekozen"
                        : $"{r.TypeLijst.Artikelnummer} · {r.TypeLijst.Soort}",
                IsSelected = false
            })
        );
        Uitvoering.RegelsVanWerkBon = RegelsVanWerkBon;
    }

    // ═══════════════════════════════════════════════════
    // BLOKKEER LOGICA
    // ═══════════════════════════════════════════════════

    private HashSet<DateTime> _geblokkeerd = new();
    private Dictionary<DateTime, string?> _geblokkeerdMetReden = new();

    [ObservableProperty] private string blokkeerReden = string.Empty;

    public bool IsGeselecteerdeDagGeblokkeerd => _geblokkeerd.Contains(SelectedDate.Date);

    public string BlokkeerDagButtonText =>
        IsGeselecteerdeDagGeblokkeerd ? "🔓 Deblokkeer dag" : "🔒 Blokkeer dag";

    public string GeselecteerdeDagRedenTekst =>
        _geblokkeerdMetReden.TryGetValue(SelectedDate.Date, out var r) && !string.IsNullOrWhiteSpace(r)
            ? r
            : string.Empty;

    private async Task<bool> IsDagGeblokkeerd(DateTime datum)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.GeblokkeerDagen.AnyAsync(g => g.Datum == datum.Date);
    }

    [RelayCommand]
    private async Task ToggleBlokkeerDagAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var datum = SelectedDate.Date;
        var bestaand = await db.GeblokkeerDagen.FirstOrDefaultAsync(g => g.Datum == datum);

        if (bestaand is not null)
        {
            db.GeblokkeerDagen.Remove(bestaand);
            BlokkeerReden = string.Empty;
            _toast.Success($"{datum:dd/MM} gedeblokkeerd.");
        }
        else
        {
            var reden = string.IsNullOrWhiteSpace(BlokkeerReden) ? null : BlokkeerReden.Trim();
            db.GeblokkeerDagen.Add(new GeblokkeerdeDag { Datum = datum, Reden = reden });
            _toast.Success($"{datum:dd/MM} geblokkeerd.");
        }

        await db.SaveChangesAsync();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ToggleBlokkeerWeekAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        var weekStart = ISOWeek.ToDateTime(SelectedDate.Year, SelectedWeekNr, DayOfWeek.Monday);
        var weekDagen = Enumerable.Range(0, 7).Select(i => weekStart.AddDays(i).Date).ToList();

        var bestaand = await db.GeblokkeerDagen
            .Where(g => weekDagen.Contains(g.Datum))
            .ToListAsync();

        if (bestaand.Count >= 5) // meeste dagen al geblokkeerd → deblokkeer
        {
            db.GeblokkeerDagen.RemoveRange(bestaand);
            _toast.Success($"Week {SelectedWeekNr} gedeblokkeerd.");
        }
        else
        {
            // Blokkeer alle dagen die nog niet geblokkeerd zijn
            var bestaandeDatums = bestaand.Select(g => g.Datum).ToHashSet();
            foreach (var dag in weekDagen.Where(d => !bestaandeDatums.Contains(d)))
            {
                db.GeblokkeerDagen.Add(new GeblokkeerdeDag { Datum = dag, Reden = "Week geblokkeerd" });
            }
            _toast.Success($"Week {SelectedWeekNr} geblokkeerd.");
        }

        await db.SaveChangesAsync();
        await RefreshAsync();
    }

    // ───────── REFRESH HELPER ─────────

    /// <summary>
    /// Na elke wijziging aan de planning (inplannen, herplannen, verwijderen, (de)blokkeren), nadat de
    /// kalender herladen is. Het dossier en de planner luisterden vroeger naar de KPI's van de getoonde
    /// maand; werd er in een andere maand gepland, dan veranderde er geen KPI en bleef het dossier
    /// "Plan eerst alle inlijstingen" tonen.
    /// </summary>
    public event Action? Gewijzigd;

    private async Task RefreshAsync()
    {
        await LoadAsync();
        await LoadTakenVanDagAsync();
        await LoadWeekRowsAsync(ISOWeek.GetWeekOfYear(SelectedDate));
        OnPropertyChanged(nameof(IsGeselecteerdeDagGeblokkeerd));
        OnPropertyChanged(nameof(BlokkeerDagButtonText));
        OnPropertyChanged(nameof(GeselecteerdeDagRedenTekst));
        Gewijzigd?.Invoke();
    }

    // ───────── DAG DETAIL ─────────

    [ObservableProperty]
    private ObservableCollection<WerkTaak> takenVanDag = new();

    public async Task LoadTakenVanDagAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();

        var taken = await db.WerkTaken
            .Include(t => t.WerkBon)
                .ThenInclude(w => w.Offerte)
                    .ThenInclude(o => o.Klant)
            .Include(t => t.OfferteRegel)
                .ThenInclude(r => r!.TypeLijst)
            .Include(t => t.OfferteRegel)
                .ThenInclude(r => r!.KantKlaarKader)   // US-80
            .Where(t => t.GeplandVan.Date == SelectedDate.Date)
            .OrderBy(t => t.GeplandVan)
            .ToListAsync();

        await QuadroApp.Service.Verkoop.VerkoopNummers.VulAsync(db, taken.Select(t => t.WerkBon));
        TakenVanDag = new ObservableCollection<WerkTaak>(taken);

        // US-49 Fase C — dag-workload samenvatting.
        var usedDag = taken.Sum(t => t.DuurMinuten);
        DagGeplandLabel = $"{usedDag / 60}u {usedDag % 60}m";
        var vrij = Math.Max(0, CapaciteitMinuten - usedDag);
        DagVrijLabel = IsGeselecteerdeDagGeblokkeerd ? "geblokkeerd" : $"{vrij / 60}u {vrij % 60}m";
    }

    // ───────── MAAND OVERZICHT ─────────

    public ObservableCollection<DayTile> MonthDays { get; } = new();
    public ObservableCollection<WeekSummary> WeekSummaries { get; } = new();

    [ObservableProperty] private ObservableCollection<DayRow> dayRows = new();
    [ObservableProperty] private ObservableCollection<WeekRow> weekRows = new();
    [ObservableProperty] private ObservableCollection<WeekDagGroep> weekDagGroepen = new();

    public async Task LoadAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();

        var firstOfMonth = new DateTime(Year, Month, 1);
        int offset = ((int)firstOfMonth.DayOfWeek + 6) % 7;
        var start = firstOfMonth.AddDays(-offset);

        // Aantal cellen dynamisch (5 óf 6 weken): een maand die laat in de week
        // start en 30/31 dagen telt, beslaat 6 kalenderweken — bij vaste 35
        // cellen vielen de laatste dagen weg.
        int totalCells = (int)Math.Ceiling((offset + DateTime.DaysInMonth(Year, Month)) / 7.0) * 7;
        var end = start.AddDays(totalCells);

        var taken = await db.WerkTaken
            .Include(t => t.WerkBon).ThenInclude(w => w.Offerte).ThenInclude(o => o.Klant)
            .Where(t => t.GeplandVan >= start && t.GeplandVan < end)
            .ToListAsync();

        // Geblokkeerde dagen laden
        var geblokkeerdeList = await db.GeblokkeerDagen
            .Where(g => g.Datum >= start && g.Datum < end)
            .ToListAsync();

        _geblokkeerd = geblokkeerdeList.Select(g => g.Datum.Date).ToHashSet();
        _geblokkeerdMetReden = geblokkeerdeList.ToDictionary(g => g.Datum.Date, g => g.Reden);

        MonthDays.Clear();
        WeekSummaries.Clear();
        DayRows.Clear();

        for (int i = 0; i < totalCells; i++)
        {
            var date = start.AddDays(i);
            var dagTaken = taken.Where(t => t.GeplandVan.Date == date.Date).ToList();
            var used = dagTaken.Sum(x => x.DuurMinuten);
            var isGeblokkeerd = _geblokkeerd.Contains(date.Date);
            var util = isGeblokkeerd ? 1.0 : Math.Clamp((double)used / CapaciteitMinuten, 0, 1);

            bool isVandaag = date.Date == DateTime.Today;
            bool isAndereMaand = date.Month != Month;
            bool isWeekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            bool isSelected = date.Date == SelectedDate.Date;

            string busyLabel;
            if (isGeblokkeerd)
            {
                busyLabel = _geblokkeerdMetReden.TryGetValue(date.Date, out var reden) && !string.IsNullOrWhiteSpace(reden) ? reden : "Geblokkeerd";
            }
            else
            {
                busyLabel = used == 0
                    ? $"/ {CapaciteitMinuten / 60}u"
                    : $"{used / 60}u {used % 60}m / {CapaciteitMinuten / 60}u";
            }

            // US-49 — korte klant-hint op de tegel (zonder klikken).
            string taakPreview = "";
            if (!isGeblokkeerd && dagTaken.Count > 0)
            {
                var namen = dagTaken
                    .Select(t => t.WerkBon?.Offerte?.Klant?.Achternaam)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct()
                    .ToList();
                taakPreview = namen.Count == 0
                    ? $"{dagTaken.Count} taak/taken"
                    : namen.Count <= 2
                        ? string.Join(", ", namen)
                        : $"{namen[0]}, {namen[1]} +{namen.Count - 2}";
            }

            MonthDays.Add(new DayTile
            {
                Date = date,
                DayNumber = date.Day.ToString(),
                BusyLabel = busyLabel,
                TakenPreview = taakPreview,
                Busy = util,
                IsToday = isVandaag,
                IsWeekend = isWeekend,
                IsOtherMonth = isAndereMaand,
                IsSelected = isSelected,
                IsGeblokkeerd = isGeblokkeerd
            });

            DayRows.Add(new DayRow
            {
                WeekNr = ISOWeek.GetWeekOfYear(date),
                Dag = date.ToString("dd d", Nl),
                Datum = date.Date,
                Uren = used / 60,
                Minuten = used % 60,
                IsGeblokkeerd = isGeblokkeerd
            });
        }

        // Week summaries
        var weekStart = start;
        while (weekStart < end)
        {
            var weekEnd = weekStart.AddDays(7);
            var weekMinutes = MonthDays
                .Where(x => x.Date >= weekStart && x.Date < weekEnd && !x.IsGeblokkeerd)
                .Sum(x => (int)(x.Busy * CapaciteitMinuten));

            var weekGeblokkeerd = MonthDays
                .Count(x => x.Date >= weekStart && x.Date < weekEnd && x.IsGeblokkeerd);

            var label = weekGeblokkeerd > 0
                ? $"{weekMinutes / 60}u {weekMinutes % 60}m · {weekGeblokkeerd} geblok."
                : $"{weekMinutes / 60}u {weekMinutes % 60}m";

            WeekSummaries.Add(new WeekSummary
            {
                Title = $"Week {ISOWeek.GetWeekOfYear(weekStart)}",
                Range = $"{weekStart:dd/MM} - {weekEnd.AddDays(-1):dd/MM}",
                TotalLabel = label
            });
            weekStart = weekEnd;
        }

        // ── US-49 Fase A: dashboard-KPI's (afgeleid van de geladen data) ──
        var vandaagTile = MonthDays.FirstOrDefault(d => d.IsToday);
        KpiUtilVandaag = vandaagTile is null ? "–" : $"{(int)Math.Round(vandaagTile.Busy * 100)}%";

        var refDatum = vandaagTile?.Date ?? DateTime.Today;
        int refWeek = ISOWeek.GetWeekOfYear(refDatum);
        var weekWerkdagen = MonthDays
            .Where(d => ISOWeek.GetWeekOfYear(d.Date) == refWeek
                        && d.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .ToList();
        double weekUtil = weekWerkdagen.Count == 0 ? 0 : weekWerkdagen.Average(d => d.Busy);
        KpiUtilWeek = $"{(int)Math.Round(weekUtil * 100)}%";

        KpiOpenWerkbonnen = taken
            .Where(t => t.GeplandVan.Month == Month && t.GeplandVan.Year == Year)
            .Select(t => t.WerkBonId).Distinct().Count();

        KpiBlokdagen = MonthDays.Count(d => d.IsGeblokkeerd && !d.IsOtherMonth);

        int beschikbaarMin = 0;
        foreach (var dag in MonthDays.Where(d => !d.IsOtherMonth && !d.IsGeblokkeerd
                     && d.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)))
        {
            var usedDag = taken.Where(t => t.GeplandVan.Date == dag.Date).Sum(t => t.DuurMinuten);
            beschikbaarMin += Math.Max(0, CapaciteitMinuten - usedDag);
        }
        KpiBeschikbareUren = $"{beschikbaarMin / 60}u";

        OnPropertyChanged(nameof(IsGeselecteerdeDagGeblokkeerd));
        OnPropertyChanged(nameof(BlokkeerDagButtonText));
        OnPropertyChanged(nameof(GeselecteerdeDagRedenTekst));
    }

    // ───────── WEEKDETAIL ─────────

    public async Task LoadWeekRowsAsync(int weekNr)
    {
        await using var db = await _factory.CreateDbContextAsync();

        var y = SelectedDate.Year;
        var weekStart = ISOWeek.ToDateTime(y, weekNr, DayOfWeek.Monday);
        var weekEnd = weekStart.AddDays(7);

        var taken = await db.WerkTaken
            .Include(t => t.WerkBon)
                .ThenInclude(w => w.Offerte)
                    .ThenInclude(o => o.Klant)
            .Include(t => t.OfferteRegel)
                .ThenInclude(r => r!.TypeLijst)
            .Include(t => t.OfferteRegel)
                .ThenInclude(r => r!.KantKlaarKader)   // US-80
            .Where(t => t.GeplandVan >= weekStart && t.GeplandVan < weekEnd)
            .OrderBy(t => t.GeplandVan)
            .ToListAsync();

        await QuadroApp.Service.Verkoop.VerkoopNummers.VulAsync(db, taken.Select(t => t.WerkBon));
        WeekRows.Clear();

        foreach (var t in taken)
        {
            var r = t.OfferteRegel;
            WeekRows.Add(new WeekRow
            {
                BonNr = t.WerkBon?.VerkoopNummerTekst ?? "",   // één nummer per verkoop
                DuurMin = t.DuurMinuten,
                Datum = t.GeplandVan.Date,
                KlantNaam = t.WerkBon?.Offerte?.Klant?.Achternaam ?? "",
                Afmeting = r is null ? "" : $"{r.AantalStuks}× {r.BreedteCm}×{r.HoogteCm}",
                Lijst = r is null ? "" : LijstOfKader(r) ?? "",
                LijstType = r?.KantKlaarKader is not null ? "Standaardkader" : r?.TypeLijst?.Soort ?? "",
                Dag = Capitalize(t.GeplandVan.ToString("ddd dd/MM", Nl))
            });
        }

        // US-49 — weekdetail per dag groeperen (leesbaarder dan één platte lijst).
        WeekDagGroepen.Clear();
        foreach (var g in WeekRows.GroupBy(w => w.Datum).OrderBy(x => x.Key))
        {
            var min = g.Sum(w => w.DuurMin);
            WeekDagGroepen.Add(new WeekDagGroep
            {
                DagLabel = Capitalize(g.Key.ToString("dddd dd/MM", Nl)),
                TotaalLabel = $"{g.Count()} regel(s) · {min / 60}u {min % 60:00}m",
                Regels = g.ToList()
            });
        }

        // US-49 Fase C — week-samenvatting.
        var weekMin = taken.Sum(t => t.DuurMinuten);
        WeekGeplandLabel = $"{weekMin / 60}u {weekMin % 60}m";
        WeekUtilLabel = $"{(int)Math.Round(100.0 * weekMin / (5 * CapaciteitMinuten))}%";
    }
}
