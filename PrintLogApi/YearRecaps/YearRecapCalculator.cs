using Microsoft.EntityFrameworkCore;
using PrintLogApi.Achievements;
using PrintLogApi.Email;
using PrintLogApi.Extensions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Analytics;
using PrintLogApi.Profiles;
using PrintLogApi.Services.Analytics;
using PrintLogApi.Workspaces;
using PrintStatus = PrintLogApi.Models.Print.PrintStatus;

namespace PrintLogApi.YearRecaps;

/// <summary>
/// Computes one user's <see cref="YearRecapStats"/> for their local calendar year (spec §5.2).
///
/// The totals come from <see cref="IAnalyticsService.GetOverview"/> over the same window, so the
/// recap and the analytics page never disagree. Everything else is aggregated in memory from two
/// projections (the year's prints, and their usage rows): a year is at most a few thousand rows
/// for the heaviest users, and grouping in SQL would cost a query per figure on S0.
/// </summary>
public sealed class YearRecapCalculator(PrintLogContext db, IAnalyticsService analytics) : IYearRecapCalculator
{
    public const int QuietAfterDays = 60;
    public const int LightMaxPrints = 4;
    public const int PaletteMax = 8;

    /// <summary>A half year needs this many prints before its success rate means anything.</summary>
    public const int HalfYearMinPrints = 5;

    private const double DefaultDensity = 1.24;
    private const double DefaultDiameterMm = 1.75;

    public async Task<YearRecapStats?> ComputeAsync(long userId, int year, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
    {
        var (from, to) = LocalYear(year, zone);

        // The personal workspace (Phase 0); a user with none yet has no prints in one, and 0 names no workspace.
        var workspaceId = await PersonalWorkspaces.FindAsync(db, userId, ct) ?? 0;
        var overview = await analytics.GetOverview(
            userId, workspaceId, new AnalyticsFilter { FromDate = from, ToDate = to, TimeZone = zone.Id }, ct);
        var tiles = overview.Tiles;
        var printCount = (int)Math.Round(tiles.PrintCount.Value ?? 0);
        if (printCount == 0)
        {
            return null;
        }

        var prints = await PrintsQuery(db, userId, from, to).ToListAsync(ct);
        var usage = await UsageQuery(db, userId, from, to).ToListAsync(ct);

        // Another user's spool can sit on a print through a shared job. Its grams still count, but
        // its color and type are that user's data, so only the user's own spools describe the year.
        var owned = usage.Where(u => u.OwnerId == userId).ToList();

        var local = prints.Select(p => (Row: p, Local: TimeZoneInfo.ConvertTime(p.StartDate, zone).DateTime)).ToList();
        static double Hours(PrintRow p) => PrintMetrics.Resolve(p.PrintTimeInSeconds, p.EstimatedPrintTimeInSeconds) / 3600.0;

        var printsByMonth = new int[12];
        var hoursByMonth = new double[12];
        var byHour = new int[24];
        foreach (var (row, at) in local)
        {
            printsByMonth[at.Month - 1]++;
            hoursByMonth[at.Month - 1] += Hours(row);
            byHour[at.Hour]++;
        }

        var filamentGrams = tiles.FilamentGrams.Value ?? 0;
        var rowGrams = usage.Sum(u => PrintMetrics.Round(u.Mg)) / 1000.0;
        var meters = usage.Where(u => !IsResin(u)).Sum(u => Meters(PrintMetrics.Round(u.Mg) / 1000.0, u.Density, u.DiameterMm))
            + Meters(Math.Max(0, filamentGrams - rowGrams), null, null);

        var cost = tiles.TotalCost.Value is { } c and > 0 ? decimal.Round(c, 2) : (decimal?)null;
        var lastPrintAt = prints.Where(p => p.StartDate <= now).Select(p => (DateTimeOffset?)p.StartDate).Max();
        var successRate = tiles.SuccessRatePercent.Value is { } rate ? Math.Round(rate, 1) : (double?)null;

        return new YearRecapStats(
            SchemaVersion: YearRecapStats.CurrentSchemaVersion,
            PrintCount: printCount,
            SuccessCount: prints.Count(p => p.Status == PrintStatus.Success),
            PrintHours: Round2((tiles.PrintTimeSeconds.Value ?? 0) / 3600),
            FilamentGrams: Math.Round(filamentGrams, 1),
            FilamentMeters: Math.Round(meters, 1),
            FilamentMl: tiles.FilamentMl.Value is { } ml and > 0 ? ml : null,
            TotalCost: cost,
            Currency: cost is null ? null : tiles.TotalCost.Currency,
            CostPerPrint: cost is { } total ? decimal.Round(total / printCount, 2) : null,
            SuccessRate: successRate,
            SuccessRateH1: HalfRate(local.Where(x => x.Local.Month <= 6).Select(x => x.Row)),
            SuccessRateH2: HalfRate(local.Where(x => x.Local.Month > 6).Select(x => x.Row)),
            TopPrinter: TopPrinter(prints.Where(p => p.PrinterOwnerId == userId)),
            TopMaterial: TopMaterial(owned),
            LongestPrint: Longest(prints),
            PrintsByMonth: printsByMonth,
            HoursByMonth: hoursByMonth.Select(Round2).ToArray(),
            BusiestMonth: local.Count == 0 ? null : Array.IndexOf(printsByMonth, printsByMonth.Max()) + 1,
            BusiestHour: local.Count == 0 ? null : Array.IndexOf(byHour, byHour.Max()),
            NightShare: local.Count == 0 ? null : Round2((double)local.Count(x => x.Local.Hour >= 22 || x.Local.Hour < 4) / local.Count),
            ActivePrinters: prints.Where(p => p.PrinterOwnerId == userId).Select(p => p.PrinterId).Distinct().Count(),
            DistinctColors: owned.SelectMany(AllColors).Distinct(StringComparer.Ordinal).Count(),
            Palette: Palette(owned),
            Failures: Failures(prints, userId),
            Badges: await BadgesAsync(userId, from, to, ct),
            FilamentComparison: FilamentComparisons.For(meters),
            PrintsPercentile: null,
            HoursPercentile: null,
            IsLight: printCount <= LightMaxPrints,
            IsQuiet: lastPrintAt is null || lastPrintAt < now.AddDays(-QuietAfterDays),
            LastPrintAt: lastPrintAt);
    }

    /// <summary>The year's prints, one narrow row each. Internal for the SQL Server translation test.</summary>
    internal static IQueryable<PrintRow> PrintsQuery(PrintLogContext db, long userId, DateTimeOffset from, DateTimeOffset to)
        => db.Prints.AsNoTracking()
            .Where(p => p.CreatedById == userId && p.StartDate >= from && p.StartDate < to)
            .Select(p => new PrintRow(
                p.Id,
                p.Title,
                p.Status,
                p.StartDate!.Value,
                p.PrintTimeInSeconds,
                p.EstimatedPrintTimeInSeconds,
                p.PrinterId,
                p.Printer.UserId,
                p.Printer.Name,
                p.Printer.Make,
                p.Printer.Model));

    /// <summary>
    /// The year's usage rows, each resolved to milligrams by the shared rule, with the spool's color
    /// and type. Spool columns are read through the row's own navigation (8124, see
    /// FilamentSqlServerTranslationTests). Internal for the SQL Server translation test.
    /// </summary>
    internal static IQueryable<UsageRow> UsageQuery(PrintLogContext db, long userId, DateTimeOffset from, DateTimeOffset to)
        => db.PrintFilament.AsNoTracking()
            .Where(pf => pf.Print.CreatedById == userId && pf.Print.StartDate >= from && pf.Print.StartDate < to)
            .Select(ExpressionSplice.With((PrintFilament pf, double mg) => new UsageRow(
                mg,
                pf.Filament != null ? pf.Filament.CreatedById : (long?)null,
                pf.Filament!.ColorHex,
                pf.Filament!.ColorName,
                pf.Filament!.Colors,
                pf.Filament!.MaterialType,
                pf.Filament!.MaterialCategoryNickname,
                pf.Filament != null ? pf.Filament.MaterialDensityGramPerCubicCm : (double?)null,
                pf.Filament!.DiameterMm), FilamentProfile.UsageRowMg));

    /// <summary>
    /// The user's local calendar year as a half-open window, both ends at offset zero: SQLite
    /// compares DateTimeOffset as text, so the bounds must share the stored values' offset there.
    /// </summary>
    public static (DateTimeOffset From, DateTimeOffset To) LocalYear(int year, TimeZoneInfo zone)
        => (EmailTimeZones.AtLocal(new DateOnly(year, 1, 1), 0, zone).ToUniversalTime(),
            EmailTimeZones.AtLocal(new DateOnly(year + 1, 1, 1), 0, zone).ToUniversalTime());

    private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static bool IsResin(UsageRow u) => string.Equals(u.Category, "resin", StringComparison.OrdinalIgnoreCase);

    /// <summary>Grams of filament as meters: volume over the cross-section, 1.75 mm and PLA's density unless the spool says otherwise.</summary>
    internal static double Meters(double grams, double? density, double? diameterMm)
    {
        var d = density is > 0 ? density.Value : DefaultDensity;
        var radiusCm = (diameterMm is > 0 ? diameterMm.Value : DefaultDiameterMm) / 20.0;
        return grams / d / (Math.PI * radiusCm * radiusCm) / 100.0;
    }

    /// <summary>Success over the finished prints (the analytics rule), or null when the half has too few prints to say.</summary>
    private static double? HalfRate(IEnumerable<PrintRow> half)
    {
        var list = half.ToList();
        if (list.Count < HalfYearMinPrints)
        {
            return null;
        }

        var finished = list.Count(p => p.Status is PrintStatus.Success or PrintStatus.PartialSuccess or PrintStatus.Failed or PrintStatus.Cancelled);
        return finished == 0 ? null : Math.Round(100.0 * list.Count(p => p.Status == PrintStatus.Success) / finished, 1);
    }

    private static string PrinterName(PrintRow p)
        => string.IsNullOrWhiteSpace(p.PrinterName) ? $"{p.PrinterMake} {p.PrinterModel}".Trim() : p.PrinterName.Trim();

    private static RecapPrinter? TopPrinter(IEnumerable<PrintRow> prints)
        => prints
            .GroupBy(p => p.PrinterId)
            .Select(g => (Id: g.Key, Name: PrinterName(g.First()), Count: g.Count(), Hours: g.Sum(p => PrintMetrics.Resolve(p.PrintTimeInSeconds, p.EstimatedPrintTimeInSeconds)) / 3600.0))
            .OrderByDescending(x => x.Count).ThenByDescending(x => x.Hours).ThenBy(x => x.Id)
            .Select(x => new RecapPrinter(x.Name, x.Count, Round2(x.Hours)))
            .FirstOrDefault();

    private static RecapMaterial? TopMaterial(IEnumerable<UsageRow> owned)
        => owned
            .Where(u => !string.IsNullOrWhiteSpace(u.MaterialType))
            .GroupBy(u => u.MaterialType!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new RecapMaterial(g.First().MaterialType!.Trim(), Math.Round(g.Sum(u => PrintMetrics.Round(u.Mg)) / 1000.0, 1)))
            .Where(m => m.Grams > 0)
            .OrderByDescending(m => m.Grams).ThenBy(m => m.Label, StringComparer.Ordinal)
            .FirstOrDefault();

    private static RecapPrint? Longest(IEnumerable<PrintRow> prints)
        => prints
            .Select(p => (Row: p, Seconds: PrintMetrics.Resolve(p.PrintTimeInSeconds, p.EstimatedPrintTimeInSeconds)))
            .Where(x => x.Seconds > 0)
            .OrderByDescending(x => x.Seconds).ThenBy(x => x.Row.Id)
            .Select(x => new RecapPrint(x.Row.Id, x.Row.Title, Round2(x.Seconds / 3600.0)))
            .FirstOrDefault();

    /// <summary><c>#RRGGBB</c> upper case, or null for anything that is not a color.</summary>
    internal static string? NormalizeHex(string? raw)
    {
        var s = raw?.Trim().TrimStart('#');
        if (string.IsNullOrEmpty(s) || !s.All(Uri.IsHexDigit))
        {
            return null;
        }

        s = s.Length switch
        {
            3 => string.Concat(s.Select(ch => $"{ch}{ch}")),
            6 => s,
            8 => s[..6],
            _ => null,
        };
        return s is null ? null : "#" + s.ToUpperInvariant();
    }

    /// <summary>The spool's main color: its hex, else the first of its multi-color list.</summary>
    private static string? MainColor(UsageRow u) => NormalizeHex(u.ColorHex) ?? u.Colors?.Select(NormalizeHex).FirstOrDefault(h => h is not null);

    private static IEnumerable<string> AllColors(UsageRow u)
    {
        if (NormalizeHex(u.ColorHex) is { } hex) yield return hex;
        foreach (var c in u.Colors ?? [])
        {
            if (NormalizeHex(c) is { } h) yield return h;
        }
    }

    private static IReadOnlyList<PaletteEntry> Palette(IEnumerable<UsageRow> owned)
        => owned
            .Select(u => (Hex: MainColor(u), Row: u, Mg: PrintMetrics.Round(u.Mg)))
            .Where(x => x.Hex is not null && x.Mg > 0)
            .GroupBy(x => x.Hex!, StringComparer.Ordinal)
            .Select(g => new PaletteEntry(
                g.Key,
                g.OrderByDescending(x => x.Mg).Select(x => x.Row.ColorName?.Trim()).FirstOrDefault(n => !string.IsNullOrEmpty(n)),
                Math.Round(g.Sum(x => x.Mg) / 1000.0, 1)))
            .OrderByDescending(p => p.Grams).ThenBy(p => p.Hex, StringComparer.Ordinal)
            .Take(PaletteMax)
            .ToList();

    private static RecapFailures Failures(IReadOnlyList<PrintRow> prints, long userId)
    {
        var failed = prints.Where(p => p.Status is PrintStatus.Failed or PrintStatus.Cancelled or PrintStatus.PartialSuccess).ToList();
        return new RecapFailures(
            failed.Count,
            failed.Count(p => p.Status == PrintStatus.Failed),
            failed.Count(p => p.Status == PrintStatus.Cancelled),
            failed.Count(p => p.Status == PrintStatus.PartialSuccess),
            TopPrinter(failed.Where(p => p.PrinterOwnerId == userId)));
    }

    /// <summary>Badges unlocked in the year, each family once at its best tier, ordered as the monthly recap orders them.</summary>
    private async Task<IReadOnlyList<RecapBadgeRef>> BadgesAsync(long userId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var startUtc = from.UtcDateTime;
        var endUtc = to.UtcDateTime;
        return (await db.UserAchievements.AsNoTracking()
                .Where(a => a.UserId == userId && a.UnlockedAt >= startUtc && a.UnlockedAt < endUtc)
                .Select(a => new { a.AchievementKey, a.Tier, a.UnlockedAt })
                .ToListAsync(ct))
            .Select(a => (Definition: AchievementCatalog.Find(a.AchievementKey), a.Tier, a.UnlockedAt))
            .Where(a => a.Definition is not null && a.Tier >= 1
                && a.Tier <= AchievementCatalog.TierNames.Count && a.Tier <= a.Definition.Thresholds.Count)
            .GroupBy(a => a.Definition!.Key)
            .Select(g => g.MaxBy(a => a.Tier))
            .OrderBy(a => a.Definition!.Thresholds.Count == 1)
            .ThenByDescending(a => a.Tier)
            .ThenBy(a => a.UnlockedAt)
            .ThenBy(a => a.Definition!.Key, StringComparer.Ordinal)
            .Select(a => new RecapBadgeRef(a.Definition!.Key, a.Tier))
            .ToList();
    }

    internal sealed record PrintRow(
        long Id,
        string? Title,
        PrintStatus Status,
        DateTimeOffset StartDate,
        int? PrintTimeInSeconds,
        int? EstimatedPrintTimeInSeconds,
        long PrinterId,
        long PrinterOwnerId,
        string? PrinterName,
        string? PrinterMake,
        string? PrinterModel);

    internal sealed record UsageRow(
        double Mg,
        long? OwnerId,
        string? ColorHex,
        string? ColorName,
        List<string>? Colors,
        string? MaterialType,
        string? Category,
        double? Density,
        double? DiameterMm);
}
