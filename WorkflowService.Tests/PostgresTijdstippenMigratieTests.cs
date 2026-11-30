using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using QuadroApp.Data;
using QuadroApp.Model.DB;
using System;
using System.Linq;
using System.Threading.Tasks;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

/// <summary>
/// Migratie TijdstippenEnVersiesGelijk (PostgreSQL): de datumkolommen stonden op
/// 'timestamp with time zone' terwijl de app (legacy-modus) wandkloktijden schrijft. Elke datum kwam
/// daardoor verschoven terug. Deze test schrijft gegevens in het oude schema en controleert dat ze na
/// de migratie exact terugkomen. Draait enkel als QUADRO_TEST_PG gezet is (zie DbFactoryBuilder).
/// </summary>
public class PostgresTijdstippenMigratieTests
{
    private const string VorigeMigratie = "20261120192351_ExterneFactuurOpBestelbon";

    [Fact]
    public async Task Datums_blijven_exact_dezelfde_na_de_migratie_en_bij_opnieuw_opslaan()
    {
        if (DbFactoryBuilder.PostgresBasis is not { } basis) return;   // enkel met PostgreSQL

        var (scope, _) = await DbFactoryBuilder.CreateLegePostgresAsync(basis);
        await using var _scope = scope;

        await using (var db = await scope.Factory.CreateDbContextAsync())
            await db.GetService<IMigrator>().MigrateAsync(VorigeMigratie);

        var offerteDatum = new DateTime(2026, 7, 15);                 // kalenderdatum (lokaal, zomer)
        var gepland = new DateTime(2026, 7, 16, 9, 30, 0);              // planningstijd
        var geannuleerdOp = new DateTime(2026, 7, 20, 14, 5, 0, DateTimeKind.Utc);   // UTC-tijdstip
        int offerteId;
        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var offerte = new Offerte
            {
                OfferteNummer = 1, Datum = offerteDatum, GeplandeDatum = gepland, GeannuleerdOp = geannuleerdOp,
                Klant = new Klant { Voornaam = "Test", Achternaam = "Tijd" }
            };
            db.Offertes.Add(offerte);
            await db.SaveChangesAsync();
            offerteId = offerte.Id;
        }

        await using (var db = await scope.Factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();

        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var o = await db.Offertes.SingleAsync(x => x.Id == offerteId);
            Assert.Equal(offerteDatum, o.Datum);
            Assert.Equal(gepland, o.GeplandeDatum);
            Assert.Equal(DateTime.SpecifyKind(geannuleerdOp, DateTimeKind.Unspecified), DateTime.SpecifyKind(o.GeannuleerdOp!.Value, DateTimeKind.Unspecified));

            // Opnieuw opslaan mag niets verschuiven (vroeger: elke keer een uur later).
            o.Opmerking = "nog eens bewaard";
            await db.SaveChangesAsync();
        }

        await using (var db = await scope.Factory.CreateDbContextAsync())
        {
            var o = await db.Offertes.AsNoTracking().SingleAsync(x => x.Id == offerteId);
            Assert.Equal(offerteDatum, o.Datum);
            Assert.Equal(gepland, o.GeplandeDatum);

            var metTijdzone = await db.Database
                .SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM information_schema.columns " +
                                  "WHERE table_schema = 'public' AND data_type = 'timestamp with time zone'")
                .SingleAsync();
            Assert.Equal(0, metTijdzone);
        }
    }
}
