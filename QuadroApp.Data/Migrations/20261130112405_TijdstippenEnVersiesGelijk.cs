using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuadroApp.Migrations
{
    /// <summary>
    /// SQLite: geen schemawijziging. RowVersion wordt voortaan door de app opgehoogd (AppDbContext.
    /// SaveChangesAsync) in plaats van als "door de database gegenereerd" te gelden; dat staat enkel in
    /// het model. Zelfde naam als de PostgreSQL-migratie, die de datumkolommen omzet.
    /// </summary>
    public partial class TijdstippenEnVersiesGelijk : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
