// Rendert schermen van QuadroApp buiten beeld (Avalonia.Headless + Skia) naar PNG, met testgegevens.
//
//   dotnet run --project Tools/SchermAfbeeldingen -- <uitvoermap> [scenario ...]
//
// Zonder scenario's worden ze allemaal gerenderd. Een nieuw scherm toevoegen = een scenario
// toevoegen aan `Scenarios` hieronder (seed wat het scherm nodig heeft, bouw de ViewModel op
// zoals de app, en roep Schermen.RenderAsync aan). Zie CLAUDE.md.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using ClosedXML.Excel;
using Microsoft.Extensions.Logging.Abstractions;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service;
using QuadroApp.Service.Import;
using QuadroApp.Service.Interfaces;
using QuadroApp.Service.Model;
using QuadroApp.Service.Pricing;
using QuadroApp.Service.Verkoop;
using QuadroApp.Validation;
using QuadroApp.ViewModels;
using QuadroApp.Views;
using Microsoft.EntityFrameworkCore;
using WorkflowService.Tests.TestInfrastructure;

var nl = System.Globalization.CultureInfo.GetCultureInfo("nl-BE");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = nl;
System.Globalization.CultureInfo.CurrentCulture = nl;

QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;   // voor de PDF-voorbeelden

var uitvoer = args.Length > 0 ? args[0] : "schermafbeeldingen";
var gekozen = args.Skip(1).ToHashSet(StringComparer.OrdinalIgnoreCase);
Directory.CreateDirectory(uitvoer);

AppBuilder.Configure<RenderApp>().UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();
QuadroApp.Views.DatumKiezerTekst.Registreer();   // zoals in App: "dag/maand/jaar" in lege datumkiezers
QuadroApp.Views.GetalInvoerFout.Registreer(Application.Current!);   // zoals in App: duidelijke tekst bij een fout getal

// De app wacht op de UI-thread; die moet hier zelf verwerkt worden zolang er gerenderd wordt.
var job = Schermen.AllesAsync(uitvoer, gekozen);
while (!job.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
job.GetAwaiter().GetResult();

static class Schermen
{
    static readonly Dictionary<string, Func<IDbContextFactory<AppDbContext>, Task<Control>>> Scenarios = new()
    {
        ["offertelijst"] = async f =>
        {
            await TestGegevens.SeedVandaagAsync(f);
            await Breng412NaarAsync(f, VerkoopStap.InProductie);
            await TestGegevens.SeedAfgeslotenVerkopenAsync(f);
            return await OffertelijstAsync(f);
        },
        ["offertelijst-werkbonnen"] = f => OffertelijstAsync(f, VerkoopFase.LopendeWerkbonnen),
        ["offertelijst-klaar"] = async f => { await TestGegevens.SeedVandaagAsync(f); return await OffertelijstAsync(f, VerkoopFase.KlaarOmAfTeHalen); },
        ["planning-pagina"] = PlanningPaginaAsync,
        ["planning-pagina-werkbon"] = async f =>
        {
            var toast = new TestToastService();
            var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast);
            await using var db = await f.CreateDbContextAsync();
            var wbId = await db.WerkBonnen.Where(w => w.Offerte.OfferteNummer == 412).Select(w => w.Id).SingleAsync();
            var vm = new PlanningPaginaViewModel(f, new WerkBonWorkflowService(f, wf), toast, wf, new TestNavigationService()) { WerkBonId = wbId };
            await vm.InitializeAsync();
            return new QuadroApp.Views.Planning.PlanningPaginaView { DataContext = vm };
        },
        ["dossier-1-offerte"] = f => DossierAsync(f, 419),
        ["dossier-2-werkbon"] = f => DossierAsync(f, 412),
        ["dossier-4-klaar"] = async f => { await TestGegevens.SeedVandaagAsync(f); return await DossierAsync(f, 421); },
        ["dossier-5-nog-te-betalen"] = async f => { await TestGegevens.SeedVandaagAsync(f); return await DossierAsync(f, 423); },
        ["dossier-1-inlijsting"] = f => DossierAsync(f, 419, daarna: vm => { vm.Stap1!.SelectedRegel = vm.Stap1.Regels.First(); return Task.CompletedTask; }),
        ["dossier-1-gewiste-afwerking"] = async f =>
        {
            await TestGegevens.SeedGewisteAfwerkingAsync(f);
            return await DossierAsync(f, 419, daarna: async vm =>
            {
                vm.Stap1!.SelectedRegel = vm.Stap1.Regels.First();
                await vm.Stap1.SaveCoreAsync(reloadAfterSave: true);
                vm.Stap1.SelectedRegel = vm.Stap1.Regels.First();
            });
        },
        ["dossier-2-lang"] = f => DossierAsync(f, 412),
        ["dossier-2-delen"] = f => DossierAsync(f, 412, daarna: async vm =>
        {
            var p = vm.Planner!;
            var dag = p.Dagen.First(d => d.KanPlannen && d.Datum.DayOfWeek == DayOfWeek.Friday);
            var toast = new TestToastService();
            var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast);
            await using var db = await f.CreateDbContextAsync();
            var wb = await db.WerkBonnen.Where(w => w.Offerte.OfferteNummer == 412).Select(w => new { w.Id, w.OfferteId }).SingleAsync();
            var regelId = await db.OfferteRegels.Where(r => r.OfferteId == wb.OfferteId).Select(r => r.Id).FirstAsync();
            await new WerkBonWorkflowService(f, wf).PlanRegelMetDagCapaciteitAsync(wb.Id, regelId, dag.Datum, 600, 480, "Trouwfoto");
            await p.LaadAsync();
        }),
        ["dossier-2-maand"] = f => DossierAsync(f, 412, daarna: vm => vm.Planner!.ToonMaandCommand.ExecuteAsync(null)),
        ["betalingen-factuur"] = async f =>
        {
            // Overzicht betalingen: bestelbon 2026-23 heeft al een factuur in het externe systeem.
            await TestGegevens.SeedVandaagAsync(f);
            await using (var db = await f.CreateDbContextAsync())
                await db.Bestelbonnen.Where(b => b.BestelbonNummer == "2026-23")
                    .ExecuteUpdateAsync(s => s.SetProperty(b => b.HeeftExterneFactuur, true));
            var vm = new OverzichtBetalingenViewModel(
                new QuadroApp.Service.BetalingsOverzichtService(f), new TestNavigationService(), new TestToastService(), new TestPathOpener());
            await vm.InitializeAsync();
            vm.GeselecteerdeDag = vm.Dagen.OrderByDescending(d => d.MetExterneFactuur).FirstOrDefault();
            return new OverzichtBetalingenView { DataContext = vm };
        },
        ["betalingen-factuur-pdf"] = async f =>
        {
            // Afdruk "Per dag (detail)" met bestelbon 2026-23 al gefactureerd in het externe systeem.
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
            await TestGegevens.SeedVandaagAsync(f);
            await using (var db = await f.CreateDbContextAsync())
                await db.Bestelbonnen.Where(b => b.BestelbonNummer == "2026-23")
                    .ExecuteUpdateAsync(s => s.SetProperty(b => b.HeeftExterneFactuur, true));
            var o = await new QuadroApp.Service.BetalingsOverzichtService(f)
                .GetOverzichtAsync(new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1), DateTime.Today);
            var pad = new QuadroApp.Service.PdfBetalingsOverzichtExporter().ExportDetail(o);
            return new TextBlock { Text = Path.GetFullPath(pad) };
        },
        ["dossier-5-factuur"] = async f =>
        {
            await TestGegevens.SeedVandaagAsync(f);
            await using (var db = await f.CreateDbContextAsync())
                await db.Bestelbonnen.Where(b => b.BestelbonNummer == "2026-23")
                    .ExecuteUpdateAsync(s => s.SetProperty(b => b.HeeftExterneFactuur, true));
            return await DossierAsync(f, 423);
        },
        ["koppelen"] = _ => Task.FromResult<Control>(KoppelVenster(fout: false)),
        ["aanmelden-opstart"] = _ => Task.FromResult<Control>(new QuadroApp.MainWindow
        {
            DataContext = new MainWindowViewModel(new TestNavigationService(), new TestToastService(), new TestAuthService())
            {
                LoginGebruikersnaam = "admin"
            }
        }),
        ["koppelen-fout"] = async _ =>
        {
            var venster = KoppelVenster(fout: true);
            var vm = (KoppelViewModel)venster.DataContext!;
            vm.Wachtwoord = "fout";
            await vm.KoppelenCommand.ExecuteAsync(null);
            vm.Wachtwoord = "••••";
            return venster;
        },
        ["planning-dagdetail"] = f => PlanningDetailVensterAsync(f, week: false),
        ["planning-weekdetail"] = f => PlanningDetailVensterAsync(f, week: true),
        ["dossier-2-gepland"] = f => DossierAsync(f, 412, daarna: async vm =>
        {
            var p = vm.Planner!;
            var dag = p.Dagen.First(d => d.KanPlannen && d.Datum > DateTime.Today.AddDays(4));
            p.KiesDagCommand.Execute(dag);
            p.Regels.First().IsSelected = true;
            await p.PlanOpDagCommand.ExecuteAsync(null);
            await Task.Delay(800);
        }),
        // Wens Veerle 10/12: de laatste inlijsting inplannen → het dossier springt vanzelf naar stap 1 (bewerkbaar).
        ["dossier-1-na-plannen"] = f => DossierAsync(f, 412, daarna: async vm =>
        {
            await PlanAllesAsync(vm);
            if (vm.Stap1 is not null) vm.Stap1.SelectedRegel = vm.Stap1.Regels.FirstOrDefault();
        }),
        ["dossier-1-gewiste-lijst"] = async f =>
        {
            await TestGegevens.SeedGewisteLijstAsync(f);
            return await DossierAsync(f, 419, daarna: async vm =>
            {
                vm.Stap1!.SelectedRegel = vm.Stap1.Regels.First();
                await vm.Stap1.SaveCoreAsync(reloadAfterSave: true);
                vm.Stap1.SelectedRegel = vm.Stap1.Regels.First();
            });
        },
        ["dossier-1-lang"] = async f => { await TestGegevens.SeedVandaagAsync(f); return await DossierAsync(f, 419, daarna: vm => { vm.Stap1!.SelectedRegel = vm.Stap1.Regels.First(); return Task.CompletedTask; }); },
        ["dossier-1-terug-412"] = f => DossierAsync(f, 412, bekijk: QuadroApp.Service.Verkoop.VerkoopStap.Offerte,
            daarna: vm => { vm.Stap1!.SelectedRegel = vm.Stap1.Regels.FirstOrDefault(); return Task.CompletedTask; }),
        ["dossier-1-aanpassen-412"] = f => DossierAsync(f, 412, bekijk: QuadroApp.Service.Verkoop.VerkoopStap.Offerte,
            daarna: vm => { vm.OfferteAanpassenCommand.Execute(null); vm.Stap1!.SelectedRegel = vm.Stap1.Regels.FirstOrDefault(); return Task.CompletedTask; }),
        ["dossier-3-productie"] = async f => { await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.InProductie); return await DossierAsync(f, 412); },
        ["dossier-3-overslaan"] = async f => { await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.Werkbon); return await OverslaanDialoogAsync(); },
        ["dossier-4-klaar-bon"] = async f => { await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.KlaarOmAfTeHalen); return await DossierAsync(f, 412); },
        ["dossier-4-afrekenen"] = async f => { await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.KlaarOmAfTeHalen); return await DossierAsync(f, 412, daarna: vm => vm.HoofdKnopCommand.ExecuteAsync(null)); },
        ["dossier-5-rest"] = async f => { await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.AfgehaaldEnBetaald); return await DossierAsync(f, 412); },
        ["dossier-5-afgerond"] = async f => { await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.AfgehaaldEnBetaald, afgerond: true); return await DossierAsync(f, 412); },
        ["werkbon-pdf"] = async f =>
        {
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;   // zoals App.axaml.cs
            await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.InProductie);
            await using var db = await f.CreateDbContextAsync();
            var wbId = await db.WerkBonnen.Where(w => w.Offerte.OfferteNummer == 412).Select(w => w.Id).SingleAsync();
            var data = await PdfWerkBonExporter.LeesAsync(f, wbId);
            var pad = new PdfWerkBonExporter().Export(data, metPrijzen: false);
            new PdfWerkBonExporter().Export(data, metPrijzen: true);
            return new TextBlock { Text = pad };
        },
        ["dossier-nieuw"] = async f =>
        {
            var wf = VolledigeWorkflow(f);
            var vm = new QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel(f, new VerkoopOverzichtService(f),
                new QuadroApp.Service.Verkoop.VerkoopDossierService(f, wf), new TestNavigationService(), new GeenOfferteNavigatie(),
                wf, new WerkBonWorkflowService(f, wf), new TestDialogService(), new TestToastService(),
                ontvangsten: MaakOntvangsten(f), services: new OfferteVmProvider(f));
            await vm.ReceiveAsync(0);   // "+ Nieuwe verkoop"
            await vm.InitializeAsync();
            await Task.Delay(300);
            return new VerkoopDossierView { DataContext = vm };
        },
        ["dossier-2-na-bevestigen"] = f => DossierAsync(f, 419, daarna: BevestigMetWerkbonAsync),
        ["dossier-2-na-eerste-planning"] = f => DossierAsync(f, 419, daarna: async vm =>
        {
            await BevestigMetWerkbonAsync(vm);
            var planner = vm.Planner!;
            var dag = planner.Dagen.First(d => d.KanPlannen && d.Datum >= DateTime.Today);
            planner.KiesDagCommand.Execute(dag);
            planner.Regels.First().IsSelected = true;
            await planner.PlanOpDagCommand.ExecuteAsync(null);
            for (var i = 0; i < 50 && !ToontDefinitieveBestelbon(vm); i++)
                await Task.Delay(100);
            if (!ToontDefinitieveBestelbon(vm))
                throw new InvalidOperationException("Na plannen toont het dossier geen definitief nummer.");
        }),
        ["dossier-2-meer-acties"] = f => DossierAsync(f, 419, daarna: BevestigMetWerkbonAsync),
        ["lijsten-bestellen"] = async f =>
        {
            await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.Werkbon);
            var toast = new TestToastService();
            var wf = VolledigeWorkflow(f);
            await using var db = await f.CreateDbContextAsync();
            var wbId = await db.WerkBonnen.Where(w => w.Offerte.OfferteNummer == 412).Select(w => w.Id).SingleAsync();
            var vm = new WerkBonDetailViewModel(f, wf, new GeenOfferteNavigatie(), toast, wbId, MaakOntvangsten(f));
            await vm.LoadAsync();
            return VensterInhoud(new LijstenBestellenDialog { DataContext = vm }, vm, 720);
        },
        ["bestelbon-dialoog"] = async f =>
        {
            await Breng412NaarAsync(f, QuadroApp.Service.Verkoop.VerkoopStap.KlaarOmAfTeHalen);
            await using var db = await f.CreateDbContextAsync();
            var offerteId = await db.Offertes.Where(o => o.OfferteNummer == 412).Select(o => o.Id).SingleAsync();
            var vm = (BestelbonnenViewModel)new OfferteVmProvider(f).GetService(typeof(BestelbonnenViewModel))!;
            await vm.InitializeAsync();
            vm.GeselecteerdeBestelbon = vm.Bestelbonnen.First(b => b.OfferteId == offerteId);
            await Task.Delay(300);
            return VensterInhoud(new BestelbonDialog { DataContext = vm }, vm, 760);
        },
        ["dossier-terug-gekeken"] = async f => { await TestGegevens.SeedVandaagAsync(f); return await DossierAsync(f, 423, bekijk: QuadroApp.Service.Verkoop.VerkoopStap.Offerte); },
        ["dossier-annuleren"] = async f => { await TestGegevens.SeedVandaagAsync(f); return await AnnulerenDialoogAsync(f, 421); },
        ["foutmeldingen"] = async f =>
        {
            await TestGegevens.SeedFoutmeldingenAsync(f);
            var vm = new QuadroApp.ViewModels.Gebruikers.FoutmeldingenViewModel(
                new QuadroApp.Service.Foutlog.FoutLogService(f, new TestAuthService()));
            await vm.LadenCommand.ExecuteAsync(null);
            vm.Geselecteerd = vm.Rijen.First();
            return new FoutmeldingenView { DataContext = vm };
        },
        ["getalveld-leeg"] = async f =>
        {
            // Aantal stuks leegmaken en het veld verlaten: duidelijke tekst i.p.v. InvalidCastException.
            var scherm = await DossierAsync(f, 419, daarna: vm => { vm.Stap1!.SelectedRegel = vm.Stap1.Regels.First(); return Task.CompletedTask; });
            var venster = new Window { Content = scherm, Width = 1440, Height = 900 };
            venster.Show();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(200);
            var velden = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(venster).OfType<NumericUpDown>().ToList();
            velden[0].Focus();
            velden[0].Text = "";
            velden[1].Focus();
            Dispatcher.UIThread.RunJobs();
            return venster;
        },
        ["bestelbon-voorbeeld"] = BestelbonVoorbeeldAsync,
        ["startklaar"] = f => StartklaarAsync(f, uitvoeren: false),
        ["klanten"] = f => KlantenAsync(f, gearchiveerd: false),
        ["klanten-gearchiveerd"] = f => KlantenAsync(f, gearchiveerd: true),
        ["lijsten-gearchiveerd"] = LijstenGearchiveerdAsync,
        ["lijsten-prijs"] = LijstenPrijsAsync,
        ["lijsten-afdrukken"] = LijstenAfdrukkenAsync,
        ["lijsten-pdf-overzicht"] = f => LijstenPdfAsync(f, QuadroApp.Service.LijstenAfdruk.Overzicht),
        ["lijsten-pdf-inventaris"] = f => LijstenPdfAsync(f, QuadroApp.Service.LijstenAfdruk.Inventaris),
        ["lijstdialoog-prijs"] = async f => new LijstDialog(await TestGegevens.SeedLijstMetPrijsAsync(f)),
        ["bulklijsten-prijs"] = BulkLijstenPrijsAsync,
        ["excel-export-lijsten-prijs"] = ExcelExportLijstenPrijsAsync,
        ["lijsten-importvoorbeeld"] = LijstenImportvoorbeeldAsync,
        ["startklaar-klaar"] = f => StartklaarAsync(f, uitvoeren: true),
        ["standaardkaders"] = StandaardkadersAsync,
        ["weeklijst-pdf"] = WeeklijstPdfAsync,
        ["winkelverkopen-na-opslaan"] = WinkelverkopenNaOpslaanAsync,
        ["home"] = f => HomeAsync(f, metVandaag: true),
        ["home-leeg"] = f => HomeAsync(f, metVandaag: false),
        ["home-vol"] = async f => { await TestGegevens.SeedVeelAsync(f, 10); return await HomeAsync(f, metVandaag: false); },
        ["home-druk"] = async f => { await TestGegevens.SeedWaarschuwingenAsync(f); return await HomeAsync(f, metVandaag: true); },
        ["home-druk-open"] = async f => { await TestGegevens.SeedWaarschuwingenAsync(f); return await HomeAsync(f, metVandaag: true, voorraadOpen: true); },
        ["home-klein"] = async f => { await TestGegevens.SeedWaarschuwingenAsync(f); await TestGegevens.SeedVeelAsync(f, 10); return await HomeAsync(f, metVandaag: false); },
    };

    /// <summary>Scenario's met een ander venster dan 1440×900.</summary>
    static readonly Dictionary<string, (int Breedte, int Hoogte)> Formaten = new()
    {
        ["home-klein"] = (1024, 768),
        ["dossier-1-lang"] = (1440, 2000),
        ["dossier-1-gewiste-afwerking"] = (1440, 2000),
        ["dossier-3-productie"] = (1440, 1100),
        ["dossier-4-klaar-bon"] = (1440, 1100),
        ["dossier-4-afrekenen"] = (1440, 1200),
        ["dossier-5-rest"] = (1440, 1100),
        ["dossier-5-afgerond"] = (1440, 1100),
        ["dossier-2-lang"] = (1440, 1500),
        ["planning-pagina"] = (1440, 1300),
        ["planning-pagina-werkbon"] = (1440, 1300),
        ["dossier-2-gepland"] = (1440, 1500),
        ["dossier-1-na-plannen"] = (1440, 1400),
        ["dossier-1-gewiste-lijst"] = (1440, 1400),
        ["dossier-2-delen"] = (1440, 1500),
        ["bestelbon-voorbeeld"] = (860, 620),
        ["dossier-2-maand"] = (1440, 1300),
        ["planning-dagdetail"] = (560, 640),
        ["koppelen"] = (560, 380),
        ["aanmelden-opstart"] = (1040, 720),
        ["lijsten-importvoorbeeld"] = (1040, 760),
        ["lijsten-prijs"] = (1180, 1010),
        ["lijstdialoog-prijs"] = (520, 1080),
        ["bulklijsten-prijs"] = (1120, 1280),
        ["excel-export-lijsten-prijs"] = (1100, 1600),
        ["koppelen-fout"] = (560, 440),
        ["planning-weekdetail"] = (560, 640),
        ["startklaar"] = (820, 680),
        ["startklaar-klaar"] = (820, 680),
    };

    static readonly Dictionary<string, int> BestelbonPdfScenarios = new()
    {
        ["bestelbon-pdf-twee-inlijstingen"] = 2,
        ["bestelbon-pdf-lange-bon"] = 9,
    };

    public static async Task AllesAsync(string uitvoer, HashSet<string> gekozen)
    {
        foreach (var (naam, aantal) in BestelbonPdfScenarios.Where(s => gekozen.Count == 0 || gekozen.Contains(s.Key)))
        {
            var bon = BestelbonAfdrukVoorbeelden.Maak(aantal);
            var resultaat = await new PdfBestelbonExporter().ExportAsync(bon, Path.Combine(uitvoer, naam));
            if (!resultaat.Success)
                throw new InvalidOperationException(resultaat.Message);
            Console.WriteLine(resultaat.BestandPad);
        }

        foreach (var (naam, maak) in Scenarios.Where(s => gekozen.Count == 0 || gekozen.Contains(s.Key)))
        {
            await using var scope = await DbFactoryBuilder.CreateSqliteAsync();
            await TestGegevens.SeedAsync(scope.Factory);
            var scherm = await maak(scope.Factory);
            var pad = Path.Combine(uitvoer, naam + ".png");
            var (b, h) = Formaten.GetValueOrDefault(naam, (1440, 900));
            await RenderAsync(scherm, pad, b, h, naam == "dossier-2-meer-acties" ? "MeerActiesKnop" : null);
            Console.WriteLine(pad);
        }
    }

    /// <summary>Toont het scherm in een venster van 1440×900 (zoals op de Mac) en bewaart een PNG.</summary>
    public static async Task RenderAsync(Control scherm, string pad, int breedte = 1440, int hoogte = 900, string? menuKnop = null)
    {
        // Een eigen venster (bv. het bestelbon-voorbeeld) wordt zelf getoond.
        var venster = scherm as Window ?? new Window { Content = scherm };
        venster.Width = breedte;
        venster.Height = hoogte;
        venster.Show();
        Dispatcher.UIThread.RunJobs();
        if (menuKnop is not null)
        {
            var knop = scherm.FindControl<Button>(menuKnop)
                ?? throw new InvalidOperationException($"Menuknop {menuKnop} niet gevonden.");
            knop.Flyout!.ShowAt(knop);
        }
        await Task.Delay(200);
        Dispatcher.UIThread.RunJobs();
        venster.CaptureRenderedFrame()!.Save(pad);
        venster.Close();
    }

    static OfferteViewModel MaakOfferteVm(IDbContextFactory<AppDbContext> f)
    {
        var toast = new TestToastService();
        var auth = new TestAuthService();
        var pricing = new PricingService(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);
        var bestelbonWf = new BestelbonWorkflowService(f, pricing, auth);
        // Zoals in de app: de workflow kent de bestelbon-service (bon definitief bij het bevestigen).
        var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast, bestelbonWf);
        var vm = new OfferteViewModel(f, new TestNavigationService(), new TestDialogService(), pricing,
            new OfferteWorkflowService(f, wf), new WerkBonWorkflowService(f, wf), wf, bestelbonWf,
            new BestelbonExportService(f, new IBestelbonExporter[] { new PdfBestelbonExporter() }), new TestFilePickerService(),
            new OfferteValidator(f), toast, new KlantValidator(f), new KlantDialogService(),
            new OntvangstService(f, auth, bestelbonWf), new TestPathOpener(), new GeenOfferteNavigatie(), auth);
        return vm;
    }

    /// <summary>US-91 — het dossier vraagt een OfferteViewModel voor stap 1.</summary>
    sealed class OfferteVmProvider(IDbContextFactory<AppDbContext> f) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(OfferteViewModel)) return MaakOfferteVm(f);
            if (serviceType == typeof(BestelbonnenViewModel))   // US-93: stap 4/5
            {
                var auth = new TestAuthService();
                var pricing = new PricingService(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);
                var wf = new BestelbonWorkflowService(f, pricing, auth);
                return new BestelbonnenViewModel(f, wf, new BestelbonExportService(f, new IBestelbonExporter[] { new PdfBestelbonExporter() }),
                    new TestToastService(), new TestNavigationService(), new OntvangstService(f, auth, wf), new TestPathOpener());
            }
            return null;
        }
    }

    static OntvangstService MaakOntvangsten(IDbContextFactory<AppDbContext> f)
    {
        var auth = new TestAuthService();
        var pricing = new PricingService(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);
        return new OntvangstService(f, auth, new BestelbonWorkflowService(f, pricing, auth));
    }

    /// <summary>US-93 — workflow met bestelbon-service (zoals in de app), voor de stappen 3–5.</summary>
    static BestelbonWorkflowService MaakBestelbonWorkflow(IDbContextFactory<AppDbContext> f)
    {
        var auth = new TestAuthService();
        var pricing = new PricingService(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);
        return new BestelbonWorkflowService(f, pricing, auth);
    }

    static QuadroApp.Service.WorkflowService VolledigeWorkflow(IDbContextFactory<AppDbContext> f)
    {
        return new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, new TestToastService(),
            MaakBestelbonWorkflow(f));
    }

    /// <summary>US-93 — verkoop 412 door de echte stappen brengen: plannen, productie, klaar, afhalen, betalen.</summary>
    static async Task Breng412NaarAsync(IDbContextFactory<AppDbContext> f, QuadroApp.Service.Verkoop.VerkoopStap stap, bool afgerond = false)
    {
        var wf = VolledigeWorkflow(f);
        var dossier = new QuadroApp.Service.Verkoop.VerkoopDossierService(f, wf, new TestAuthService());
        int offerteId, wbId; int[] regels;
        await using (var db = await f.CreateDbContextAsync())
        {
            var wb = await db.WerkBonnen.Where(w => w.Offerte.OfferteNummer == 412).Select(w => new { w.Id, w.OfferteId }).SingleAsync();
            offerteId = wb.OfferteId; wbId = wb.Id;
            regels = await db.OfferteRegels.Where(r => r.OfferteId == offerteId).Select(r => r.Id).ToArrayAsync();
        }
        var dag = DateTime.Today.AddDays(1);
        while (dag.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dag = dag.AddDays(1);
        foreach (var id in regels)
            await new WerkBonWorkflowService(f, wf, MaakBestelbonWorkflow(f)).PlanRegelMetDagCapaciteitAsync(wbId, id, dag, 45, 480, "Trouwfoto");
        if (stap < QuadroApp.Service.Verkoop.VerkoopStap.InProductie) return;
        await dossier.StartProductieAsync(offerteId);
        if (stap < QuadroApp.Service.Verkoop.VerkoopStap.KlaarOmAfTeHalen) return;
        await dossier.MeldKlaarAsync(offerteId);
        if (stap < QuadroApp.Service.Verkoop.VerkoopStap.AfgehaaldEnBetaald) return;
        var auth = new TestAuthService();
        var pricing = new PricingService(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);
        var ontv = new OntvangstService(f, auth, new BestelbonWorkflowService(f, pricing, auth));
        var stand = await ontv.GetAfrekenStandAsync(wbId);
        var bedrag = afgerond ? stand!.Stand.Rest : 20m;
        await ontv.AfrekenenBijAfhalingAsync(wbId, bedrag, DateTime.Today, Betaalwijze.Cash);
        if (afgerond) await dossier.MaakMomentopnameAsync(offerteId);
    }

    static async Task<Control> OffertelijstAsync(IDbContextFactory<AppDbContext> f, VerkoopFase? fase = null)
    {
        var vm = new OffertesLijstViewModel(f, new GeenOfferteNavigatie(), new TestDialogService(),
            new TestNavigationService(), new TestToastService(),
            new OfferteArchiefService(f, new TestAuthService(), NullLogger<OfferteArchiefService>.Instance), new VerkoopOverzichtService(f));
        await vm.LoadAsync();
        vm.GeselecteerdeFasefilter = vm.Fasefilters.Single(optie => optie.Fase == fase);
        return new OffertesLijstView { DataContext = vm };
    }

    /// <summary>Plant elke inlijsting van de werkbon op een werkdag over enkele dagen (stap 2).</summary>
    static async Task PlanAllesAsync(QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel vm)
    {
        var p = vm.Planner!;
        var dag = p.Dagen.First(d => d.KanPlannen && d.Datum > DateTime.Today.AddDays(4));
        p.KiesDagCommand.Execute(dag);
        foreach (var r in p.Regels) r.IsSelected = true;
        await p.PlanOpDagCommand.ExecuteAsync(null);
        await Task.Delay(800);
    }

    static async Task BevestigMetWerkbonAsync(QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel vm)
    {
        await vm.HoofdKnopCommand.ExecuteAsync(null);
        for (var i = 0; i < 50 && vm.Planner is null; i++)
            await Task.Delay(100);
    }

    static bool ToontDefinitieveBestelbon(QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel vm) =>
        vm.Chips.Any(c => c.Bestaat && c.Tekst.StartsWith("Bestelbon ", StringComparison.Ordinal)
            && c.Tekst != "Bestelbon voorlopig");

    /// <summary>US-90 — het verkoopdossier op de huidige stap (of een vorige, terug gekeken).</summary>
    static async Task<Control> DossierAsync(IDbContextFactory<AppDbContext> f, int offerteNummer,
        QuadroApp.Service.Verkoop.VerkoopStap? bekijk = null, Func<QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel, Task>? daarna = null)
    {
        var toast = new TestToastService();
        var wf = VolledigeWorkflow(f);
        await using var db = await f.CreateDbContextAsync();
        var id = await db.Offertes.Where(o => o.OfferteNummer == offerteNummer).Select(o => o.Id).SingleAsync();
        var vm = new QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel(f, new VerkoopOverzichtService(f),
            new QuadroApp.Service.Verkoop.VerkoopDossierService(f, wf), new TestNavigationService(), new GeenOfferteNavigatie(),
            wf, new WerkBonWorkflowService(f, wf, MaakBestelbonWorkflow(f)), new TestDialogService(), toast,
            ontvangsten: MaakOntvangsten(f), services: new OfferteVmProvider(f));
        await vm.ReceiveAsync(id);
        await vm.InitializeAsync();
        if (bekijk is { } stap)
            await vm.BekijkStapCommand.ExecuteAsync(vm.Stappen.First(s => s.Stap == stap));
        if (daarna is not null) await daarna(vm);
        await Task.Delay(300);
        return new VerkoopDossierView { DataContext = vm };
    }

    /// <summary>US-95 — inhoud van een venster los renderen (zoals de dialogen).</summary>
    static Control VensterInhoud(Window venster, object vm, double breedte)
    {
        var inhoud = (Control)venster.Content!;
        venster.Content = null;
        foreach (var stijl in venster.Styles.ToList()) { venster.Styles.Remove(stijl); inhoud.Styles.Add(stijl); }
        inhoud.DataContext = vm;
        return new Border { Width = breedte, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, Child = inhoud };
    }

    /// <summary>US-93 — "⤼ Stap overslaan" (dialoog los gerenderd).</summary>
    static Task<Control> OverslaanDialoogAsync()
    {
        var vm = new QuadroApp.ViewModels.Verkoop.StapOverslaanDialogViewModel(QuadroApp.Service.Verkoop.VerkoopStap.Werkbon);
        var dialog = new StapOverslaanDialog { DataContext = vm };
        var inhoud = (Control)dialog.Content!;
        dialog.Content = null;
        inhoud.DataContext = vm;
        return Task.FromResult<Control>(new Border
        {
            Background = Avalonia.Media.Brushes.Gray, Padding = new Avalonia.Thickness(200, 80),
            Child = new Border { Width = 560, Background = Avalonia.Media.Brushes.White, Child = inhoud, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top }
        });
    }

    /// <summary>US-90 — menu ⋯ "Verkoop annuleren…" (dialoog los gerenderd).</summary>
    static async Task<Control> AnnulerenDialoogAsync(IDbContextFactory<AppDbContext> f, int offerteNummer)
    {
        await using var db = await f.CreateDbContextAsync();
        var id = await db.Offertes.Where(o => o.OfferteNummer == offerteNummer).Select(o => o.Id).SingleAsync();
        var toast = new TestToastService();
        var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast);
        var ontvangen = await new QuadroApp.Service.Verkoop.VerkoopDossierService(f, wf).OntvangenBedragAsync(id);
        var vm = new QuadroApp.ViewModels.Verkoop.AnnuleerVerkoopDialogViewModel(offerteNummer, ontvangen, "2026-20") { Reden = "Klant ziet af" };
        var dialog = new AnnuleerVerkoopDialog { DataContext = vm };
        var inhoud = (Control)dialog.Content!;
        dialog.Content = null;
        inhoud.DataContext = vm;
        return new Border
        {
            Background = Avalonia.Media.Brushes.Gray, Padding = new Avalonia.Thickness(200, 80),
            Child = new Border { Width = 600, Background = Avalonia.Media.Brushes.White, Child = inhoud, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top }
        };
    }

    /// <summary>US-92 — Planning als pagina (zijbalk).</summary>
    static async Task<Control> PlanningPaginaAsync(IDbContextFactory<AppDbContext> f)
    {
        var toast = new TestToastService();
        var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast);
        var vm = new PlanningPaginaViewModel(f, new WerkBonWorkflowService(f, wf), toast, wf, new TestNavigationService());
        await vm.InitializeAsync();
        return new QuadroApp.Views.Planning.PlanningPaginaView { DataContext = vm };
    }

    /// <summary>Eerste start op een nieuwe laptop: koppelscherm (verbinding wordt hier niet echt gemaakt).</summary>
    static Window KoppelVenster(bool fout)
    {
        var map = Path.Combine(Path.GetTempPath(), "QuadroKoppelRender");
        var vm = new KoppelViewModel(
            "Host=quadro-db.fr-par.scw.cloud;Port=5432;Database=quadrodb;Username=quadro;Password=__SECRET__", map,
            (_, _) => fout
                ? throw new Npgsql.PostgresException("password authentication failed", "FATAL", "FATAL", "28P01")
                : Task.CompletedTask);
        return new QuadroApp.Views.KoppelWindow { DataContext = vm };
    }

    /// <summary>Planning: knoppen "Dagdetail" / "Weekdetail" openen een venster. Werkbon 412 wordt op een dag gepland die gekozen is.</summary>
    static async Task<Control> PlanningDetailVensterAsync(IDbContextFactory<AppDbContext> f, bool week)
    {
        var toast = new TestToastService();
        var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast);
        await using var db = await f.CreateDbContextAsync();
        var wbId = await db.WerkBonnen.Where(w => w.Offerte.OfferteNummer == 412).Select(w => w.Id).SingleAsync();
        var vm = new PlanningPaginaViewModel(f, new WerkBonWorkflowService(f, wf), toast, wf, new TestNavigationService()) { WerkBonId = wbId };
        await vm.InitializeAsync();
        var p = vm.Planner;
        var dag = p.Dagen.First(d => d.KanPlannen && d.Datum > DateTime.Today.AddDays(4));
        p.KiesDagCommand.Execute(dag);
        p.Regels.First().IsSelected = true;
        await p.PlanOpDagCommand.ExecuteAsync(null);
        await Task.Delay(800);

        Control inhoud = week
            ? new QuadroApp.Views.Planning.PlanningWeekDetail()
            : new StackPanel { Spacing = 16, Children = { new QuadroApp.Views.Planning.PlanningDagDetails(), new QuadroApp.Views.Planning.PlanningBlokkeren() } };
        return new QuadroApp.Views.Planning.PlanningDetailVenster(week ? "Weekdetail" : "Dagdetail", inhoud, p.Kalender);
    }

    /// <summary>"Bestelbon bekijken": het voorbeeldvenster; de PDF opent pas met de knop «PDF openen».</summary>
    static async Task<Control> BestelbonVoorbeeldAsync(IDbContextFactory<AppDbContext> f)
    {
        await TestGegevens.SeedVandaagAsync(f);
        var toast = new TestToastService();
        var auth = new TestAuthService();
        var pricing = new PricingService(f, new PricingSettingsProvider(f), new PricingEngine(), NullLogger<PricingService>.Instance);
        var workflow = new BestelbonWorkflowService(f, pricing, auth);
        await using var db = await f.CreateDbContextAsync();
        var id = await db.Bestelbonnen.Where(b => b.BestelbonNummer == "2026-23").Select(b => b.Id).SingleAsync();
        var bon = (await workflow.GetBestelbonAsync(id))!;
        var vm = new BestelbonPreviewViewModel(bon.Id, bon, workflow,
            new BestelbonExportService(f, new IBestelbonExporter[] { new PdfBestelbonExporter() }),
            new TestFilePickerService(), toast);
        await vm.InitializeAsync();
        return new BestelbonPreviewWindow { DataContext = vm };
    }

    /// <summary>Standaardkaders: prijs incl. btw in de lijst en in het invoerveld (feedback 12/11).</summary>
    static async Task<Control> StandaardkadersAsync(IDbContextFactory<AppDbContext> f)
    {
        var vm = new KantKlaarKaderenViewModel(f, new TestNavigationService(), new TestDialogService(), new TestToastService());
        await vm.InitializeAsync();
        vm.NieuwCommand.Execute(null);
        vm.GeselecteerdeKader!.Naam = "Quadrum";
        vm.GeselecteerdeKader.Beschrijving = "Hout naturel 30×40";
        vm.GeselecteerdeKader.PrijsPerStukIncl = 29.95m;
        await vm.SaveCommand.ExecuteAsync(null);
        vm.GeselecteerdeKader = vm.GefilterdeKaders.First(k => k.Naam == "C2");
        return new KantKlaarKaderenView { DataContext = vm };
    }

    /// <summary>Winkelverkopen: na "Opslaan" staat de verkoop meteen in de lijst, zonder "Ververs".
    /// De periodefilter staat leeg, zodat de lege datumkiezers "dag/maand/jaar" tonen.</summary>
    static async Task<Control> WinkelverkopenNaOpslaanAsync(IDbContextFactory<AppDbContext> f)
    {
        var vm = new WinkelVerkopenViewModel(f, new TestNavigationService(), new TestDialogService(), new TestToastService(), new TestAuthService());
        await vm.InitializeAsync();
        vm.NieuwCommand.Execute(null);
        vm.GeselecteerdeVerkoop!.Omschrijving = "Wenskaart Quadro";
        vm.GeselecteerdeVerkoop.Aantal = 2;
        vm.GeselecteerdeVerkoop.PrijsPerStukIncl = 3.50m;
        await vm.SaveCommand.ExecuteAsync(null);
        vm.NieuwCommand.Execute(null);
        vm.FilterVanaf = null;   // lege datumkiezers: "dag / maand / jaar"
        vm.FilterTot = null;
        return new WinkelVerkopenView { DataContext = vm };
    }

    /// <summary>Weeklijst als PDF (week 46/2026): een klant zonder achternaam en twee klanten met
    /// dezelfde achternaam (feedback 12/11). Het pad van de PDF staat in de afbeelding.</summary>
    static async Task<Control> WeeklijstPdfAsync(IDbContextFactory<AppDbContext> f)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var maandag = new DateTime(2026, 11, 9);
        await using (var db = await f.CreateDbContextAsync())
        {
            var nr = 900;
            void Taak(Klant klant, string titel, decimal b, decimal h)
            {
                var regel = new OfferteRegel { Titel = titel, AantalStuks = 1, BreedteCm = b, HoogteCm = h };
                var offerte = new Offerte { OfferteNummer = nr++, Datum = maandag, Status = OfferteStatus.Goedgekeurd, Klant = klant, Regels = { regel } };
                var bon = new WerkBon { Offerte = offerte, Status = WerkBonStatus.Gepland };
                db.WerkTaken.Add(new WerkTaak { WerkBon = bon, OfferteRegel = regel, Omschrijving = titel, DuurMinuten = 60,
                    GeplandVan = maandag.AddDays(3).AddHours(10), GeplandTot = maandag.AddDays(3).AddHours(11) });
            }
            Taak(new Klant { Voornaam = "Voetbalploeg KFC", Achternaam = "" }, "Foto voetbalploeg", 30, 40);
            Taak(new Klant { Voornaam = "Jan", Achternaam = "Peeters" }, "Litho Magritte", 40, 50);
            Taak(new Klant { Voornaam = "An", Achternaam = "Peeters" }, "Aquarel in clipskader", 50, 40);
            await db.SaveChangesAsync();
        }
        var vm = new WeekWerkLijstViewModel(f, new QuadroApp.Service.WorkflowService(
            f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, new TestToastService()));
        await vm.InitializeAsync(2026, 46);
        var pad = new PdfWeekLijstExporter().Export(2026, 46, vm.Blocks.ToList());
        return new TextBlock { Text = Path.GetFullPath(pad) };
    }

    /// <summary>Instellingen → Startklaar maken: vóór (aantallen, STARTKLAAR ingetypt) en na het wissen.</summary>
    static async Task<Control> StartklaarAsync(IDbContextFactory<AppDbContext> f, bool uitvoeren)
    {
        await TestGegevens.SeedVandaagAsync(f);
        var vm = new QuadroApp.ViewModels.Gebruikers.StartklaarViewModel(
            new StartklaarService(f, new TestAuthService()), new TestToastService());
        await vm.LadenAsync();
        vm.Bevestiging = "STARTKLAAR";
        if (uitvoeren) await vm.UitvoerenCommand.ExecuteAsync(null);
        return new StartklaarWindow { DataContext = vm };
    }

    /// <summary>Klanten: gewone lijst of "Toon gearchiveerde" met Terugzetten / Definitief verwijderen (19/11/2026).</summary>
    static async Task<Control> KlantenAsync(IDbContextFactory<AppDbContext> f, bool gearchiveerd)
    {
        await using (var db = await f.CreateDbContextAsync())
        {
            db.Klanten.Add(new Klant { Voornaam = "Oude", Achternaam = "Klant", Gemeente = "Leuven", IsGearchiveerd = true, GearchiveerdOp = DateTime.UtcNow });
            db.Klanten.Add(new Klant { Voornaam = "Verhuisd", Achternaam = "Peeters", Gemeente = "Diest", IsGearchiveerd = true, GearchiveerdOp = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var toast = new TestToastService();
        var vm = new KlantenViewModel(f, new TestNavigationService(), new KlantValidator(f), new TestDialogService(), new KlantDialogService(),
            new QuadroApp.Service.Import.KlantImportDefinition(new QuadroApp.Service.Import.ImportService(f, new QuadroApp.Service.Import.ClosedXmlExcelParser(), NullLogger<QuadroApp.Service.Import.ImportService>.Instance),
                new QuadroApp.Service.Import.KlantExcelMap(), new QuadroApp.Service.Import.KlantImportValidator(), new QuadroApp.Service.Import.KlantImportCommitter()),
            toast, new TestAuthService());
        await vm.InitializeAsync();
        if (gearchiveerd)
        {
            vm.ToonGearchiveerd = true;
            for (var i = 0; i < 50 && vm.FilteredKlanten.Count == 0; i++) await Task.Delay(50);
            vm.SelectedKlant = vm.FilteredKlanten.FirstOrDefault();
        }
        return new KlantenView { DataContext = vm };
    }

    static async Task<Control> LijstenImportvoorbeeldAsync(IDbContextFactory<AppDbContext> f)
    {
        await TestGegevens.SeedLijstenImportvoorbeeldAsync(f);
        var pad = TestGegevens.MaakLijstenImportbestand();
        try
        {
            var service = new ImportService(f, new ClosedXmlExcelParser(), NullLogger<ImportService>.Instance);
            var definitie = new TypeLijstImportDefinition(service, new TypeLijstExcelMap(),
                new TypeLijstImportValidator(), new TypeLijstImportCommitter());
            var vm = new ImportPreviewViewModel(definitie, new TestFilePickerService(),
                new TestToastService(), NullLogger<ImportPreviewViewModel>.Instance, _ => { })
            {
                SelectedFilePath = pad
            };
            await vm.DryRunCommand.ExecuteAsync(null);
            vm.SelectedRow = vm.Rows.Single(rij => rij.RowNumber == 2);
            return new ImportPreviewView { DataContext = vm };
        }
        finally
        {
            File.Delete(pad);
        }
    }

    /// <summary>Lijsten met "Toon gearchiveerde" aan (19/11/2026).</summary>
    static async Task<Control> LijstenGearchiveerdAsync(IDbContextFactory<AppDbContext> f)
    {
        await using (var db = await f.CreateDbContextAsync())
        {
            var lev = new Leverancier { Naam = "ICO" };
            db.TypeLijsten.Add(new TypeLijst { Artikelnummer = "0303/132", Levcode = "ICO-132", Leverancier = lev, BreedteCm = 30, Soort = "HOU", IsGearchiveerd = true });
            db.TypeLijsten.Add(new TypeLijst { Artikelnummer = "406/9N", Levcode = "ICO-9N", Leverancier = lev, BreedteCm = 20, Soort = "ALU", IsGearchiveerd = true });
            db.TypeLijsten.Add(new TypeLijst { Artikelnummer = "112005/8E", Levcode = "ICO-8E", Leverancier = lev, BreedteCm = 25, Soort = "HOU" });
            await db.SaveChangesAsync();
        }
        var vm = MaakLijstenVm(f);
        await vm.InitializeAsync();
        vm.ToonGearchiveerd = true;
        for (var i = 0; i < 50 && vm.PagedLijsten.Count == 0; i++) await Task.Delay(50);
        vm.GeselecteerdeLijst = vm.PagedLijsten.FirstOrDefault();
        return new LijstenView { DataContext = vm };
    }

    /// <summary>Klantgesprek 10/12/2026: lijsten van één leverancier afdrukken (overzicht of inventaris).</summary>
    static async Task SeedLijstenVoorAfdrukAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var eur = new Leverancier { Naam = "EUR" };
        var cam = new Leverancier { Naam = "CAM" };
        db.TypeLijsten.AddRange(
            new TypeLijst { Artikelnummer = "426/3H", Levcode = "426", Leverancier = eur, BreedteCm = 1.4m, Soort = "HOU", PrijsPerMeter = 8.40m, VoorraadMeter = 11.1m, MinimumVoorraad = 5m, Opmerking = "WORTELHOUT BRUIN" },
            new TypeLijst { Artikelnummer = "369/2L", Levcode = "369", Leverancier = eur, BreedteCm = 3.8m, Soort = "HOU", PrijsPerMeter = 0m, VoorraadMeter = 0.1m, Opmerking = "rood met goud" },
            new TypeLijst { Artikelnummer = "512/7A", Levcode = "512", Leverancier = eur, BreedteCm = 2.5m, Soort = "ALU", PrijsPerMeter = 6.95m, VoorraadMeter = 24m, MinimumVoorraad = 10m, Opmerking = "zilver mat" },
            new TypeLijst { Artikelnummer = "KI-01-0270", Levcode = "KI-01-0270", Leverancier = cam, BreedteCm = 2m, Soort = "HOU", PrijsPerMeter = 7.10m, VoorraadMeter = 3.4m, Opmerking = "LICHTBRUIN MET GOUD AFHELLEND" });
        await db.SaveChangesAsync();
    }

    static async Task<Control> LijstenAfdrukkenAsync(IDbContextFactory<AppDbContext> f)
    {
        await SeedLijstenVoorAfdrukAsync(f);
        var vm = MaakLijstenVm(f);
        await vm.InitializeAsync();
        vm.Zoekterm = "EUR";
        return new LijstenView { DataContext = vm };
    }

    static async Task<Control> LijstenPdfAsync(IDbContextFactory<AppDbContext> f, QuadroApp.Service.LijstenAfdruk soort)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await SeedLijstenVoorAfdrukAsync(f);
        var vm = MaakLijstenVm(f);
        await vm.InitializeAsync();
        vm.Zoekterm = "EUR";
        var pad = new QuadroApp.Service.PdfLijstenExporter().Export(vm.FilteredLijsten.ToList(), soort,
            LijstenViewModel.AfdrukFilterTekst(vm.Zoekterm, false), Path.Combine(Path.GetTempPath(), "quadro-lijsten-pdf"));
        return new TextBlock { Text = Path.GetFullPath(pad) };
    }

    static LijstenViewModel MaakLijstenVm(IDbContextFactory<AppDbContext> f) =>
        new(f, new TestNavigationService(), new TestDialogService(), new LijstDialogService(),
            new QuadroApp.Service.Import.TypeLijstImportDefinition(new QuadroApp.Service.Import.ImportService(f, new QuadroApp.Service.Import.ClosedXmlExcelParser(), NullLogger<QuadroApp.Service.Import.ImportService>.Instance),
                new QuadroApp.Service.Import.TypeLijstExcelMap(), new QuadroApp.Service.Import.TypeLijstImportValidator(), new QuadroApp.Service.Import.TypeLijstImportCommitter()),
            new TypeLijstValidator(f), new TestToastService(), new TestAuthService());

    static async Task<Control> LijstenPrijsAsync(IDbContextFactory<AppDbContext> f)
    {
        var lijst = await TestGegevens.SeedLijstMetPrijsAsync(f);
        var vm = MaakLijstenVm(f);
        await vm.InitializeAsync();
        vm.GeselecteerdeLijst = vm.PagedLijsten.Single(l => l.Id == lijst.Id);
        return new LijstenView { DataContext = vm };
    }

    static async Task<Control> BulkLijstenPrijsAsync(IDbContextFactory<AppDbContext> f)
    {
        var lijst = await TestGegevens.SeedLijstMetPrijsAsync(f);
        var vm = new BulkLijstenViewModel(f, new TypeLijstValidator(f), new TestToastService(), new TestAuthService());
        await vm.InitializeAsync();
        vm.UpdateSelectedLijsten(vm.FilteredLijsten.Where(l => l.Id == lijst.Id));
        vm.BijwerkPrijsPerMeter = true;
        vm.NieuwePrijsPerMeter = 7.25m;
        return new BulkLijstenWindow { DataContext = vm };
    }

    static async Task<Control> ExcelExportLijstenPrijsAsync(IDbContextFactory<AppDbContext> f)
    {
        await TestGegevens.SeedLijstMetPrijsAsync(f);
        var instellingen = new TestAppSettingsProvider
        {
            LastExportDataset = ExcelExportDataset.Lijsten,
            LastExportFolder = Path.GetTempPath()
        };
        var vm = new ExportCenterViewModel(new TestNavigationService(), new CentralExcelExportService(f),
            new TestFilePickerService(), new TestPathOpener(), instellingen, new TestToastService());
        await vm.InitializeAsync();
        return new ExportCenterView { DataContext = vm };
    }

    static async Task<Control> HomeAsync(IDbContextFactory<AppDbContext> f, bool metVandaag, bool voorraadOpen = false)
    {
        if (metVandaag) await TestGegevens.SeedVandaagAsync(f);
        var toast = new TestToastService();
        var wf = new QuadroApp.Service.WorkflowService(f, NullLogger<QuadroApp.Service.WorkflowService>.Instance, toast);
        var vm = new HomeViewModel(new TestNavigationService(), f, new WerkBonWorkflowService(f, wf), toast, wf,
            new GeenServices(), new VerkoopOverzichtService(f), new GeenOfferteNavigatie());
        await vm.InitializeAsync();
        vm.IsVoorraadOpen = voorraadOpen;
        return new HomeView { DataContext = vm };
    }

    sealed class GeenServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    sealed class GeenOfferteNavigatie : IOfferteNavigationService
    {
        public Task OpenOfferteAsync(int offerteId) => Task.CompletedTask;
        public Task NewOfferteAsync() => Task.CompletedTask;
    }
}

/// <summary>Vaste testgegevens: offerte 419 (concept), 418 (verzonden), 412 (bevestigd, werkbon gepland),
/// 398 (afgehaald en betaald).</summary>
static partial class TestGegevens
{
    public static async Task<TypeLijst> SeedLijstMetPrijsAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var lijst = new TypeLijst
        {
            Artikelnummer = "DEMO-PRIJS-01",
            Levcode = "PRIJS-01",
            Leverancier = new Leverancier { Naam = "DEM" },
            Soort = "HOU",
            BreedteCm = 2.5m,
            PrijsPerMeter = 6.50m,
            InventarisKost = 5.20m,
            VoorraadMeter = 12m,
            MinimumVoorraad = 3m
        };
        db.TypeLijsten.Add(lijst);
        await db.SaveChangesAsync();
        return lijst;
    }

    /// <summary>Offerte 419 met een lijst die nadien gewist is.</summary>
    public static async Task SeedGewisteLijstAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var regel = await db.OfferteRegels.Include(r => r.Offerte).Include(r => r.KantKlaarKader)
            .SingleAsync(r => r.Offerte!.OfferteNummer == 419);
        regel.KantKlaarKader = null;
        regel.KantKlaarKaderId = null;
        regel.TypeLijst = new TypeLijst { Artikelnummer = "DEMO-01", Levcode = "DEMO-01", Soort = "HOU", BreedteCm = 2m, PrijsPerMeter = 10m, WinstFactor = 2m, IsGearchiveerd = true };
        await db.SaveChangesAsync();
    }

    /// <summary>Offerte 419 met een diepte kern (€ 20 excl.) die nadien gewist is.</summary>
    public static async Task SeedGewisteAfwerkingAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var regel = await db.OfferteRegels.Include(r => r.Offerte).SingleAsync(r => r.Offerte!.OfferteNummer == 419);
        regel.KantKlaarKader = null;
        regel.KantKlaarKaderId = null;
        regel.TypeLijst = new TypeLijst { Artikelnummer = "DEMO-01", Levcode = "DEMO-01", Soort = "HOU", BreedteCm = 2m, PrijsPerMeter = 10m, WinstFactor = 2m };
        var variant = new AfwerkingsVariant { Beschrijving = "Zwart", IsStandaard = true, IsActief = true, IsGearchiveerd = true };
        regel.DiepteKern = new AfwerkingsOptie
        {
            AfwerkingsGroep = await db.AfwerkingsGroepen.SingleAsync(g => g.Code == 'D'),
            Naam = "Diepte kern 10 mm", Volgnummer = '1', VasteKost = 20m, IsGearchiveerd = true, Varianten = { variant }
        };
        await db.SaveChangesAsync();
        regel.DiepteKernVariant = variant;
        await db.SaveChangesAsync();
    }

    public static async Task SeedLijstenImportvoorbeeldAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        db.TypeLijsten.Add(new TypeLijst
        {
            Artikelnummer = "DEMO-HOU-01",
            Levcode = "HOU-01",
            Soort = "HOU",
            BreedteCm = 2.5m,
            VoorraadMeter = 9m,
            PrijsPerMeter = 3.20m
        });
        await db.SaveChangesAsync();
    }

    public static string MaakLijstenImportbestand()
    {
        var pad = Path.Combine(Path.GetTempPath(), $"lijsten-voorbeeld-{Guid.NewGuid():N}.xlsx");
        using var werkmap = new XLWorkbook();
        var blad = werkmap.AddWorksheet("Lijsten");
        blad.Cell("A1").Value = "Code";
        blad.Cell("B1").Value = "Leverancier";
        blad.Cell("C1").Value = "Type";
        blad.Cell("D1").Value = "Breedte";
        blad.Cell("E1").Value = "Stock";
        blad.Cell("F1").Value = "Inventariskost";

        blad.Cell("A2").Value = "DEMO-HOU-01";
        blad.Cell("B2").Value = "DEM";
        blad.Cell("C2").Value = "HOU";
        blad.Cell("D2").Value = 2.5;
        blad.Cell("E2").Value = 12.5;
        blad.Cell("F2").Value = 4.65;

        blad.Cell("A3").Value = "DEMO-02";
        werkmap.SaveAs(pad);
        return pad;
    }

    public static async Task SeedAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        foreach (var (c, n) in new[] { ('G', "Glas"), ('P', "Passe-partout"), ('D', "Diepte"), ('O', "Opkleven"), ('R', "Rug") })
            db.AfwerkingsGroepen.Add(new AfwerkingsGroep { Code = c, Naam = n });

        var klant = new Klant { Voornaam = "Test", Achternaam = "Quadro", Gemeente = "Aarschot", Email = "test@quadro.test" };
        var kader = new KantKlaarKader { Naam = "C2", Beschrijving = "Alu zwart 50×70", PrijsPerStukExcl = 37.19m };

        OfferteRegel Regel() => new()
        {
            AantalStuks = 1, BreedteCm = 50, HoogteCm = 70, Titel = "Trouwfoto", KantKlaarKader = kader,
            TotaalExcl = 37.19m, SubtotaalExBtw = 37.19m, BtwBedrag = 7.81m, TotaalInclBtw = 45m
        };
        Offerte Offerte(int nr, OfferteStatus status) => new()
        {
            OfferteNummer = nr, Datum = new DateTime(2026, 10, 19), Klant = klant, Status = status,
            SubtotaalExBtw = 37.19m, BtwBedrag = 7.81m, TotaalInclBtw = 45m, Regels = { Regel() }
        };

        var concept = Offerte(419, OfferteStatus.Concept);
        var verzonden = Offerte(418, OfferteStatus.Verzonden);
        var bevestigd = Offerte(412, OfferteStatus.Goedgekeurd);
        bevestigd.WerkBon = new WerkBon { Status = WerkBonStatus.Gepland, TotaalPrijsIncl = 45m };
        var afgerond = Offerte(398, OfferteStatus.Betaald);
        afgerond.WerkBon = new WerkBon { Status = WerkBonStatus.Afgehaald, TotaalPrijsIncl = 45m };
        db.Offertes.AddRange(concept, verzonden, bevestigd, afgerond);
        await db.SaveChangesAsync();

        db.Bestelbonnen.Add(new Bestelbon
        {
            OfferteId = afgerond.Id, WerkBonId = afgerond.WerkBon!.Id, Jaar = 2026, VolgNr = 19, BestelbonNummer = "2026-19",
            KlantNaam = "Test Quadro", TotaalInclBtw = 45m, Status = BestelbonStatus.Betaald
        });
        await db.SaveChangesAsync();
    }
}

/// <summary>Extra voor het beginscherm (US-86): verkopen met afhaaldatum vandaag en afgehaalde
/// bonnen met een rest.</summary>
static partial class TestGegevens
{
    /// <summary>Open voorraadwaarschuwingen zoals VoorraadAlertService ze maakt (lijsten en leveringen).</summary>
    public static async Task SeedWaarschuwingenAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var nu = DateTime.UtcNow;
        VoorraadAlert A(VoorraadAlertType t, string bericht, int minutenGeleden) =>
            new() { AlertType = t, Bericht = bericht, AangemaaktOp = nu.AddMinutes(-minutenGeleden) };
        db.VoorraadAlerts.AddRange(
            A(VoorraadAlertType.BelowMinimum, "Voorraad onder minimum voor L-2045 (1,8 m beschikbaar).", 5),
            A(VoorraadAlertType.LowStock, "Voorraad bijna op voor L-1180 (4,5 m beschikbaar).", 10),
            A(VoorraadAlertType.LowStock, "Voorraad bijna op voor ALU-50Z (6 m beschikbaar).", 15),
            A(VoorraadAlertType.OpenShortage, "Open tekort voor werktaak 87 (L-2045).", 20),
            A(VoorraadAlertType.OrderOverdue, "Bestelling B-2026-031 voor leverancier Nielsen is over tijd.", 25),
            A(VoorraadAlertType.PartialReceiptPending, "Bestelling B-2026-029 is deels ontvangen en nog niet afgerond.", 30),
            A(VoorraadAlertType.OrderOverdue, "Bestelling B-2026-027 voor leverancier Larson-Juhl is over tijd.", 35));
        await db.SaveChangesAsync();
    }

    /// <summary>Drukke dag: <paramref name="aantal"/> verkopen vandaag af te halen en evenveel afgehaald met een rest.</summary>
    public static async Task SeedVeelAsync(IDbContextFactory<AppDbContext> f, int aantal)
    {
        await using var db = await f.CreateDbContextAsync();
        var vandaag = DateTime.Today;
        string[] voornamen = { "Marleen", "Luc", "Sofie", "Jan", "Els", "Tom", "An", "Pieter", "Lien", "Koen" };
        string[] namen = { "Peeters", "Janssens", "Claes", "Wouters", "Maes", "Jacobs", "Mertens", "Willems", "Goossens", "Aerts" };
        var lijst = new List<Offerte>();
        for (var i = 0; i < aantal; i++)
        {
            var totaal = 60m + i * 23.5m;
            lijst.Add(new Offerte
            {
                OfferteNummer = 430 + i, Datum = vandaag.AddDays(-14), Status = OfferteStatus.Afgewerkt,
                Klant = new Klant { Voornaam = voornamen[i % 10], Achternaam = namen[i % 10] },
                TotaalInclBtw = totaal, VoorschotBedrag = i % 3 == 0 ? 0m : 40m, AfhaalDatum = vandaag,
                WerkBon = new WerkBon { Status = WerkBonStatus.Afgewerkt, TotaalPrijsIncl = totaal, AfhaalDatum = vandaag }
            });
            lijst.Add(new Offerte
            {
                OfferteNummer = 380 + i, Datum = vandaag.AddDays(-40), Status = OfferteStatus.Besteld,
                Klant = new Klant { Voornaam = voornamen[(i + 3) % 10], Achternaam = namen[(i + 5) % 10] },
                TotaalInclBtw = totaal + 40m, VoorschotBedrag = 40m, AfhaalDatum = vandaag.AddDays(-2 - i),
                WerkBon = new WerkBon { Status = WerkBonStatus.Afgehaald, TotaalPrijsIncl = totaal + 40m, AfhaalDatum = vandaag.AddDays(-2 - i) }
            });
        }
        db.Offertes.AddRange(lijst);
        await db.SaveChangesAsync();
    }

    public static async Task SeedAfgeslotenVerkopenAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var afgerond = await db.Offertes.SingleAsync(o => o.OfferteNummer == 405);
        afgerond.Status = OfferteStatus.Betaald;
        var bon = await db.Bestelbonnen.SingleAsync(b => b.OfferteId == afgerond.Id);
        bon.Status = BestelbonStatus.Betaald;

        db.Offertes.Add(new Offerte
        {
            OfferteNummer = 425,
            Datum = DateTime.Today.AddDays(-4),
            Klant = new Klant { Voornaam = "Rita", Achternaam = "Dubois" },
            Status = OfferteStatus.Geannuleerd
        });
        await db.SaveChangesAsync();
    }

    public static async Task SeedVandaagAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var vandaag = DateTime.Today;
        Klant K(string v, string a) => new() { Voornaam = v, Achternaam = a, Gemeente = "Aarschot" };
        Offerte O(int nr, Klant k, OfferteStatus st, decimal totaal, decimal voorschot, WerkBonStatus wb, DateTime? afhaal) => new()
        {
            OfferteNummer = nr, Datum = vandaag.AddDays(-14), Klant = k, Status = st,
            TotaalInclBtw = totaal, VoorschotBedrag = voorschot, AfhaalDatum = afhaal,
            WerkBon = new WerkBon { Status = wb, TotaalPrijsIncl = totaal, AfhaalDatum = afhaal }
        };

        // Vandaag af te halen: klaar (met voorschot), klaar zonder voorschot, en al afgehaald met rest.
        var peeters = O(421, K("Marleen", "Peeters"), OfferteStatus.Afgewerkt, 186.50m, 50m, WerkBonStatus.Afgewerkt, vandaag);
        var janssens = O(422, K("Luc", "Janssens"), OfferteStatus.Afgewerkt, 64.00m, 0m, WerkBonStatus.Afgewerkt, vandaag.AddHours(15));
        var claes = O(423, K("Sofie", "Claes"), OfferteStatus.Besteld, 245.00m, 100m, WerkBonStatus.Afgehaald, vandaag);
        // Nog te betalen: eerder afgehaald, rest staat open.
        var wouters = O(405, K("Jan", "Wouters"), OfferteStatus.Besteld, 120.00m, 40m, WerkBonStatus.Afgehaald, vandaag.AddDays(-6));
        // Niet op het beginscherm: klaar, maar pas morgen af te halen.
        var morgen = O(424, K("Els", "Maes"), OfferteStatus.Afgewerkt, 80m, 0m, WerkBonStatus.Afgewerkt, vandaag.AddDays(1));
        db.Offertes.AddRange(peeters, janssens, claes, wouters, morgen);
        await db.SaveChangesAsync();

        Bestelbon Bon(Offerte o, int volgNr, decimal voorschot) => new()
        {
            OfferteId = o.Id, WerkBonId = o.WerkBon!.Id, Jaar = 2026, VolgNr = volgNr, BestelbonNummer = $"2026-{volgNr}",
            KlantNaam = $"{o.Klant!.Voornaam} {o.Klant.Achternaam}", TotaalInclBtw = o.TotaalInclBtw,
            VoorschotBedrag = voorschot, Status = BestelbonStatus.KlaarVoorExport,
            BestelbonDatum = o.Datum, VervalDatum = o.Datum.AddDays(30),
            Lijnen =
            {
                new BestelbonLijn { Omschrijving = "Kader 50×70, alu zwart, ontspiegeld glas", Aantal = 1, BtwPct = 21,
                    TotaalIncl = o.TotaalInclBtw, TotaalExcl = Math.Round(o.TotaalInclBtw / 1.21m, 2),
                    PrijsExcl = Math.Round(o.TotaalInclBtw / 1.21m, 2), TotaalBtw = o.TotaalInclBtw - Math.Round(o.TotaalInclBtw / 1.21m, 2) }
            }
        };
        db.Bestelbonnen.AddRange(Bon(claes, 23, 100m), Bon(wouters, 21, 40m));

        // US-90: voorschotten ook als ontvangst (zoals de app ze registreert, US-69).
        foreach (var o in new[] { peeters, claes, wouters })
            db.Ontvangsten.Add(new Ontvangst
            {
                Soort = OntvangstSoort.Voorschot, OfferteId = o.Id, Datum = o.Datum, BedragIncl = o.VoorschotBedrag,
                Betaalwijze = Betaalwijze.Bancontact, Omschrijving = $"Voorschot offerte {o.OfferteNummer}"
            });
        await db.SaveChangesAsync();
    }
}

sealed class RenderApp : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new Huskui.Avalonia.HuskuiTheme());
        Styles.Add(new StyleInclude(new Uri("avares://QuadroApp/"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml")   // zoals App.axaml: anders renderen DataGrids leeg
        });
        Styles.Add(new StyleInclude(new Uri("avares://QuadroApp/"))
        {
            Source = new Uri("avares://QuadroApp/Styles/QuadroTheme.axaml")
        });
    }
}

/// <summary>Fictieve foutmeldingen (geen klantgegevens) voor het beheerdersscherm Foutmeldingen.</summary>
static partial class TestGegevens
{
    public static async Task SeedFoutmeldingenAsync(IDbContextFactory<AppDbContext> f)
    {
        await using var db = await f.CreateDbContextAsync();
        var nu = DateTime.UtcNow;
        FoutLog L(int minutenGeleden, string bron, string pc, string scherm, string type, string melding, string trace, bool bekeken = false) => new()
        {
            Tijdstip = new DateTime(nu.Year, nu.Month, nu.Day, nu.Hour, nu.Minute, 0, DateTimeKind.Utc).AddMinutes(-minutenGeleden),
            Bron = bron, Computernaam = pc, Scherm = scherm, ExceptionType = type, Melding = melding,
            Stacktrace = $"{type}: {melding}\n{trace}", AppVersie = "1.14.2", Gebruiker = "veerle",
            LaatsteKlikken = "Verkoop > Dossier openen\nStap 2: Werkbon\nKnop: Plan in agenda",
            Hash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), IsBekeken = bekeken
        };
        db.FoutLogs.AddRange(
            L(35, "UI-thread", "KASSA-PC", "VerkoopDossierViewModel", "System.NullReferenceException", "Object reference not set to an instance of an object.",
              "   at QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel.VernieuwNaWerkbonAsync() in VerkoopDossierViewModel.cs:line 412\n   at QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel.HoofdKnopAsync() in VerkoopDossierViewModel.cs:line 233\n   at CommunityToolkit.Mvvm.Input.AsyncRelayCommand.Execute(Object parameter)"),
            L(180, "UnobservedTask", "ATELIER-PC", "OfferteViewModel", "Microsoft.EntityFrameworkCore.DbUpdateException", "An error occurred while saving the entity changes.",
              "   at Microsoft.EntityFrameworkCore.Update.ReaderModificationCommandBatch.ExecuteAsync(IRelationalConnection connection, CancellationToken cancellationToken)\n   at QuadroApp.ViewModels.OfferteViewModel.SaveAsync() in OfferteViewModel.cs:line 1187"),
            L(1500, "UI-thread", "KASSA-PC", "OfferteViewModel", "System.InvalidOperationException", "Sequence contains no elements",
              "   at System.Linq.ThrowHelper.ThrowNoElementsException()\n   at QuadroApp.ViewModels.OfferteViewModel.BerekenAsync() in OfferteViewModel.cs:line 764"),
            L(2900, "Geïmporteerd", "ATELIER-PC", "PlanningPaginaViewModel", "System.TimeoutException", "De bewerking is verlopen.",
              "   at QuadroApp.Service.WerkBonWorkflowService.PlanRegelMetDagCapaciteitAsync(Int32 werkBonId, Int32 regelId, DateTime dag) in WerkBonWorkflowService.cs:line 98"),
            L(5800, "UnobservedTask", "KASSA-PC", "VerkoopDossierViewModel", "System.ObjectDisposedException", "Cannot access a disposed object.",
              "   at QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel.LaadAsync() in VerkoopDossierViewModel.cs:line 151", bekeken: true));
        await db.SaveChangesAsync();
    }
}
