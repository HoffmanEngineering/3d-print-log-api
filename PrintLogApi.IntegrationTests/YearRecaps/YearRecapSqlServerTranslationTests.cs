using Microsoft.EntityFrameworkCore;
using PrintLogApi.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

/// <summary>
/// The calculator's two projections, compiled through the SQL Server provider (no database). The
/// suite runs on SQLite, so a projection SQL Server cannot translate would otherwise pass here and
/// fail the nightly job in production.
/// </summary>
public class YearRecapSqlServerTranslationTests
{
    private static PrintLogContext SqlServer() => new(new DbContextOptionsBuilder<PrintLogContext>()
        .UseSqlServer("Server=unused;Database=unused;Trusted_Connection=True;", sql => sql.UseCompatibilityLevel(PrintLogContext.SqlServerCompatibilityLevel))
        .Options);

    private static readonly DateTimeOffset From = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PrintsQuery_Translates()
    {
        using var db = SqlServer();
        var sql = YearRecapCalculator.PrintsQuery(db, 1, From, From.AddYears(1)).ToQueryString();
        Assert.Contains("[StartDate] >= @", sql);
    }

    [Fact]
    public void UsageQuery_Translates_AndReadsSpoolThroughTheRowsJoin()
    {
        using var db = SqlServer();
        var sql = YearRecapCalculator.UsageQuery(db, 1, From, From.AddYears(1)).ToQueryString();
        Assert.Contains("[Colors]", sql);
        Assert.DoesNotContain("SUM(", sql);
    }
}
