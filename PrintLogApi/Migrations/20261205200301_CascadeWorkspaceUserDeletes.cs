using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <summary>
    /// Deleting a user cascades to their memberships and the workspaces they created. The release
    /// before workspaces (still serving during the deploy, or redeployed as a rollback) deletes a
    /// user's data and then the Users row, and knows nothing of these tables; with NoAction that
    /// delete failed for every account. Runs before <see cref="BackfillWorkspaces"/>, while both
    /// tables are still empty, so re-adding the keys checks no rows.
    /// </summary>
    public partial class CascadeWorkspaceUserDeletes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Memberships_Users_UserId",
                table: "Memberships");

            migrationBuilder.DropForeignKey(
                name: "FK_Workspaces_Users_CreatedById",
                table: "Workspaces");

            migrationBuilder.AddForeignKey(
                name: "FK_Memberships_Users_UserId",
                table: "Memberships",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Workspaces_Users_CreatedById",
                table: "Workspaces",
                column: "CreatedById",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Memberships_Users_UserId",
                table: "Memberships");

            migrationBuilder.DropForeignKey(
                name: "FK_Workspaces_Users_CreatedById",
                table: "Workspaces");

            migrationBuilder.AddForeignKey(
                name: "FK_Memberships_Users_UserId",
                table: "Memberships",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Workspaces_Users_CreatedById",
                table: "Workspaces",
                column: "CreatedById",
                principalTable: "Users",
                principalColumn: "Id");
        }
    }
}
