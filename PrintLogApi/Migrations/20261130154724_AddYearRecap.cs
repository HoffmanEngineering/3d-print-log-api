using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <inheritdoc />
    public partial class AddYearRecap : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PrintGoals",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Year = table.Column<int>(type: "int", nullable: false),
                    Metric = table.Column<int>(type: "int", nullable: false),
                    Target = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintGoals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PrintGoals_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "YearRecapCommunities",
                columns: table => new
                {
                    Year = table.Column<int>(type: "int", nullable: false),
                    StatsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    EligibleUsers = table.Column<int>(type: "int", nullable: false),
                    ComputedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    IsFinal = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_YearRecapCommunities", x => x.Year);
                });

            migrationBuilder.CreateTable(
                name: "YearRecaps",
                columns: table => new
                {
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Year = table.Column<int>(type: "int", nullable: false),
                    StatsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    PersonaKey = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    FeaturedPrintId = table.Column<long>(type: "bigint", nullable: true),
                    PublicSlug = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    IsPublic = table.Column<bool>(type: "bit", nullable: false),
                    IsFinal = table.Column<bool>(type: "bit", nullable: false),
                    IsWithdrawn = table.Column<bool>(type: "bit", nullable: false),
                    ComputedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_YearRecaps", x => new { x.UserId, x.Year });
                    table.ForeignKey(
                        name: "FK_YearRecaps_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PrintGoals_UserId_Year_Metric",
                table: "PrintGoals",
                columns: new[] { "UserId", "Year", "Metric" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_YearRecaps_PublicSlug",
                table: "YearRecaps",
                column: "PublicSlug",
                unique: true,
                filter: "[PublicSlug] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_YearRecaps_Year",
                table: "YearRecaps",
                column: "Year")
                .Annotation("SqlServer:Include", new[] { "UserId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PrintGoals");

            migrationBuilder.DropTable(
                name: "YearRecapCommunities");

            migrationBuilder.DropTable(
                name: "YearRecaps");
        }
    }
}
