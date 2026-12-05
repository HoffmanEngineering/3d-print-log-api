using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <inheritdoc />
    public partial class DropPerUserSpoolNumberIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Filaments_CreatedById_SpoolNumber",
                table: "Filaments");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Filaments_CreatedById_SpoolNumber",
                table: "Filaments",
                columns: new[] { "CreatedById", "SpoolNumber" },
                unique: true,
                filter: "[SpoolNumber] IS NOT NULL");
        }
    }
}
