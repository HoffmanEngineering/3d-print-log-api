using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrintLogApi.Email;
using PrintLogApi.Email.Campaigns;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Analytics;
using PrintLogApi.Models.DTOs.YearRecaps;
using PrintLogApi.Services.Analytics;
using PrintLogApi.Workspaces;

namespace PrintLogApi.YearRecaps;

/// <summary>
/// A user's goals for a year (spec §8): at most one per metric, each with its year-to-date value
/// from the analytics overview over the user's local year, the same numbers the recap uses.
/// </summary>
public sealed class PrintGoalService(PrintLogContext db, IAnalyticsService analytics, IOptions<EmailOptions> emailOptions)
{
    public const decimal MinTarget = 1;
    public const decimal MaxCountTarget = 100_000;
    public const decimal MaxSuccessRateTarget = 100;

    /// <summary>The user's goals for <paramref name="year"/> with progress as of <paramref name="now"/>. Also read by the monthly recap.</summary>
    public async Task<IReadOnlyList<PrintGoalDto>> ProgressAsync(long userId, int year, DateTimeOffset now, CancellationToken ct)
    {
        var goals = await db.PrintGoals.AsNoTracking()
            .Where(g => g.UserId == userId && g.Year == year)
            .OrderBy(g => g.Metric)
            .Select(g => new { g.Metric, g.Target })
            .ToListAsync(ct);
        if (goals.Count == 0)
        {
            return [];
        }

        var zone = await ZoneAsync(userId, ct);
        var (from, to) = YearRecapCalculator.LocalYear(year, zone);
        if (now < to)
        {
            to = now.ToUniversalTime();
        }

        // The personal workspace (Phase 0); a user with none yet has no prints in one, and 0 names no workspace.
        var workspaceId = await PersonalWorkspaces.FindAsync(db, userId, ct) ?? 0;
        var tiles = from >= to
            ? null
            : (await analytics.GetOverview(userId, workspaceId, new AnalyticsFilter { FromDate = from, ToDate = to, TimeZone = zone.Id }, ct)).Tiles;

        return goals.Select(g => new PrintGoalDto(g.Metric, g.Target, g.Metric switch
        {
            PrintGoalMetric.Prints => tiles?.PrintCount.Value ?? 0,
            PrintGoalMetric.Hours => Math.Round((tiles?.PrintTimeSeconds.Value ?? 0) / 3600, 1),
            _ => Math.Round(tiles?.SuccessRatePercent.Value ?? 0, 1),
        })).ToList();
    }

    /// <summary>Null when valid, else the reason for the 400.</summary>
    public async Task<string?> ValidateAsync(long userId, int year, PrintGoalMetric? metric, decimal? target, DateTimeOffset now, CancellationToken ct)
    {
        var thisYear = EmailTimeZones.LocalDate(now, await ZoneAsync(userId, ct)).Year;
        if (year != thisYear && year != thisYear + 1)
        {
            return $"Goals can be set for {thisYear} or {thisYear + 1}.";
        }

        if (metric is null || !Enum.IsDefined(metric.Value))
        {
            return "Metric must be Prints (1), Hours (2) or SuccessRate (3).";
        }

        var max = metric == PrintGoalMetric.SuccessRate ? MaxSuccessRateTarget : MaxCountTarget;
        if (target is null || target < MinTarget || target > max)
        {
            return $"Target must be between {MinTarget} and {max:N0}.";
        }

        if (metric != PrintGoalMetric.SuccessRate && target != decimal.Truncate(target.Value))
        {
            return "Prints and Hours targets must be whole numbers.";
        }

        return null;
    }

    public async Task UpsertAsync(long userId, int year, PrintGoalMetric metric, decimal target, DateTimeOffset now, CancellationToken ct)
    {
        var goal = await db.PrintGoals.SingleOrDefaultAsync(g => g.UserId == userId && g.Year == year && g.Metric == metric, ct);
        if (goal is null)
        {
            db.PrintGoals.Add(new PrintGoal { UserId = userId, Year = year, Metric = metric, Target = target, CreatedAt = now });
        }
        else
        {
            goal.Target = target;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (goal is null)
        {
            // A concurrent request created it first: apply this target to that row.
            db.ChangeTracker.Clear();
            await db.PrintGoals.Where(g => g.UserId == userId && g.Year == year && g.Metric == metric)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.Target, target), ct);
        }
    }

    public Task<int> DeleteAsync(long userId, int year, PrintGoalMetric metric, CancellationToken ct)
        => db.PrintGoals.Where(g => g.UserId == userId && g.Year == year && g.Metric == metric).ExecuteDeleteAsync(ct);

    private async Task<TimeZoneInfo> ZoneAsync(long userId, CancellationToken ct)
        => EmailTimeZones.For(await EmailUserZones.LoadAsync(db, userId, ct), emailOptions.Value.DefaultTimeZone);
}
