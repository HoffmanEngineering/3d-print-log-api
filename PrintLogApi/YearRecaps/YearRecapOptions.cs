namespace PrintLogApi.YearRecaps;

/// <summary>
/// <c>YearRecap</c> configuration. App Service names: <c>YearRecap__Enabled</c>,
/// <c>YearRecap__Year</c> and so on. Ships disabled; the release turns it on.
/// </summary>
public sealed class YearRecapOptions
{
    public const string SectionName = "YearRecap";

    /// <summary>Runs the nightly snapshot job. The endpoints work either way, reading what the job wrote.</summary>
    public bool Enabled { get; set; }

    public int Year { get; set; } = 2026;

    /// <summary>The UTC hour of the nightly run after the first. 09:00 UTC is the middle of the night for US users.</summary>
    public int RunHourUtc { get; set; } = 9;

    public int BatchSize { get; set; } = 200;

    /// <summary>Pause between batches, so the run leaves the S0 database room for requests.</summary>
    public TimeSpan BatchDelay { get; set; } = TimeSpan.FromSeconds(2);
}
