using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using QuadroApp.Service;
using QuadroApp.Service.Import;
using QuadroApp.Service.Interfaces;
using QuadroApp.Service.Pricing;
using QuadroApp.Service.Backup;
using QuadroApp.Service.Foutlog;
using QuadroApp.Service.Security;
using QuadroApp.Service.Toast;
using QuadroApp.Validation;
using QuadroApp.ViewModels;
using Serilog;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace QuadroApp;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = default!;
    private static ILogger<App> _logger = default!;

    /// <summary>
    /// Writable crash log path — resolved once at class load time so it is
    /// available before DI / ILogger are initialised.
    /// Windows : %LOCALAPPDATA%\QuadroApp\crash.log
    /// macOS   : ~/Library/Application Support/QuadroApp/crash.log
    /// </summary>
    private static readonly string _crashLogPath = BuildCrashLogPath();

    /// <summary>
    /// Crash-registratie (crash.log + FoutLogs-tabel). Werkt al vóór DI bestaat: de factory en de
    /// gebruiker worden pas bij een fout opgevraagd en zijn null/leeg zolang <see cref="Services"/> ontbreekt.
    /// </summary>
    private static readonly FoutRegistratie _foutRegistratie = new(
        _crashLogPath,
        () => Services?.GetService<IDbContextFactory<AppDbContext>>(),
        () =>
        {
            try { return Services?.GetService<IAuthService>()?.CurrentUser?.GebruikersNaam; }
            catch { return null; }
        },
        Environment.MachineName,
        FoutRegistratie.HuidigeAppVersie());

    private static int _foutImportGestart;

    private static string BuildCrashLogPath()
    {
        var dir = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal),
                           "Library", "Application Support", "QuadroApp")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                           "QuadroApp");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "crash.log");
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // ==============================
        // 1️⃣ GLOBAL EXCEPTION HANDLING
        // ==============================

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            LogException(e.ExceptionObject as Exception, FoutLogBron.Achtergrondthread,
                "AppDomain.UnhandledException", wachtOpDb: e.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogException(e.Exception, FoutLogBron.UnobservedTask,
                "TaskScheduler.UnobservedTaskException, Task zonder await, boven bij GC");
            e.SetObserved();
        };

        // crash.log: onthoud op welke knoppen laatst geklikt werd (enkel voor het logboek).
        Button.ClickEvent.AddClassHandler<Button>(
            (b, _) => CrashContext.NoteerActie(BeschrijfKnop(b)),
            Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        // Eerste start op een nieuwe laptop: de installer kent het serveradres (Password=__SECRET__),
        // maar het databasewachtwoord staat nog niet op deze laptop → eerst het koppelscherm.
        // Na een geslaagde koppeling start de app gewoon verder.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime koppelDesktop
            && MoetKoppelen(out var csMetPlaceholder))
        {
            var koppelVm = new KoppelViewModel(csMetPlaceholder, GetDataDirectory());
            var koppelVenster = new QuadroApp.Views.KoppelWindow { DataContext = koppelVm };
            koppelVm.Gekoppeld = () =>
            {
                StartApp(naKoppelen: true);
                koppelVenster.Close();
            };
            koppelDesktop.MainWindow = koppelVenster;
            base.OnFrameworkInitializationCompleted();
            return;
        }

        StartApp(naKoppelen: false);
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Postgres-verbinding met een wachtwoord dat nog niet op deze laptop staat.</summary>
    private static bool MoetKoppelen(out string connectionString)
    {
        connectionString = GetConnectionString();
        return IsPostgresConnectionString(connectionString) && SecretStore.HasUnresolvedPlaceholder(connectionString);
    }

    /// <summary>Services, hoofdvenster, database en updatecontrole (de gewone opstart).</summary>
    private void StartApp(bool naKoppelen)
    {
        // ==============================
        // 2️⃣ DEPENDENCY INJECTION
        // ==============================

        var services = new ServiceCollection();

        // 🔹 Logging (US-31): Serilog roterend bestand. Console/Debug alleen in dev-builds.
        var serilog = Service.LoggingSetup.CreateLogger(GetDataDirectory(), GetConfigValue("Logging:MinimumLevel"));
        services.AddLogging(builder =>
        {
            builder.AddSerilog(serilog, dispose: true);
#if DEBUG
            builder.AddDebug();
            builder.AddConsole();
#endif
            // EF Core mag nooit op Debug loggen naar de console/debug-providers: dat
            // overspoelt de output met query-compilatie-dumps én is duur om op te bouwen.
            // De Serilog-bestandslog zet EF al op Warning; deze filter geldt voor álle providers.
            builder.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
            builder.SetMinimumLevel(LogLevel.Information);
        });

        // 🔹 Database — connection string comes from appsettings.json when present,
        //   falls back to local SQLite so existing installs keep working without any config file.
        //   Provider is detected automatically from the connection string:
        //     "Host=..."   → PostgreSQL (shared LAN server, both PCs)
        //     "Data Source=..." → SQLite (local single-PC, default)
        var connectionString = GetConnectionString();
        var isPostgres = IsPostgresConnectionString(connectionString);

        services.AddDbContextFactory<AppDbContext>(options =>
        {
            if (isPostgres)
                // US-43: retry-on-failure weer aan. Alle 12 door-de-gebruiker geopende
                // transacties (ImportService, StockService, OfferteArchiefService,
                // WerkBonArchiefService, WorkflowService) draaien nu binnen
                // db.ExecuteWithRetryAsync(...) (CreateExecutionStrategy().ExecuteAsync),
                // zodat de retry-strategie ze wél toelaat: een korte netwerk-blip wordt
                // automatisch opnieuw geprobeerd i.p.v. te falen.
                options.UseNpgsql(connectionString, npgsql =>
                {
                    // US-41: PG-migraties leven in QuadroApp.Migrations.Npgsql. (Init draait
                    // nog op EnsureCreatedAsync tot de Baseline gegenereerd is — zie US41-plan.)
                    npgsql.MigrationsAssembly("QuadroApp.Migrations.Npgsql");
                    npgsql.EnableRetryOnFailure(
                        maxRetryCount: 5,
                        maxRetryDelay: TimeSpan.FromSeconds(5),
                        errorCodesToAdd: null);
                });
            else
                options.UseSqlite(connectionString);

            // US-30/US-41: schema wordt beheerd via echte EF-migraties.
            // Model-drift wordt bewaakt op BUILD/CI-niveau met
            //   dotnet ef migrations has-pending-model-changes
            // (zie US41-plan, stap H). Op de RUNTIME mag de app echter niet crashen op de
            // model-vs-snapshot-vergelijking van MigrateAsync: de database matcht het model
            // en migraties moeten gewoon toegepast worden. Daarom loggen we die waarschuwing
            // hier i.p.v. 'm als fout te gooien.
            options.ConfigureWarnings(w =>
                w.Log(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
        });

        // ==============================
        // 3️⃣ NAVIGATION & UI SERVICES
        // ==============================

        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IOfferteNavigationService, OfferteNavigationService>();

        services.AddSingleton<IWindowProvider, WindowProvider>();
        services.AddSingleton<IFilePickerService, FilePickerService>();
        services.AddSingleton<IPathOpener, PathOpener>();
        services.AddSingleton<IToastService, ToastService>();
        services.AddSingleton<IDialogService, DialogService>();

        services.AddTransient<IKlantDialogService, KlantDialogService>();
        services.AddTransient<ILijstDialogService, LijstDialogService>();

        // ==============================
        // 4️⃣ DOMAIN SERVICES
        // ==============================

        services.AddScoped<IAfwerkingenService, AfwerkingenService>();
        services.AddScoped<IStockService, StockService>();
        services.AddScoped<IWerkBonArchiefService, WerkBonArchiefService>();
        services.AddScoped<IOfferteArchiefService, OfferteArchiefService>();
        services.AddScoped<IWorkflowService, WorkflowService>();
        services.AddScoped<IOfferteWorkflowService, OfferteWorkflowService>();
        services.AddScoped<IWerkBonWorkflowService, WerkBonWorkflowService>();
        services.AddScoped<IBestelbonWorkflowService, BestelbonWorkflowService>();
        services.AddScoped<IOntvangstService, OntvangstService>();   // US-69/US-70
        services.AddScoped<IBetalingsOverzichtService, BetalingsOverzichtService>();   // US-67
        services.AddScoped<QuadroApp.Service.Verkoop.IVerkoopOverzichtService, QuadroApp.Service.Verkoop.VerkoopOverzichtService>();   // US-84
        services.AddScoped<QuadroApp.Service.Verkoop.IVerkoopDossierService, QuadroApp.Service.Verkoop.VerkoopDossierService>();   // US-87
        services.AddScoped<IBestelbonExportService, BestelbonExportService>();
        services.AddScoped<ICentralExcelExportService, CentralExcelExportService>();
        services.AddScoped<IBestelbonExporter, PdfBestelbonExporter>();
        services.AddScoped<IGdprService, GdprService>(); // US-37

        // US-32: authenticatie & autorisatie (singleton — CurrentUser is app-breed)
        services.AddSingleton<IAuthService, AuthService>();
        services.AddSingleton<IAuditService, AuditService>(); // US-40
        services.AddSingleton<QuadroApp.Service.Foutlog.IFoutLogService, QuadroApp.Service.Foutlog.FoutLogService>();
        services.AddSingleton<IOfferteStatusReconciliatieService, OfferteStatusReconciliatieService>(); // US-48

        // US-34: daily automatic backups (SQLite online-backup API)
        services.AddSingleton<IBackupService>(sp => new BackupService(
            connectionString,
            GetDataDirectory(),
            GetBackupOptions(),
            sp.GetRequiredService<ILogger<BackupService>>()));

        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        services.AddSingleton<PricingEngine>();
        services.AddSingleton<IPricingSettingsProvider, PricingSettingsProvider>();
        services.AddSingleton<IPricingService, PricingService>();
        services.AddSingleton<IAppSettingsProvider, AppSettingsProvider>();

        // Enterprise import pipeline
        services.AddTransient<IExcelParser, ClosedXmlExcelParser>();
        services.AddTransient<IImportService, ImportService>();
        services.AddTransient<IExcelMap<Klant>, KlantExcelMap>();
        services.AddTransient<IImportValidator<Klant>, KlantImportValidator>();
        services.AddTransient<IImportCommitter<Klant>, KlantImportCommitter>();
        services.AddTransient<KlantImportDefinition>();

        services.AddTransient<IExcelMap<TypeLijst>, TypeLijstExcelMap>();
        services.AddTransient<IImportValidator<TypeLijst>, TypeLijstImportValidator>();
        services.AddTransient<IImportCommitter<TypeLijst>, TypeLijstImportCommitter>();
        services.AddTransient<TypeLijstImportDefinition>();

        services.AddTransient<IExcelMap<AfwerkingsOptie>, AfwerkingsOptieExcelMap>();
        services.AddTransient<IImportValidator<AfwerkingsOptie>, AfwerkingsOptieImportValidator>();
        services.AddTransient<IImportCommitter<AfwerkingsOptie>, AfwerkingsOptieImportCommitter>();
        services.AddTransient<AfwerkingsOptieImportDefinition>();

        // Validators
        services.AddScoped<ICrudValidator<TypeLijst>, TypeLijstValidator>();
        services.AddScoped<ICrudValidator<Klant>, KlantValidator>();
        services.AddTransient<ICrudValidator<AfwerkingsOptie>, AfwerkingsOptieValidator>();
        services.AddScoped<IOfferteValidator, OfferteValidator>();

        // ==============================
        // 5️⃣ VIEWMODELS
        // ==============================

        services.AddSingleton<MainWindowViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<KlantenViewModel>();
        services.AddTransient<LijstenViewModel>();
        services.AddTransient<KantKlaarKaderenViewModel>();
        services.AddTransient<WinkelVerkopenViewModel>();
        services.AddTransient<OverzichtBetalingenViewModel>();
        services.AddTransient<LeveranciersViewModel>();
        services.AddTransient<AfwerkingenViewModel>();
        services.AddTransient<OffertesLijstViewModel>();
        services.AddTransient<QuadroApp.ViewModels.Verkoop.VerkoopDossierViewModel>();   // US-90
        services.AddTransient<PlanningPaginaViewModel>();   // US-92
        services.AddTransient<OfferteViewModel>();
        services.AddTransient<KlantDetailViewModel>();
        services.AddTransient<ArchiefViewModel>();
        services.AddTransient<BestelbonnenViewModel>();
        services.AddTransient<ExportCenterViewModel>();
        services.AddTransient<InstellingenViewModel>();
        services.AddTransient<ViewModels.Gebruikers.WachtwoordWijzigViewModel>();
        services.AddTransient<ViewModels.Gebruikers.GebruikersBeheerViewModel>();
        services.AddTransient<ViewModels.Gebruikers.AuditLogViewModel>();
        services.AddTransient<ViewModels.Gebruikers.FoutmeldingenViewModel>();
        services.AddTransient<IStartklaarService, StartklaarService>();   // start op 1 januari
        services.AddTransient<ViewModels.Gebruikers.StartklaarViewModel>();

        Services = services.BuildServiceProvider();
        _logger = Services.GetRequiredService<ILogger<App>>();

        // UI-thread (dispatcher) excepties: begrens elke onverwachte fout met een toast
        // en voorkom dat de app crasht. De gebruiker ziet dat er iets misging en dat de
        // actie niet is uitgevoerd; de fout wordt naar crash.log geschreven.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            LogToFile(e.Exception, FoutLogBron.UiThread, "enkel toast");
            ShowErrorToast(e.Exception);
        };

        // Foutlog: na de eerste login crash.log eenmalig inlezen in de database.
        PlanCrashLogImport();

        // crash.log: onthoud welk scherm open staat.
        Services.GetRequiredService<INavigationService>().CurrentViewModelChanged += CrashContext.NoteerScherm;

        // ==============================
        // 6️⃣ MAIN WINDOW — open first so the user sees the app immediately
        // ==============================

        MainWindowViewModel? mainVm = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            mainVm = Services.GetRequiredService<MainWindowViewModel>();
            QuadroApp.Views.VensterGrootte.Registreer();   // vensters nooit groter dan het scherm
            QuadroApp.Views.DatumKiezerTekst.Registreer();  // "dag/maand/jaar" i.p.v. "day/month/year"
            QuadroApp.Views.GetalInvoerFout.Registreer(this); // leeg/fout getal: duidelijke tekst i.p.v. InvalidCastException
            desktop.MainWindow = new MainWindow { DataContext = mainVm };
            if (naKoppelen) desktop.MainWindow.Show();   // na het koppelscherm: zelf tonen
        }

        // ==============================
        // 7️⃣ DATABASE INITIALIZATION — runs in background after window is visible.
        //    Previously used GetAwaiter().GetResult() which froze the UI thread and
        //    could deadlock on a slow PostgreSQL connection. Window now opens instantly;
        //    MainWindowViewModel.IsInitializing controls a loading overlay in the AXAML.
        // ==============================

        _ = InitializeInBackgroundAsync(mainVm);

        // Check for updates in the background — never blocks startup, never crashes the app.
        _ = VelopackUpdateChecker.CheckAndNotifyAsync(Services, _logger);
    }
    // ==============================
    // 🚀 BACKGROUND STARTUP
    // ==============================

    /// <summary>
    /// Runs DB initialisation and startup tasks on a background thread after the
    /// window is already visible. Updates <see cref="MainWindowViewModel.IsInitializing"/>
    /// and <see cref="MainWindowViewModel.InitError"/> so the AXAML can show a
    /// loading overlay / error message without blocking the UI thread.
    /// </summary>
    private static async Task InitializeInBackgroundAsync(MainWindowViewModel? mainVm)
    {
        try
        {
            await Task.Run(async () =>
            {
                await InitializeDatabaseAsync(Services);
                await RunStartupTasksAsync(Services);
            });
        }
        catch (Exception ex)
        {
            LogException(ex, FoutLogBron.Opstarten, "database");
            if (mainVm is not null)
                await Dispatcher.UIThread.InvokeAsync(() =>
                    mainVm.InitError = $"Database kon niet worden gestart: {ex.Message}");
            return;
        }

        if (mainVm is not null)
            await Dispatcher.UIThread.InvokeAsync(() => mainVm.IsInitializing = false);
    }

    // ==============================
    // ⚙️ CONFIGURATION
    // ==============================

    /// <summary>
    /// Reads the DB connection string from appsettings.json if present.
    /// Falls back to a platform-appropriate SQLite path so the app works
    /// on both Windows and macOS without any config file.
    ///
    /// To switch to PostgreSQL on Thursday:
    ///   Place an appsettings.json next to the exe with:
    ///   { "ConnectionStrings": { "Default": "Host=192.168.1.X;Database=quadrodb;Username=quadro;Password=XXXX" } }
    ///   Then swap UseSqlite → UseNpgsql in the DI registration.
    /// </summary>
    private static string GetConnectionString()
    {
        var cs = ResolveConfiguredConnectionString();

        // Dev-vangnet: een Debug-build draait nooit op de echte PostgreSQL-database, ook niet als
        // %LOCALAPPDATA%\QuadroApp\appsettings.json (gedeeld met de geïnstalleerde app) of
        // QUADRO_CONNECTION_STRING daarnaar wijst. Bewust toch PG in dev: QUADRO_DEV_ALLOW_PG=1.
#if DEBUG
        const bool isDebugBuild = true;
#else
        const bool isDebugBuild = false;
#endif
        var dataDir = GetDataDirectory();
        var result = DevDatabaseGuard.Apply(cs, isDebugBuild,
            Environment.GetEnvironmentVariable(DevDatabaseGuard.AllowPgEnvVar), dataDir, out var redirected);

        if (redirected)
        {
            var melding = $"[DEV] Debug-build: PostgreSQL-verbinding genegeerd, gebruikt lokale dev-database " +
                          $"{System.IO.Path.Combine(dataDir, DevDatabaseGuard.DevDbFileName)}. " +
                          $"Zet {DevDatabaseGuard.AllowPgEnvVar}=1 om bewust op PostgreSQL te testen.";
            System.Diagnostics.Debug.WriteLine(melding);
            try { File.AppendAllText(_crashLogPath, melding + "\n"); } catch { /* nooit laten crashen */ }
        }

        return result;
    }

    private static string ResolveConfiguredConnectionString()
    {
        // US-33: full connection string may come from an environment variable
        // (highest priority, useful for testing and server deployments).
        var fromEnv = Environment.GetEnvironmentVariable("QUADRO_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return SecretStore.InjectPassword(fromEnv, GetDataDirectory());

        try
        {
            var config = BuildAppConfiguration();

            var cs = config.GetConnectionString("Default");
            if (!string.IsNullOrWhiteSpace(cs))
            {
                // US-33: replace Password=__SECRET__ with the real password from
                // env var / DPAPI secret file. SQLite strings pass through untouched.
                cs = SecretStore.InjectPassword(cs, GetDataDirectory());

                if (SecretStore.HasUnresolvedPlaceholder(cs))
                    File.AppendAllText(_crashLogPath,
                        $"[Config] DB-wachtwoord niet gevonden. Zet omgevingsvariabele {SecretStore.PasswordEnvVar} " +
                        $"of maak het secret-bestand aan met Scripts/set-db-secret.ps1.\n");

                return cs;
            }
        }
        catch (Exception ex)
        {
            // Config load failure is non-fatal — fall back to SQLite.
            // _logger is not yet available here (called during DI setup), so write directly.
            File.AppendAllText(_crashLogPath, $"[Config] appsettings.json lezen mislukt: {ex.Message}\n");
        }

        return GetDefaultSqliteConnectionString();
    }

    /// <summary>
    /// Platform-appropriate user-writable data directory (also holds db.secret):
    ///   Windows → %LOCALAPPDATA%\QuadroApp
    ///   macOS   → ~/Library/Application Support/QuadroApp
    /// </summary>
    private static string GetDataDirectory()
    {
        string dataDir;
        if (OperatingSystem.IsMacOS())
        {
            dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Personal),
                "Library", "Application Support", "QuadroApp");
        }
        else
        {
            dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QuadroApp");
        }
        Directory.CreateDirectory(dataDir);
        return dataDir;
    }

    /// <summary>
    /// Laadt appsettings.json uit twee locaties, laatste wint:
    ///   1. naast de exe (AppContext.BaseDirectory) — Windows / dev.
    ///   2. de schrijfbare data-map (GetDataDirectory) — VERPLICHT op macOS, waar de exe binnen een
    ///      genotariseerde .app-bundle zit; bestanden daar wijzigen breekt de Apple-handtekening.
    /// De data-map overschrijft de exe-map wanneer beide een appsettings.json bevatten. Rooted paden
    /// krijgen automatisch hun eigen PhysicalFileProvider, dus SetBasePath is niet nodig.
    /// </summary>
    private static IConfiguration BuildAppConfiguration()
    {
        return new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true, reloadOnChange: false)
            .AddJsonFile(Path.Combine(GetDataDirectory(), "appsettings.json"), optional: true, reloadOnChange: false)
            .Build();
    }

    /// <summary>
    /// Returns a SQLite connection string pointing to the correct user-writable
    /// data folder on the current platform:
    ///   Windows → %LOCALAPPDATA%\QuadroApp\quadro.db
    ///   macOS   → ~/Library/Application Support/QuadroApp/quadro.db
    ///
    /// On macOS the app bundle's own folder is read-only, so we can never store
    /// the database next to the exe. This method always uses the OS data folder.
    ///
    /// One-time migration: if an old quadro.db exists next to the exe (from an
    /// earlier install) it is moved to the new location automatically.
    /// </summary>
    /// <summary>
    /// Returns true when the connection string targets PostgreSQL.
    /// The Npgsql connection string always contains "Host=" while SQLite uses "Data Source=".
    /// </summary>
    private static bool IsPostgresConnectionString(string cs)
        => cs.Contains("Host=", StringComparison.OrdinalIgnoreCase);

    private static string GetDefaultSqliteConnectionString()
    {
        var dataDir = GetDataDirectory();
        var newDbPath = Path.Combine(dataDir, "quadro.db");

        // One-time migration from the old location (next to the exe).
        // _logger is not yet available here — write directly to crash.log on failure.
        var oldDbPath = Path.Combine(AppContext.BaseDirectory, "quadro.db");
        if (!File.Exists(newDbPath) && File.Exists(oldDbPath))
        {
            try
            {
                File.Move(oldDbPath, newDbPath);
            }
            catch (Exception ex)
            {
                File.AppendAllText(_crashLogPath, $"[DB] Kon quadro.db niet verplaatsen: {ex.Message}\n");
            }
        }

        return $"Data Source={newDbPath}";
    }

    /// <summary>Schrijf een exception naar crash.log (faalt nooit zelf).</summary>
    private static void LogToFile(Exception? ex, string bron, string? toelichting = null, bool wachtOpDb = false)
    {
        if (ex == null) return;
        try
        {
            // crash.log wordt synchroon geschreven; de database-kant loopt op de achtergrond.
            var taak = _foutRegistratie.Registreer(ex, bron, toelichting: toelichting);
            if (wachtOpDb) taak.Wait(TimeSpan.FromSeconds(2));   // proces gaat eraan: kort wachten
        }
        catch { /* logging mag de app nooit laten vallen */ }
    }

    /// <summary>
    /// Na de eerste succesvolle login (één keer per app-run): crash.log inlezen in de database en
    /// oude bekeken fouten opruimen. Op de achtergrond, vertraagt opstarten en login niet.
    /// </summary>
    private static void PlanCrashLogImport()
    {
        try
        {
            var auth = Services.GetRequiredService<IAuthService>();

            void OnChanged(object? sender, EventArgs e) => Start();

            void Start()
            {
                if (auth.CurrentUser is null) return;
                if (Interlocked.Exchange(ref _foutImportGestart, 1) == 1) return;
                auth.CurrentUserChanged -= OnChanged;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var factory = Services.GetService<IDbContextFactory<AppDbContext>>();
                        if (factory is null) return;
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                        await CrashLogImporter.ImporteerAsync(factory, _crashLogPath, Environment.MachineName, cts.Token);
                        await CrashLogImporter.RuimOpAsync(factory, DateTime.UtcNow, cts.Token);
                    }
                    catch
                    {
                        // DB niet bereikbaar: bij de volgende login opnieuw proberen.
                        Interlocked.Exchange(ref _foutImportGestart, 0);
                        try { auth.CurrentUserChanged += OnChanged; } catch { /* nooit laten vallen */ }
                    }
                });
            }

            auth.CurrentUserChanged += OnChanged;
            Start();   // voor het geval er al iemand ingelogd is
        }
        catch { /* nooit laten vallen */ }
    }

    /// <summary>Korte omschrijving van een knop voor crash.log: tekst of tooltip, het object erachter
    /// (scherm of rij) en het venster.</summary>
    private static string BeschrijfKnop(Button b)
    {
        try
        {
            var context = b.DataContext?.GetType().Name ?? "-";
            var venster = TopLevel.GetTopLevel(b) is Window w && !string.IsNullOrEmpty(w.Title) ? $", venster '{w.Title}'" : "";

            // Een knop in een rij (DataContext is geen ViewModel van een scherm) kan klantnamen in de tekst hebben:
            // dan enkel het type van de rij loggen.
            if (!context.EndsWith("ViewModel", StringComparison.Ordinal))
                return $"klik (rij {context}{venster})";

            var tekst = b.Content as string ?? ToolTip.GetTip(b) as string ?? b.Name ?? "(knop zonder tekst)";
            tekst = tekst.ReplaceLineEndings(" ").Trim();
            if (tekst.Length > 40) tekst = tekst[..39] + "…";
            return $"klik '{tekst}' ({context}{venster})";
        }
        catch { return "klik (onbekende knop)"; }
    }

    /// <summary>Toon een nette foutmelding-toast i.p.v. te crashen (UI-thread veilig).</summary>
    private static void ShowErrorToast(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var sp = Services;
            var toast = sp?.GetService<IToastService>();
            if (toast is null) return;

            var detail = (ex.InnerException ?? ex).Message;
            void Show() => toast.Error($"Er ging iets mis — de actie werd niet uitgevoerd. ({detail})");

            if (Dispatcher.UIThread.CheckAccess()) Show();
            else Dispatcher.UIThread.Post(Show);
        }
        catch { /* een fout-handler mag nooit zelf falen */ }
    }

    private static void LogException(Exception? ex, string bron, string? toelichting = null, bool wachtOpDb = false)
    {
        if (ex == null) return;

        LogToFile(ex, bron, toelichting, wachtOpDb);

        // US-31: ook naar het gestructureerde log (wanneer DI al opgestart is).
        try { _logger?.LogError(ex, "Onafgevangen exceptie: {Message}", ex.Message); }
        catch { /* logging mag nooit zelf crashen */ }

        if (Application.Current?.ApplicationLifetime
            is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var win = new Window
                {
                    Width = 500,
                    Height = 200,
                    Content = new TextBlock
                    {
                        Text = "Er is een fout opgetreden.\nZie crash.log",
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
                    }
                };

                var owner = desktop.MainWindow;
                if (owner is null)
                {
                    win.Show();
                    return;
                }

                _ = win.ShowDialog(owner);
            });
        }
    }
    private static async Task InitializeDatabaseAsync(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();

        if (db.Database.IsNpgsql())
            await InitializePostgresDatabaseAsync(db);
        else
            await InitializeSqliteDatabaseAsync(db);

        // Referentiedata (afwerkingsgroepen, instellingen) — idempotent, elke start.
        DbSeeder.SeedReferenceData(db);

        // Demo-/testdata (klanten, leveranciers, demo-lijsten en -prijzen) NOOIT in
        // productie: een verse installatie moet leeg starten. Alleen in DEBUG-builds of
        // expliciet via omgevingsvariabele QUADRO_SEED_DEMO=1.
        if (ShouldSeedDemoData())
        {
            DbSeeder.SeedDemoData(db);
            _logger.LogWarning("[DB] Demo-data geseed (QUADRO_SEED_DEMO / DEBUG). Niet gebruiken in productie.");
        }

        _logger.LogInformation("[DB] Klanten={K}, TypeLijsten={L}, Offertes={O}",
            await db.Klanten.CountAsync(),
            await db.TypeLijsten.CountAsync(t => !t.IsGearchiveerd),
            await db.Offertes.CountAsync());
    }

    /// <summary>
    /// PostgreSQL initialisatie (US-41). Draait nu op echte EF-migraties via
    /// <see cref="PostgresSchemaPatcher"/>:
    ///   • verse DB → MigrateAsync bouwt het schema uit de Baseline;
    ///   • bestaande (EnsureCreated-)DB → de Baseline wordt eenmalig gemarkeerd als toegepast
    ///     (geen DDL) en daarna past MigrateAsync enkel nieuwere migraties toe.
    ///
    /// Optimistic concurrency draait op PostgreSQL via de systeemkolom xmin (geconfigureerd in
    /// AppDbContext.OnModelCreating), NIET via de byte[] RowVersion — die wordt door PostgreSQL
    /// niet automatisch onderhouden. Zo werkt de US-38 lost-update-detectie ook multi-user.
    /// </summary>
    private static async Task InitializePostgresDatabaseAsync(AppDbContext db)
    {
        try
        {
            await PostgresSchemaPatcher.PatchAsync(db, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DB] Fout bij PostgreSQL initialisatie: {Message}", ex.Message);
            throw;
        }
    }

    /// <summary>
    /// US-30: SQLite initialisation via echte EF-migraties.
    /// Fresh DB → MigrateAsync (Baseline). Bestaande DB → healer-patches +
    /// Baseline-markering + MigrateAsync. Zie SqliteSchemaPatcher.
    /// </summary>
    private static async Task InitializeSqliteDatabaseAsync(AppDbContext db)
    {
        await SqliteSchemaPatcher.PatchAsync(db, _logger);
    }


    private static async Task RunStartupTasksAsync(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        var stockService = scope.ServiceProvider.GetRequiredService<IStockService>();

        _logger.LogInformation("[Startup] Refreshing voorraad alerts...");
        await stockService.RefreshAlertsAsync();

        // US-32: standaard admin aanmaken wanneer er nog geen gebruikers zijn.
        var auth = provider.GetRequiredService<IAuthService>();
        await auth.SeedDefaultAdminAsync();

        // US-34: daily backup — runs after DB init, never blocks or crashes startup.
        var backupService = scope.ServiceProvider.GetRequiredService<IBackupService>();
        await backupService.RunDailyBackupAsync();

        // Auditlog: regels ouder dan 30 dagen weg, anders blijft de tabel groeien (afspraak 19/11/2026).
        try
        {
            var factory = provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            var weg = await AuditService.RuimOudeRegelsOpAsync(factory, DateTime.UtcNow);
            if (weg > 0)
                _logger.LogInformation("[Startup] {Aantal} auditregels ouder dan {Dagen} dagen verwijderd.", weg, AuditService.BewaarDagen);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Startup] Opruimen van het auditlog mislukt; volgende start opnieuw.");
        }
    }

    /// <summary>US-31: leest één configuratiewaarde uit appsettings.json (null bij afwezigheid/fout).</summary>
    private static string? GetConfigValue(string key)
    {
        try
        {
            var config = BuildAppConfiguration();
            return config[key];
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Bepaalt of demo-/testdata geseed mag worden. Standaard UIT (productie).
    /// Aan wanneer omgevingsvariabele QUADRO_SEED_DEMO = 1/true, of in een DEBUG-build.
    /// </summary>
    private static bool ShouldSeedDemoData()
    {
        var flag = Environment.GetEnvironmentVariable("QUADRO_SEED_DEMO");
        if (!string.IsNullOrWhiteSpace(flag))
            return flag.Trim() == "1" || flag.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

#if DEBUG
        return true;
#else
        return false;
#endif
    }

    /// <summary>US-34: reads the optional Backup section from appsettings.json.</summary>
    private static Service.Backup.BackupOptions GetBackupOptions()
    {
        try
        {
            var config = BuildAppConfiguration();

            var section = config.GetSection("Backup");
            return new Service.Backup.BackupOptions
            {
                Directory = section["Directory"],
                RetentionDays = int.TryParse(section["RetentionDays"], out var days) ? days : 30
            };
        }
        catch
        {
            return new Service.Backup.BackupOptions();
        }
    }






}
