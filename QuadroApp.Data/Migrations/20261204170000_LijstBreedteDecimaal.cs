using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuadroApp.Migrations
{
    /// <summary>Breedte van een lijst met decimalen (1,7 cm) i.p.v. een geheel getal, voor de lijstenfile van Quadro.</summary>
    public partial class LijstBreedteDecimaal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "BreedteCm",
                table: "TypeLijsten",
                type: "TEXT",
                precision: 6,
                scale: 2,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "BreedteCm",
                table: "TypeLijsten",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "TEXT",
                oldPrecision: 6,
                oldScale: 2);
        }
    }
}
