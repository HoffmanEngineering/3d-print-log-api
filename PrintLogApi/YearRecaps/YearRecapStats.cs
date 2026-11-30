namespace PrintLogApi.YearRecaps;

/// <summary>
/// One user's year in prints (spec §5.2), stored as <c>YearRecap.StatsJson</c>. Every figure the
/// data may not support is nullable, and the UI skips a slide whose data is absent. Bump
/// <see cref="SchemaVersion"/> when a field's meaning changes.
/// </summary>
public sealed record YearRecapStats(
    int SchemaVersion,
    int PrintCount,
    int SuccessCount,
    double PrintHours,
    double FilamentGrams,
    double FilamentMeters,
    double? FilamentMl,
    decimal? TotalCost,
    string? Currency,
    decimal? CostPerPrint,
    double? SuccessRate,
    double? SuccessRateH1,
    double? SuccessRateH2,
    RecapPrinter? TopPrinter,
    RecapMaterial? TopMaterial,
    RecapPrint? LongestPrint,
    IReadOnlyList<int> PrintsByMonth,
    IReadOnlyList<double> HoursByMonth,
    int? BusiestMonth,
    int? BusiestHour,
    double? NightShare,
    int ActivePrinters,
    int DistinctColors,
    IReadOnlyList<PaletteEntry> Palette,
    RecapFailures Failures,
    IReadOnlyList<RecapBadgeRef> Badges,
    FilamentComparison? FilamentComparison,
    int? PrintsPercentile,
    int? HoursPercentile,
    bool IsLight,
    bool IsQuiet,
    DateTimeOffset? LastPrintAt)
{
    public const int CurrentSchemaVersion = 1;
}

public sealed record RecapPrinter(string Name, int Prints, double Hours);

/// <summary>A material type (PLA, PETG, ...) and the grams of it used in the year.</summary>
public sealed record RecapMaterial(string Label, double Grams);

public sealed record RecapPrint(long Id, string? Title, double Hours);

/// <summary>One color of the year: <see cref="Hex"/> is <c>#RRGGBB</c>, upper case.</summary>
public sealed record PaletteEntry(string Hex, string? Name, double Grams);

public sealed record RecapFailures(int Count, int Failed, int Cancelled, int Partial, RecapPrinter? WorstPrinter);

public sealed record RecapBadgeRef(string Key, int Tier);

/// <summary>"Your filament would span the Golden Gate Bridge 2.2 times."</summary>
public sealed record FilamentComparison(string Label, double Multiple);
