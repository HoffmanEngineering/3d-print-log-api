namespace PrintLogApi.YearRecaps;

/// <summary>
/// Turns a filament length into something people can picture (spec §5.2): the largest landmark
/// the length covers at least once, else a fraction of a football field.
/// </summary>
public static class FilamentComparisons
{
    public const string FootballField = "a football field";

    // Largest first. Lengths in meters.
    private static readonly (string Label, double Meters)[] Landmarks =
    [
        ("a marathon", 42_195),
        ("the Golden Gate Bridge", 2_737),
        ("the Eiffel Tower", 330),
        (FootballField, 91.4),
    ];

    public static FilamentComparison For(double meters)
    {
        foreach (var (label, length) in Landmarks)
        {
            var multiple = meters / length;
            if (multiple >= 1)
            {
                return new FilamentComparison(label, Math.Round(multiple, 2));
            }
        }

        return new FilamentComparison(FootballField, Math.Round(Math.Max(0, meters) / 91.4, 2));
    }
}
