using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using QuadroApp.Data;
using System;
using System.Threading.Tasks;

namespace WorkflowService.Tests.TestInfrastructure;

public static class DbFactoryBuilder
{
    public static IDbContextFactory<AppDbContext> CreateInMemoryFactory(string? databaseName = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName ?? Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        return new PooledDbContextFactory<AppDbContext>(options);
    }

    /// <summary>
    /// Verbinding met een PostgreSQL-server voor de tests (zonder Database=), bv.
    /// <c>Host=localhost;Username=postgres;Password=...</c>. Is deze omgevingsvariabele gezet, dan
    /// draaien alle tests die <see cref="CreateSqliteAsync"/> gebruiken tegen PostgreSQL, met dezelfde
    /// migraties, legacy-tijdmodus en retry-strategie als de app. Zo komen verschillen tussen SQLite en
    /// PostgreSQL (versies, datums) in de tests boven. Niet gezet: gewoon SQLite in het geheugen.
    /// </summary>
    public static string? PostgresBasis => Environment.GetEnvironmentVariable("QUADRO_TEST_PG") is { Length: > 0 } cs ? cs : null;

    private static readonly System.Threading.SemaphoreSlim _sjabloonSlot = new(1, 1);
    private static bool _sjabloonKlaar;

    public static async Task<SqliteTestDatabase> CreateSqliteAsync()
    {
        if (PostgresBasis is { } pg) return await CreatePostgresAsync(pg);
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        var factory = new PooledDbContextFactory<AppDbContext>(options);

        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();

        return new SqliteTestDatabase(connection, factory);
    }

    internal static DbContextOptions<AppDbContext> PgOptions(string cs) =>
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, o =>
            {
                // Zoals in App.axaml.cs: zelfde migraties en dezelfde retry-strategie als de app.
                o.MigrationsAssembly("QuadroApp.Migrations.Npgsql");
                o.EnableRetryOnFailure(3, TimeSpan.FromSeconds(1), null);
            })
            .ConfigureWarnings(w => w.Log(RelationalEventId.PendingModelChangesWarning))
            .Options;

    internal static async Task VoerUitAsync(string basis, string sql)
    {
        await using var c = new Npgsql.NpgsqlConnection(basis + ";Database=postgres;Pooling=false");
        await c.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Lege PostgreSQL-database (zonder tabellen), bv. voor een migratietest.</summary>
    public static async Task<(SqliteTestDatabase Scope, string ConnectionString)> CreateLegePostgresAsync(string basis)
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);   // zoals Program.Main
        var naam = "q_" + Guid.NewGuid().ToString("N");
        await VoerUitAsync(basis, $"CREATE DATABASE {naam}");
        var cs = basis + ";Database=" + naam;
        return (new SqliteTestDatabase(new WegwerpDatabase(basis, naam), new PooledDbContextFactory<AppDbContext>(PgOptions(cs))), cs);
    }

    private static async Task<SqliteTestDatabase> CreatePostgresAsync(string basis)
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);   // zoals Program.Main

        // Eén keer migreren naar een sjabloon; elke test krijgt daar een verse kopie van.
        await _sjabloonSlot.WaitAsync();
        try
        {
            if (!_sjabloonKlaar)
            {
                await RuimOudeTestDatabasesOpAsync(basis);
                await VoerUitAsync(basis, "DROP DATABASE IF EXISTS quadro_test_sjabloon WITH (FORCE)");
                await VoerUitAsync(basis, "CREATE DATABASE quadro_test_sjabloon");
                await using (var db = new AppDbContext(PgOptions(basis + ";Database=quadro_test_sjabloon;Pooling=false")))
                    await db.Database.MigrateAsync();
                _sjabloonKlaar = true;
            }

            var naam = "q_" + Guid.NewGuid().ToString("N");
            await VoerUitAsync(basis, $"CREATE DATABASE {naam} TEMPLATE quadro_test_sjabloon");
            var factory = new PooledDbContextFactory<AppDbContext>(PgOptions(basis + ";Database=" + naam));
            return new SqliteTestDatabase(new WegwerpDatabase(basis, naam), factory);
        }
        finally { _sjabloonSlot.Release(); }
    }

    /// <summary>Test-databases van een vorige run (een test die zijn scope niet opruimde).</summary>
    private static async Task RuimOudeTestDatabasesOpAsync(string basis)
    {
        var namen = new System.Collections.Generic.List<string>();
        await using (var c = new Npgsql.NpgsqlConnection(basis + ";Database=postgres;Pooling=false"))
        {
            await c.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand(
                "SELECT datname FROM pg_database WHERE datname ~ '^q_[0-9a-f]{32}$'", c);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) namen.Add(r.GetString(0));
        }
        foreach (var naam in namen)
            await VoerUitAsync(basis, $"DROP DATABASE IF EXISTS {naam} WITH (FORCE)");
    }

    /// <summary>Ruimt een test-database op PostgreSQL op na de test.</summary>
    private sealed class WegwerpDatabase(string basis, string naam) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                using (var c = new Npgsql.NpgsqlConnection(basis + ";Database=" + naam))
                    Npgsql.NpgsqlConnection.ClearPool(c);
                await VoerUitAsync(basis, $"DROP DATABASE IF EXISTS {naam} WITH (FORCE)");
            }
            catch
            {
                // Opruimen mag een test nooit laten falen.
            }
        }
    }
}

public sealed class SqliteTestDatabase : IAsyncDisposable
{
    private readonly IAsyncDisposable? _connection;

    internal SqliteTestDatabase(IAsyncDisposable? connection, IDbContextFactory<AppDbContext> factory)
    {
        _connection = connection;
        Factory = factory;
    }

    public IDbContextFactory<AppDbContext> Factory { get; }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }
}
