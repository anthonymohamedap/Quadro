using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using QuadroApp.Data;

namespace QuadroApp.Migrations.Npgsql;

/// <summary>
/// PostgreSQL design-time factory voor <c>dotnet ef</c>. Leeft in dit project zodat EF ze vindt
/// wanneer je dit project als startup gebruikt:
///
/// <code>
/// dotnet ef migrations add X --project QuadroApp.Migrations.Npgsql --startup-project QuadroApp.Migrations.Npgsql
/// </code>
///
/// Connection string uit <c>QUADRO_PG_DESIGN_CS</c> (met een wegwerp-dev-fallback). Voor
/// <c>migrations add</c> is geen draaiende DB nodig; voor <c>database update</c>/<c>script</c> wel.
/// </summary>
public class NpgsqlDesignTimeFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        // Zelfde instelling als Program.Main. Zonder dit bouwde 'dotnet ef' het model zonder de
        // legacy-modus en kregen alle datums in de migraties 'timestamp with time zone', terwijl de
        // app ze als 'timestamp without time zone' (wandkloktijd) schrijft. Gevolg: elke datum kwam
        // op PostgreSQL 1 uur (zomer: 2 uur) later terug, en schoof bij elke keer opslaan verder op.
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

        var cs = Environment.GetEnvironmentVariable("QUADRO_PG_DESIGN_CS")
                 ?? "Host=localhost;Port=5432;Database=quadro_migdev;Username=postgres;Password=postgres";

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, o => o.MigrationsAssembly("QuadroApp.Migrations.Npgsql"))
            .Options;

        return new AppDbContext(options);
    }
}
