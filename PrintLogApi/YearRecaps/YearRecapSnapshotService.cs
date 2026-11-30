using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using PrintLogApi.Caching;
using PrintLogApi.Email;
using PrintLogApi.Email.Campaigns;
using PrintLogApi.Models;

namespace PrintLogApi.YearRecaps;

/// <summary>The per-user calculation, as a seam for the snapshot tests.</summary>
public interface IYearRecapCalculator
{
    Task<YearRecapStats?> ComputeAsync(long userId, int year, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// Writes <see cref="YearRecap"/> snapshots (spec §5.1): the whole community in
/// <see cref="RunAsync"/> (the nightly job), or one user on their first visit in
/// <see cref="ComputeOneAsync"/>.
/// </summary>
public sealed class YearRecapSnapshotService(
    PrintLogContext db,
    IYearRecapCalculator calculator,
    IMemoryCache cache,
    IOptions<YearRecapOptions> options,
    IOptions<EmailOptions> emailOptions,
    TimeProvider timeProvider,
    ILogger<YearRecapSnapshotService> logger)
{
    /// <summary>Wider than any zone's offset from UTC (+14h / -12h), so a padded UTC year holds every zone's local year.</summary>
    private static readonly TimeSpan ZonePadding = TimeSpan.FromHours(14);

    /// <summary>The on-request path computes a user at most this often.</summary>
    public static readonly TimeSpan OnRequestInterval = TimeSpan.FromHours(1);

    /// <summary>Every zone's year has ended by noon UTC on Jan 1 (the last zone is UTC-12).</summary>
    public static DateTimeOffset CommunityFinalAt(int year) => new(year + 1, 1, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Computes every eligible user not yet final, in batches, then the community row, then each
    /// row's percentiles. One user's failure is logged and skipped. Returns the users computed.
    /// </summary>
    public async Task<int> RunAsync(int year, DateTimeOffset now, CancellationToken ct)
    {
        var settings = options.Value;
        var batchSize = Math.Max(1, settings.BatchSize);

        var candidates = await CandidatesAsync(year, ct);
        var finalBefore = (await db.YearRecaps.AsNoTracking()
                .Where(r => r.Year == year && r.IsFinal)
                .Select(r => r.UserId)
                .ToListAsync(ct))
            .ToHashSet();
        var pending = candidates.Where(id => !finalBefore.Contains(id)).ToList();

        var computed = 0;
        var failed = 0;
        var withStats = new HashSet<long>(finalBefore);
        foreach (var batch in pending.Chunk(batchSize))
        {
            var zones = await EmailUserZones.LoadAsync(db, batch, ct);
            var rows = await db.YearRecaps
                .Where(r => r.Year == year && batch.Contains(r.UserId))
                .ToDictionaryAsync(r => r.UserId, ct);

            foreach (var userId in batch)
            {
                try
                {
                    var zone = ZoneFor(zones.GetValueOrDefault(userId));
                    var stats = await calculator.ComputeAsync(userId, year, zone, now, ct);
                    if (stats is null)
                    {
                        continue;
                    }

                    Apply(rows.GetValueOrDefault(userId), userId, year, stats, IsUserFinal(year, zone, now), now);
                    await db.SaveChangesAsync(ct);
                    withStats.Add(userId);
                    computed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed++;
                    logger.LogError(ex, "Year recap failed for user {UserId}", userId);
                    db.ChangeTracker.Clear();
                    rows = await db.YearRecaps
                        .Where(r => r.Year == year && batch.Contains(r.UserId))
                        .ToDictionaryAsync(r => r.UserId, ct);
                }
            }

            db.ChangeTracker.Clear();
            await PauseAsync(settings.BatchDelay, ct);
        }

        await RemoveStaleAsync(year, withStats, batchSize, ct);
        var community = await WriteCommunityAsync(year, now, ct);
        await FillPercentilesAsync(year, community, finalBefore, batchSize, settings.BatchDelay, ct);

        logger.LogInformation("Year recap run wrote {Count} users ({Failed} failed) for {Year}", computed, failed, year);
        return computed;
    }

    /// <summary>
    /// The user's snapshot, computed now if they have none: the first visit before the nightly run.
    /// At most once an hour per user (a user with nothing to show is remembered for the hour);
    /// percentiles stay as stored until the nightly run. Null when the user has no print in their year.
    /// </summary>
    public async Task<YearRecap?> ComputeOneAsync(long userId, int year, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.YearRecaps.SingleOrDefaultAsync(r => r.UserId == userId && r.Year == year, ct);
        if (row is not null && (row.IsFinal || row.ComputedAt > now - OnRequestInterval))
        {
            return row;
        }

        var missKey = $"year-recap:miss:{userId}:{year}";
        if (cache.TryGetValue(missKey, out _))
        {
            return row;
        }

        // One EXISTS over the padded year gates the calculator: the UI banner asks on every
        // session, and most users with nothing to show have no print near the year at all.
        var (start, end) = PaddedYear(year);
        var eligible = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == userId
                && u.DeactivationDateTime == null
                && db.Prints.Any(p => p.CreatedById == userId && p.StartDate >= start && p.StartDate < end), ct);
        var zone = ZoneFor(eligible ? await EmailUserZones.LoadAsync(db, userId, ct) : null);
        var stats = eligible ? await calculator.ComputeAsync(userId, year, zone, now, ct) : null;
        if (stats is null)
        {
            cache.Set(missKey, true, new MemoryCacheEntryOptions()
                .SetSize(CacheBudget.SmallEntryBytes)
                .SetAbsoluteExpiration(OnRequestInterval));
            return row;
        }

        var written = Apply(row, userId, year, stats, IsUserFinal(year, zone, now), now);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (row is null)
        {
            // The nightly run (or a second tab) inserted it first: theirs is as good as ours.
            db.ChangeTracker.Clear();
            return await db.YearRecaps.SingleOrDefaultAsync(r => r.UserId == userId && r.Year == year, ct);
        }

        return written;
    }

    /// <summary>True once the user's local year has ended: the run that sees this writes the final snapshot.</summary>
    public static bool IsUserFinal(int year, TimeZoneInfo zone, DateTimeOffset now) => now >= YearRecapCalculator.LocalYear(year, zone).To;

    private TimeZoneInfo ZoneFor(string? userZone) => EmailTimeZones.For(userZone, emailOptions.Value.DefaultTimeZone);

    /// <summary>
    /// Inserts or updates the row. The stored percentiles are carried into the new stats so the
    /// comparison sees only real changes: <see cref="YearRecap.Version"/> moves only when the
    /// stats or persona do.
    /// </summary>
    private YearRecap Apply(YearRecap? row, long userId, int year, YearRecapStats stats, bool final, DateTimeOffset now)
    {
        var previous = row is null ? null : YearRecapJson.ReadStats(row.StatsJson);
        stats = stats with { PrintsPercentile = previous?.PrintsPercentile, HoursPercentile = previous?.HoursPercentile };
        var json = YearRecapJson.Write(stats);
        var persona = PersonaRules.Choose(stats);

        if (row is null)
        {
            row = new YearRecap
            {
                UserId = userId,
                Year = year,
                StatsJson = json,
                PersonaKey = persona,
                Version = 1,
            };
            db.YearRecaps.Add(row);
        }
        else if (row.StatsJson != json || row.PersonaKey != persona)
        {
            row.StatsJson = json;
            row.PersonaKey = persona;
            row.Version++;
        }

        row.ComputedAt = now;
        row.IsFinal = final;
        return row;
    }

    /// <summary>
    /// Users with a print in the padded UTC year who are not pending deletion. The padding lets in
    /// users whose prints are all just outside their own local year; the calculator returns null
    /// for those.
    /// </summary>
    /// <summary>The UTC year widened by <see cref="ZonePadding"/> each side; UTC offsets, so SQLite's text comparison holds.</summary>
    private static (DateTimeOffset Start, DateTimeOffset End) PaddedYear(int year)
        => (new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero) - ZonePadding,
            new DateTimeOffset(year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero) + ZonePadding);

    private async Task<List<long>> CandidatesAsync(int year, CancellationToken ct)
    {
        var (start, end) = PaddedYear(year);
        return await db.Users.AsNoTracking()
            .Where(u => u.DeactivationDateTime == null
                && db.Prints.Any(p => p.CreatedById == u.Id && p.StartDate >= start && p.StartDate < end))
            .Select(u => u.Id)
            .OrderBy(id => id)
            .ToListAsync(ct);
    }

    /// <summary>Rows (not final) for users who no longer have a print in their year, or are pending deletion.</summary>
    private async Task RemoveStaleAsync(int year, HashSet<long> keep, int batchSize, CancellationToken ct)
    {
        var stale = (await db.YearRecaps.AsNoTracking()
                .Where(r => r.Year == year && !r.IsFinal)
                .Select(r => r.UserId)
                .ToListAsync(ct))
            .Where(id => !keep.Contains(id))
            .ToList();
        foreach (var batch in stale.Chunk(batchSize))
        {
            await db.YearRecaps.Where(r => r.Year == year && !r.IsFinal && batch.Contains(r.UserId)).ExecuteDeleteAsync(ct);
        }
    }

    private async Task<YearRecapCommunityStats> WriteCommunityAsync(int year, DateTimeOffset now, CancellationToken ct)
    {
        var users = (await db.YearRecaps.AsNoTracking()
                .Where(r => r.Year == year)
                .Select(r => new { r.StatsJson, r.PersonaKey })
                .ToListAsync(ct))
            .Select(r => (Stats: YearRecapJson.ReadStats(r.StatsJson), r.PersonaKey))
            .Where(r => r.Stats is not null)
            .Select(r => (r.Stats!, r.PersonaKey))
            .ToList();
        var stats = YearRecapCommunityStats.From(users);

        var row = await db.YearRecapCommunities.SingleOrDefaultAsync(c => c.Year == year, ct);
        if (row is null)
        {
            row = new YearRecapCommunity { Year = year };
            db.YearRecapCommunities.Add(row);
        }

        row.StatsJson = YearRecapJson.Write(stats);
        row.EligibleUsers = stats.EligibleUsers;
        row.ComputedAt = now;
        row.IsFinal = now >= CommunityFinalAt(year);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return stats;
    }

    /// <summary>The second write per row: percentiles against the community just computed. Rows final before this run are left alone.</summary>
    private async Task FillPercentilesAsync(int year, YearRecapCommunityStats community, HashSet<long> finalBefore, int batchSize, TimeSpan delay, CancellationToken ct)
    {
        var ids = (await db.YearRecaps.AsNoTracking()
                .Where(r => r.Year == year)
                .Select(r => r.UserId)
                .OrderBy(id => id)
                .ToListAsync(ct))
            .Where(id => !finalBefore.Contains(id))
            .ToList();

        foreach (var batch in ids.Chunk(batchSize))
        {
            var rows = await db.YearRecaps.Where(r => r.Year == year && batch.Contains(r.UserId)).ToListAsync(ct);
            foreach (var row in rows)
            {
                if (YearRecapJson.ReadStats(row.StatsJson) is not { } stats)
                {
                    continue;
                }

                var updated = stats with
                {
                    PrintsPercentile = YearRecapCommunityStats.Percentile(stats.PrintCount, community.PrintsBreakpoints, community.EligibleUsers),
                    HoursPercentile = YearRecapCommunityStats.Percentile(stats.PrintHours, community.HoursBreakpoints, community.EligibleUsers),
                };
                if (!SamePercentiles(updated, stats))
                {
                    row.StatsJson = YearRecapJson.Write(updated);
                    row.Version++;
                }
            }

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            await PauseAsync(delay, ct);
        }
    }

    // Records compare their list members by reference, so compare the two fields that can change.
    private static bool SamePercentiles(YearRecapStats a, YearRecapStats b)
        => a.PrintsPercentile == b.PrintsPercentile && a.HoursPercentile == b.HoursPercentile;

    private Task PauseAsync(TimeSpan delay, CancellationToken ct)
        => delay > TimeSpan.Zero ? Task.Delay(delay, timeProvider, ct) : Task.CompletedTask;
}
