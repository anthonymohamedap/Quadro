using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QuadroApp.Migrations.Npgsql.Migrations
{
    /// <inheritdoc />
    public partial class AfwerkingVolgnummerVrijNaArchief : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AfwerkingsOpties_AfwerkingsGroepId_Volgnummer_Kleur",
                table: "AfwerkingsOpties");

            migrationBuilder.CreateIndex(
                name: "IX_AfwerkingsOpties_AfwerkingsGroepId_Volgnummer_Kleur",
                table: "AfwerkingsOpties",
                columns: new[] { "AfwerkingsGroepId", "Volgnummer", "Kleur" },
                unique: true,
                filter: "NOT \"IsGearchiveerd\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AfwerkingsOpties_AfwerkingsGroepId_Volgnummer_Kleur",
                table: "AfwerkingsOpties");

            migrationBuilder.CreateIndex(
                name: "IX_AfwerkingsOpties_AfwerkingsGroepId_Volgnummer_Kleur",
                table: "AfwerkingsOpties",
                columns: new[] { "AfwerkingsGroepId", "Volgnummer", "Kleur" },
                unique: true);
        }
    }
}
