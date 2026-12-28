using Microsoft.EntityFrameworkCore;
using PrintLogApi.IntegrationTests.Workspaces;
using PrintLogApi.Models.DTOs.Analytics;
using PrintLogApi.Services.Analytics;
using Xunit;

namespace PrintLogApi.IntegrationTests.Analytics;

public class AnalyticsQueryScopeTests : IClassFixture<Mcp.McpDataWebApplicationFactory>
{
    private readonly Mcp.McpDataWebApplicationFactory _factory;

    public AnalyticsQueryScopeTests(Mcp.McpDataWebApplicationFactory factory) => _factory = factory;

    private PrintLogContext Db(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<PrintLogContext>();

    [Fact]
    public async Task Scope_ReturnsOnlyTheWorkspacesPrints()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);

        var scoped = AnalyticsQueryScope.ForWorkspace(
            db.Prints.AsNoTracking(), TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId, new AnalyticsFilter(), null, null);

        var workspaceId = TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId;
        Assert.All(await scoped.Include(p => p.Printer).ToListAsync(cancellationToken: TestContext.Current.CancellationToken),
            p => Assert.Equal(workspaceId, p.Printer.WorkspaceId));
    }

    [Fact]
    public async Task Scope_AnUnownedPrinterIdMatchesNothingRatherThanThrowing()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);

        var filter = new AnalyticsFilter { PrinterIds = { long.MaxValue } };
        var scoped = AnalyticsQueryScope.ForWorkspace(
            db.Prints.AsNoTracking(), TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId, filter, null, null);

        Assert.Empty(await scoped.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Scope_RangeIsHalfOpenSoAdjacentWindowsNeverDoubleCount()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);

        var boundary = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var filter = new AnalyticsFilter();

        var before = await AnalyticsQueryScope
            .ForWorkspace(db.Prints.AsNoTracking(), TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId, filter,
                   boundary.AddYears(-5), boundary)
            .CountAsync(cancellationToken: TestContext.Current.CancellationToken);
        var after = await AnalyticsQueryScope
            .ForWorkspace(db.Prints.AsNoTracking(), TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId, filter,
                   boundary, boundary.AddYears(5))
            .CountAsync(cancellationToken: TestContext.Current.CancellationToken);
        var whole = await AnalyticsQueryScope
            .ForWorkspace(db.Prints.AsNoTracking(), TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId, filter,
                   boundary.AddYears(-5), boundary.AddYears(5))
            .CountAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(whole, before + after);
    }

    [Fact]
    public async Task Scope_WithoutARangeIncludesUndatedPrints()
    {
        using var scope = _factory.Services.CreateScope();
        var db = Db(scope);

        var all = AnalyticsQueryScope.ForWorkspace(
            db.Prints.AsNoTracking(), TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId, new AnalyticsFilter(), null, null);

        var ranged = AnalyticsQueryScope.ForWorkspace(
            db.Prints.AsNoTracking(), TestCallers.For(scope.ServiceProvider, Mcp.McpTestData.MetricsUserId).PersonalWorkspaceId, new AnalyticsFilter(),
            new DateTimeOffset(1990, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.True(await all.CountAsync(cancellationToken: TestContext.Current.CancellationToken) >= await ranged.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await ranged.Where(p => p.StartDate == null).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
}
