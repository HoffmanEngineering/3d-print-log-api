using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace PrintLogApi.YearRecaps;

/// <summary>
/// Nightly Year in Prints snapshots (spec §5.1), shaped like <c>PrinterPopularityJob</c>. The
/// first tick, five minutes after start, runs whenever no run has completed today (UTC), judged
/// by the community row's <c>ComputedAt</c>: a deploy produces the first snapshot without waiting
/// for <see cref="YearRecapOptions.RunHourUtc"/>. Later ticks run at that hour. Does nothing while
/// <see cref="YearRecapOptions.Enabled"/> is off or once the year's community row is final. A
/// failed tick is logged and the loop carries on.
/// </summary>
public sealed class YearRecapJob(
    IServiceScopeFactory scopeFactory,
    IOptions<YearRecapOptions> options,
    TimeProvider timeProvider,
    ILogger<YearRecapJob> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, timeProvider, stoppingToken);
            var firstTick = true;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunIfDueAsync(timeProvider.GetUtcNow(), firstTick, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Year recap job failed");
                }

                firstTick = false;
                var now = timeProvider.GetUtcNow();
                await Task.Delay(NextRun(now, options.Value.RunHourUtc) - now, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>The next <paramref name="hourUtc"/>:00 UTC strictly after <paramref name="now"/>.</summary>
    internal static DateTimeOffset NextRun(DateTimeOffset now, int hourUtc)
    {
        var utc = now.ToUniversalTime();
        var today = new DateTimeOffset(utc.Year, utc.Month, utc.Day, Math.Clamp(hourUtc, 0, 23), 0, 0, TimeSpan.Zero);
        return today > utc ? today : today.AddDays(1);
    }

    /// <summary>
    /// Runs the snapshot for <see cref="YearRecapOptions.Year"/> unless it is off, final, or (on
    /// the first tick) already ran today. Returns whether it ran.
    /// </summary>
    public async Task<bool> RunIfDueAsync(DateTimeOffset now, bool firstTick, CancellationToken ct)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return false;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var community = await db.YearRecapCommunities.AsNoTracking()
            .Where(c => c.Year == settings.Year)
            .Select(c => new { c.IsFinal, c.ComputedAt })
            .SingleOrDefaultAsync(ct);
        if (community is { IsFinal: true })
        {
            return false;
        }

        if (firstTick && community is not null && community.ComputedAt.UtcDateTime.Date == now.UtcDateTime.Date)
        {
            return false;
        }

        await scope.ServiceProvider.GetRequiredService<YearRecapSnapshotService>().RunAsync(settings.Year, now, ct);
        return true;
    }
}
