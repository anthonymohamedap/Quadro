using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service;
using QuadroApp.Service.Import;
using QuadroApp.Service.Interfaces;
using QuadroApp.Service.Security;
using QuadroApp.Validation;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace QuadroApp.ViewModels;

public partial class OfferteViewModel : AsyncViewModelBase, IAsyncInitializable
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly INavigationService _nav;
    private readonly IDialogService _dialogs;
    private readonly IOfferteValidator _validator;
    private readonly IOntvangstService _ontvangsten;   // US-69
    private readonly IAuthService _auth;               // US-101: ontgrendelen enkel voor admin

    // ── Root aggregate state ──
    [ObservableProperty] private Offerte? offerte;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string? foutmelding;

    private bool _suppressRecalc;
    // Guard: voorkomt dat Avalonia's TwoWay binding _selectedXxxNaam wist
    // terwijl ApplyNaamFilter de gefilterde collectie opbouwt.
    private bool _applyingNaamFilter;

    // ── Sub-ViewModels ──
    public KlantSelectieViewModel KlantSelectie { get; }
    public OfferteRegelViewModel Regelbeheer { get; }
    public OffertePrijsViewModel Prijzen { get; }
    public OfferteWorkflowViewModel Workflow { get; }

    // ── Forwarding properties: AXAML hoeft NIET te wijzigen ──

    // Totalen (footer)
    public decimal OfferteEx        => Offerte?.SubtotaalExBtw   ?? 0m;
    public decimal OfferteBtw       => Offerte?.BtwBedrag        ?? 0m;
    public decimal OfferteIncl      => Offerte?.TotaalInclBtw    ?? 0m;
    public decimal OfferteVoorschot  => Offerte?.VoorschotBedrag  ?? 0m;
    /// <summary>Nog te betalen. Zodra er een bestelbon is, telt ook wat daarop betaald werd (bij het
    /// afhalen of achteraf) — niet enkel het voorschot. Dezelfde rest als in de stappenbalk.</summary>
    public decimal OfferteRest => Workflow.GekoppeldeBestelbon is not null && Workflow.StappenBalk.Info is { } stap
        ? stap.NogTeBetalen
        : Offerte?.RestTeBetalen ?? 0m;
    public bool    HeeftVoorschot    => OfferteVoorschot > 0m;

    // Wrapper zodat het voorschot live zichtbaar is tijdens de berekening
    public decimal VoorschotBedragInput
    {
        get => Offerte?.VoorschotBedrag ?? 0m;
        set
        {
            if (Offerte is null) return;
            Offerte.VoorschotBedrag = value;
            RefreshTotals();
            OnPropertyChanged();
        }
    }

    // ── US-69: voorschot ontvangen (met datum + betaalwijze → ontvangstenregister) ──
    public ObservableCollection<Ontvangst> Voorschotten { get; } = new();
    public IReadOnlyList<Betaalwijze> BetaalwijzeOpties { get; } = Enum.GetValues<Betaalwijze>();
    [ObservableProperty] private decimal? nieuwVoorschotBedrag;
    [ObservableProperty] private DateTimeOffset? nieuwVoorschotDatum = new DateTimeOffset(DateTime.Today);
    [ObservableProperty] private Betaalwijze nieuwVoorschotBetaalwijze = Betaalwijze.Bancontact;
    public bool HeeftVoorschotRegels => Voorschotten.Count > 0;

    private async Task LaadVoorschottenAsync()
    {
        Voorschotten.Clear();
        if (Offerte is { Id: > 0 } o)
            foreach (var v in await _ontvangsten.GetVoorschottenAsync(o.Id))
                Voorschotten.Add(v);
        OnPropertyChanged(nameof(HeeftVoorschotRegels));
    }

    [RelayCommand]
    private async Task RegistreerVoorschotAsync()
    {
        if (Offerte is null) return;
        if (Offerte.Id == 0)
        {
            Toast.Warning("Sla de offerte eerst op voor je een voorschot registreert.");
            return;
        }
        if (NieuwVoorschotBedrag is not > 0m)
        {
            Toast.Warning("Geef een voorschotbedrag groter dan 0 in.");
            return;
        }

        try
        {
            var datum = NieuwVoorschotDatum?.Date ?? DateTime.Today;
            var totaal = await _ontvangsten.RegistreerVoorschotAsync(Offerte.Id, NieuwVoorschotBedrag.Value, datum, NieuwVoorschotBetaalwijze);
            await NaVoorschotWijzigingAsync(totaal);
            Toast.Success($"Voorschot van € {NieuwVoorschotBedrag.Value:0.00} geregistreerd ({NieuwVoorschotBetaalwijze.Label()}).");
            NieuwVoorschotBedrag = null;
        }
        catch (Exception ex)
        {
            Toast.Error($"Voorschot registreren mislukt: {ex.GetBaseException().Message}");
        }
    }

    [RelayCommand]
    private async Task VerwijderVoorschotAsync(Ontvangst? voorschot)
    {
        if (voorschot is null || Offerte is null) return;
        var ok = await _dialogs.ConfirmAsync("Voorschot verwijderen",
            $"Voorschot van € {voorschot.BedragIncl:0.00} ({voorschot.Betaalwijze.Label()}, {voorschot.Datum:dd/MM/yyyy}) verwijderen?\n\n" +
            "Het verdwijnt ook uit het overzicht betalingen.");
        if (!ok) return;

        try
        {
            var totaal = await _ontvangsten.VerwijderAsync(voorschot.Id);
            await NaVoorschotWijzigingAsync(totaal ?? Offerte.VoorschotBedrag);
        }
        catch (Exception ex)
        {
            Toast.Error($"Verwijderen mislukt: {ex.GetBaseException().Message}");
        }
    }

    /// <summary>De service wijzigde de offerte in de DB (voorschot + RowVersion). Neem beide over,
    /// anders geeft de volgende "Opslaan" een onterechte melding "gelijktijdig gewijzigd".</summary>
    private async Task NaVoorschotWijzigingAsync(decimal nieuwVoorschot)
    {
        if (Offerte is null) return;
        Offerte.VoorschotBedrag = nieuwVoorschot;
        Offerte.IsVoorschotBetaald = nieuwVoorschot > 0m;

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            // Hele rij laden: PgVersie bestaat enkel op PostgreSQL en kan daarom niet in een Select.
            var vers = await db.Offertes.AsNoTracking().FirstOrDefaultAsync(o => o.Id == Offerte.Id);
            Offerte.RowVersion = vers?.RowVersion;
            Offerte.PgVersie = vers?.PgVersie ?? 0;
        }

        OnPropertyChanged(nameof(VoorschotBedragInput));
        RefreshTotals();
        await LaadVoorschottenAsync();
    }

    /// <summary>US-81 — het offertenummer op het scherm; een nieuwe offerte krijgt het bij opslaan.</summary>
    public string OfferteNummerTekst => Offerte is { OfferteNummer: > 0 } o
        ? o.OfferteNummer.ToString()
        : "nieuw";

    // Afhaal datum — manueel in te vullen door de gebruiker
    public DateTimeOffset? AfhaalDatumInput
    {
        get => Offerte?.AfhaalDatum.HasValue == true
            ? new DateTimeOffset(Offerte.AfhaalDatum.Value, TimeSpan.Zero)
            : null;
        set
        {
            if (Offerte is null) return;
            Offerte.AfhaalDatum = value?.DateTime.Date;
            OnPropertyChanged();
        }
    }

    // Notify wrapper properties when a different offerte is loaded
    partial void OnOfferteChanged(Offerte? value)
    {
        OnPropertyChanged(nameof(VoorschotBedragInput));
        OnPropertyChanged(nameof(OfferteKortingPct));      // US-78
        OnPropertyChanged(nameof(OfferteMeerPrijsIncl));
        RunAsync(LaadVoorschottenAsync);   // US-69
        OnPropertyChanged(nameof(AfhaalDatumInput));
        OnPropertyChanged(nameof(OfferteNummerTekst));
        OnPropertyChanged(nameof(KanNaarVerzonden));
        OnPropertyChanged(nameof(KanTerugNaarConcept));
        OnPropertyChanged(nameof(KanTerugNaarVerzonden));
        OnPropertyChanged(nameof(IsManueleStatusWijzigingZichtbaar));
        RefreshTotals();
    }

    // Workflow
    public string BestelbonButtonText       => Workflow.BestelbonButtonText;
    public string BestelbonStatusText       => Workflow.BestelbonStatusText;
    public bool   IsBevestigenZichtbaar   => Workflow.IsBevestigenZichtbaar;
    public bool   IsPlanningZichtbaar     => Workflow.IsPlanningZichtbaar;

    // ── Status (US-56): manueel wijzigen tussen Concept ↔ Verzonden ↔ Goedgekeurd ──
    // Voorbij Goedgekeurd (InProductie e.v.) is dit blokje niet zichtbaar, dus een offerte
    // die al in productie is kan hier nooit per ongeluk terug naar Concept gezet worden.
    // De automatische propagatie (OfferteStatusPropagation) blijft hier volledig los van.
    public bool KanNaarVerzonden      => Offerte?.Status == OfferteStatus.Concept;
    // US-103 (P15): zodra er een werkbon is, kan de offerte niet meer met de hand terug naar
    // Concept/Verzonden — dat ging buiten de statusmachine om en liet de werkbon gewoon bestaan.
    private bool HeeftWerkBon => Workflow.GekoppeldeWerkBon is not null;
    public bool KanTerugNaarConcept   => Offerte?.Status is OfferteStatus.Verzonden
                                         || (Offerte?.Status == OfferteStatus.Goedgekeurd && !HeeftWerkBon);
    public bool KanTerugNaarVerzonden => Offerte?.Status == OfferteStatus.Goedgekeurd && !HeeftWerkBon;
    public bool IsManueleStatusWijzigingZichtbaar =>
        Offerte is { Id: > 0 } &&
        Offerte.Status is OfferteStatus.Concept or OfferteStatus.Verzonden or OfferteStatus.Goedgekeurd;

    // Commands (alle geforward vanuit sub-VMs)
    public IAsyncRelayCommand BerekenCommand      => Prijzen.BerekenCommand;
    public IAsyncRelayCommand BevestigenCommand   => Workflow.BevestigenCommand;
    public IAsyncRelayCommand OpenPlanningCommand => Workflow.OpenPlanningCommand;
    public IAsyncRelayCommand BestelbonCommand      => Workflow.BestelbonCommand;
    public IAsyncRelayCommand NieuweKlantCommand => KlantSelectie.NieuweKlantCommand;
    public IRelayCommand  RegelDuplicerenCommand    => Regelbeheer.RegelDuplicerenCommand;
    public IAsyncRelayCommand ApplyLegacyCodeCommand => Regelbeheer.ApplyLegacyCodeCommand;
    public IRelayCommand  GenerateLegacyCodeCommand  => Regelbeheer.GenerateLegacyCodeCommand;
    public IAsyncRelayCommand OpenTypeLijstCommand   => Regelbeheer.OpenTypeLijstCommand;

    // KlantSelectie doorsturen
    public string? KlantZoekterm
    {
        get => KlantSelectie.KlantZoekterm;
        set => KlantSelectie.KlantZoekterm = value;
    }
    public System.Collections.ObjectModel.ObservableCollection<Klant> GefilterdeKlanten
        => KlantSelectie.GefilterdeKlanten;
    public Klant? SelectedKlant
    {
        get => KlantSelectie.SelectedKlant;
        set => KlantSelectie.SelectedKlant = value;
    }

    // Regelbeheer doorsturen
    public System.Collections.ObjectModel.ObservableCollection<OfferteRegel> Regels
        => Regelbeheer.Regels;
    public OfferteRegel? SelectedRegel
    {
        get => Regelbeheer.SelectedRegel;
        set => Regelbeheer.SelectedRegel = value;
    }
    public string? TypeLijstZoekterm
    {
        get => Regelbeheer.TypeLijstZoekterm;
        set => Regelbeheer.TypeLijstZoekterm = value;
    }
    public System.Collections.ObjectModel.ObservableCollection<TypeLijst> GefilterdeTypeLijsten
        => Regelbeheer.GefilterdeTypeLijsten;
    // ── US-53: inleg-nummer picker facade ──
    public string? InlegTypeLijstZoekterm
    {
        get => Regelbeheer.InlegTypeLijstZoekterm;
        set => Regelbeheer.InlegTypeLijstZoekterm = value;
    }
    public System.Collections.ObjectModel.ObservableCollection<TypeLijst> GefilterdeInlegTypeLijsten
        => Regelbeheer.GefilterdeInlegTypeLijsten;
    // ── US-58: kant-en-klaar kader picker facade ──
    public System.Collections.ObjectModel.ObservableCollection<KantKlaarKader> KantKlaarKaders
        => Regelbeheer.KantKlaarKaders;

    /// <summary>US-80 — zoeken in de standaardkaders op naam en omschrijving.</summary>
    public string? KantKlaarKaderZoekterm
    {
        get => Regelbeheer.KantKlaarKaderZoekterm;
        set => Regelbeheer.KantKlaarKaderZoekterm = value;
    }
    public System.Collections.ObjectModel.ObservableCollection<KantKlaarKader> GefilterdeKantKlaarKaders
        => Regelbeheer.GefilterdeKantKlaarKaders;
    public System.Collections.ObjectModel.ObservableCollection<AfwerkingsOptie> GlasOpties
        => Regelbeheer.GlasOpties;
    public System.Collections.ObjectModel.ObservableCollection<AfwerkingsOptie> Passe1Opties
        => Regelbeheer.Passe1Opties;
    public System.Collections.ObjectModel.ObservableCollection<AfwerkingsOptie> Passe2Opties
        => Regelbeheer.Passe2Opties;
    public System.Collections.ObjectModel.ObservableCollection<AfwerkingsOptie> DiepteOpties
        => Regelbeheer.DiepteOpties;
    public System.Collections.ObjectModel.ObservableCollection<AfwerkingsOptie> OpkleefOpties
        => Regelbeheer.OpkleefOpties;
    public System.Collections.ObjectModel.ObservableCollection<AfwerkingsOptie> RugOpties
        => Regelbeheer.RugOpties;
    public string? LegacyCode
    {
        get => Regelbeheer.LegacyCode;
        set => Regelbeheer.LegacyCode = value;
    }

    /// <summary>Afhaal datum voor de geselecteerde offerte-regel (als DateTimeOffset? voor Avalonia DatePicker).</summary>
    public DateTimeOffset? SelectedRegelAfhaalDatum
    {
        get => Regelbeheer.SelectedRegel?.AfhaalDatum.HasValue == true
            ? new DateTimeOffset(Regelbeheer.SelectedRegel.AfhaalDatum!.Value, TimeSpan.Zero)
            : null;
        set
        {
            if (Regelbeheer.SelectedRegel is null) return;
            Regelbeheer.SelectedRegel.AfhaalDatum = value?.DateTime.Date;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// US-22: afgesproken prijs (incl. BTW) voor de geselecteerde regel.
    /// Bindt via een VM-proxy zodat élke wijziging — invullen én leegmaken — een
    /// herberekening triggert. Daardoor VERVANGT de afgesproken prijs de berekende
    /// regelprijs (engine doet dit), en keert het totaal terug naar de berekening
    /// zodra het veld leeggemaakt wordt. Voorheen schreef de TextBox rechtstreeks naar
    /// het model zonder recalc → oude (opgetelde) totaal bleef staan.
    /// </summary>
    public decimal? SelectedRegelAfgesprokenPrijs
    {
        get => Regelbeheer.SelectedRegel?.AfgesprokenPrijsExcl;
        set
        {
            if (Regelbeheer.SelectedRegel is null) return;
            if (Regelbeheer.SelectedRegel.AfgesprokenPrijsExcl == value) return;
            Regelbeheer.SelectedRegel.AfgesprokenPrijsExcl = value;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    /// <summary>US-63 — korting in % op de geselecteerde inlijsting. Zelfde patroon als
    /// <see cref="SelectedRegelAfgesprokenPrijs"/>: schrijft naar het model en triggert een
    /// herberekening, zodat regelprijs en offertetotaal live meebewegen.</summary>
    public decimal? SelectedRegelKortingPct
    {
        get => Regelbeheer.SelectedRegel?.KortingPct;
        set
        {
            if (Regelbeheer.SelectedRegel is null) return;
            var nieuw = Math.Clamp(value ?? 0m, 0m, 100m);
            if (Regelbeheer.SelectedRegel.KortingPct == nieuw)
            {
                // US-78: leeg gemaakt veld springt terug naar "0" (geen verschil tussen leeg en 0).
                if (value is null) OnPropertyChanged();
                return;
            }
            Regelbeheer.SelectedRegel.KortingPct = nieuw;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    /// <summary>US-77 — prijs (incl. btw) van de inlijsting die je aan het invullen bent, live.</summary>
    public decimal SelectedRegelPrijsIncl => Regelbeheer.SelectedRegel?.TotaalInclBtw ?? 0m;

    /// <summary>US-78 — korting op het offertetotaal via de VM, zodat een wijziging meteen
    /// herberekent (voorheen schreef het veld rechtstreeks naar het model zonder herberekening,
    /// waardoor de korting pas meetelde als er daarna nog iets anders wijzigde).</summary>
    public decimal? OfferteKortingPct
    {
        get => Offerte?.KortingPct;
        set
        {
            if (Offerte is null) return;
            var nieuw = Math.Clamp(value ?? 0m, 0m, 100m);
            if (Offerte.KortingPct == nieuw)
            {
                if (value is null) OnPropertyChanged();   // leeg → toont terug "0"
                return;
            }
            Offerte.KortingPct = nieuw;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    /// <summary>US-78 — meerprijs (incl. btw) via de VM, met herberekening.</summary>
    public decimal? OfferteMeerPrijsIncl
    {
        get => Offerte?.MeerPrijsIncl;
        set
        {
            if (Offerte is null) return;
            var nieuw = Math.Max(0m, value ?? 0m);
            if (Offerte.MeerPrijsIncl == nieuw)
            {
                if (value is null) OnPropertyChanged();
                return;
            }
            Offerte.MeerPrijsIncl = nieuw;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    /// <summary>US-65 — afmetingen van de geselecteerde regel via de VM, zodat een wijziging
    /// (ook van de inlegmaat, die nu de inlegprijs bepaalt) meteen een herberekening triggert.
    /// Voorheen schreef de NumericUpDown rechtstreeks naar het model zonder recalc.</summary>
    public decimal? SelectedRegelBreedteCm
    {
        get => Regelbeheer.SelectedRegel?.BreedteCm;
        set
        {
            if (Regelbeheer.SelectedRegel is null) return;
            var nieuw = value ?? 0m;
            if (Regelbeheer.SelectedRegel.BreedteCm == nieuw) return;
            Regelbeheer.SelectedRegel.BreedteCm = nieuw;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    public decimal? SelectedRegelHoogteCm
    {
        get => Regelbeheer.SelectedRegel?.HoogteCm;
        set
        {
            if (Regelbeheer.SelectedRegel is null) return;
            var nieuw = value ?? 0m;
            if (Regelbeheer.SelectedRegel.HoogteCm == nieuw) return;
            Regelbeheer.SelectedRegel.HoogteCm = nieuw;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    public decimal? SelectedRegelInlegBreedteCm
    {
        get => Regelbeheer.SelectedRegel?.InlegBreedteCm;
        set
        {
            if (Regelbeheer.SelectedRegel is null) return;
            var nieuw = value;
            if (Regelbeheer.SelectedRegel.InlegBreedteCm == nieuw) return;
            Regelbeheer.SelectedRegel.InlegBreedteCm = nieuw;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    public decimal? SelectedRegelInlegHoogteCm
    {
        get => Regelbeheer.SelectedRegel?.InlegHoogteCm;
        set
        {
            if (Regelbeheer.SelectedRegel is null) return;
            var nieuw = value;
            if (Regelbeheer.SelectedRegel.InlegHoogteCm == nieuw) return;
            Regelbeheer.SelectedRegel.InlegHoogteCm = nieuw;
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    // ── TypeLijst selectie: zelfde patroon als SelectedKlant in KlantSelectieViewModel.
    //    SelectedTypeLijst is een echte [ObservableProperty] op Regelbeheer, dus Avalonia
    //    kan het betrouwbaar tracken zonder multi-segment path binding issues. ──
    public TypeLijst? SelectedRegelTypeLijst
    {
        get => Regelbeheer.SelectedTypeLijst;
        set => Regelbeheer.SelectedTypeLijst = value;
    }

    // ── US-53: gekozen inleg-TypeLijst (kader/afstandshouder-nummer) ──
    public TypeLijst? SelectedRegelInlegTypeLijst
    {
        get => Regelbeheer.SelectedInlegTypeLijst;
        set => Regelbeheer.SelectedInlegTypeLijst = value;
    }

    // ── US-58: gekozen kant-en-klaar kader (alternatief voor TypeLijst) ──
    public KantKlaarKader? SelectedRegelKantKlaarKader
    {
        get => Regelbeheer.SelectedKantKlaarKader;
        set => Regelbeheer.SelectedKantKlaarKader = value;
    }

    /// <summary>US-58 — true zodra de huidige regel een kant-en-klaar kader gebruikt: de UI zet
    /// Breedte/Hoogte dan read-only.</summary>
    public bool HasKantKlaarKader => Regelbeheer.HasKantKlaarKader;

    // ── Overige regel-navigatie: dedicated single-segment properties voor afwerkingen. ──
    public AfwerkingsOptie? SelectedRegelGlas
    {
        get => Regelbeheer.SelectedRegel?.Glas;
        set
        {
            if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return;
            Regelbeheer.SelectedRegel.Glas = value;
            OptieGewijzigd(value, GlasVarianten, v => Regelbeheer.SelectedRegel.GlasVariant = v, nameof(SelectedRegelGlasVariant));
            SyncNaamBackward(value?.Naam, ref _selectedGlasNaam, nameof(SelectedGlasNaam));
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }
    public AfwerkingsOptie? SelectedRegelPasse1
    {
        get => Regelbeheer.SelectedRegel?.PassePartout1;
        set
        {
            if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return;
            Regelbeheer.SelectedRegel.PassePartout1 = value;
            OptieGewijzigd(value, Passe1VariantLijst, v => Regelbeheer.SelectedRegel.PassePartout1Variant = v, nameof(SelectedRegelPasse1Variant));
            SyncNaamBackward(value?.Naam, ref _selectedPasse1Naam, nameof(SelectedPasse1Naam));
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }
    public AfwerkingsOptie? SelectedRegelPasse2
    {
        get => Regelbeheer.SelectedRegel?.PassePartout2;
        set
        {
            if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return;
            Regelbeheer.SelectedRegel.PassePartout2 = value;
            OptieGewijzigd(value, Passe2VariantLijst, v => Regelbeheer.SelectedRegel.PassePartout2Variant = v, nameof(SelectedRegelPasse2Variant));
            SyncNaamBackward(value?.Naam, ref _selectedPasse2Naam, nameof(SelectedPasse2Naam));
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }
    public AfwerkingsOptie? SelectedRegelDiepte
    {
        get => Regelbeheer.SelectedRegel?.DiepteKern;
        set
        {
            if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return;
            Regelbeheer.SelectedRegel.DiepteKern = value;
            OptieGewijzigd(value, DiepteVariantLijst, v => Regelbeheer.SelectedRegel.DiepteKernVariant = v, nameof(SelectedRegelDiepteVariant));
            SyncNaamBackward(value?.Naam, ref _selectedDiepteNaam, nameof(SelectedDiepteNaam));
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }
    public AfwerkingsOptie? SelectedRegelOpkleven
    {
        get => Regelbeheer.SelectedRegel?.Opkleven;
        set
        {
            if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return;
            Regelbeheer.SelectedRegel.Opkleven = value;
            OptieGewijzigd(value, OpklevenVariantLijst, v => Regelbeheer.SelectedRegel.OpklevenVariant = v, nameof(SelectedRegelOpklevenVariant));
            SyncNaamBackward(value?.Naam, ref _selectedOpklevenNaam, nameof(SelectedOpklevenNaam));
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }
    public AfwerkingsOptie? SelectedRegelRug
    {
        get => Regelbeheer.SelectedRegel?.Rug;
        set
        {
            if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return;
            Regelbeheer.SelectedRegel.Rug = value;
            OptieGewijzigd(value, RugVariantLijst, v => Regelbeheer.SelectedRegel.RugVariant = v, nameof(SelectedRegelRugVariant));
            SyncNaamBackward(value?.Naam, ref _selectedRugNaam, nameof(SelectedRugNaam));
            OnPropertyChanged();
            if (!_suppressRecalc) Prijzen.TriggerRecalc();
        }
    }

    // ── Niveau 3 — AfwerkingsVariant per slot (bv. "Brons"/"Zwart") ────────────
    // De keuzelijst toont de Varianten van de gekozen optie; de keuze wordt op de
    // OfferteRegel bewaard (GlasVariant enz.) en verschijnt op bestelbon + weeklijst.
    public ObservableCollection<AfwerkingsVariant> GlasVarianten      { get; } = new();
    public ObservableCollection<AfwerkingsVariant> Passe1VariantLijst { get; } = new();
    public ObservableCollection<AfwerkingsVariant> Passe2VariantLijst { get; } = new();
    public ObservableCollection<AfwerkingsVariant> DiepteVariantLijst { get; } = new();
    public ObservableCollection<AfwerkingsVariant> OpklevenVariantLijst { get; } = new();
    public ObservableCollection<AfwerkingsVariant> RugVariantLijst    { get; } = new();

    public AfwerkingsVariant? SelectedRegelGlasVariant
    {
        get => Regelbeheer.SelectedRegel?.GlasVariant;
        set { if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return; Regelbeheer.SelectedRegel.GlasVariant = value; OnPropertyChanged(); }
    }
    public AfwerkingsVariant? SelectedRegelPasse1Variant
    {
        get => Regelbeheer.SelectedRegel?.PassePartout1Variant;
        set { if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return; Regelbeheer.SelectedRegel.PassePartout1Variant = value; OnPropertyChanged(); }
    }
    public AfwerkingsVariant? SelectedRegelPasse2Variant
    {
        get => Regelbeheer.SelectedRegel?.PassePartout2Variant;
        set { if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return; Regelbeheer.SelectedRegel.PassePartout2Variant = value; OnPropertyChanged(); }
    }
    public AfwerkingsVariant? SelectedRegelDiepteVariant
    {
        get => Regelbeheer.SelectedRegel?.DiepteKernVariant;
        set { if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return; Regelbeheer.SelectedRegel.DiepteKernVariant = value; OnPropertyChanged(); }
    }
    public AfwerkingsVariant? SelectedRegelOpklevenVariant
    {
        get => Regelbeheer.SelectedRegel?.OpklevenVariant;
        set { if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return; Regelbeheer.SelectedRegel.OpklevenVariant = value; OnPropertyChanged(); }
    }
    public AfwerkingsVariant? SelectedRegelRugVariant
    {
        get => Regelbeheer.SelectedRegel?.RugVariant;
        set { if (Regelbeheer.SelectedRegel is null || _applyingNaamFilter) return; Regelbeheer.SelectedRegel.RugVariant = value; OnPropertyChanged(); }
    }

    private static void FillVarianten(ObservableCollection<AfwerkingsVariant> tgt, AfwerkingsOptie? optie)
    {
        var desired = optie is null
            ? new System.Collections.Generic.List<AfwerkingsVariant>()
            : optie.Varianten
                   // Bij een gewiste optie zijn ook de varianten gewist: die blijven hier kiesbaar.
                   .Where(v => v.IsActief && (!v.IsGearchiveerd || optie.IsGearchiveerd))
                   .OrderByDescending(v => v.IsStandaard)
                   .ThenBy(v => v.Beschrijving)
                   .ToList();

        // Niet onnodig herbouwen: als de inhoud al identiek is (zelfde instanties,
        // zelfde volgorde) laten we de keuzelijst met rust, zodat de ComboBox zijn
        // selectie behoudt na opslaan/herladen.
        if (tgt.Count == desired.Count && tgt.SequenceEqual(desired)) return;

        tgt.Clear();
        foreach (var v in desired) tgt.Add(v);
    }

    /// <summary>Herbouwt alle variant-keuzelijsten vanuit de opties van de geselecteerde regel
    /// (behoudt de reeds gekozen varianten). Aangeroepen bij regelselectie/herladen.</summary>
    private void RefreshAlleVarianten()
    {
        var r = Regelbeheer.SelectedRegel;
        // Guard aan tijdens het herbouwen van de ItemsSource: zo negeren de
        // variant-setters de null-writeback die Avalonia doet wanneer Clear()
        // de keuzelijst even leegt (anders wordt de gekozen variant gewist).
        _applyingNaamFilter = true;
        try
        {
            FillVarianten(GlasVarianten, r?.Glas);
            FillVarianten(Passe1VariantLijst, r?.PassePartout1);
            FillVarianten(Passe2VariantLijst, r?.PassePartout2);
            FillVarianten(DiepteVariantLijst, r?.DiepteKern);
            FillVarianten(OpklevenVariantLijst, r?.Opkleven);
            FillVarianten(RugVariantLijst, r?.Rug);
        }
        finally
        {
            _applyingNaamFilter = false;
        }
        OnPropertyChanged(nameof(SelectedRegelGlasVariant));
        OnPropertyChanged(nameof(SelectedRegelPasse1Variant));
        OnPropertyChanged(nameof(SelectedRegelPasse2Variant));
        OnPropertyChanged(nameof(SelectedRegelDiepteVariant));
        OnPropertyChanged(nameof(SelectedRegelOpklevenVariant));
        OnPropertyChanged(nameof(SelectedRegelRugVariant));
    }

    /// <summary>Na het wijzigen van een afwerkingsoptie: vul de variantlijst en kies de
    /// standaardvariant (of niets). Aangeroepen vanuit de optie-setters.</summary>
    private void OptieGewijzigd(AfwerkingsOptie? optie, ObservableCollection<AfwerkingsVariant> tgt,
                               System.Action<AfwerkingsVariant?> setVariant, string variantProxy)
    {
        // Guard aan tijdens herbouw zodat de binding-writeback de selectie niet wist;
        // save/restore omdat dit ook vanuit ApplyNaamFilter (guard al aan) kan komen.
        var prev = _applyingNaamFilter;
        _applyingNaamFilter = true;
        try { FillVarianten(tgt, optie); }
        finally { _applyingNaamFilter = prev; }

        setVariant(tgt.FirstOrDefault(v => v.IsStandaard) ?? tgt.FirstOrDefault());
        OnPropertyChanged(variantProxy);
    }

    // ── Twee-niveau afwerking selectie ────────────────────────────────────────
    // Niveau 1 — unieke namen per groep (gebouwd na catalog load)
    public System.Collections.Generic.List<string> GlasNamen    { get; private set; } = new();
    public System.Collections.Generic.List<string> Passe1Namen  { get; private set; } = new();
    public System.Collections.Generic.List<string> Passe2Namen  { get; private set; } = new();
    public System.Collections.Generic.List<string> DiepteNamen  { get; private set; } = new();
    public System.Collections.Generic.List<string> OpklevenNamen { get; private set; } = new();
    public System.Collections.Generic.List<string> RugNamen     { get; private set; } = new();

    // Niveau 2 — gefilterde opties op basis van geselecteerde naam
    public ObservableCollection<AfwerkingsOptie> GefilterdeGlasVarianten     { get; } = new();
    public ObservableCollection<AfwerkingsOptie> GefilterdePasse1Varianten   { get; } = new();
    public ObservableCollection<AfwerkingsOptie> GefilterdePasse2Varianten   { get; } = new();
    public ObservableCollection<AfwerkingsOptie> GefilterdeDiepteVarianten   { get; } = new();
    public ObservableCollection<AfwerkingsOptie> GefilterdeOpklevenVarianten { get; } = new();
    public ObservableCollection<AfwerkingsOptie> GefilterdeRugVarianten      { get; } = new();

    // Backing fields voor geselecteerde naam (level 1)
    private string? _selectedGlasNaam;
    private string? _selectedPasse1Naam;
    private string? _selectedPasse2Naam;
    private string? _selectedDiepteNaam;
    private string? _selectedOpklevenNaam;
    private string? _selectedRugNaam;

    public string? SelectedGlasNaam
    {
        get => _selectedGlasNaam;
        set
        {
            if (_selectedGlasNaam == value) return;
            _selectedGlasNaam = value;
            OnPropertyChanged();
            ApplyNaamFilter(Regelbeheer.GlasOpties, GefilterdeGlasVarianten, value,
                () => SelectedRegelGlas,
                v => { if (Regelbeheer.SelectedRegel is not null) { Regelbeheer.SelectedRegel.Glas = v; OptieGewijzigd(v, GlasVarianten, vr => Regelbeheer.SelectedRegel.GlasVariant = vr, nameof(SelectedRegelGlasVariant)); OnPropertyChanged(nameof(SelectedRegelGlas)); if (!_suppressRecalc) Prijzen.TriggerRecalc(); } });
        }
    }
    public string? SelectedPasse1Naam
    {
        get => _selectedPasse1Naam;
        set
        {
            if (_selectedPasse1Naam == value) return;
            _selectedPasse1Naam = value;
            OnPropertyChanged();
            ApplyNaamFilter(Regelbeheer.Passe1Opties, GefilterdePasse1Varianten, value,
                () => SelectedRegelPasse1,
                v => { if (Regelbeheer.SelectedRegel is not null) { Regelbeheer.SelectedRegel.PassePartout1 = v; OptieGewijzigd(v, Passe1VariantLijst, vr => Regelbeheer.SelectedRegel.PassePartout1Variant = vr, nameof(SelectedRegelPasse1Variant)); OnPropertyChanged(nameof(SelectedRegelPasse1)); if (!_suppressRecalc) Prijzen.TriggerRecalc(); } });
        }
    }
    public string? SelectedPasse2Naam
    {
        get => _selectedPasse2Naam;
        set
        {
            if (_selectedPasse2Naam == value) return;
            _selectedPasse2Naam = value;
            OnPropertyChanged();
            ApplyNaamFilter(Regelbeheer.Passe2Opties, GefilterdePasse2Varianten, value,
                () => SelectedRegelPasse2,
                v => { if (Regelbeheer.SelectedRegel is not null) { Regelbeheer.SelectedRegel.PassePartout2 = v; OptieGewijzigd(v, Passe2VariantLijst, vr => Regelbeheer.SelectedRegel.PassePartout2Variant = vr, nameof(SelectedRegelPasse2Variant)); OnPropertyChanged(nameof(SelectedRegelPasse2)); if (!_suppressRecalc) Prijzen.TriggerRecalc(); } });
        }
    }
    public string? SelectedDiepteNaam
    {
        get => _selectedDiepteNaam;
        set
        {
            if (_selectedDiepteNaam == value) return;
            _selectedDiepteNaam = value;
            OnPropertyChanged();
            ApplyNaamFilter(Regelbeheer.DiepteOpties, GefilterdeDiepteVarianten, value,
                () => SelectedRegelDiepte,
                v => { if (Regelbeheer.SelectedRegel is not null) { Regelbeheer.SelectedRegel.DiepteKern = v; OptieGewijzigd(v, DiepteVariantLijst, vr => Regelbeheer.SelectedRegel.DiepteKernVariant = vr, nameof(SelectedRegelDiepteVariant)); OnPropertyChanged(nameof(SelectedRegelDiepte)); if (!_suppressRecalc) Prijzen.TriggerRecalc(); } });
        }
    }
    public string? SelectedOpklevenNaam
    {
        get => _selectedOpklevenNaam;
        set
        {
            if (_selectedOpklevenNaam == value) return;
            _selectedOpklevenNaam = value;
            OnPropertyChanged();
            ApplyNaamFilter(Regelbeheer.OpkleefOpties, GefilterdeOpklevenVarianten, value,
                () => SelectedRegelOpkleven,
                v => { if (Regelbeheer.SelectedRegel is not null) { Regelbeheer.SelectedRegel.Opkleven = v; OptieGewijzigd(v, OpklevenVariantLijst, vr => Regelbeheer.SelectedRegel.OpklevenVariant = vr, nameof(SelectedRegelOpklevenVariant)); OnPropertyChanged(nameof(SelectedRegelOpkleven)); if (!_suppressRecalc) Prijzen.TriggerRecalc(); } });
        }
    }
    public string? SelectedRugNaam
    {
        get => _selectedRugNaam;
        set
        {
            if (_selectedRugNaam == value) return;
            _selectedRugNaam = value;
            OnPropertyChanged();
            ApplyNaamFilter(Regelbeheer.RugOpties, GefilterdeRugVarianten, value,
                () => SelectedRegelRug,
                v => { if (Regelbeheer.SelectedRegel is not null) { Regelbeheer.SelectedRegel.Rug = v; OptieGewijzigd(v, RugVariantLijst, vr => Regelbeheer.SelectedRegel.RugVariant = vr, nameof(SelectedRegelRugVariant)); OnPropertyChanged(nameof(SelectedRegelRug)); if (!_suppressRecalc) Prijzen.TriggerRecalc(); } });
        }
    }

    /// <summary>
    /// Vult een gefilterde level-2 collectie op basis van de gekozen naam.
    /// Selecteert automatisch als er maar 1 variant is; wist de selectie als de
    /// huidige selectie niet langer in de gefilterde lijst staat.
    /// </summary>
    private void ApplyNaamFilter(
        ObservableCollection<AfwerkingsOptie> source,
        ObservableCollection<AfwerkingsOptie> target,
        string? naam,
        Func<AfwerkingsOptie?> getSelected,
        Action<AfwerkingsOptie?> setSelected)
    {
        // Zet de guard vóór Clear(): als Avalonia's TwoWay binding daarna
        // SelectedRegelXxx = null terugschrijft, slaat SyncNaamBackward dit over
        // zodat _selectedXxxNaam intact blijft tijdens het herbouwen.
        _applyingNaamFilter = true;
        try
        {
            var current = Regelbeheer.SelectedRegel is null ? null : getSelected();

            // Bestaat dezelfde naam ook als gewiste optie, dan krijgt de zichtbare voorrang,
            // tenzij deze regel de gewiste al gebruikt.
            var metNaam = naam is null ? [] : source.Where(x => x.Naam == naam).ToList();
            var voorkeur = metNaam.Where(x => !x.IsGearchiveerd || ReferenceEquals(x, current)).ToList();

            target.Clear();
            foreach (var o in voorkeur.Count > 0 ? voorkeur : metNaam)
                target.Add(o);

            if (Regelbeheer.SelectedRegel is null) return;

            if (target.Count == 1)
                setSelected(target[0]);
            else if (current is not null && !target.Contains(current))
                setSelected(null);
        }
        finally
        {
            _applyingNaamFilter = false;
        }
    }

    /// <summary>
    /// Synct _selectedXxxNaam terug vanuit een SelectedRegelXxx setter
    /// (bijv. na ApplyLegacyCode) zonder de ApplyNaamFilter te triggeren.
    /// </summary>
    private void SyncNaamBackward(string? naam, ref string? field, string propName)
    {
        if (field == naam) return;
        field = naam;
        OnPropertyChanged(propName);
    }

    /// <summary>
    /// Herbouwt de naam-lijsten (level 1) nadat de catalog geladen is.
    /// </summary>
    private void RebuildNaamLijsten()
    {
        static System.Collections.Generic.List<string> Distinct(ObservableCollection<AfwerkingsOptie> src)
            => src.Select(o => o.Naam ?? "").Where(n => n.Length > 0).Distinct().OrderBy(n => n).ToList();

        GlasNamen    = Distinct(Regelbeheer.GlasOpties);
        Passe1Namen  = Distinct(Regelbeheer.Passe1Opties);
        Passe2Namen  = Distinct(Regelbeheer.Passe2Opties);
        DiepteNamen  = Distinct(Regelbeheer.DiepteOpties);
        OpklevenNamen = Distinct(Regelbeheer.OpkleefOpties);
        RugNamen     = Distinct(Regelbeheer.RugOpties);

        OnPropertyChanged(nameof(GlasNamen));
        OnPropertyChanged(nameof(Passe1Namen));
        OnPropertyChanged(nameof(Passe2Namen));
        OnPropertyChanged(nameof(DiepteNamen));
        OnPropertyChanged(nameof(OpklevenNamen));
        OnPropertyChanged(nameof(RugNamen));
    }

    /// <summary>
    /// Synct de geselecteerde naam (level 1) en de gefilterde varianten (level 2)
    /// vanuit de huidig geselecteerde OfferteRegel — zonder auto-select of wissen.
    /// </summary>
    private void SyncNaamSelectiesFromRegel()
    {
        // Guard prevents Avalonia's TwoWay binding from writing null back to
        // SelectedRegelGlas etc. when Clear() momentarily empties ItemsSource.
        _applyingNaamFilter = true;
        try
        {
            var r = Regelbeheer.SelectedRegel;

            _selectedGlasNaam    = r?.Glas?.Naam;
            _selectedPasse1Naam  = r?.PassePartout1?.Naam;
            _selectedPasse2Naam  = r?.PassePartout2?.Naam;
            _selectedDiepteNaam  = r?.DiepteKern?.Naam;
            _selectedOpklevenNaam = r?.Opkleven?.Naam;
            _selectedRugNaam     = r?.Rug?.Naam;

            void Fill(ObservableCollection<AfwerkingsOptie> src, string? naam, ObservableCollection<AfwerkingsOptie> tgt)
            {
                tgt.Clear();
                if (naam is not null)
                    foreach (var o in src.Where(x => x.Naam == naam)) tgt.Add(o);
            }

            Fill(Regelbeheer.GlasOpties,    _selectedGlasNaam,     GefilterdeGlasVarianten);
            Fill(Regelbeheer.Passe1Opties,  _selectedPasse1Naam,   GefilterdePasse1Varianten);
            Fill(Regelbeheer.Passe2Opties,  _selectedPasse2Naam,   GefilterdePasse2Varianten);
            Fill(Regelbeheer.DiepteOpties,  _selectedDiepteNaam,   GefilterdeDiepteVarianten);
            Fill(Regelbeheer.OpkleefOpties, _selectedOpklevenNaam, GefilterdeOpklevenVarianten);
            Fill(Regelbeheer.RugOpties,     _selectedRugNaam,      GefilterdeRugVarianten);

            OnPropertyChanged(nameof(SelectedGlasNaam));
            OnPropertyChanged(nameof(SelectedPasse1Naam));
            OnPropertyChanged(nameof(SelectedPasse2Naam));
            OnPropertyChanged(nameof(SelectedDiepteNaam));
            OnPropertyChanged(nameof(SelectedOpklevenNaam));
            OnPropertyChanged(nameof(SelectedRugNaam));
        }
        finally
        {
            _applyingNaamFilter = false;
            // Fire level-2 notifications AFTER guard is off so ComboBoxes
            // re-read SelectedRegelXxx against the newly filled ItemsSource.
            OnPropertyChanged(nameof(SelectedRegelGlas));
            OnPropertyChanged(nameof(SelectedRegelPasse1));
            OnPropertyChanged(nameof(SelectedRegelPasse2));
            OnPropertyChanged(nameof(SelectedRegelDiepte));
            OnPropertyChanged(nameof(SelectedRegelOpkleven));
            OnPropertyChanged(nameof(SelectedRegelRug));
            OnPropertyChanged(nameof(SelectedRegelAfhaalDatum));
            OnPropertyChanged(nameof(SelectedRegelAfgesprokenPrijs));   // US-22
            OnPropertyChanged(nameof(SelectedRegelKortingPct));         // US-63
            OnPropertyChanged(nameof(SelectedRegelPrijsIncl));          // US-77
            OnPropertyChanged(nameof(SelectedRegelBreedteCm));          // US-65
            OnPropertyChanged(nameof(SelectedRegelHoogteCm));
            OnPropertyChanged(nameof(SelectedRegelInlegBreedteCm));
            OnPropertyChanged(nameof(SelectedRegelInlegHoogteCm));
            RefreshAlleVarianten();   // variant-keuzelijsten + selecties bijwerken
        }
    }

    public OfferteViewModel(
        IDbContextFactory<AppDbContext> dbFactory,
        INavigationService nav,
        IDialogService dialogs,
        IPricingService pricing,
        IOfferteWorkflowService workflow,
        IWerkBonWorkflowService werkBonWorkflow,
        IWorkflowService statusWorkflow,
        IBestelbonWorkflowService bestelbonWorkflow,
        IBestelbonExportService bestelbonExportService,
        IFilePickerService filePickerService,
        IOfferteValidator validator,
        IToastService toast,
        ICrudValidator<Klant> crudValidator,
        IKlantDialogService klantDialog,
        IOntvangstService ontvangsten,
        IPathOpener pathOpener,
        IOfferteNavigationService offerteNav,
        IAuthService auth)
        : base(toast)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _ontvangsten = ontvangsten ?? throw new ArgumentNullException(nameof(ontvangsten));
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _nav = nav ?? throw new ArgumentNullException(nameof(nav));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));

        KlantSelectie = new KlantSelectieViewModel(dbFactory, crudValidator, klantDialog, dialogs, toast);
        KlantSelectie.KlantSelected += k =>
        {
            if (Offerte is not null) Offerte.KlantId = k?.Id;
        };

        Regelbeheer = new OfferteRegelViewModel(dbFactory, dialogs, toast);
        Regelbeheer.RegelChanged += () =>
        {
            if (!_suppressRecalc) Prijzen?.TriggerRecalc();
        };

        Prijzen = new OffertePrijsViewModel(
            pricing, dialogs, toast,
            runFullValidation: showFeedback => RunValidationOrToastAsync(
                o => validator.ValidateForPricingAsync(o), showFeedback),
            refreshLijstPrijzen: RefreshLijstPrijzenAsync,
            buildSnapshot: BuildSnapshotForPricing,
            applySnapshot: ApplyPricingSnapshot,
            isPrijsVast: () => IsPrijsVast);

        Workflow = new OfferteWorkflowViewModel(
            dbFactory, workflow, werkBonWorkflow, statusWorkflow,
            bestelbonWorkflow, bestelbonExportService, filePickerService,
            dialogs, toast, ontvangsten, pathOpener, offerteNav,
            getOfferteId: () => Offerte?.Id ?? 0,
            saveAndReload: () => SaveCoreAsync(reloadAfterSave: true),
            berekenAsync: () => BerekenSilentAsync(),
            runValidation: showFeedback => RunValidationOrToastAsync(
                o => validator.ValidateForPricingAsync(o), showFeedback),
            // Alleen herladen (niet opslaan) — bv. na het sluiten van de planningskalender,
            // zodat de via planning gezette afhaaldatum zichtbaar wordt zonder de
            // in-memory waarden terug te schrijven.
            reloadOnly: async () =>
            {
                if (Offerte is { Id: > 0 } o)
                {
                    var selectedId = Regelbeheer.SelectedRegel?.Id;
                    await LoadAsync(o.Id, reloadCatalog: false);

                    // Herstel de selectie zodat de (nu read-only) afhaaldatum van de
                    // geselecteerde regel meteen zichtbaar is.
                    if (selectedId is int id && id > 0)
                    {
                        Regelbeheer.SelectedRegel = Regelbeheer.Regels.FirstOrDefault(r => r.Id == id);
                        OnPropertyChanged(nameof(SelectedRegel));
                    }
                }
            });

        // Propageer PropertyChanged van sub-VMs naar root zodat AXAML bindings updaten
        KlantSelectie.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(KlantSelectie.SelectedKlant):       OnPropertyChanged(nameof(SelectedKlant)); break;
                case nameof(KlantSelectie.KlantZoekterm):       OnPropertyChanged(nameof(KlantZoekterm)); break;
                case nameof(KlantSelectie.GefilterdeKlanten):   OnPropertyChanged(nameof(GefilterdeKlanten)); break;
            }
        };

        Regelbeheer.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(Regelbeheer.SelectedRegel):
                    OnPropertyChanged(nameof(SelectedRegel));
                    OnPropertyChanged(nameof(LegacyCode));
                    // SelectedRegelXxx notifications are fired by SyncNaamSelectiesFromRegel()
                    // in its finally block, AFTER GefilterdeXxxVarianten are rebuilt, so the
                    // ComboBoxes find their items and never write null back via TwoWay binding.
                    SyncNaamSelectiesFromRegel();
                    break;
                case nameof(Regelbeheer.SelectedTypeLijst):   OnPropertyChanged(nameof(SelectedRegelTypeLijst)); break;
                case nameof(Regelbeheer.Regels):              OnPropertyChanged(nameof(Regels)); break;
                case nameof(Regelbeheer.TypeLijstZoekterm):   OnPropertyChanged(nameof(TypeLijstZoekterm)); break;
                case nameof(Regelbeheer.GefilterdeTypeLijsten): OnPropertyChanged(nameof(GefilterdeTypeLijsten)); break;
                case nameof(Regelbeheer.SelectedInlegTypeLijst): OnPropertyChanged(nameof(SelectedRegelInlegTypeLijst)); break;
                case nameof(Regelbeheer.InlegTypeLijstZoekterm): OnPropertyChanged(nameof(InlegTypeLijstZoekterm)); break;
                case nameof(Regelbeheer.GefilterdeInlegTypeLijsten): OnPropertyChanged(nameof(GefilterdeInlegTypeLijsten)); break;
                case nameof(Regelbeheer.SelectedKantKlaarKader): OnPropertyChanged(nameof(SelectedRegelKantKlaarKader)); break;
                case nameof(Regelbeheer.KantKlaarKaders): OnPropertyChanged(nameof(KantKlaarKaders)); break;
                case nameof(Regelbeheer.KantKlaarKaderZoekterm): OnPropertyChanged(nameof(KantKlaarKaderZoekterm)); break;
                case nameof(Regelbeheer.HasKantKlaarKader): OnPropertyChanged(nameof(HasKantKlaarKader)); break;
                case nameof(Regelbeheer.GlasOpties):
                    OnPropertyChanged(nameof(GlasOpties));
                    RebuildNaamLijsten();
                    break;
                case nameof(Regelbeheer.Passe1Opties):
                    OnPropertyChanged(nameof(Passe1Opties));
                    RebuildNaamLijsten();
                    break;
                case nameof(Regelbeheer.Passe2Opties):
                    OnPropertyChanged(nameof(Passe2Opties));
                    RebuildNaamLijsten();
                    break;
                case nameof(Regelbeheer.DiepteOpties):
                    OnPropertyChanged(nameof(DiepteOpties));
                    RebuildNaamLijsten();
                    break;
                case nameof(Regelbeheer.OpkleefOpties):
                    OnPropertyChanged(nameof(OpkleefOpties));
                    RebuildNaamLijsten();
                    break;
                case nameof(Regelbeheer.RugOpties):
                    OnPropertyChanged(nameof(RugOpties));
                    RebuildNaamLijsten();
                    break;
                case nameof(Regelbeheer.LegacyCode):          OnPropertyChanged(nameof(LegacyCode)); break;
            }
        };

        // US-92: planning als pagina; "Terug" opent deze offerte opnieuw (vers uit de database, met de
        // via de planning gezette afhaaldatum). Vóór "Planning bekijken" wordt de offerte bewaard.
        Workflow.ToonPlanningAsync = async (werkBonId, eerstOpslaan) =>
        {
            if (eerstOpslaan && KanBewerken && Offerte is { Id: > 0 })
                await SaveCoreAsync(reloadAfterSave: false);
            var offerteId = Offerte?.Id ?? 0;
            await PlanningPaginaViewModel.ToonAsync(_nav, dbFactory, werkBonWorkflow, toast, statusWorkflow, werkBonId,
                () => offerteId > 0 ? offerteNav.OpenOfferteAsync(offerteId) : _nav.NavigateToAsync<OffertesLijstViewModel>());
        };

        Workflow.StappenBalk.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Workflow.StappenBalk.Info))
                OnPropertyChanged(nameof(OfferteRest));
        };

        Workflow.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Workflow.BestelbonButtonText)
                               or nameof(Workflow.BestelbonStatusText)
                               or nameof(Workflow.IsBevestigenZichtbaar)
                               or nameof(Workflow.IsPlanningZichtbaar))
                OnPropertyChanged(e.PropertyName);

            if (e.PropertyName is nameof(Workflow.GekoppeldeBestelbon))
                OnPropertyChanged(nameof(OfferteRest));

            if (e.PropertyName is nameof(Workflow.GekoppeldeWerkBon))   // US-103
            {
                OnPropertyChanged(nameof(KanTerugNaarConcept));
                OnPropertyChanged(nameof(KanTerugNaarVerzonden));
            }

            // US-100/101
            if (e.PropertyName is nameof(Workflow.IsPrijsVast) or nameof(Workflow.IsVergrendeld))
            {
                OnPropertyChanged(nameof(IsPrijsVast));
                OnPropertyChanged(nameof(IsAlleenLezen));
                OnPropertyChanged(nameof(KanBewerken));
                OnPropertyChanged(nameof(BerekenKnopTekst));
                OnPropertyChanged(nameof(IsPrijsVastMeldingZichtbaar));
                OnPropertyChanged(nameof(IsOntgrendelenZichtbaar));
                OntgrendelenCommand.NotifyCanExecuteChanged();
            }
        };
    }

    public async Task InitializeAsync() => await LoadCatalogAsync();

    /// <summary>Regels van de offerte die geladen wordt, om haar gewiste lijsten en kaders mee te laden.</summary>
    private System.Collections.Generic.List<OfferteRegel> _opgeslagenRegels = new();

    private static (System.Collections.Generic.List<int> Lijsten, System.Collections.Generic.List<int> Kaders) LijstEnKaderIds(
        System.Collections.Generic.IEnumerable<OfferteRegel> regels)
    {
        var alle = regels.ToList();
        return (alle.SelectMany(r => new[] { r.TypeLijstId, r.InlegTypeLijstId }).OfType<int>().Distinct().ToList(),
                alle.Select(r => r.KantKlaarKaderId).OfType<int>().Distinct().ToList());
    }

    // ── Catalog ──
    public async Task LoadCatalogAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        // Gewiste lijsten en standaardkaders staan enkel in de keuzelijsten als deze offerte ze al gebruikt.
        var (lijstIds, kaderIds) = LijstEnKaderIds(Regelbeheer.Regels.Concat(_opgeslagenRegels));
        var lijsten = await db.TypeLijsten.AsNoTracking()
            .Where(t => !t.IsGearchiveerd || lijstIds.Contains(t.Id))
            .OrderBy(t => t.Artikelnummer)
            .ToListAsync();

        Regelbeheer.TypeLijsten.Clear();
        foreach (var l in lijsten)
            Regelbeheer.TypeLijsten.Add(l);

        // Sync GefilterdeTypeLijsten via diff (nooit Clear/replace) zodat de ComboBox
        // zijn SelectedItem niet verliest als de catalog wordt herladen.
        Regelbeheer.ApplyTypeLijstFilter(Regelbeheer.TypeLijstZoekterm);
        Regelbeheer.ApplyInlegTypeLijstFilter(Regelbeheer.InlegTypeLijstZoekterm);

        // US-58: standaardkaders. US-80: gesorteerd op naam én omschrijving (8× "C2"), met zoekfilter.
        var kantKlaarKaders = await db.KantKlaarKaders.AsNoTracking()
            .Where(k => !k.IsGearchiveerd || kaderIds.Contains(k.Id))
            .OrderBy(k => k.Naam).ThenBy(k => k.Beschrijving)
            .ToListAsync();

        Regelbeheer.KantKlaarKaders.Clear();
        foreach (var k in kantKlaarKaders)
            Regelbeheer.KantKlaarKaders.Add(k);
        Regelbeheer.ApplyKantKlaarKaderFilter(Regelbeheer.KantKlaarKaderZoekterm);

        var klanten = await db.Klanten.AsNoTracking()
            .OrderBy(k => k.Achternaam).ThenBy(k => k.Voornaam)
            .ToListAsync();

        // Gewiste afwerkingen staan enkel in de keuzelijsten als deze offerte ze al gebruikt.
        var gebruikt = OptieIds(Regelbeheer.Regels).Union(_optieIdsVanOfferte).ToList();
        Regelbeheer.GlasOpties   = await LoadOptiesAsync(db, 'G', gebruikt);
        Regelbeheer.Passe1Opties = await LoadOptiesAsync(db, 'P', gebruikt);
        Regelbeheer.Passe2Opties = await LoadOptiesAsync(db, 'P', gebruikt);
        Regelbeheer.DiepteOpties = await LoadOptiesAsync(db, 'D', gebruikt);
        Regelbeheer.OpkleefOpties = await LoadOptiesAsync(db, 'O', gebruikt);
        Regelbeheer.RugOpties    = await LoadOptiesAsync(db, 'R', gebruikt);

        KlantSelectie.SetKlanten(klanten, Offerte?.KlantId);

        RebuildNaamLijsten();
        RelinkSelectionsAfterCatalog();
    }

    private static async Task<ObservableCollection<AfwerkingsOptie>> LoadOptiesAsync(
        AppDbContext db, char code, System.Collections.Generic.List<int> gebruikt)
    {
        var groepId = await db.AfwerkingsGroepen
            .Where(g => g.Code == code)
            .Select(g => g.Id)
            .FirstAsync();

        var list = await db.AfwerkingsOpties.AsNoTracking()
            .Include(a => a.Varianten)
            .Where(a => a.AfwerkingsGroepId == groepId && (!a.IsGearchiveerd || gebruikt.Contains(a.Id)))
            .OrderBy(a => a.Volgnummer).ThenBy(a => a.Kleur).ThenBy(a => a.Naam)
            .ToListAsync();

        return new ObservableCollection<AfwerkingsOptie>(list);
    }

    /// <summary>Afwerkingen op de offerte die geladen wordt, ook als ze intussen gewist zijn.</summary>
    private System.Collections.Generic.List<int> _optieIdsVanOfferte = new();

    private static System.Collections.Generic.List<int> OptieIds(System.Collections.Generic.IEnumerable<OfferteRegel> regels) =>
        regels.SelectMany(r => new[] { r.GlasId, r.PassePartout1Id, r.PassePartout2Id, r.DiepteKernId, r.OpklevenId, r.RugId })
              .OfType<int>().Distinct().ToList();

    private void RelinkSelectionsAfterCatalog()
    {
        foreach (var regel in Regelbeheer.Regels)
        {
            if (regel.TypeLijstId is int tid)
                regel.TypeLijst = Regelbeheer.TypeLijsten.FirstOrDefault(t => t.Id == tid);
            if (regel.InlegTypeLijstId is int itid)
                regel.InlegTypeLijst = Regelbeheer.TypeLijsten.FirstOrDefault(t => t.Id == itid);
            if (regel.KantKlaarKaderId is int kkid)
                regel.KantKlaarKader = Regelbeheer.KantKlaarKaders.FirstOrDefault(k => k.Id == kkid);
            if (regel.GlasId is int gid)
                regel.Glas = Regelbeheer.GlasOpties.FirstOrDefault(g => g.Id == gid);
            if (regel.PassePartout1Id is int p1id)
                regel.PassePartout1 = Regelbeheer.Passe1Opties.FirstOrDefault(p => p.Id == p1id);
            if (regel.PassePartout2Id is int p2id)
                regel.PassePartout2 = Regelbeheer.Passe2Opties.FirstOrDefault(p => p.Id == p2id);
            if (regel.DiepteKernId is int did)
                regel.DiepteKern = Regelbeheer.DiepteOpties.FirstOrDefault(d => d.Id == did);
            if (regel.OpklevenId is int oid)
                regel.Opkleven = Regelbeheer.OpkleefOpties.FirstOrDefault(o => o.Id == oid);
            if (regel.RugId is int rid)
                regel.Rug = Regelbeheer.RugOpties.FirstOrDefault(r => r.Id == rid);
        }

        // Na het relinken van catalog-referenties, sync SelectedTypeLijst zodat
        // de ComboBox de nieuwe catalog-instantie toont.
        Regelbeheer.SyncTypeLijstFromSelectedRegel();
        Regelbeheer.SyncInlegTypeLijstFromSelectedRegel();
        Regelbeheer.SyncKantKlaarKaderFromSelectedRegel();
    }

    // ── Load offerte ──
    public async Task LoadAsync(int offerteId) => await LoadAsync(offerteId, reloadCatalog: true);

    private async Task LoadAsync(int offerteId, bool reloadCatalog)
    {
        _suppressRecalc = true;
        try
        {
            // ── Null SelectedRegel FIRST ──────────────────────────────────────────────
            // When LoadCatalogAsync replaces ItemsSource collections (GlasOpties, etc.),
            // Avalonia's ComboBoxes lose their SelectedItem and write null back via the
            // TwoWay binding. The SelectedRegelXxx setters guard against this with
            // "if (Regelbeheer.SelectedRegel is null) return;" so they cannot wipe FK IDs
            // — but only when SelectedRegel is already null before the catalog reload.
            Regelbeheer.SelectedRegel = null;
            await using (var lees = await _dbFactory.CreateDbContextAsync())
                _opgeslagenRegels = await lees.OfferteRegels.AsNoTracking().Where(r => r.OfferteId == offerteId).ToListAsync();

            if (reloadCatalog)
            {
                await using (var db = await _dbFactory.CreateDbContextAsync())
                    _optieIdsVanOfferte = OptieIds(await db.OfferteRegels.AsNoTracking()
                        .Where(r => r.OfferteId == offerteId).ToListAsync());
                await LoadCatalogAsync();
            }

            // ── Laad data op background thread om UI responsive te houden ──
            var (offerte, regels, klantId) = await Task.Run(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync();

                var o = await db.Offertes
                    .Include(x => x.Regels)
                    .AsNoTracking()
                    .FirstAsync(x => x.Id == offerteId);

                // Bouw lookup dictionaries voor snelle catalog matching (O(1) ipv O(n))
                var typeLijstDict = Regelbeheer.TypeLijsten.ToDictionary(t => t.Id);
                var kantKlaarKaderDict = Regelbeheer.KantKlaarKaders.ToDictionary(k => k.Id);
                var glasDict = Regelbeheer.GlasOpties.ToDictionary(g => g.Id);
                var passe1Dict = Regelbeheer.Passe1Opties.ToDictionary(p => p.Id);
                var passe2Dict = Regelbeheer.Passe2Opties.ToDictionary(p => p.Id);
                var diepteDict = Regelbeheer.DiepteOpties.ToDictionary(d => d.Id);
                var opkleefDict = Regelbeheer.OpkleefOpties.ToDictionary(o => o.Id);
                var rugDict = Regelbeheer.RugOpties.ToDictionary(r => r.Id);

                var regelsList = new System.Collections.Generic.List<OfferteRegel>();
                foreach (var dbRule in o.Regels)
                {
                    var rule = new OfferteRegel
                    {
                        Id = dbRule.Id, OfferteId = dbRule.OfferteId,
                        AantalStuks = dbRule.AantalStuks, BreedteCm = dbRule.BreedteCm,
                        HoogteCm = dbRule.HoogteCm, InlegBreedteCm = dbRule.InlegBreedteCm,
                        InlegHoogteCm = dbRule.InlegHoogteCm, InlegTypeLijstId = dbRule.InlegTypeLijstId,
                        KantKlaarKaderId = dbRule.KantKlaarKaderId,
                        Titel = dbRule.Titel,
                        Opmerking = dbRule.Opmerking, TypeLijstId = dbRule.TypeLijstId,
                        GlasId = dbRule.GlasId, PassePartout1Id = dbRule.PassePartout1Id,
                        PassePartout2Id = dbRule.PassePartout2Id, DiepteKernId = dbRule.DiepteKernId,
                        OpklevenId = dbRule.OpklevenId, RugId = dbRule.RugId,
                        GlasVariantId = dbRule.GlasVariantId, PassePartout1VariantId = dbRule.PassePartout1VariantId,
                        PassePartout2VariantId = dbRule.PassePartout2VariantId, DiepteKernVariantId = dbRule.DiepteKernVariantId,
                        OpklevenVariantId = dbRule.OpklevenVariantId, RugVariantId = dbRule.RugVariantId,
                        ExtraWerkMinuten = dbRule.ExtraWerkMinuten, ExtraPrijs = dbRule.ExtraPrijs,
                        Korting = dbRule.Korting, KortingPct = dbRule.KortingPct, LegacyCode = dbRule.LegacyCode,
                        AfgesprokenPrijsExcl = dbRule.AfgesprokenPrijsExcl,
                        TotaalExcl = dbRule.TotaalExcl, SubtotaalExBtw = dbRule.SubtotaalExBtw,
                        BtwBedrag = dbRule.BtwBedrag, TotaalInclBtw = dbRule.TotaalInclBtw,
                        AfhaalDatum = dbRule.AfhaalDatum
                    };

                    // Gebruik dictionary lookups ipv LINQ FirstOrDefault (veel sneller)
                    if (rule.TypeLijstId.HasValue && typeLijstDict.TryGetValue(rule.TypeLijstId.Value, out var typeLijst))
                        rule.TypeLijst = typeLijst;
                    if (rule.InlegTypeLijstId.HasValue && typeLijstDict.TryGetValue(rule.InlegTypeLijstId.Value, out var inlegTypeLijst))
                        rule.InlegTypeLijst = inlegTypeLijst;
                    if (rule.KantKlaarKaderId.HasValue && kantKlaarKaderDict.TryGetValue(rule.KantKlaarKaderId.Value, out var kantKlaarKader))
                        rule.KantKlaarKader = kantKlaarKader;
                    // Lokale helper: relink de gekozen variant uit de Varianten van de optie.
                    static AfwerkingsVariant? Variant(AfwerkingsOptie? optie, int? variantId) =>
                        optie is null || !variantId.HasValue
                            ? null
                            : optie.Varianten.FirstOrDefault(v => v.Id == variantId.Value);

                    if (rule.GlasId.HasValue && glasDict.TryGetValue(rule.GlasId.Value, out var glas))
                    {
                        rule.Glas = glas;
                        rule.GlasVariant = Variant(glas, rule.GlasVariantId);
                    }
                    if (rule.PassePartout1Id.HasValue && passe1Dict.TryGetValue(rule.PassePartout1Id.Value, out var passe1))
                    {
                        rule.PassePartout1 = passe1;
                        rule.PassePartout1Variant = Variant(passe1, rule.PassePartout1VariantId);
                    }
                    if (rule.PassePartout2Id.HasValue && passe2Dict.TryGetValue(rule.PassePartout2Id.Value, out var passe2))
                    {
                        rule.PassePartout2 = passe2;
                        rule.PassePartout2Variant = Variant(passe2, rule.PassePartout2VariantId);
                    }
                    if (rule.DiepteKernId.HasValue && diepteDict.TryGetValue(rule.DiepteKernId.Value, out var diepte))
                    {
                        rule.DiepteKern = diepte;
                        rule.DiepteKernVariant = Variant(diepte, rule.DiepteKernVariantId);
                    }
                    if (rule.OpklevenId.HasValue && opkleefDict.TryGetValue(rule.OpklevenId.Value, out var opkleven))
                    {
                        rule.Opkleven = opkleven;
                        rule.OpklevenVariant = Variant(opkleven, rule.OpklevenVariantId);
                    }
                    if (rule.RugId.HasValue && rugDict.TryGetValue(rule.RugId.Value, out var rug))
                    {
                        rule.Rug = rug;
                        rule.RugVariant = Variant(rug, rule.RugVariantId);
                    }

                    regelsList.Add(rule);
                }

                return (o, regelsList, o.KlantId);
            });

            // ── Update UI op main thread ──
            Offerte = offerte;
            await Workflow.LoadBestelbonContextAsync(await _dbFactory.CreateDbContextAsync(), offerteId);

            // Selecteer de juiste klant uit de al-geladen catalogus.
            // Niet SetKlanten aanroepen met de eigen collectie — dat wist hem eerst (self-clear bug).
            KlantSelectie.SelectedKlant = KlantSelectie.Klanten.FirstOrDefault(k => k.Id == klantId);

            Regelbeheer.Regels = new ObservableCollection<OfferteRegel>(regels);
            Regelbeheer.SelectedRegel = null;  // Geen auto-selectie — gebruiker klikt zelf een regel aan.

            RefreshTotals();
        }
        finally
        {
            _suppressRecalc = false;
        }
    }

    // ── New ──
    [RelayCommand]
    public Task NewAsync()
    {
        Offerte = new Offerte();
        Regelbeheer.Regels = new ObservableCollection<OfferteRegel>();
        Regelbeheer.SelectedRegel = null;
        Workflow.GekoppeldeWerkBon = null;
        Workflow.GekoppeldeBestelbon = null;
        Workflow.IsOntgrendeld = false;
        Workflow.ToonStappen(OfferteStatus.Concept, nogTeBetalen: 0m);
        RefreshTotals();
        return Task.CompletedTask;
    }

    // ── Regel CRUD commands (forwarding naar Regelbeheer, zodat AXAML RelayCommand attrs werken) ──
    [RelayCommand]
    private void RegelToevoegen() => Regelbeheer.RegelToevoegen();

    [RelayCommand]
    private void RegelVerwijderen(OfferteRegel? regel) => Regelbeheer.RegelVerwijderen(regel);

    // ── Status (US-56): manueel wijzigen, enkel de toegelaten overgangen ──
    [RelayCommand] private Task NaarVerzondenAsync()      => ZetStatusAsync(OfferteStatus.Verzonden);
    [RelayCommand] private Task TerugNaarConceptAsync()   => ZetStatusAsync(OfferteStatus.Concept);
    [RelayCommand] private Task TerugNaarVerzondenAsync() => ZetStatusAsync(OfferteStatus.Verzonden);

    private async Task ZetStatusAsync(OfferteStatus nieuweStatus)
    {
        if (Offerte is null || IsBusy) return;

        var toegelaten = Offerte.Status switch
        {
            OfferteStatus.Concept     => nieuweStatus == OfferteStatus.Verzonden,
            // US-104: goedkeuren kan enkel nog via "Bevestigen → Werkbon" (maakt de werkbon aan,
            // kent het volgnummer van de bestelbon toe en zet de prijs vast).
            OfferteStatus.Verzonden   => nieuweStatus == OfferteStatus.Concept,
            OfferteStatus.Goedgekeurd => !HeeftWerkBon && (nieuweStatus is OfferteStatus.Concept or OfferteStatus.Verzonden),
            _ => false
        };
        if (!toegelaten) return;

        Offerte.Status = nieuweStatus;
        await SaveCoreAsync(reloadAfterSave: true);
    }

    /// <summary>US-65 — wist één keuze op de geselecteerde regel (het ✕-knopje naast een
    /// keuzelijst). Loopt via dezelfde properties als de keuzelijsten zelf, zodat navigatie,
    /// varianten en de live prijs correct mee bijwerken. Een afwerking wissen wist ook haar variant.</summary>
    [RelayCommand]
    private void WisKeuze(string? wat)
    {
        if (Regelbeheer.SelectedRegel is null) return;

        switch (wat)
        {
            case "TypeLijst":
                SelectedRegelTypeLijst = null;
                TypeLijstZoekterm = null;
                break;
            case "Inleg":
                SelectedRegelInlegTypeLijst = null;
                InlegTypeLijstZoekterm = null;
                break;
            case "KantKlaar":     SelectedRegelKantKlaarKader = null; break;
            case "Glas":          SelectedRegelGlas = null; break;
            case "Passe1":        SelectedRegelPasse1 = null; break;
            case "Passe2":        SelectedRegelPasse2 = null; break;
            case "Diepte":        SelectedRegelDiepte = null; break;
            case "Opkleven":      SelectedRegelOpkleven = null; break;
            case "Rug":           SelectedRegelRug = null; break;
            case "GlasVariant":     SelectedRegelGlasVariant = null; break;
            case "Passe1Variant":   SelectedRegelPasse1Variant = null; break;
            case "Passe2Variant":   SelectedRegelPasse2Variant = null; break;
            case "DiepteVariant":   SelectedRegelDiepteVariant = null; break;
            case "OpklevenVariant": SelectedRegelOpklevenVariant = null; break;
            case "RugVariant":      SelectedRegelRugVariant = null; break;
        }
    }

    // ── US-100: prijs vast na bevestiging; US-101: afgeronde verkoop vergrendeld ──

    /// <summary>De klant heeft bevestigd: geen automatische herberekening meer.</summary>
    public bool IsPrijsVast => Workflow.IsPrijsVast;

    /// <summary>Afgehaald en volledig betaald (en niet ontgrendeld): niets meer wijzigen.</summary>
    public bool IsAlleenLezen => Workflow.IsVergrendeld;

    /// <summary>
    /// US-91 — in het dossier: een vorige stap terugkijken is enkel bekijken (tot "Offerte aanpassen…").
    /// In het oude offertescherm altijd false.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KanBewerken))]
    private bool alleenBekijken;

    /// <summary>US-91 — velden en knoppen van de offerte zijn bewerkbaar (niet afgerond, niet terugkijken).</summary>
    public bool KanBewerken => !IsAlleenLezen && !AlleenBekijken;

    public bool IsPrijsVastMeldingZichtbaar => IsPrijsVast && !IsAlleenLezen;

    public string BerekenKnopTekst => IsPrijsVast ? "Prijzen herberekenen" : "Berekenen";

    /// <summary>Een admin kan een afgeronde verkoop tijdelijk ontgrendelen om een fout recht te
    /// zetten. Elke wijziging die daarna opgeslagen wordt, staat in het auditlogboek.</summary>
    [RelayCommand(CanExecute = nameof(KanOntgrendelen))]
    private async Task OntgrendelenAsync()
    {
        var ok = await _dialogs.ConfirmAsync(
            "Afgeronde verkoop ontgrendelen",
            "Deze verkoop is afgehaald en volledig betaald. Wil je hem toch aanpassen?\n\n" +
            "De bestelbon (betaald) verandert niet mee. Wijzigingen worden in het auditlogboek bijgehouden.");
        if (!ok) return;

        Workflow.IsOntgrendeld = true;
        Toast.Warning("Verkoop ontgrendeld — wijzigingen worden in het auditlogboek bijgehouden.");
    }

    private bool KanOntgrendelen() => IsAlleenLezen && _auth.HeeftPermissie(Permissie.GebruikersBeheren);

    public bool IsOntgrendelenZichtbaar => KanOntgrendelen();

    // ── Save ──
    [RelayCommand]
    private async Task SaveAsync() => await SaveCoreAsync(reloadAfterSave: true);

    public async Task SaveCoreAsync(bool reloadAfterSave)
    {
        if (Offerte is null) return;

        // US-101: een afgeronde verkoop blijft zoals hij is.
        if (IsAlleenLezen)
        {
            Toast.Warning("Deze verkoop is afgehaald en betaald en kan niet meer gewijzigd worden.");
            return;
        }
        if (IsBusy) return;

        try
        {
            IsBusy = true;
            await using var db = await _dbFactory.CreateDbContextAsync();

            Offerte.KlantId = KlantSelectie.SelectedKlant?.Id;

            if (Offerte.KlantId is null)
            {
                Toast.Error("Selecteer een klant.");
                return;
            }

            Offerte.Klant = null;
            if (Offerte.Datum == default) Offerte.Datum = DateTime.Today;

            var shouldSaveAtEnd = true;
            Offerte? bewaardeStub = null;

            if (Offerte.Id == 0)
            {
                Offerte.OfferteNummer = await OfferteNummering.VolgendeAsync(db);
                db.Offertes.Add(Offerte);
                await db.SaveChangesAsync();

                foreach (var vmRule in Regelbeheer.Regels)
                {
                    var newRule = BuildDbRegel(vmRule, Offerte.Id);
                    db.OfferteRegels.Add(newRule);
                }

                await db.SaveChangesAsync();
                shouldSaveAtEnd = false;
            }
            else
            {
                var offerteStub = new Offerte
                {
                    Id = Offerte.Id, KlantId = Offerte.KlantId, Datum = Offerte.Datum,
                    Opmerking = Offerte.Opmerking, GeplandeDatum = Offerte.GeplandeDatum,
                    AfhaalDatum = Offerte.AfhaalDatum,
                    DeadlineDatum = Offerte.DeadlineDatum, GeschatteMinuten = Offerte.GeschatteMinuten,
                    Status = Offerte.Status, KortingPct = Offerte.KortingPct,
                    MeerPrijsIncl = Offerte.MeerPrijsIncl, IsVoorschotBetaald = Offerte.IsVoorschotBetaald,
                    VoorschotBedrag = Offerte.VoorschotBedrag, SubtotaalExBtw = Offerte.SubtotaalExBtw,
                    BtwBedrag = Offerte.BtwBedrag, TotaalInclBtw = Offerte.TotaalInclBtw,
                    // RowVersion must be included so EF Core can detect concurrent edits.
                    // If two users save the same version, the second save throws
                    // DbUpdateConcurrencyException and we show a clear Dutch message.
                    RowVersion = Offerte.RowVersion,
                    // A-04: op PostgreSQL is xmin het token (PgVersie); de kopie moet de geladen versie meedragen.
                    PgVersie = Offerte.PgVersie
                };

                db.Offertes.Attach(offerteStub);
                bewaardeStub = offerteStub;
                // Fix: enkel de velden die dit scherm bewaart als gewijzigd markeren. Met de hele rij
                // op Modified werden velden die niet in de stub staan (o.a. het offertenummer) leeg
                // weggeschreven: na opslaan stond de offerte op nummer 0 ("Werkbon 0").
                var entry = db.Entry(offerteStub);
                foreach (var veld in new[]
                {
                    nameof(Offerte.KlantId), nameof(Offerte.Datum), nameof(Offerte.Opmerking),
                    nameof(Offerte.GeplandeDatum), nameof(Offerte.AfhaalDatum), nameof(Offerte.DeadlineDatum),
                    nameof(Offerte.GeschatteMinuten), nameof(Offerte.Status), nameof(Offerte.KortingPct),
                    nameof(Offerte.MeerPrijsIncl), nameof(Offerte.IsVoorschotBetaald), nameof(Offerte.VoorschotBedrag),
                    nameof(Offerte.SubtotaalExBtw), nameof(Offerte.BtwBedrag), nameof(Offerte.TotaalInclBtw)
                })
                    entry.Property(veld).IsModified = true;

                var existingRules = await db.OfferteRegels
                    .Where(x => x.OfferteId == Offerte.Id)
                    .ToListAsync();

                var currentIds = Regelbeheer.Regels.Where(r => r.Id > 0).Select(r => r.Id).ToHashSet();
                var toDelete = existingRules.Where(x => !currentIds.Contains(x.Id)).ToList();
                if (toDelete.Count > 0)
                    db.OfferteRegels.RemoveRange(toDelete);

                foreach (var vmRule in Regelbeheer.Regels)
                {
                    if (vmRule.Id == 0)
                    {
                        db.OfferteRegels.Add(BuildDbRegel(vmRule, Offerte.Id));
                    }
                    else
                    {
                        var dbRule = existingRules.First(x => x.Id == vmRule.Id);
                        ApplyToDbRegel(dbRule, vmRule);
                    }
                }

                // Feedback Veerle: de werkbon bewaart een kopie van het offertetotaal. Werd er na
                // het bevestigen nog een inlijsting toegevoegd of gewijzigd, dan bleef de werkbon op
                // het oude totaal staan (enkel de prijs van de eerste inlijsting). Mee bijwerken.
                var werkBon = await db.WerkBonnen.FirstOrDefaultAsync(w => w.OfferteId == Offerte.Id);
                if (werkBon is not null && werkBon.TotaalPrijsIncl != Offerte.TotaalInclBtw)
                    werkBon.TotaalPrijsIncl = Offerte.TotaalInclBtw;
            }

            if (shouldSaveAtEnd)
                await db.SaveChangesAsync();

            // A-04: de database gaf de rij een nieuwe versie; neem die over, anders geeft een volgende
            // "Opslaan" zonder herladen een onterechte melding "gelijktijdig gewijzigd".
            if (bewaardeStub is not null)
            {
                Offerte.PgVersie = bewaardeStub.PgVersie;
                Offerte.RowVersion = bewaardeStub.RowVersion;
            }

            Toast.Success("Offerte opgeslagen");

            if (reloadAfterSave)
                await LoadAsync(Offerte.Id, reloadCatalog: false);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another user saved this offerte while you had it open.
            // Reload to get the latest version — their changes are preserved.
            Foutmelding = "Iemand anders heeft deze offerte gewijzigd terwijl je hem open had. " +
                          "De offerte wordt herladen met de laatste versie.";
            await _dialogs.ShowErrorAsync("Opslaan mislukt — gelijktijdige wijziging", Foutmelding);
            await LoadAsync(Offerte!.Id, reloadCatalog: false);
        }
        catch (Exception ex)
        {
            Foutmelding = ex.InnerException?.Message ?? ex.Message;
            await _dialogs.ShowErrorAsync("Opslaan mislukt", Foutmelding);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ── Pricing helpers (blijven hier want ze werken op root state) ──
    private async Task<bool> RunValidationOrToastAsync(
        Func<Offerte, Task<ValidationResult>> validate, bool showFeedback)
    {
        var snapshot = BuildSnapshotForValidation();
        var vr = await validate(snapshot);

        var warn = vr.WarningText();
        if (showFeedback && !string.IsNullOrWhiteSpace(warn))
            Toast.Warning(warn);

        if (!vr.IsValid)
        {
            if (showFeedback) Toast.Error(vr.ErrorText());
            return false;
        }

        if (Offerte is not null)
        {
            Offerte.Datum = snapshot.Datum;
            Offerte.KlantId = snapshot.KlantId;
        }

        return true;
    }

    /// <summary>
    /// US-91 — vingerafdruk van wat de gebruiker kan wijzigen (klant, korting, meerprijs, opmerking en
    /// alle eenvoudige velden van elke inlijsting). Het dossier vergelijkt hem om te weten of er
    /// automatisch bewaard moet worden; de offerte zelf verandert er niet door.
    /// </summary>
    public string Vingerafdruk()
    {
        var sb = new System.Text.StringBuilder();
        var o = Offerte;
        sb.Append(KlantSelectie.SelectedKlant?.Id).Append('|').Append(o?.KortingPct).Append('|')
          .Append(o?.MeerPrijsIncl).Append('|').Append(o?.Opmerking).Append('|').Append(Regelbeheer.Regels.Count);
        foreach (var r in Regelbeheer.Regels)
        {
            sb.Append('#');
            foreach (var prop in typeof(OfferteRegel).GetProperties())
            {
                var t = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (!prop.CanRead || !prop.CanWrite || !(t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime)))
                    continue;
                sb.Append(prop.Name).Append('=').Append(prop.GetValue(r)).Append(';');
            }
        }
        return sb.ToString();
    }

    private Offerte BuildSnapshotForValidation()
    {
        var source = Offerte ?? new Offerte();
        var o = new Offerte
        {
            Id = source.Id, Datum = source.Datum, Opmerking = source.Opmerking,
            GeplandeDatum = source.GeplandeDatum, DeadlineDatum = source.DeadlineDatum,
            GeschatteMinuten = source.GeschatteMinuten, Status = source.Status,
            KortingPct = source.KortingPct, MeerPrijsIncl = source.MeerPrijsIncl,
            IsVoorschotBetaald = source.IsVoorschotBetaald, VoorschotBedrag = source.VoorschotBedrag,
            SubtotaalExBtw = source.SubtotaalExBtw, BtwBedrag = source.BtwBedrag,
            TotaalInclBtw = source.TotaalInclBtw
        };

        if (o.Datum == default) o.Datum = DateTime.Today;
        o.KlantId = KlantSelectie.SelectedKlant?.Id;
        o.Regels = Regelbeheer.Regels.Select(r => CloneRegelForSnapshot(r)).ToList();
        return o;
    }

    private Offerte BuildSnapshotForPricing()
    {
        var snapshot = BuildSnapshotForValidation();
        snapshot.Regels = Regelbeheer.Regels
            .Select(r => CloneRegelForSnapshot(r, includeNavigations: true))
            .ToList();
        return snapshot;
    }

    private static OfferteRegel CloneRegelForSnapshot(OfferteRegel r, bool includeNavigations = false)
    {
        return new OfferteRegel
        {
            Id = r.Id, OfferteId = r.OfferteId, AantalStuks = r.AantalStuks,
            BreedteCm = r.BreedteCm, HoogteCm = r.HoogteCm,
            InlegBreedteCm = r.InlegBreedteCm, InlegHoogteCm = r.InlegHoogteCm,
            Titel = r.Titel, Opmerking = r.Opmerking,
            TypeLijstId = r.TypeLijst?.Id ?? r.TypeLijstId,
            InlegTypeLijstId = r.InlegTypeLijst?.Id ?? r.InlegTypeLijstId,
            KantKlaarKaderId = r.KantKlaarKader?.Id ?? r.KantKlaarKaderId,   // US-65: engine moet kant-en-klaar herkennen
            GlasId = r.Glas?.Id ?? r.GlasId,
            PassePartout1Id = r.PassePartout1?.Id ?? r.PassePartout1Id,
            PassePartout2Id = r.PassePartout2?.Id ?? r.PassePartout2Id,
            DiepteKernId = r.DiepteKern?.Id ?? r.DiepteKernId,
            OpklevenId = r.Opkleven?.Id ?? r.OpklevenId,
            RugId = r.Rug?.Id ?? r.RugId,
            AfgesprokenPrijsExcl = r.AfgesprokenPrijsExcl, ExtraWerkMinuten = r.ExtraWerkMinuten,
            ExtraPrijs = r.ExtraPrijs, Korting = r.Korting, KortingPct = r.KortingPct, LegacyCode = r.LegacyCode,
            TotaalExcl = r.TotaalExcl, SubtotaalExBtw = r.SubtotaalExBtw,
            BtwBedrag = r.BtwBedrag, TotaalInclBtw = r.TotaalInclBtw,
            TypeLijst  = includeNavigations ? r.TypeLijst  : null,
            InlegTypeLijst = includeNavigations ? r.InlegTypeLijst : null,
            KantKlaarKader = includeNavigations ? r.KantKlaarKader : null,
            Glas       = includeNavigations ? r.Glas       : null,
            PassePartout1 = includeNavigations ? r.PassePartout1 : null,
            PassePartout2 = includeNavigations ? r.PassePartout2 : null,
            DiepteKern = includeNavigations ? r.DiepteKern : null,
            Opkleven   = includeNavigations ? r.Opkleven   : null,
            Rug        = includeNavigations ? r.Rug        : null
        };
    }

    private void ApplyPricingSnapshot(Offerte snapshot)
    {
        if (Offerte is null) return;

        _suppressRecalc = true;
        try
        {
            Offerte.SubtotaalExBtw  = snapshot.SubtotaalExBtw;
            Offerte.BtwBedrag       = snapshot.BtwBedrag;
            Offerte.TotaalInclBtw   = snapshot.TotaalInclBtw;
            Offerte.VoorschotBedrag = snapshot.VoorschotBedrag;

            // Patch ONLY price fields in-place on the existing OfferteRegel instances.
            // Never replace the instances themselves: swapping an instance out of the
            // ObservableCollection causes the ListBox to null the TwoWay SelectedRegel
            // binding, which momentarily clears all ComboBox selections.
            var srcRegels = snapshot.Regels.ToList();   // ICollection → indexed list
            var count = Math.Min(Regelbeheer.Regels.Count, srcRegels.Count);
            for (var i = 0; i < count; i++)
            {
                var dst = Regelbeheer.Regels[i];
                var src = srcRegels[i];
                dst.TotaalExcl     = src.TotaalExcl;
                dst.SubtotaalExBtw = src.SubtotaalExBtw;
                dst.BtwBedrag      = src.BtwBedrag;
                dst.TotaalInclBtw  = src.TotaalInclBtw;
                dst.MeldWeergaveGewijzigd();   // US-77: prijs in de lijst live bijwerken
            }
            // Remove any excess regels (defensive; should not happen in practice).
            while (Regelbeheer.Regels.Count > srcRegels.Count)
                Regelbeheer.Regels.RemoveAt(Regelbeheer.Regels.Count - 1);

            // RefreshLijstPrijzenAsync replaces regel navigation properties with fresh
            // DB instances for accurate pricing.  Re-link them back to the catalog
            // instances so ComboBox reference-equality matching still works.
            RelinkSelectionsAfterCatalog();

            // Force the ComboBox SelectedItem bindings to re-read from the re-linked regel.
            OnPropertyChanged(nameof(SelectedRegelTypeLijst));
            OnPropertyChanged(nameof(SelectedRegelInlegTypeLijst));
            OnPropertyChanged(nameof(SelectedRegelGlas));
            OnPropertyChanged(nameof(SelectedRegelPasse1));
            OnPropertyChanged(nameof(SelectedRegelPasse2));
            OnPropertyChanged(nameof(SelectedRegelDiepte));
            OnPropertyChanged(nameof(SelectedRegelOpkleven));
            OnPropertyChanged(nameof(SelectedRegelRug));
            SyncNaamSelectiesFromRegel();

            RefreshTotals();
        }
        finally
        {
            _suppressRecalc = false;
        }
    }

    private async Task RefreshLijstPrijzenAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var lijstIds = Regelbeheer.Regels
            .SelectMany(r => new[] { r.TypeLijst?.Id ?? r.TypeLijstId, r.InlegTypeLijst?.Id ?? r.InlegTypeLijstId })   // US-65: ook inleg
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();

        var optieIds = Regelbeheer.Regels
            .SelectMany(r => new[]
            {
                r.Glas?.Id ?? r.GlasId, r.PassePartout1?.Id ?? r.PassePartout1Id,
                r.PassePartout2?.Id ?? r.PassePartout2Id, r.DiepteKern?.Id ?? r.DiepteKernId,
                r.Opkleven?.Id ?? r.OpklevenId, r.Rug?.Id ?? r.RugId
            })
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();

        var freshLijsten = lijstIds.Count > 0
            ? await db.TypeLijsten.Where(l => lijstIds.Contains(l.Id)).ToListAsync()
            : new System.Collections.Generic.List<TypeLijst>();

        var freshOpties = optieIds.Count > 0
            ? await db.AfwerkingsOpties.Where(o => optieIds.Contains(o.Id)).ToListAsync()
            : new System.Collections.Generic.List<AfwerkingsOptie>();

        foreach (var regel in Regelbeheer.Regels)
        {
            if (regel.TypeLijst is not null)
            {
                var fresh = freshLijsten.FirstOrDefault(l => l.Id == regel.TypeLijst.Id);
                if (fresh is not null) regel.TypeLijst = fresh;
            }
            if (regel.InlegTypeLijst is not null)   // US-65: inleg telt mee in de prijs
            {
                var fresh = freshLijsten.FirstOrDefault(l => l.Id == regel.InlegTypeLijst.Id);
                if (fresh is not null) regel.InlegTypeLijst = fresh;
            }
            if (regel.Glas is not null)
            {
                var fresh = freshOpties.FirstOrDefault(o => o.Id == regel.Glas.Id);
                if (fresh is not null) regel.Glas = fresh;
            }
            if (regel.PassePartout1 is not null)
            {
                var fresh = freshOpties.FirstOrDefault(o => o.Id == regel.PassePartout1.Id);
                if (fresh is not null) regel.PassePartout1 = fresh;
            }
            if (regel.PassePartout2 is not null)
            {
                var fresh = freshOpties.FirstOrDefault(o => o.Id == regel.PassePartout2.Id);
                if (fresh is not null) regel.PassePartout2 = fresh;
            }
            if (regel.DiepteKern is not null)
            {
                var fresh = freshOpties.FirstOrDefault(o => o.Id == regel.DiepteKern.Id);
                if (fresh is not null) regel.DiepteKern = fresh;
            }
            if (regel.Opkleven is not null)
            {
                var fresh = freshOpties.FirstOrDefault(o => o.Id == regel.Opkleven.Id);
                if (fresh is not null) regel.Opkleven = fresh;
            }
            if (regel.Rug is not null)
            {
                var fresh = freshOpties.FirstOrDefault(o => o.Id == regel.Rug.Id);
                if (fresh is not null) regel.Rug = fresh;
            }
        }
    }

    // Wrapper voor gebruik in Workflow delegate (geen showFeedback nodig)
    private Task BerekenSilentAsync() => Prijzen.BerekenSilentAsync();

    private void RefreshTotals()
    {
        OnPropertyChanged(nameof(SelectedRegelPrijsIncl));   // US-77
        OnPropertyChanged(nameof(OfferteKortingPct));        // US-78
        OnPropertyChanged(nameof(OfferteMeerPrijsIncl));
        OnPropertyChanged(nameof(OfferteEx));
        OnPropertyChanged(nameof(OfferteBtw));
        OnPropertyChanged(nameof(OfferteIncl));
        OnPropertyChanged(nameof(OfferteVoorschot));
        OnPropertyChanged(nameof(OfferteRest));
        OnPropertyChanged(nameof(HeeftVoorschot));
    }

    // ── Navigation ──
    [RelayCommand]
    private async Task GaTerugAsync() => await _nav.NavigateToAsync<OffertesLijstViewModel>();

    [RelayCommand]
    private async Task OpenLijstBeheerAsync()
    {
        if (App.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            return;

        var window = new QuadroApp.Views.LijstenWindow();
        window.Closed += async (_, _) => await LoadCatalogAsync();

        if (desktop.MainWindow is { } owner)
            window.Show(owner);
        else
            window.Show();
    }

    // ── DB helpers ──
    private static OfferteRegel BuildDbRegel(OfferteRegel vmRule, int offerteId) => new()
    {
        OfferteId = offerteId, AantalStuks = vmRule.AantalStuks, BreedteCm = vmRule.BreedteCm,
        HoogteCm = vmRule.HoogteCm, InlegBreedteCm = vmRule.InlegBreedteCm,
        InlegHoogteCm = vmRule.InlegHoogteCm, Titel = vmRule.Titel, Opmerking = vmRule.Opmerking,
        TypeLijstId = vmRule.TypeLijst?.Id, InlegTypeLijstId = vmRule.InlegTypeLijst?.Id, GlasId = vmRule.Glas?.Id,
        // US-58/US-68: standaardkader moet mee opgeslagen worden (werd voorheen weggegooid bij opslaan).
        KantKlaarKaderId = vmRule.KantKlaarKader?.Id ?? vmRule.KantKlaarKaderId,
        PassePartout1Id = vmRule.PassePartout1?.Id, PassePartout2Id = vmRule.PassePartout2?.Id,
        DiepteKernId = vmRule.DiepteKern?.Id, OpklevenId = vmRule.Opkleven?.Id,
        RugId = vmRule.Rug?.Id, AfgesprokenPrijsExcl = vmRule.AfgesprokenPrijsExcl,
        GlasVariantId = vmRule.GlasVariant?.Id, PassePartout1VariantId = vmRule.PassePartout1Variant?.Id,
        PassePartout2VariantId = vmRule.PassePartout2Variant?.Id, DiepteKernVariantId = vmRule.DiepteKernVariant?.Id,
        OpklevenVariantId = vmRule.OpklevenVariant?.Id, RugVariantId = vmRule.RugVariant?.Id,
        ExtraWerkMinuten = vmRule.ExtraWerkMinuten, ExtraPrijs = vmRule.ExtraPrijs,
        Korting = vmRule.Korting, KortingPct = vmRule.KortingPct, LegacyCode = vmRule.LegacyCode, TotaalExcl = vmRule.TotaalExcl,
        SubtotaalExBtw = vmRule.SubtotaalExBtw, BtwBedrag = vmRule.BtwBedrag,
        TotaalInclBtw = vmRule.TotaalInclBtw, AfhaalDatum = vmRule.AfhaalDatum
    };

    private static void ApplyToDbRegel(OfferteRegel dbRule, OfferteRegel vmRule)
    {
        dbRule.AantalStuks = vmRule.AantalStuks; dbRule.BreedteCm = vmRule.BreedteCm;
        dbRule.HoogteCm = vmRule.HoogteCm; dbRule.InlegBreedteCm = vmRule.InlegBreedteCm;
        dbRule.InlegHoogteCm = vmRule.InlegHoogteCm; dbRule.Titel = vmRule.Titel;
        dbRule.Opmerking = vmRule.Opmerking; dbRule.TypeLijstId = vmRule.TypeLijst?.Id;
        dbRule.InlegTypeLijstId = vmRule.InlegTypeLijst?.Id;
        dbRule.KantKlaarKaderId = vmRule.KantKlaarKader?.Id ?? vmRule.KantKlaarKaderId;   // US-68
        dbRule.GlasId = vmRule.Glas?.Id; dbRule.PassePartout1Id = vmRule.PassePartout1?.Id;
        dbRule.PassePartout2Id = vmRule.PassePartout2?.Id; dbRule.DiepteKernId = vmRule.DiepteKern?.Id;
        dbRule.OpklevenId = vmRule.Opkleven?.Id; dbRule.RugId = vmRule.Rug?.Id;
        dbRule.GlasVariantId = vmRule.GlasVariant?.Id;
        dbRule.PassePartout1VariantId = vmRule.PassePartout1Variant?.Id;
        dbRule.PassePartout2VariantId = vmRule.PassePartout2Variant?.Id;
        dbRule.DiepteKernVariantId = vmRule.DiepteKernVariant?.Id;
        dbRule.OpklevenVariantId = vmRule.OpklevenVariant?.Id;
        dbRule.RugVariantId = vmRule.RugVariant?.Id;
        dbRule.AfgesprokenPrijsExcl = vmRule.AfgesprokenPrijsExcl;
        dbRule.ExtraWerkMinuten = vmRule.ExtraWerkMinuten; dbRule.ExtraPrijs = vmRule.ExtraPrijs;
        dbRule.Korting = vmRule.Korting; dbRule.KortingPct = vmRule.KortingPct; dbRule.LegacyCode = vmRule.LegacyCode;
        dbRule.TotaalExcl = vmRule.TotaalExcl; dbRule.SubtotaalExBtw = vmRule.SubtotaalExBtw;
        dbRule.BtwBedrag = vmRule.BtwBedrag; dbRule.TotaalInclBtw = vmRule.TotaalInclBtw;
        dbRule.AfhaalDatum = vmRule.AfhaalDatum;
    }
}
