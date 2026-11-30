namespace PrintLogApi.YearRecaps;

/// <summary>
/// <c>YearRecap</c> configuration. App Service names: <c>YearRecap__Enabled</c>,
/// <c>YearRecap__Year</c> and so on. Ships disabled; the release turns it on.
/// </summary>
public sealed class YearRecapOptions
{
    public const string SectionName = "YearRecap";

    /// <summary>
    /// The feature switch: the nightly job, the on-request compute and the recap endpoints (which
    /// answer 404 while it is off).
    /// </summary>
    public bool Enabled { get; set; }

    public int Year { get; set; } = 2026;

    /// <summary>The UTC hour of the nightly run after the first. 09:00 UTC is the middle of the night for US users.</summary>
    public int RunHourUtc { get; set; } = 9;

    public int BatchSize { get; set; } = 200;

    /// <summary>Pause between batches, so the run leaves the S0 database room for requests.</summary>
    public TimeSpan BatchDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Pause after each user's calculation (several analytics queries each).</summary>
    public TimeSpan PerUserDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// A run stops computing users after this long. The users it did not reach are the least
    /// recently computed, so the next run, <see cref="ResumeAfter"/> later, starts with them.
    /// </summary>
    public TimeSpan MaxRunDuration { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How soon the job runs again after a run that stopped at <see cref="MaxRunDuration"/>.</summary>
    public TimeSpan ResumeAfter { get; set; } = TimeSpan.FromHours(1);
}
