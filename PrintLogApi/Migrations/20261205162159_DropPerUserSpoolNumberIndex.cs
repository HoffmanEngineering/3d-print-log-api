using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <summary>
    /// Spool numbers are unique per workspace, so the per-user unique index goes.
    /// IX_Filaments_CreatedById still serves lookups by user. Down recreates it and so fails once a
    /// user has one spool number in two workspaces: redeploy the previous release without
    /// reverting this migration, which it does not need reverted.
    /// </summary>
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
