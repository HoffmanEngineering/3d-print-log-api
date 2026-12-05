using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

            migrationBuilder.CreateIndex(
                name: "IX_WebhookSubscriptions_WorkspaceId",
                table: "WebhookSubscriptions",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_UserApiKeys_WorkspaceId",
                table: "UserApiKeys",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_SpoolmanConnections_WorkspaceId",
                table: "SpoolmanConnections",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_Projects_WorkspaceId",
                table: "Projects",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_Printers_WorkspaceId",
                table: "Printers",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_Filaments_WorkspaceId",
                table: "Filaments",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_Filaments_WorkspaceId_SpoolNumber",
                table: "Filaments",
                columns: new[] { "WorkspaceId", "SpoolNumber" },
                unique: true,
                filter: "[SpoolNumber] IS NOT NULL AND [WorkspaceId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceGrants_WorkspaceId",
                table: "DeviceGrants",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_Connections_WorkspaceId",
                table: "Connections",
                column: "WorkspaceId");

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

            // Backfill (spec §4.3). One personal workspace per user, paired with its user through
            // CreatedById, an Owner membership, then every owned row's WorkspaceId. Each statement
            // only touches what is still missing, so a rerun changes nothing. Sizes in production
            // (Dec 2026): Users 18k, Filaments 30k, Printers 13k, Projects 335, the rest tiny.
            // Prints is not touched. UserApiKeys stay null: a null WorkspaceId is a user key.
            // WorkspaceCatchUpService repeats the same statements after the deploy, for rows the
            // previous app version writes while this migration runs.
            migrationBuilder.Sql(@"
INSERT INTO [Workspaces] ([Kind], [Name], [Slug], [LastSpoolNumber], [IsPublic], [CreatedDate], [CreatedById])
SELECT 0, LEFT(COALESCE(NULLIF(LTRIM(RTRIM(u.[DisplayName])), N''), N'Personal'), 100), NULL, u.[LastSpoolNumber], 0, SYSUTCDATETIME(), u.[Id]
FROM [Users] u
WHERE NOT EXISTS (SELECT 1 FROM [Workspaces] w WHERE w.[Kind] = 0 AND w.[CreatedById] = u.[Id]);

INSERT INTO [Memberships] ([WorkspaceId], [UserId], [Role], [JoinedAt], [NotifyPrinterEvents])
SELECT w.[Id], w.[CreatedById], 3, SYSUTCDATETIME(), 1
FROM [Workspaces] w
WHERE w.[Kind] = 0 AND NOT EXISTS (SELECT 1 FROM [Memberships] m WHERE m.[WorkspaceId] = w.[Id]);

UPDATE p SET [WorkspaceId] = w.[Id] FROM [Printers] p
JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = p.[UserId] WHERE p.[WorkspaceId] IS NULL;

UPDATE f SET [WorkspaceId] = w.[Id] FROM [Filaments] f
JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = f.[CreatedById] WHERE f.[WorkspaceId] IS NULL;

UPDATE p SET [WorkspaceId] = w.[Id] FROM [Projects] p
JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = p.[CreatedById] WHERE p.[WorkspaceId] IS NULL;

UPDATE g SET [WorkspaceId] = w.[Id] FROM [DeviceGrants] g
JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = g.[UserId] WHERE g.[WorkspaceId] IS NULL;

UPDATE c SET [WorkspaceId] = w.[Id] FROM [Connections] c
JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = c.[UserId] WHERE c.[WorkspaceId] IS NULL;

UPDATE s SET [WorkspaceId] = w.[Id] FROM [SpoolmanConnections] s
JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = s.[UserId] WHERE s.[WorkspaceId] IS NULL;

UPDATE h SET [WorkspaceId] = w.[Id] FROM [WebhookSubscriptions] h
JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = h.[UserId] WHERE h.[WorkspaceId] IS NULL;
");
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

            migrationBuilder.DropIndex(
                name: "IX_WebhookSubscriptions_WorkspaceId",
                table: "WebhookSubscriptions");

            migrationBuilder.DropIndex(
                name: "IX_UserApiKeys_WorkspaceId",
                table: "UserApiKeys");

            migrationBuilder.DropIndex(
                name: "IX_SpoolmanConnections_WorkspaceId",
                table: "SpoolmanConnections");

            migrationBuilder.DropIndex(
                name: "IX_Projects_WorkspaceId",
                table: "Projects");

            migrationBuilder.DropIndex(
                name: "IX_Printers_WorkspaceId",
                table: "Printers");

            migrationBuilder.DropIndex(
                name: "IX_Filaments_WorkspaceId",
                table: "Filaments");

            migrationBuilder.DropIndex(
                name: "IX_Filaments_WorkspaceId_SpoolNumber",
                table: "Filaments");

            migrationBuilder.DropIndex(
                name: "IX_DeviceGrants_WorkspaceId",
                table: "DeviceGrants");

            migrationBuilder.DropIndex(
                name: "IX_Connections_WorkspaceId",
                table: "Connections");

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
