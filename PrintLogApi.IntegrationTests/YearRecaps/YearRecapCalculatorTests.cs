using Microsoft.EntityFrameworkCore;
using PrintLogApi.Email;
using PrintLogApi.IntegrationTests.Email;
using PrintLogApi.IntegrationTests.Email.Campaigns;
using PrintLogApi.IntegrationTests.Workspaces;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Analytics;
using PrintLogApi.Services;
using PrintLogApi.Services.Analytics;
using PrintLogApi.YearRecaps;
using Xunit;

namespace PrintLogApi.IntegrationTests.YearRecaps;

public class YearRecapCalculatorTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public YearRecapCalculatorTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset Utc(int month, int day, int hour = 12) => new(2026, month, day, hour, 0, 0, TimeSpan.Zero);

    private static TimeZoneInfo Zone(string id) => TimeZoneResolver.TryResolve(id, out var zone) ? zone : throw new InvalidOperationException(id);

    private async Task<YearRecapStats?> ComputeAsync(long userId, string zone = "UTC", DateTimeOffset? now = null)
    {
        using var scope = _factory.Services.CreateScope();
        var calculator = scope.ServiceProvider.GetRequiredService<YearRecapCalculator>();
        return await calculator.ComputeAsync(userId, 2026, Zone(zone), now ?? Now, Ct);
    }

    private (IServiceScope Scope, PrintLogContext Db) Seed()
    {
        var scope = _factory.Services.CreateScope();
        return (scope, scope.ServiceProvider.GetRequiredService<PrintLogContext>());
    }

    [Fact]
    public async Task Totals_MatchAnalyticsOverview()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        var red = await YearRecapTestData.FilamentAsync(db, user.Id, "ff0000");
        for (var i = 1; i <= 6; i++)
        {
            var print = await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(i, 10), printSeconds: i * 1800,
                status: i == 3 ? Print.PrintStatus.Failed : Print.PrintStatus.Success);
            await YearRecapTestData.UsageAsync(db, print.Id, red, 10 * i);
        }

        var stats = await ComputeAsync(user.Id);

        var from = EmailTimeZones.AtLocal(new DateOnly(2026, 1, 1), 0, TimeZoneInfo.Utc);
        var to = EmailTimeZones.AtLocal(new DateOnly(2027, 1, 1), 0, TimeZoneInfo.Utc);
        var overview = await scope.ServiceProvider.GetRequiredService<IAnalyticsService>()
            .GetOverview(user.Id, TestCallers.For(scope.ServiceProvider, user.Id).PersonalWorkspaceId, new AnalyticsFilter { FromDate = from, ToDate = to, TimeZone = "UTC" }, Ct);

        Assert.NotNull(stats);
        Assert.Equal(YearRecapStats.CurrentSchemaVersion, stats.SchemaVersion);
        Assert.Equal(overview.Tiles.PrintCount.Value, stats.PrintCount);
        Assert.Equal(overview.Tiles.PrintTimeSeconds.Value!.Value / 3600, stats.PrintHours, 2);
        Assert.Equal(overview.Tiles.FilamentGrams.Value!.Value, stats.FilamentGrams, 3);
        Assert.Equal(5, stats.SuccessCount);
        Assert.Equal(Math.Round(overview.Tiles.SuccessRatePercent.Value!.Value, 1), stats.SuccessRate);
        // 210 g of 1.75 mm PLA at 1.24 g/cm3 is about 70.4 m.
        Assert.Equal(210 / (1.24 * Math.PI * 0.0875 * 0.0875) / 100, stats.FilamentMeters, 1);
        Assert.Equal(6, stats.PrintsByMonth.Take(6).Sum());
        Assert.Equal(12, stats.PrintsByMonth.Count);
        Assert.Equal(12, stats.HoursByMonth.Count);
        Assert.Equal(new RecapPrinter("Prusa MK4", 6, stats.PrintHours), stats.TopPrinter);
        Assert.Equal(new RecapMaterial("PLA", 210), stats.TopMaterial);
        Assert.Equal(3, stats.LongestPrint!.Hours);
        Assert.False(stats.IsLight);
    }

    [Fact]
    public async Task LocalYear_UsesUserZone()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        // Kiritimati is UTC+14: 11:00Z on Dec 31 is 01:00 on Jan 1 2027 there.
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2026, 12, 31, 11, 0, 0, TimeSpan.Zero));
        // 10:30Z on Dec 31 2025 is 00:30 on Jan 1 2026 local: 2026 there.
        var inYear = await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2025, 12, 31, 10, 30, 0, TimeSpan.Zero));
        // 09:30Z on Dec 31 2025 is 23:30 on Dec 31 2025 local.
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2025, 12, 31, 9, 30, 0, TimeSpan.Zero));

        var stats = await ComputeAsync(user.Id, "Pacific/Kiritimati", new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));

        Assert.NotNull(stats);
        Assert.Equal(1, stats.PrintCount);
        Assert.Equal(inYear.Id, stats.LongestPrint!.Id);
        Assert.Equal(1, stats.PrintsByMonth[0]);
        Assert.Equal(0, stats.BusiestHour);
    }

    [Fact]
    public async Task NoPrintsInYear_IsNull()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero));

        Assert.Null(await ComputeAsync(user.Id));
    }

    [Fact]
    public async Task Palette_GroupsByHex_OrdersByGrams_MaxEight()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        var print = await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(5, 5));

        // Ten colors, 10 g to 100 g. Two spools share #00000A, so it groups to 100 + 95 = 195 g.
        for (var i = 1; i <= 10; i++)
        {
            var spool = await YearRecapTestData.FilamentAsync(db, user.Id, $"0000{i:X2}", colorName: $"Color {i}");
            await YearRecapTestData.UsageAsync(db, print.Id, spool, i * 10);
        }
        var twin = await YearRecapTestData.FilamentAsync(db, user.Id, "#00000a", colorName: "Twin");
        await YearRecapTestData.UsageAsync(db, print.Id, twin, 95);
        // A multi-color spool with no hex uses its first color.
        var multi = await YearRecapTestData.FilamentAsync(db, user.Id, null, colors: ["#ABCDEF", "#123456"]);
        await YearRecapTestData.UsageAsync(db, print.Id, multi, 500);
        // No color at all: left out of the palette.
        var plain = await YearRecapTestData.FilamentAsync(db, user.Id, null);
        await YearRecapTestData.UsageAsync(db, print.Id, plain, 1000);
        // Untracked material: left out too.
        await YearRecapTestData.UsageAsync(db, print.Id, null, 1000);

        var stats = await ComputeAsync(user.Id);

        Assert.NotNull(stats);
        Assert.Equal(8, stats.Palette.Count);
        Assert.Equal("#ABCDEF", stats.Palette[0].Hex);
        Assert.Equal(500, stats.Palette[0].Grams);
        Assert.Equal("#00000A", stats.Palette[1].Hex);
        Assert.Equal(195, stats.Palette[1].Grams);
        Assert.Equal("#000009", stats.Palette[2].Hex);
        Assert.Equal(stats.Palette.OrderByDescending(p => p.Grams).ToList(), stats.Palette);
        Assert.DoesNotContain(stats.Palette, p => p.Hex == "#000001");
        // Ten hexes (the twin repeats one) plus both colors of the multi-color spool.
        Assert.Equal(12, stats.DistinctColors);
    }

    [Fact]
    public async Task HalfYearRates_NullUnderFivePrints()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        // H1: five prints, four successful. H2: four prints.
        for (var i = 0; i < 5; i++)
        {
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(2, 1 + i),
                status: i == 0 ? Print.PrintStatus.Failed : Print.PrintStatus.Success);
        }
        for (var i = 0; i < 4; i++)
        {
            await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(9, 1 + i));
        }

        var stats = await ComputeAsync(user.Id);

        Assert.Equal(80, stats!.SuccessRateH1);
        Assert.Null(stats.SuccessRateH2);
    }

    [Fact]
    public async Task Failures_CountByStatus_WorstPrinter()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var good = await CampaignTestData.PrinterAsync(db, user.Id, "Good One");
        var bad = await CampaignTestData.PrinterAsync(db, user.Id, "Bad One");
        await CampaignTestData.PrintAsync(db, user.Id, good.Id, Utc(3, 1), status: Print.PrintStatus.Failed);
        await CampaignTestData.PrintAsync(db, user.Id, bad.Id, Utc(3, 2), status: Print.PrintStatus.Failed);
        await CampaignTestData.PrintAsync(db, user.Id, bad.Id, Utc(3, 3), status: Print.PrintStatus.Cancelled);
        await CampaignTestData.PrintAsync(db, user.Id, bad.Id, Utc(3, 4), status: Print.PrintStatus.PartialSuccess);
        await CampaignTestData.PrintAsync(db, user.Id, good.Id, Utc(3, 5));
        await CampaignTestData.PrintAsync(db, user.Id, good.Id, Utc(3, 6), status: Print.PrintStatus.Printing);

        var stats = await ComputeAsync(user.Id);

        Assert.Equal(new RecapFailures(4, 2, 1, 1, new RecapPrinter("Bad One", 3, 3)), stats!.Failures);
        Assert.Equal(2, stats.ActivePrinters);
    }

    [Fact]
    public async Task BusiestHour_IsLocal()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        // 04:00Z in July is 23:00 CDT the day before; three of them, plus one at 18:00Z (13:00).
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(7, 2, 4));
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(7, 3, 4));
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(7, 4, 4));
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(7, 4, 18));

        var stats = await ComputeAsync(user.Id, "America/Chicago");

        Assert.Equal(23, stats!.BusiestHour);
        Assert.Equal(0.75, stats.NightShare);
        Assert.Equal(7, stats.BusiestMonth);
        // The first of them is local July 1.
        Assert.Equal(4, stats.PrintsByMonth[6]);
    }

    [Fact]
    public async Task SinglePrint_NoColorNoCost_IsLightAndNullsWhereAbsent()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(4, 4), printSeconds: 0);
        await db.UserAchievements.Where(a => a.UserId == user.Id).ExecuteDeleteAsync(Ct);

        var stats = await ComputeAsync(user.Id);

        Assert.NotNull(stats);
        Assert.True(stats.IsLight);
        Assert.Equal(1, stats.PrintCount);
        Assert.Empty(stats.Palette);
        Assert.Empty(stats.Badges);
        Assert.Null(stats.TopMaterial);
        Assert.Null(stats.TotalCost);
        Assert.Null(stats.CostPerPrint);
        Assert.Null(stats.LongestPrint);
        Assert.Null(stats.SuccessRateH1);
        Assert.Null(stats.PrintsPercentile);
        Assert.Equal(0, stats.FilamentGrams);
        Assert.Equal(new RecapFailures(0, 0, 0, 0, null), stats.Failures);
        Assert.Equal(FilamentComparisons.FootballField, stats.FilamentComparison!.Label);
    }

    [Fact]
    public async Task Badges_BestTierPerFamily_UnlockedInYear()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, Utc(4, 4));
        await db.UserAchievements.Where(a => a.UserId == user.Id).ExecuteDeleteAsync(Ct);
        db.UserAchievements.AddRange(
            new UserAchievement { UserId = user.Id, AchievementKey = "print-hours", Tier = 1, UnlockedAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc) },
            new UserAchievement { UserId = user.Id, AchievementKey = "print-hours", Tier = 2, UnlockedAt = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc) },
            new UserAchievement { UserId = user.Id, AchievementKey = "first-print", Tier = 1, UnlockedAt = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc) });
        await db.SaveChangesAsync(Ct);

        var stats = await ComputeAsync(user.Id);

        Assert.Equal([new RecapBadgeRef("print-hours", 2)], stats!.Badges);
    }

    [Fact]
    public async Task IsQuiet_WhenLastPrintOver60DaysBeforeNow()
    {
        var (scope, db) = Seed();
        using var _ = scope;
        var user = await EmailTestData.CreateUserAsync(db);
        var printer = await CampaignTestData.PrinterAsync(db, user.Id);
        var last = Utc(9, 1);
        await CampaignTestData.PrintAsync(db, user.Id, printer.Id, last);

        var quiet = await ComputeAsync(user.Id, now: last.AddDays(61));
        var active = await ComputeAsync(user.Id, now: last.AddDays(59));

        Assert.True(quiet!.IsQuiet);
        Assert.Equal(last, quiet.LastPrintAt);
        Assert.False(active!.IsQuiet);
    }

    [Theory]
    [InlineData(6000, "the Golden Gate Bridge", 2.19)]
    [InlineData(50, FilamentComparisons.FootballField, 0.55)]
    [InlineData(100_000, "a marathon", 2.37)]
    [InlineData(400, "the Eiffel Tower", 1.21)]
    public void FilamentComparisons_For(double meters, string label, double multiple)
    {
        Assert.Equal(new FilamentComparison(label, multiple), FilamentComparisons.For(meters));
    }
}
