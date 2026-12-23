using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PrintLogApi.Achievements.Triggers;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Filament;
using PrintLogApi.Services;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// The workspace migrations and the deploy overlap against a real SQL Server, which the SQLite
/// suite cannot vouch for: it builds its schema with EnsureCreated (no migration ever runs), checks
/// foreign keys its own way, and shares one connection, so nothing in it runs in parallel.
///
/// Skipped unless PRINTLOG_SQLSERVER_TEST_CONNECTION points at a server; the database named in it
/// is ignored, and a uniquely named one is created and dropped.
/// </summary>
public class WorkspaceMigrationSqlServerTests(WorkspaceMigrationSqlServerTests.SqlServerFactory factory)
    : IClassFixture<WorkspaceMigrationSqlServerTests.SqlServerFactory>
{
    private const string MigrationBefore = "20261130154724_AddYearRecap";
    private const string CascadeMigration = "20261205200301_CascadeWorkspaceUserDeletes";
    private const string BackfillMigration = "20261205200327_BackfillWorkspaces";

    private static readonly string[] WorkspaceIdIndexes =
    [
        "IX_Printers_WorkspaceId", "IX_Filaments_WorkspaceId", "IX_Filaments_WorkspaceId_SpoolNumber",
        "IX_Projects_WorkspaceId", "IX_DeviceGrants_WorkspaceId", "IX_Connections_WorkspaceId",
        "IX_SpoolmanConnections_WorkspaceId", "IX_WebhookSubscriptions_WorkspaceId", "IX_UserApiKeys_WorkspaceId",
    ];

    // Per release. The window between this release's two statements is short, so it takes many
    // reservations side by side to land one of the previous release's increments inside it.
    private const int ParallelReservations = 40;

    private static readonly string? Connection = Environment.GetEnvironmentVariable("PRINTLOG_SQLSERVER_TEST_CONNECTION");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// One test, because the migrations can only be applied once per database: the legacy rows
    /// have to exist before they run, and everything after needs them to have run.
    /// </summary>
    [Fact]
    public async Task Migrations_BackfillAndRerun_ThenThePreviousReleaseCanDeleteUsersAndNumberSpools()
    {
        Assert.SkipUnless(Connection is not null, "Set PRINTLOG_SQLSERVER_TEST_CONNECTION to run against SQL Server.");

        long alice, bob;
        Guid bobsSpool;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await db.GetService<IMigrator>().MigrateAsync(MigrationBefore, Ct);

            // As the previous release leaves them: users with numbered spools and no workspace.
            alice = await InsertLegacyUserAsync(db, "alice", lastSpoolNumber: 3);
            bob = await InsertLegacyUserAsync(db, "bob", lastSpoolNumber: 1);
            for (var n = 1; n <= 3; n++)
            {
                await InsertLegacyFilamentAsync(db, alice, $"a-{n}", n, Guid.NewGuid());
            }

            bobsSpool = Guid.NewGuid();
            await InsertLegacyFilamentAsync(db, bob, "b-1", 1, bobsSpool);

            await db.Database.MigrateAsync(Ct);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await AssertBackfilledAsync(db, alice, bob);

            // Every BackfillWorkspaces statement runs outside a transaction and only does what is
            // still missing, so a deploy that failed part-way can run it again.
            var script = db.GetService<IMigrator>().GenerateScript(CascadeMigration, BackfillMigration);
            foreach (var batch in script.Split("\nGO", StringSplitOptions.RemoveEmptyEntries))
            {
                if (batch.Contains("__EFMigrationsHistory", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(batch))
                {
                    continue;
                }

                await db.Database.ExecuteSqlRawAsync(batch, Ct);
            }

            await AssertBackfilledAsync(db, alice, bob);
        }

        // The previous release deletes a user's data, then the Users row, knowing nothing of
        // Workspaces or Memberships. The cascades must let that last delete through on SQL Server,
        // which checks the NoAction key from Memberships to Workspaces in the same statement.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            await db.Database.ExecuteSqlAsync($"DELETE FROM Filaments WHERE Id = {bobsSpool}", Ct);
            await db.Database.ExecuteSqlAsync($"DELETE FROM Users WHERE Id = {bob}", Ct);

            Assert.False(await db.Workspaces.AnyAsync(w => w.CreatedById == bob, Ct));
            Assert.False(await db.Memberships.AnyAsync(m => m.UserId == bob, Ct));
        }

        // During the deploy both releases number alice's spools at once: the previous one with an
        // atomic increment of Users.LastSpoolNumber, this one through its reservation. Truly
        // parallel, each on its own thread, scope and pooled connection.
        var previousRelease = Enumerable.Range(0, ParallelReservations).Select(_ => Task.Run(async () =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            var taken = await db.Database.SqlQuery<int>(
                $"UPDATE [Users] SET [LastSpoolNumber] = [LastSpoolNumber] + 1 OUTPUT INSERTED.[LastSpoolNumber] AS [Value] WHERE [Id] = {alice}")
                .ToListAsync(Ct);
            return taken.Single();
        }, Ct));
        var thisRelease = Enumerable.Range(0, ParallelReservations).Select(_ => Task.Run(async () =>
        {
            using var scope = factory.Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<IFilamentService>();
            return (await service.AddFilament(new AddFilamentDto
            {
                DisplayName = $"Parallel {Guid.NewGuid():N}",
                MaterialType = "PLA",
                DiameterMm = 1.75,
                InitialNominalWeightMg = 1_000_000,
                MaterialDensityGramPerCubicCm = 1.24,
                IsActive = true,
            }, TestCallers.For(scope.ServiceProvider, alice))).SpoolNumber!.Value;
        }, Ct));

        var numbers = await Task.WhenAll(previousRelease.Concat(thisRelease));

        Assert.Equal(Enumerable.Range(4, 2 * ParallelReservations), numbers.Order());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            Assert.Equal(3 + 2 * ParallelReservations, await db.Users.Where(u => u.Id == alice).Select(u => u.LastSpoolNumber).SingleAsync(Ct));
        }
    }

    private static async Task AssertBackfilledAsync(PrintLogContext db, long alice, long bob)
    {
        foreach (var (user, counter) in new[] { (alice, 3), (bob, 1) })
        {
            var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.CreatedById == user, Ct);
            Assert.Equal(WorkspaceKind.Personal, workspace.Kind);
            Assert.Equal(counter, workspace.LastSpoolNumber);
            Assert.Equal(1, await db.Memberships.CountAsync(m => m.UserId == user && m.WorkspaceId == workspace.Id && m.Role == WorkspaceRole.Owner, Ct));
            Assert.False(await db.Filaments.AnyAsync(f => f.CreatedById == user && f.WorkspaceId != workspace.Id, Ct));
        }

        var indexes = await db.Database.SqlQuery<string>($"SELECT name AS Value FROM sys.indexes WHERE name LIKE 'IX[_]%[_]WorkspaceId%'").ToListAsync(Ct);
        Assert.All(WorkspaceIdIndexes, name => Assert.Contains(name, indexes));
    }

    private static async Task<long> InsertLegacyUserAsync(PrintLogContext db, string name, int lastSpoolNumber)
    {
        // Raw SQL: the model already has the new columns, so EF would write to columns this
        // schema does not have yet.
        var ids = await db.Database.SqlQuery<long>($"""
            INSERT INTO Users (OAuthUserId, DisplayName, ViewStatus, AchievementCatalogVersion, EmailVerified, LastSpoolNumber)
            OUTPUT INSERTED.Id AS Value
            VALUES ({"auth0|ws-sql-" + name + Guid.NewGuid().ToString("N")}, {name}, 4, 0, 0, {lastSpoolNumber})
            """).ToListAsync(Ct);
        return ids.Single();
    }

    private static Task InsertLegacyFilamentAsync(PrintLogContext db, long userId, string name, int spoolNumber, Guid id)
    {
        var created = new DateTime(2025, 1, 1);
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO Filaments (Id, MaterialCategoryNickname, DisplayName, MaterialDensityGramPerCubicCm, Source, IsActive, IsFavorite, SpoolNumber, CreatedDate, CreatedById, UpdatedDate, UpdatedById)
            VALUES ({id}, 'filament', {name}, 1.24, 1, 1, 0, {spoolNumber}, {created}, {userId}, {created}, {userId})
            """, Ct);
    }

    /// <summary>The standard test host on a scratch SQL Server database, left unmigrated for the test to drive.</summary>
    public sealed class SqlServerFactory : CustomWebApplicationFactory
    {
        private readonly string? _connection = Connection is null
            ? null
            : new SqlConnectionStringBuilder(Connection) { InitialCatalog = $"WorkspaceMigration_{Guid.NewGuid():N}" }.ConnectionString;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            if (_connection is null)
            {
                return;
            }

            builder.ConfigureServices(services =>
            {
                foreach (var descriptor in services.Where(d =>
                             d.ServiceType == typeof(DbContextOptions<PrintLogContext>) ||
                             d.ServiceType == typeof(DbContextOptions) ||
                             d.ServiceType == typeof(PrintLogContext) ||
                             d.ServiceType.FullName?.Contains("EntityFrameworkCore") == true).ToList())
                {
                    services.Remove(descriptor);
                }

                services.AddDbContext<PrintLogContext>((sp, options) =>
                {
                    options.UseSqlServer(_connection);
                    options.AddAchievementInterceptors(sp);
                    options.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
                });
            });
        }

        protected override void PrepareDatabase(PrintLogContext db)
        {
            if (_connection is null)
            {
                base.PrepareDatabase(db);
            }

            // Otherwise left empty: the test migrates in two steps around its legacy rows.
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _connection is not null)
            {
                var name = new SqlConnectionStringBuilder(_connection).InitialCatalog;
                var master = new SqlConnectionStringBuilder(_connection) { InitialCatalog = "master" }.ConnectionString;
                SqlConnection.ClearAllPools();
                using var conn = new SqlConnection(master);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
                cmd.ExecuteNonQuery();
            }

            base.Dispose(disposing);
        }
    }
}
