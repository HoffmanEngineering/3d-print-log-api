namespace PrintLogApi.YearRecaps;

/// <summary>
/// What 3D Print Log users made together in a year (spec §5.3), stored as
/// <c>YearRecapCommunity.StatsJson</c>. <see cref="Printers"/> is the sum of each user's printers
/// with a print in the year; <see cref="TopMaterial"/> is the material type with the most grams
/// among users' top materials.
/// </summary>
public sealed record YearRecapCommunityStats(
    double Prints,
    double Hours,
    double Kilograms,
    double Meters,
    int EligibleUsers,
    int Printers,
    string? TopMaterial,
    IReadOnlyDictionary<string, int> Personas,
    Breakpoints PrintsBreakpoints,
    Breakpoints HoursBreakpoints)
{
    /// <summary>Percentiles are shown only once the community is at least this big.</summary>
    public const int MinUsersForPercentiles = 200;

    public static YearRecapCommunityStats From(IReadOnlyCollection<(YearRecapStats Stats, string Persona)> users)
    {
        var stats = users.Select(u => u.Stats).ToList();
        return new YearRecapCommunityStats(
            Prints: stats.Sum(s => s.PrintCount),
            Hours: Math.Round(stats.Sum(s => s.PrintHours), 1),
            Kilograms: Math.Round(stats.Sum(s => s.FilamentGrams) / 1000, 1),
            Meters: Math.Round(stats.Sum(s => s.FilamentMeters), 1),
            EligibleUsers: users.Count,
            Printers: stats.Sum(s => s.ActivePrinters),
            TopMaterial: stats
                .Where(s => s.TopMaterial is not null)
                .GroupBy(s => s.TopMaterial!.Label, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Sum(s => s.TopMaterial!.Grams))
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.First().TopMaterial!.Label)
                .FirstOrDefault(),
            Personas: users.GroupBy(u => u.Persona, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            PrintsBreakpoints: Breakpoints.Of(stats.Select(s => (double)s.PrintCount)),
            HoursBreakpoints: Breakpoints.Of(stats.Select(s => s.PrintHours)));
    }

    /// <summary>
    /// "Top N%" for a user's <paramref name="value"/>: 1, 5, 10 or 25, or null under the 75th
    /// percentile or while the community has fewer than <see cref="MinUsersForPercentiles"/> users.
    /// </summary>
    public static int? Percentile(double value, Breakpoints b, int eligibleUsers)
    {
        if (eligibleUsers < MinUsersForPercentiles || value <= 0)
        {
            return null;
        }

        if (value >= b.P99) return 1;
        if (value >= b.P95) return 5;
        if (value >= b.P90) return 10;
        if (value >= b.P75) return 25;
        return null;
    }
}

/// <summary>Values at the 50th, 75th, 90th, 95th and 99th percentiles (nearest rank).</summary>
public sealed record Breakpoints(double P50, double P75, double P90, double P95, double P99)
{
    public static Breakpoints Of(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return new Breakpoints(At(sorted, 50), At(sorted, 75), At(sorted, 90), At(sorted, 95), At(sorted, 99));
    }

    private static double At(double[] sorted, int percentile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        var rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }
}
