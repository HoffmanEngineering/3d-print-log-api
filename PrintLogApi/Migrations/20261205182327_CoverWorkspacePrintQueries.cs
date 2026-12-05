using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PrintLogApi.Migrations
{
    /// <summary>
    /// Widens <c>IX_Prints_PrinterId_StartDate</c> to cover the workspace print queries. A print
    /// belongs to its printer's workspace, so the owner-view summary, grouped feed, statistics, CSV
    /// export, analytics and sync totals now reach a workspace's prints through its printers and
    /// seek this index by PrinterId, where the per-user queries they replaced sought
    /// <c>IX_Prints_CreatedById</c> or <c>IX_Prints_Summary</c>. With only <c>Status</c> included,
    /// each print would cost a lookup into the clustered index, which carries <c>Notes</c> in row:
    /// a page read per print on S0.
    /// </summary>
    /// <remarks>
    /// Hand-written in the shape of <see cref="QueryStoreIndexes"/>: outside the migration's
    /// transaction, rebuilt <c>ONLINE</c> in place with <c>DROP_EXISTING</c> (the queries that use
    /// the index keep it throughout), an offline retry on error 1712 (Express), and skipped when
    /// the index already includes the widest column, so a part-way failure can simply run again.
    /// The build reads every row of Prints once.
    /// </remarks>
    public partial class CoverWorkspacePrintQueries : Migration
    {
        private const string Name = "IX_Prints_PrinterId_StartDate";
        private const string Keys = "([PrinterId], [StartDate])";

        private const string Wide = "INCLUDE ([Status], [CreatedById], [CreatedDate], [ViewStatus], [Title], [ProjectId], [Source], [Slicer], " +
            "[PrintTimeInSeconds], [EstimatedPrintTimeInSeconds], [FilamentUsageMg], [EstimatedFilamentUsageMg])";

        private const string Narrow = "INCLUDE ([Status])";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            Rebuild(migrationBuilder, Wide, onlyIfIncludesTitle: false);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            Rebuild(migrationBuilder, Narrow, onlyIfIncludesTitle: true);

        /// <summary>
        /// Rebuilds the index with <paramref name="include"/>. Up skips an index that already
        /// includes Title (already widened); Down skips one that does not (already narrow).
        /// </summary>
        private static void Rebuild(MigrationBuilder migrationBuilder, string include, bool onlyIfIncludesTitle)
        {
            var create = $"CREATE INDEX [{Name}] ON [Prints] {Keys} {include}";
            var includesTitle = $@"EXISTS (
    SELECT 1 FROM sys.index_columns ic
    JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
    JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
    WHERE i.name = N'{Name}' AND i.object_id = OBJECT_ID(N'[Prints]') AND ic.is_included_column = 1 AND c.name = N'Title')";
            var guard = onlyIfIncludesTitle ? includesTitle : $"NOT {includesTitle}";
            migrationBuilder.Sql($@"
IF {guard}
BEGIN
    DECLARE @exists bit = CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{Name}' AND object_id = OBJECT_ID(N'[Prints]')) THEN 1 ELSE 0 END;
    BEGIN TRY
        IF @exists = 1 {create} WITH (DROP_EXISTING = ON, ONLINE = ON);
        ELSE {create} WITH (ONLINE = ON);
    END TRY
    BEGIN CATCH
        IF ERROR_NUMBER() <> 1712 THROW;
        IF @exists = 1 {create} WITH (DROP_EXISTING = ON);
        ELSE {create};
    END CATCH
END
", suppressTransaction: true);
        }
    }
}
