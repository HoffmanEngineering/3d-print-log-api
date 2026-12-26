using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PrintLogApi.IntegrationTests.Workspaces;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Analytics;
using PrintLogApi.Services.Analytics;
using Xunit;

namespace PrintLogApi.IntegrationTests.Analytics;

/// <summary>
/// "Compare to previous" reads only what the tiles show of the earlier window. It used to compute
/// the whole tab a second time (charts, groups, highlights) and throw most of it away.
///
/// Each tab is checked twice over. The deltas must equal the figures the tab gives for that
/// earlier window when asked for it directly, which is what a cheaper path could get wrong. And
/// the extra statements are counted, which no result can show.
/// </summary>
public class PreviousWindowQueryTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset PreviousStart = new(2026, 5, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset CurrentStart = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset CurrentEnd = new(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public List<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static AnalyticsFilter Window(DateTimeOffset from, DateTimeOffset to, bool compare)
    {
        var filter = new AnalyticsFilter { TimeZone = "UTC", FromDate = from, ToDate = to, ComparePrevious = compare };
        filter.Normalize();
        return filter;
    }

    /// <summary>Runs one tab for the current window with and without the comparison, and for the previous window alone.</summary>
    private async Task<(T Compared, T Previous, List<string> ExtraCommands)> RunAsync<T>(
        Func<PrintLogContext, AnalyticsFilter, Task<T>> tab)
    {
        async Task<(T Response, List<string> Commands)> Run(AnalyticsFilter filter)
        {
            using var scope = factory.Services.CreateScope();
            var connection = scope.ServiceProvider.GetRequiredService<PrintLogContext>().Database.GetDbConnection();
            var counter = new CommandCounter();
            await using var db = new PrintLogContext(new DbContextOptionsBuilder<PrintLogContext>()
                .UseSqlite(connection)
                .AddInterceptors(counter)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options);
            return (await tab(db, filter), counter.Commands);
        }

        var (_, plain) = await Run(Window(CurrentStart, CurrentEnd, compare: false));
        var (compared, all) = await Run(Window(CurrentStart, CurrentEnd, compare: true));
        var (previous, _) = await Run(Window(PreviousStart, CurrentStart, compare: false));

        // The current window runs first, so what the comparison adds is the tail.
        Assert.Equal(plain, all.Take(plain.Count));
        return (compared, previous, all.Skip(plain.Count).ToList());
    }

    /// <summary>
    /// Two busy printers, one idle, one with prints but no durations; a priced spool; failures;
    /// a print running into the previous window from before it; and a maintenance entry in each
    /// window. The two windows differ in every figure.
    /// </summary>
    private async Task<long> SeedAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|previous-{Guid.NewGuid():N}" };
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);

        Printer NewPrinter(string name) => new() { Name = name, UserId = user.Id, IsActive = true, WattageW = 200 };
        var first = NewPrinter("First");
        var second = NewPrinter("Second");
        var idle = NewPrinter("Idle");
        var untimed = NewPrinter("Untimed");
        db.Printers.AddRange(first, second, idle, untimed);
        var spool = new Filament
        {
            Id = Guid.NewGuid(),
            DisplayName = "Priced",
            MaterialType = "PLA",
            Brand = "Acme",
            PurchasePriceValue = "20",
            InitialNominalWeightMg = 1_000_000,
            MaterialDensityGramPerCubicCm = 1.24,
            DiameterMm = 1.75,
            Source = Filament.SourceMeasurement.Weight,
            CreatedById = user.Id,
            UpdatedById = user.Id,
        };
        db.Filaments.Add(spool);
        await db.SaveChangesAsync(Ct);

        void Add(Printer printer, DateTimeOffset start, int? seconds, int grams,
            Print.PrintStatus status = Print.PrintStatus.Success) =>
            db.Prints.Add(new Print
            {
                Title = $"{printer.Name} {start:d}",
                PrinterId = printer.Id,
                Status = status,
                StartDate = start,
                PrintTimeInSeconds = seconds,
                EstimatedPrintTimeInSeconds = seconds * 9 / 10,
                CreatedById = user.Id,
                UpdatedById = user.Id,
                FilamentUsage =
                [
                    new PrintFilament
                    {
                        FilamentId = spool.Id,
                        AmountMg = grams * 1000,
                        EstimatedAmountMg = grams * 1100,
                        Source = PrintFilament.SourceMeasurement.Weight,
                        EstimatedSource = PrintFilament.SourceMeasurement.Weight,
                    },
                ],
            });

        // Starts an hour before the previous window and runs four hours into it.
        Add(second, PreviousStart.AddHours(-1), 5 * 3600, 10);
        Add(first, PreviousStart.AddDays(3), 40_000, 100);
        Add(first, PreviousStart.AddDays(5), 90_000, 150, Print.PrintStatus.Failed);
        Add(second, PreviousStart.AddDays(6), 7_200, 40);
        Add(untimed, PreviousStart.AddDays(7), null, 20);
        Add(first, CurrentStart.AddDays(2), 30_000, 75);
        Add(second, CurrentStart.AddDays(4), 60_000, 35, Print.PrintStatus.Cancelled);

        // Electricity_KwhRate: without it no print has an electricity cost.
        if (!await db.UserSettingTypes.AnyAsync(t => t.Id == 12, Ct))
        {
            db.UserSettingTypes.Add(new UserSettingType { Id = 12, Name = "Electricity_KwhRate", Description = "Rate" });
        }
        db.UserSettings.Add(new UserSetting { UserId = user.Id, UserSettingTypeId = 12, Value = "0.30", CreatedById = user.Id, UpdatedById = user.Id });
        db.PrinterMaintenance.AddRange(
            Maintenance(first, PreviousStart.AddDays(4), "12.50"),
            Maintenance(first, CurrentStart.AddDays(4), "3"));
        await db.SaveChangesAsync(Ct);
        return user.Id;

        PrinterMaintenance Maintenance(Printer printer, DateTimeOffset date, string price) => new()
        {
            PrinterId = printer.Id,
            Date = date,
            Done = true,
            Category = "Nozzle",
            PriceValue = price,
            CreatedById = user.Id,
            UpdatedById = user.Id,
        };
    }

    private static void AssertPrevious(double? expected, double? actual)
    {
        Assert.NotNull(expected);
        Assert.Equal(expected, actual);
    }

    private static void AssertPrevious(decimal? expected, decimal? actual)
    {
        Assert.NotNull(expected);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Overview_EveryTileMatchesThePreviousWindow_WithoutItsChartOrHighlights()
    {
        var (compared, previous, extra) = await RunAsync(await SeedAsync(), (db, f, user, workspace) =>
            new AnalyticsService(db, TimeProvider.System).GetOverview(user, workspace, f, Ct));

        AssertPrevious(previous.Tiles.PrintCount.Value, compared.Tiles.PrintCount.Previous);
        AssertPrevious(previous.Tiles.SuccessRatePercent.Value, compared.Tiles.SuccessRatePercent.Previous);
        AssertPrevious(previous.Tiles.FilamentGrams.Value, compared.Tiles.FilamentGrams.Previous);
        AssertPrevious(previous.Tiles.PrintTimeSeconds.Value, compared.Tiles.PrintTimeSeconds.Previous);
        AssertPrevious(previous.Tiles.TotalCost.Value, compared.Tiles.TotalCost.Previous);
        AssertPrevious(previous.Tiles.AvgPrintTimeSeconds.Value, compared.Tiles.AvgPrintTimeSeconds.Previous);
        AssertPrevious(previous.Tiles.FilamentMl.Value, compared.Tiles.FilamentMl.Previous);
        AssertAtMost(8, extra);
    }

    [Fact]
    public async Task Costs_EveryTileMatchesThePreviousWindow_WithoutItsGroups()
    {
        var (compared, previous, extra) = await RunAsync(await SeedAsync(), (db, f, user, workspace) =>
            new CostAnalyticsService(db, TimeProvider.System).GetCosts(user, workspace, f, Ct));

        AssertPrevious(previous.TotalSpend.Value, compared.TotalSpend.Previous);
        AssertPrevious(previous.FilamentSpend.Value, compared.FilamentSpend.Previous);
        AssertPrevious(previous.ElectricitySpend.Value, compared.ElectricitySpend.Previous);
        AssertPrevious(previous.MaintenanceSpend.Value, compared.MaintenanceSpend.Previous);
        AssertPrevious(previous.CostOfFailure.Value, compared.CostOfFailure.Previous);
        Assert.DoesNotContain(extra, c => c.Contains("\"Brand\""));
        AssertAtMost(5, extra);
    }

    [Fact]
    public async Task Printers_FleetUtilizationMatchesThePreviousWindow_WithoutCostsOrMaintenance()
    {
        var (compared, previous, extra) = await RunAsync(await SeedAsync(), (db, f, user, workspace) =>
            new PrinterAnalyticsService(db, TimeProvider.System).GetPrinters(user, workspace, f, Ct));

        // The seed has to exercise the exclusions, or a plain average would pass: an idle
        // printer, one with no durations, and an overlap from before the window.
        Assert.Contains(previous.Printers, r => r.IsIdle);
        Assert.Contains(previous.Printers, r => !r.IsIdle && r.UtilizationPercent is null);

        AssertPrevious(previous.FleetUtilizationPercent.Value, compared.FleetUtilizationPercent.Previous);
        Assert.DoesNotContain(extra, c => c.Contains("\"PrinterMaintenance\"") || c.Contains("\"PrintFilament\""));
        AssertAtMost(4, extra);
    }

    [Fact]
    public async Task Accuracy_BothMediansMatchThePreviousWindow_WithoutTheByMaterialRead()
    {
        var (compared, previous, extra) = await RunAsync(await SeedAsync(), (db, f, user, workspace) =>
            new AccuracyAnalyticsService(db, TimeProvider.System).GetAccuracy(user, workspace, f, Ct));

        AssertPrevious(previous.TimeAccuracyMedian.Value, compared.TimeAccuracyMedian.Previous);
        AssertPrevious(previous.MaterialAccuracyMedian.Value, compared.MaterialAccuracyMedian.Previous);
        AssertAtMost(2, extra);
    }

    [Fact]
    public async Task Materials_BothWasteFiguresMatchThePreviousWindow_WithoutItsUsageRows()
    {
        var (compared, previous, extra) = await RunAsync(await SeedAsync(), (db, f, user, workspace) =>
            new MaterialAnalyticsService(db, TimeProvider.System).GetMaterials(user, workspace, f, Ct));

        AssertPrevious(previous.WasteGrams.Value, compared.WasteGrams.Previous);
        AssertPrevious(previous.WasteCost.Value, compared.WasteCost.Previous);
        Assert.DoesNotContain(extra, c => c.Contains("\"Brand\""));
        AssertAtMost(6, extra);
    }

    private Task<(T Compared, T Previous, List<string> ExtraCommands)> RunAsync<T>(
        long userId, Func<PrintLogContext, AnalyticsFilter, long, long, Task<T>> tab)
    {
        using var scope = factory.Services.CreateScope();
        var workspaceId = TestCallers.For(scope.ServiceProvider, userId).PersonalWorkspaceId;
        return RunAsync((db, f) => tab(db, f, userId, workspaceId));
    }

    private static void AssertAtMost(int ceiling, List<string> commands) =>
        Assert.True(commands.Count <= ceiling,
            $"The previous window took {commands.Count} statements, over {ceiling}:\n{string.Join("\n---\n", commands)}");
}
