using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PrintLogApi.Models;
using PrintLogApi.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class YearRecapJobTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public YearRecapJobTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private YearRecapJob Job(bool enabled, int year) => new(
        _factory.Services.GetRequiredService<IServiceScopeFactory>(),
        Microsoft.Extensions.Options.Options.Create(new YearRecapOptions { Enabled = enabled, Year = year, BatchDelay = TimeSpan.Zero, PerUserDelay = TimeSpan.Zero }),
        TimeProvider.System,
        NullLogger<YearRecapJob>.Instance);

    private async Task SetCommunityAsync(int year, DateTimeOffset computedAt, bool final)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        await db.YearRecapCommunities.Where(c => c.Year == year).ExecuteDeleteAsync(Ct);
        db.YearRecapCommunities.Add(new YearRecapCommunity { Year = year, StatsJson = "{}", ComputedAt = computedAt, IsFinal = final });
        await db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Disabled_DoesNothing()
        => Assert.Null(await Job(false, 2041).RunIfDueAsync(new DateTimeOffset(2041, 12, 10, 9, 0, 0, TimeSpan.Zero), firstTick: true, Ct));

    [Fact]
    public async Task FirstTick_RunsWhenNoRunYet()
        => Assert.NotNull(await Job(true, 2042).RunIfDueAsync(new DateTimeOffset(2042, 12, 10, 9, 0, 0, TimeSpan.Zero), firstTick: true, Ct));

    [Fact]
    public async Task FirstTick_SkipsWhenAlreadyRanTodayUtc()
    {
        var now = new DateTimeOffset(2043, 12, 10, 15, 0, 0, TimeSpan.Zero);
        await SetCommunityAsync(2043, now.AddHours(-6), final: false);

        Assert.Null(await Job(true, 2043).RunIfDueAsync(now, firstTick: true, Ct));
        Assert.NotNull(await Job(true, 2043).RunIfDueAsync(now, firstTick: false, Ct));
    }

    [Fact]
    public async Task FirstTick_RunsWhenLastRunWasYesterday()
    {
        var now = new DateTimeOffset(2044, 12, 10, 1, 0, 0, TimeSpan.Zero);
        await SetCommunityAsync(2044, now.AddHours(-2), final: false);

        Assert.NotNull(await Job(true, 2044).RunIfDueAsync(now, firstTick: true, Ct));
    }

    [Fact]
    public async Task FinalCommunity_StopsTheJob()
    {
        var now = new DateTimeOffset(2046, 1, 5, 9, 0, 0, TimeSpan.Zero);
        await SetCommunityAsync(2045, now.AddDays(-3), final: true);

        Assert.Null(await Job(true, 2045).RunIfDueAsync(now, firstTick: false, Ct));
    }

    [Theory]
    [InlineData(8, "2026-12-10T09:00:00Z")]
    [InlineData(9, "2026-12-11T09:00:00Z")]
    [InlineData(10, "2026-12-11T09:00:00Z")]
    public void NextRun_IsTheNextRunHour(int hourNow, string expected)
        => Assert.Equal(DateTimeOffset.Parse(expected), YearRecapJob.NextRun(new DateTimeOffset(2026, 12, 10, hourNow, 0, 0, TimeSpan.Zero), 9));
}
