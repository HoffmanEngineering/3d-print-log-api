using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <summary>
    /// The index builds and the backfill for <see cref="AddWorkspaces"/>, kept out of that
    /// migration's transaction. Run inside it, the schema locks its column adds take on eight
    /// live tables (Printers, Filaments, Projects, Connections, DeviceGrants, SpoolmanConnections,
    /// WebhookSubscriptions, UserApiKeys) were held for the whole backfill, blocking the previous
    /// release, which keeps serving while migrations run.
    /// </summary>
    /// <remarks>
    /// <para>Every statement runs outside a transaction (<c>suppressTransaction</c>) and only does
    /// what is still missing, so a part-way failure can simply run again.</para>
    /// <para><b>Indexes</b> follow <see cref="ReduceDatabaseLoadIndexes"/>: <c>IF NOT EXISTS</c>,
    /// <c>ONLINE = ON</c> with an offline retry on error 1712 (Express). They come first, so each
    /// backfill batch seeks the rows still missing a workspace.</para>
    /// <para><b>Backfill</b> (spec §4.3): one personal workspace per user, paired with its user
    /// through CreatedById, an Owner membership, then every owned row's WorkspaceId. Production
    /// sizes (Dec 2026): Users 18k, Filaments 30k, Printers 13k, Projects 335, the rest tiny. The
    /// two inserts go to tables only this release reads. The updates run in batches of
    /// <see cref="BatchSize"/> rows, under SQL Server's lock-escalation threshold (5,000), so
    /// the previous release's reads and writes on these tables wait for one batch at most, never
    /// for a table lock. Prints is not touched. UserApiKeys stay null: a null WorkspaceId is a
    /// user key. <c>WorkspaceCatchUpService</c> repeats the backfill after the deploy, for rows
    /// the previous release writes while this runs.</para>
    /// </remarks>
    public partial class BackfillWorkspaces : Migration
    {
        private const int BatchSize = 2000;

        private static readonly (string Name, string Table, string Columns, bool Unique, string Filter)[] Indexes =
        [
            ("IX_Printers_WorkspaceId", "Printers", "[WorkspaceId]", false, null),
            ("IX_Filaments_WorkspaceId", "Filaments", "[WorkspaceId]", false, null),
            ("IX_Filaments_WorkspaceId_SpoolNumber", "Filaments", "[WorkspaceId], [SpoolNumber]", true, "[SpoolNumber] IS NOT NULL AND [WorkspaceId] IS NOT NULL"),
            ("IX_Projects_WorkspaceId", "Projects", "[WorkspaceId]", false, null),
            ("IX_DeviceGrants_WorkspaceId", "DeviceGrants", "[WorkspaceId]", false, null),
            ("IX_Connections_WorkspaceId", "Connections", "[WorkspaceId]", false, null),
            ("IX_SpoolmanConnections_WorkspaceId", "SpoolmanConnections", "[WorkspaceId]", false, null),
            ("IX_WebhookSubscriptions_WorkspaceId", "WebhookSubscriptions", "[WorkspaceId]", false, null),
            ("IX_UserApiKeys_WorkspaceId", "UserApiKeys", "[WorkspaceId]", false, null),
        ];

        // Each owned table and the column holding its owner's user id.
        private static readonly (string Table, string Owner)[] Owned =
        [
            ("Printers", "UserId"),
            ("Filaments", "CreatedById"),
            ("Projects", "CreatedById"),
            ("DeviceGrants", "UserId"),
            ("Connections", "UserId"),
            ("SpoolmanConnections", "UserId"),
            ("WebhookSubscriptions", "UserId"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AddWorkspaces limited lock waits for its own schema changes. An online build may
            // wait longer than that for its short final lock without blocking anyone for long.
            migrationBuilder.Sql("SET LOCK_TIMEOUT -1;", suppressTransaction: true);

            foreach (var index in Indexes)
            {
                var create = $"CREATE {(index.Unique ? "UNIQUE " : "")}INDEX [{index.Name}] ON [{index.Table}] ({index.Columns})" +
                    (index.Filter is null ? "" : $" WHERE {index.Filter}");
                migrationBuilder.Sql($@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{index.Name}' AND object_id = OBJECT_ID(N'[{index.Table}]'))
BEGIN
    BEGIN TRY
        {create} WITH (ONLINE = ON);
    END TRY
    BEGIN CATCH
        IF ERROR_NUMBER() <> 1712 THROW;
        {create};
    END CATCH
END
", suppressTransaction: true);
            }

            migrationBuilder.Sql(@"
INSERT INTO [Workspaces] ([Kind], [Name], [Slug], [LastSpoolNumber], [IsPublic], [CreatedDate], [CreatedById])
SELECT 0, LEFT(COALESCE(NULLIF(LTRIM(RTRIM(u.[DisplayName])), N''), N'Personal'), 100), NULL, u.[LastSpoolNumber], 0, SYSUTCDATETIME(), u.[Id]
FROM [Users] u
WHERE NOT EXISTS (SELECT 1 FROM [Workspaces] w WHERE w.[Kind] = 0 AND w.[CreatedById] = u.[Id]);
", suppressTransaction: true);

            migrationBuilder.Sql(@"
INSERT INTO [Memberships] ([WorkspaceId], [UserId], [Role], [JoinedAt], [NotifyPrinterEvents])
SELECT w.[Id], w.[CreatedById], 3, SYSUTCDATETIME(), 1
FROM [Workspaces] w
WHERE w.[Kind] = 0 AND NOT EXISTS (SELECT 1 FROM [Memberships] m WHERE m.[WorkspaceId] = w.[Id]);
", suppressTransaction: true);

            // A row whose owner has no personal workspace is not matched by the join, so the
            // loop ends when no matched row is left rather than spinning on it.
            foreach (var (table, owner) in Owned)
            {
                migrationBuilder.Sql($@"
DECLARE @filled int = 1;
WHILE @filled > 0
BEGIN
    UPDATE TOP ({BatchSize}) t SET [WorkspaceId] = w.[Id]
    FROM [{table}] t
    JOIN [Workspaces] w ON w.[Kind] = 0 AND w.[CreatedById] = t.[{owner}]
    WHERE t.[WorkspaceId] IS NULL;
    SET @filled = @@ROWCOUNT;
END
", suppressTransaction: true);
            }
        }

        /// <inheritdoc />
        /// <remarks>
        /// Drops only the indexes: <see cref="AddWorkspaces"/>'s Down drops the columns and tables
        /// the backfill wrote to.
        /// </remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var index in Indexes)
            {
                migrationBuilder.Sql($@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{index.Name}' AND object_id = OBJECT_ID(N'[{index.Table}]'))
    DROP INDEX [{index.Name}] ON [{index.Table}];
", suppressTransaction: true);
            }
        }
    }
}
