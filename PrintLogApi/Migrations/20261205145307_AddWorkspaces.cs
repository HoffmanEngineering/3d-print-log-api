using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <summary>
    /// The workspace schema: the Workspaces and Memberships tables and a nullable WorkspaceId on
    /// each owned table, with its foreign key. The column adds are metadata only, and the foreign
    /// keys scan their table once (all nulls). Each statement takes a schema lock on its live table,
    /// held until the migration commits, and the new tables' foreign keys take one on Users too: nine
    /// live tables. A lock waiting behind a slow query holds up that table's other queries, so each
    /// wait is limited to five seconds. Past that the migration rolls back whole, letting the queue
    /// through, and EF's retry policy tries it again after a pause; when the retries run out the
    /// deploy fails with nothing applied and can simply run again. Without the limit the wait could
    /// last the bundle's 900 s command timeout. Still, release at a quiet hour.
    /// The WorkspaceId indexes and the backfill are in <see cref="BackfillWorkspaces"/>, outside
    /// any transaction, so none of them run while these locks are held.
    /// </summary>
    public partial class AddWorkspaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Session-level, so it also covers CascadeWorkspaceUserDeletes; BackfillWorkspaces
            // resets it. A plain SET, so the rolled-back migration can run again unchanged.
            migrationBuilder.Sql("SET LOCK_TIMEOUT 5000;");

            // First, because their foreign keys lock Users, the busiest table: a wait for it holds
            // up nothing else yet.
            migrationBuilder.CreateTable(
                name: "Workspaces",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Slug = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    LastSpoolNumber = table.Column<int>(type: "int", nullable: false),
                    SponsorUserId = table.Column<long>(type: "bigint", nullable: true),
                    CompedUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    IsPublic = table.Column<bool>(type: "bit", nullable: false),
                    Description = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    Website = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Location = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CreatedDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedById = table.Column<long>(type: "bigint", nullable: false),
                    DeletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Workspaces", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Workspaces_Users_CreatedById",
                        column: x => x.CreatedById,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Workspaces_Users_SponsorUserId",
                        column: x => x.SponsorUserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "Memberships",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    WorkspaceId = table.Column<long>(type: "bigint", nullable: false),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Role = table.Column<int>(type: "int", nullable: false),
                    JoinedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    InvitedById = table.Column<long>(type: "bigint", nullable: true),
                    NotifyPrinterEvents = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Memberships", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Memberships_Users_InvitedById",
                        column: x => x.InvitedById,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Memberships_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_Memberships_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id");
                });

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "WebhookSubscriptions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "UserApiKeys",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "SpoolmanConnections",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "Projects",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "Printers",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "Filaments",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "DeviceGrants",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "WorkspaceId",
                table: "Connections",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Memberships_InvitedById",
                table: "Memberships",
                column: "InvitedById");

            migrationBuilder.CreateIndex(
                name: "IX_Memberships_UserId",
                table: "Memberships",
                column: "UserId")
                .Annotation("SqlServer:Include", new[] { "WorkspaceId", "Role" });

            migrationBuilder.CreateIndex(
                name: "IX_Memberships_WorkspaceId_UserId",
                table: "Memberships",
                columns: new[] { "WorkspaceId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Workspaces_CreatedById",
                table: "Workspaces",
                column: "CreatedById",
                unique: true,
                filter: "[Kind] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Workspaces_Slug",
                table: "Workspaces",
                column: "Slug",
                unique: true,
                filter: "[Slug] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Workspaces_SponsorUserId",
                table: "Workspaces",
                column: "SponsorUserId",
                unique: true,
                filter: "[SponsorUserId] IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_Connections_Workspaces_WorkspaceId",
                table: "Connections",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_DeviceGrants_Workspaces_WorkspaceId",
                table: "DeviceGrants",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Filaments_Workspaces_WorkspaceId",
                table: "Filaments",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Printers_Workspaces_WorkspaceId",
                table: "Printers",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Projects_Workspaces_WorkspaceId",
                table: "Projects",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_SpoolmanConnections_Workspaces_WorkspaceId",
                table: "SpoolmanConnections",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_UserApiKeys_Workspaces_WorkspaceId",
                table: "UserApiKeys",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_WebhookSubscriptions_Workspaces_WorkspaceId",
                table: "WebhookSubscriptions",
                column: "WorkspaceId",
                principalTable: "Workspaces",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Connections_Workspaces_WorkspaceId",
                table: "Connections");

            migrationBuilder.DropForeignKey(
                name: "FK_DeviceGrants_Workspaces_WorkspaceId",
                table: "DeviceGrants");

            migrationBuilder.DropForeignKey(
                name: "FK_Filaments_Workspaces_WorkspaceId",
                table: "Filaments");

            migrationBuilder.DropForeignKey(
                name: "FK_Printers_Workspaces_WorkspaceId",
                table: "Printers");

            migrationBuilder.DropForeignKey(
                name: "FK_Projects_Workspaces_WorkspaceId",
                table: "Projects");

            migrationBuilder.DropForeignKey(
                name: "FK_SpoolmanConnections_Workspaces_WorkspaceId",
                table: "SpoolmanConnections");

            migrationBuilder.DropForeignKey(
                name: "FK_UserApiKeys_Workspaces_WorkspaceId",
                table: "UserApiKeys");

            migrationBuilder.DropForeignKey(
                name: "FK_WebhookSubscriptions_Workspaces_WorkspaceId",
                table: "WebhookSubscriptions");

            migrationBuilder.DropTable(
                name: "Memberships");

            migrationBuilder.DropTable(
                name: "Workspaces");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "WebhookSubscriptions");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "UserApiKeys");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "SpoolmanConnections");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "Printers");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "Filaments");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "DeviceGrants");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "Connections");
        }
    }
}
