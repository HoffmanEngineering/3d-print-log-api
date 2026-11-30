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

/// <summary>What a nightly run did. <see cref="Complete"/> is false when it stopped at <see cref="YearRecapOptions.MaxRunDuration"/>.</summary>
public sealed record YearRecapRunResult(int Computed, int Failed, bool Complete);

/// <summary>
/// Writes <see cref="YearRecap"/> snapshots (spec §5.1): the whole community in
/// <see cref="RunAsync"/> (the nightly job), or one user on request in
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

    /// <summary>
    /// How long after the user's local year ends the snapshot stays open: a bridge that uploads
    /// late, or a print started on Dec 31 and logged when it finishes, still counts.
    /// </summary>
    public static readonly TimeSpan FinalGrace = TimeSpan.FromDays(3);

    /// <summary>A user the on-request path found nothing for is not tried again for this long.</summary>
    public static readonly TimeSpan OnRequestInterval = TimeSpan.FromHours(1);

    /// <summary>A stored, not-final row older than this is recomputed on request (the job normally keeps it fresher).</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(24);

    /// <summary>More failures than this (or than 5% of the users) and a run deletes nothing: something is broken, not the users.</summary>
    public const int MaxFailuresForCleanup = 50;

    /// <summary>Every zone's year has ended by noon UTC on Jan 1 (the last zone is UTC-12); every user's grace has passed three days later.</summary>
    public static DateTimeOffset CommunityFinalAt(int year) => new DateTimeOffset(year + 1, 1, 1, 12, 0, 0, TimeSpan.Zero) + FinalGrace;

    /// <summary>
    /// Computes every eligible user not yet final, least recently computed first, in batches; then
    /// removes the rows of users found ineligible; then the community row and each row's
    /// percentiles. One user's failure is logged and skipped, and their row is kept. A run that
    /// passes <see cref="YearRecapOptions.MaxRunDuration"/> stops computing and deletes nothing;
    /// the next run starts with the users it did not reach.
    /// </summary>
    public async Task<YearRecapRunResult> RunAsync(int year, DateTimeOffset now, CancellationToken ct)
    {
        var settings = options.Value;
        var batchSize = Math.Max(1, settings.BatchSize);
        var startedAt = timeProvider.GetUtcNow();
        bool OutOfTime() => timeProvider.GetUtcNow() - startedAt >= settings.MaxRunDuration;

        var candidates = (await CandidatesAsync(year, ct)).ToHashSet();
        var existing = await db.YearRecaps.AsNoTracking()
            .Where(r => r.Year == year)
            .Select(r => new { r.UserId, r.IsFinal, r.ComputedAt })
            .ToListAsync(ct);
        var finalBefore = existing.Where(r => r.IsFinal).Select(r => r.UserId).ToHashSet();
        var lastComputed = existing.ToDictionary(r => r.UserId, r => r.ComputedAt);
        var pending = candidates
            .Where(id => !finalBefore.Contains(id))
            .OrderBy(id => lastComputed.TryGetValue(id, out var at) ? at : DateTimeOffset.MinValue)
            .ThenBy(id => id)
            .ToList();

        var computed = 0;
        var failed = 0;
        var complete = true;
        var ineligible = new HashSet<long>();
        foreach (var batch in pending.Chunk(batchSize))
        {
            if (OutOfTime())
            {
                complete = false;
                break;
            }

            var zones = await EmailUserZones.LoadAsync(db, batch, ct);
            foreach (var userId in batch)
            {
                if (OutOfTime())
                {
                    complete = false;
                    break;
                }

                try
                {
                    var zone = ZoneFor(zones.GetValueOrDefault(userId));
                    var stats = await calculator.ComputeAsync(userId, year, zone, now, ct);
                    if (stats is null)
                    {
                        ineligible.Add(userId);
                    }
                    else
                    {
                        await SaveAsync(userId, year, stats, IsUserFinal(year, zone, now), now, ct);
                        computed++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed++;
                    logger.LogError(ex, "Year recap failed for user {UserId}", userId);
                }
                finally
                {
                    db.ChangeTracker.Clear();
                }

                await PauseAsync(settings.PerUserDelay, ct);
            }

            if (!complete)
            {
                break;
            }

            await PauseAsync(settings.BatchDelay, ct);
        }

        if (!complete)
        {
            logger.LogWarning("Year recap run for {Year} stopped after {Duration}; the next run resumes it", year, settings.MaxRunDuration);
        }
        else if (failed > MaxFailuresForCleanup || failed > pending.Count / 20)
        {
            logger.LogWarning("Year recap run for {Year} had {Failed} failures; removing no rows", year, failed);
        }
        else
        {
            var gone = existing
                .Where(r => !r.IsFinal && (!candidates.Contains(r.UserId) || ineligible.Contains(r.UserId)))
                .Select(r => r.UserId)
                .ToList();
            await RemoveStaleAsync(year, gone, batchSize, ct);
        }

        var community = await WriteCommunityAsync(year, now, final: complete && failed == 0 && now >= CommunityFinalAt(year), ct);
        await FillPercentilesAsync(year, community, finalBefore, batchSize, settings.BatchDelay, ct);

        logger.LogInformation("Year recap run wrote {Count} users ({Failed} failed, complete: {Complete}) for {Year}", computed, failed, complete, year);
        return new YearRecapRunResult(computed, failed, complete);
    }

    /// <summary>
    /// The user's snapshot for a request: the stored row, recomputed first when there is none,
    /// when it is not final and older than <see cref="RefreshAfter"/>, or when it was computed
    /// before the user's local year ended and that has now passed. A user with nothing to show is
    /// remembered for <see cref="OnRequestInterval"/>; percentiles stay as stored until the nightly
    /// run. Null when the user has no recap (or it is withdrawn).
    /// </summary>
    public async Task<YearRecap?> ComputeOneAsync(long userId, int year, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.YearRecaps.SingleOrDefaultAsync(r => r.UserId == userId && r.Year == year, ct);
        if (row is { IsFinal: true })
        {
            return Visible(row);
        }

        var zone = ZoneFor(await EmailUserZones.LoadAsync(db, userId, ct));
        if (row is not null && !NeedsRefresh(row, year, zone, now))
        {
            return Visible(row);
        }

        var missKey = $"year-recap:miss:{userId}:{year}";
        if (cache.TryGetValue(missKey, out _))
        {
            return Visible(row);
        }

        // One EXISTS over the padded year gates the calculator: the UI banner asks on every
        // session, and most users with nothing to show have no print near the year at all.
        var (start, end) = PaddedYear(year);
        var eligible = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == userId
                && u.DeactivationDateTime == null
                && db.Prints.Any(p => p.CreatedById == userId && p.StartDate >= start && p.StartDate < end), ct);
        var stats = eligible ? await calculator.ComputeAsync(userId, year, zone, now, ct) : null;
        if (stats is null)
        {
            cache.Set(missKey, true, new MemoryCacheEntryOptions()
                .SetSize(CacheBudget.SmallEntryBytes)
                .SetAbsoluteExpiration(OnRequestInterval));
            return Visible(row);
        }

        db.ChangeTracker.Clear();
        return Visible(await SaveAsync(userId, year, stats, IsUserFinal(year, zone, now), now, ct));
    }

    private static bool NeedsRefresh(YearRecap row, int year, TimeZoneInfo zone, DateTimeOffset now)
    {
        var yearEnd = YearRecapCalculator.LocalYear(year, zone).To;
        return row.ComputedAt <= now - RefreshAfter || (row.ComputedAt < yearEnd && now >= yearEnd);
    }

    private static YearRecap? Visible(YearRecap? row) => row is { IsWithdrawn: true } ? null : row;

    /// <summary>True once <see cref="FinalGrace"/> has passed since the user's local year ended: the run that sees this writes the final snapshot.</summary>
    public static bool IsUserFinal(int year, TimeZoneInfo zone, DateTimeOffset now) => now >= YearRecapCalculator.LocalYear(year, zone).To + FinalGrace;

    private TimeZoneInfo ZoneFor(string? userZone) => EmailTimeZones.For(userZone, emailOptions.Value.DefaultTimeZone);

    /// <summary>
    /// Inserts or updates the user's row. An insert that loses a race with another writer (the
    /// on-request path during a nightly run, or a second tab) becomes an update of the row that won.
    /// </summary>
    private async Task<YearRecap> SaveAsync(long userId, int year, YearRecapStats stats, bool final, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.YearRecaps.SingleOrDefaultAsync(r => r.UserId == userId && r.Year == year, ct);
        var written = Apply(row, userId, year, stats, final, now);
        try
        {
            await db.SaveChangesAsync(ct);
            return written;
        }
        catch (DbUpdateException) when (row is null)
        {
            db.ChangeTracker.Clear();
            row = await db.YearRecaps.SingleAsync(r => r.UserId == userId && r.Year == year, ct);
            written = Apply(row, userId, year, stats, final, now);
            await db.SaveChangesAsync(ct);
            return written;
        }
    }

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
        else if (row.StatsJson != json || row.PersonaKey != persona || row.IsWithdrawn)
        {
            row.StatsJson = json;
            row.PersonaKey = persona;
            row.Version++;
        }

        row.IsWithdrawn = false;
        row.ComputedAt = now;
        row.IsFinal = final;
        return row;
    }

    /// <summary>The UTC year widened by <see cref="ZonePadding"/> each side; UTC offsets, so SQLite's text comparison holds.</summary>
    private static (DateTimeOffset Start, DateTimeOffset End) PaddedYear(int year)
        => (new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero) - ZonePadding,
            new DateTimeOffset(year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero) + ZonePadding);

    /// <summary>
    /// Users with a print in the padded UTC year who are not pending deletion. The padding lets in
    /// users whose prints are all just outside their own local year; the calculator returns null
    /// for those.
    /// </summary>
    private async Task<List<long>> CandidatesAsync(int year, CancellationToken ct)
    {
        var (start, end) = PaddedYear(year);
        return await db.Users.AsNoTracking()
            .Where(u => u.DeactivationDateTime == null
                && db.Prints.Any(p => p.CreatedById == u.Id && p.StartDate >= start && p.StartDate < end))
            .Select(u => u.Id)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Rows (not final) of users this run found ineligible: no print in their year, or pending
    /// deletion. A published row is withdrawn rather than deleted, so its link and the user's
    /// choices survive; it stays hidden until the user has prints again.
    /// </summary>
    private async Task RemoveStaleAsync(int year, List<long> userIds, int batchSize, CancellationToken ct)
    {
        foreach (var batch in userIds.Chunk(batchSize))
        {
            await db.YearRecaps
                .Where(r => r.Year == year && !r.IsFinal && batch.Contains(r.UserId) && r.PublicSlug != null && !r.IsWithdrawn)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsWithdrawn, true).SetProperty(r => r.IsPublic, false), ct);
            await db.YearRecaps
                .Where(r => r.Year == year && !r.IsFinal && batch.Contains(r.UserId) && r.PublicSlug == null)
                .ExecuteDeleteAsync(ct);
        }
    }

    private async Task<YearRecapCommunityStats> WriteCommunityAsync(int year, DateTimeOffset now, bool final, CancellationToken ct)
    {
        var users = (await db.YearRecaps.AsNoTracking()
                .Where(r => r.Year == year && !r.IsWithdrawn)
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
        row.IsFinal = final;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return stats;
    }

    /// <summary>The second write per row: percentiles against the community just computed. Rows final before this run are left alone.</summary>
    private async Task FillPercentilesAsync(int year, YearRecapCommunityStats community, HashSet<long> finalBefore, int batchSize, TimeSpan delay, CancellationToken ct)
    {
        var ids = (await db.YearRecaps.AsNoTracking()
                .Where(r => r.Year == year && !r.IsWithdrawn)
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
