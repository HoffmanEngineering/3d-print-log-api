using System.Globalization;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Extensions;
using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Analytics;

namespace PrintLogApi.Services.Analytics;

/// <summary>
/// The Printers tab. Printer ownership is Printer.UserId — Printer is not a TimestampEntity
/// and has no CreatedById — and maintenance is scoped through its printer, so a maintenance
/// row can never reach a user who does not own the machine it belongs to.
/// </summary>
public sealed class PrinterAnalyticsService(PrintLogContext context, TimeProvider timeProvider)
    : IPrinterAnalyticsService
{
    public const int MaxMaintenanceEvents = 500;

    /// <summary>
    /// Whether the maintenance-totals read would materialize too much. Extracted as a pure
    /// predicate so the boundary is testable without seeding twenty thousand rows — a guard
    /// that can only be exercised by data nobody will seed is a guard nobody verifies.
    /// Inclusive: exactly MaxSeriesRows is allowed.
    /// </summary>
    public static bool ShouldSkipMaintenanceTotals(int rowCount) =>
        rowCount > AnalyticsService.MaxSeriesRows;

    public async Task<PrintersResponse> GetPrinters(long userId, long workspaceId, AnalyticsFilter filter, CancellationToken ct)
    {
        // ONE clock read per request, taken here at the entry point and threaded down. A
        // request can compute two windows (current and previous), and each of those closes an
        // open end at "now" — reading the clock per computation would let a single response
        // measure its two halves against two different instants.
        var now = timeProvider.GetUtcNow();

        var current = await Compute(userId, workspaceId, filter, now, ct);

        var previousFilter = PreviousWindow.For(filter, now);
        if (previousFilter is null) return current;

        var previousFleet = await PreviousFleetUtilization(workspaceId, previousFilter, ct);

        // Fleet utilization is the tab's only scalar tile; the per-printer rows are a table,
        // not tiles, and a delta column there is a different feature.
        return current with
        {
            FleetUtilizationPercent = current.FleetUtilizationPercent with
            {
                Previous = PreviousWindow.Usable(previousFleet),
            },
        };
    }

    /// <summary>
    /// The previous window's fleet utilization, which is all the tab shows of it: no
    /// per-printer stats, costs, maintenance or series. The same rules as the current window,
    /// through the same helpers. Null when it cannot be measured, or is over the row cap.
    /// </summary>
    private async Task<double?> PreviousFleetUtilization(
        long workspaceId, AnalyticsFilter filter, CancellationToken ct)
    {
        // PreviousWindow only ever produces a filter with both dates set.
        if (!filter.HasRange) return null;
        var from = filter.FromDate.Value;
        var to = filter.ToDate.Value;

        var scoped = AnalyticsQueryScope.ForWorkspace(
            context.Prints.AsNoTracking(), workspaceId, filter, from, to);

        // Only printers with a print that STARTED in the window count towards the average: an
        // idle machine is excluded, even one still finishing a print from before it. A ranged
        // scope holds dated prints only, so these counts add up to the one the row cap bounds.
        var counts = await scoped
            .GroupBy(p => new { p.PrinterId, p.Printer.WorkspaceId })
            .Select(g => new { g.Key.PrinterId, g.Key.WorkspaceId, Count = g.Count() })
            .ToListAsync(ct);
        if (counts.Sum(p => p.Count) > AnalyticsService.MaxSeriesRows) return null;

        var active = counts.Where(p => p.WorkspaceId == workspaceId).ToList();
        if (active.Count == 0) return null;

        var byPrinter = (await LoadUtilizationIntervals(workspaceId, filter, from, to, ct))
            .ToLookup(i => i.PrinterId);
        return FleetAverage(active.Select(p => Utilization(byPrinter[p.PrinterId], from, to)));
    }

    /// <summary>
    /// Share of the window a printer was printing. Reported only when it actually has a
    /// measurable interval: a printer whose prints all lack a duration would otherwise report a
    /// confident 0%, and be averaged into the fleet figure as an idle machine. "We do not know
    /// how long it ran" is not evidence that it did not run.
    /// </summary>
    private static double? Utilization(
        IEnumerable<(long PrinterId, DateTimeOffset Start, int Duration, int Count)> intervals,
        DateTimeOffset from, DateTimeOffset to)
    {
        var windowSeconds = Math.Max(0, (to - from).TotalSeconds);
        var measurable = intervals.Where(i => i.Duration > 0).ToList();
        if (measurable.Count == 0 || windowSeconds <= 0) return null;

        var union = IntervalUnion.UnionSeconds(
            measurable.Select(i => (i.Start, i.Start.AddSeconds(i.Duration))), from, to);
        return Math.Min(100.0, 100.0 * union / windowSeconds);
    }

    /// <summary>
    /// AVERAGES per-printer figures and never sums them. Callers pass active printers only, so a
    /// dormant machine does not drag the fleet toward zero.
    /// </summary>
    private static double? FleetAverage(IEnumerable<double?> activeUtilizations)
    {
        var known = activeUtilizations.OfType<double>().ToList();
        return known.Count == 0 ? null : known.Average();
    }

    /// <param name="now">
    /// The caller's single clock read. A filter with no ToDate means "up to now", so this is
    /// what closes the window — it is a parameter rather than a field read so that the two
    /// computations behind one response cannot disagree about when "now" was.
    /// </param>
    private async Task<PrintersResponse> Compute(
        long userId, long workspaceId, AnalyticsFilter filter, DateTimeOffset now, CancellationToken ct)
    {
        filter.TryResolveTimeZone(out var zone);
        zone ??= TimeZoneInfo.Utc;
        var granularity = filter.ResolveGranularity();

        var scoped = AnalyticsQueryScope.ForWorkspace(
            context.Prints.AsNoTracking(), workspaceId, filter, filter.FromDate, filter.ToDate);

        var coverage = new CoverageBuilder("printers");

        var owned = context.Printers.AsNoTracking().Where(p => p.WorkspaceId == workspaceId);
        if (filter.PrinterIds.Count > 0)
            owned = owned.Where(p => filter.PrinterIds.Contains(p.Id));

        var printers = await owned
            .Select(p => new { p.Id, p.Name, p.Make, p.Model })
            .ToListAsync(ct);
        coverage.Total = printers.Count;

        // Per printer, in SQL. The material sum is PrintMetrics.OwnedMaterialMgExpr, spliced in
        // as the Func g.Sum takes; the durations stay inline.
        var stats = await scoped
            .GroupBy(p => p.PrinterId)
            .SelectWith((g, material, milliliters) => new
            {
                PrinterId = g.Key,
                PrintCount = g.Count(),
                Success = g.Count(p => p.Status == Print.PrintStatus.Success),
                Resolved = g.Count(p =>
                    p.Status == Print.PrintStatus.Success ||
                    p.Status == Print.PrintStatus.PartialSuccess ||
                    p.Status == Print.PrintStatus.Failed ||
                    p.Status == Print.PrintStatus.Cancelled),
                // Prints with a RESOLVABLE duration. This is the average's denominator:
                // dividing by every print would treat "no duration recorded" as a real
                // observation of zero and drag the average down.
                DurationCount = g.Count(p =>
                    (p.PrintTimeInSeconds.HasValue && p.PrintTimeInSeconds > 0) ||
                    (p.EstimatedPrintTimeInSeconds.HasValue && p.EstimatedPrintTimeInSeconds > 0)),
                DurationSeconds = g.Sum(p =>
                    (long)(p.PrintTimeInSeconds.HasValue && p.PrintTimeInSeconds > 0 ? p.PrintTimeInSeconds.Value
                    : p.EstimatedPrintTimeInSeconds.HasValue && p.EstimatedPrintTimeInSeconds > 0 ? p.EstimatedPrintTimeInSeconds.Value
                    : 0)),
                // `no linked spool OR an owned one`, not `linked AND owned` — an unlinked
                // usage row is legitimate untracked material under the rowSum + other rule.
                MaterialMg = g.Sum(material),
                // Resin by volume (#294), on the same ownership rule.
                MaterialMl = g.Sum(milliliters),
            }, PrintMetrics.OwnedMaterialMgExpr, PrintMetrics.OwnedMaterialMlExpr)
            .ToDictionaryAsync(x => x.PrinterId, ct);

        // Intervals for utilization, plus the per-bucket time series: both need per-print
        // (start, duration), so they share one bounded read.
        // A single targeted COUNT, deliberately not AnalyticsPrintCounts: this is the only
        // count this method needs over `scoped`, so the shared aggregate would compute three
        // more numbers to save no round-trip at all.
        var datedCount = await scoped.CountAsync(p => p.StartDate != null, ct);
        var seriesTruncated = datedCount > AnalyticsService.MaxSeriesRows;

        var intervals = seriesTruncated
            ? new List<(long PrinterId, DateTimeOffset Start, int Duration, int Count)>()
            : (await scoped
                .Where(p => p.StartDate != null)
                .GroupBy(p => new
                {
                    p.PrinterId,
                    p.StartDate,
                    Duration = p.PrintTimeInSeconds.HasValue && p.PrintTimeInSeconds > 0
                        ? p.PrintTimeInSeconds.Value
                        : p.EstimatedPrintTimeInSeconds.HasValue && p.EstimatedPrintTimeInSeconds > 0
                            ? p.EstimatedPrintTimeInSeconds.Value
                            : 0,
                })
                .Select(g => new { g.Key.PrinterId, g.Key.StartDate, g.Key.Duration, Count = g.Count() })
                .ToListAsync(ct))
                // Element names spelled out: `x.StartDate!.Value` infers no name, which would
                // silently drop `Start` from the tuple type the rest of this method reads.
                .Select(x => (
                    PrinterId: x.PrinterId,
                    Start: x.StartDate!.Value,
                    Duration: x.Duration,
                    Count: x.Count))
                .ToList();

        if (seriesTruncated) coverage.Exclude(ExclusionReason.RowCapExceeded, datedCount);
        coverage.Exclude(ExclusionReason.DurationMissing,
            intervals.Where(i => i.Duration <= 0).Sum(i => i.Count));

        var windowFrom = filter.FromDate
            ?? (intervals.Count > 0 ? intervals.Min(i => i.Start) : now);
        var windowTo = filter.ToDate ?? now;

        var utilizationIntervals = seriesTruncated
            ? new List<(long PrinterId, DateTimeOffset Start, int Duration, int Count)>()
            : await LoadUtilizationIntervals(workspaceId, filter, windowFrom, windowTo, ct);

        var maintenance = await LoadMaintenance(workspaceId, filter, zone, coverage, ct);

        // Money comes from its OWN uncapped read. Summing the capped event list would make a
        // user past 500 entries under-report their spend with nothing on screen to say so.
        var maintenanceByPrinter = await LoadMaintenanceTotals(workspaceId, filter, coverage, ct);

        var costProjection = await AnalyticsCostProjection.Project(context, userId, workspaceId, scoped, ct);
        if (costProjection.RowCapExceeded)
            coverage.Exclude(ExclusionReason.RowCapExceeded, costProjection.PrintCount);
        else
            foreach (var (reason, count) in AnalyticsCostProjection.CountExclusions(costProjection.Prints))
                coverage.Exclude(reason, count);

        var costByPrinter = costProjection.Prints
            .GroupBy(p => p.PrinterId)
            .ToDictionary(
                g => g.Key,
                g => g.Any(p => p.Total.HasValue) ? g.Sum(p => p.Total ?? 0m) : (decimal?)null);

        var rows = new List<PrinterRow>(printers.Count);
        foreach (var printer in printers)
        {
            stats.TryGetValue(printer.Id, out var s);
            var printCount = s?.PrintCount ?? 0;
            var seconds = s?.DurationSeconds ?? 0;

            // Empty over the row cap, so utilization is then null rather than partial.
            var utilization = Utilization(
                utilizationIntervals.Where(i => i.PrinterId == printer.Id), windowFrom, windowTo);

            maintenanceByPrinter.TryGetValue(printer.Id, out var maintenanceCost);
            var printHours = seconds / 3600.0;

            rows.Add(new PrinterRow(
                PrinterId: printer.Id,
                Name: string.IsNullOrWhiteSpace(printer.Name)
                    ? $"{printer.Make} {printer.Model}".Trim()
                    : printer.Name,
                IsIdle: printCount == 0,
                PrintCount: printCount,
                SuccessRatePercent: s is null || s.Resolved == 0 ? null : 100.0 * s.Success / s.Resolved,
                PrintTimeSeconds: seconds,
                MaterialMg: s?.MaterialMg ?? 0,
                // Denominator is prints with a RECORDED duration, not every print: the
                // numerator only ever sums positive durations, so dividing by the full
                // count would silently average in zeroes nobody entered.
                AvgDurationSeconds: (s?.DurationCount ?? 0) == 0
                    ? null
                    : (double)seconds / s!.DurationCount,
                Cost: costByPrinter.TryGetValue(printer.Id, out var cost) ? cost : null,
                MaintenanceCost: maintenanceCost,
                UtilizationPercent: utilization,
                // Cost of ownership per hour actually printed. Undefined with no print hours:
                // dividing by zero would report an infinite cost for an idle machine.
                CostPerPrintHour: maintenanceCost.HasValue && printHours > 0
                    ? (double)maintenanceCost.Value / printHours
                    : null,
                MaterialMl: PrintMetrics.RoundMl(s?.MaterialMl)));
        }

        rows = rows.OrderByDescending(r => r.PrintCount).ThenBy(r => r.PrinterId).ToList();
        coverage.Counted = rows.Count(r => !r.IsIdle);

        var active = rows.Where(r => !r.IsIdle && r.UtilizationPercent.HasValue).ToList();
        var fleet = new Metric(
            FleetAverage(active.Select(r => r.UtilizationPercent)),
            null,
            new CoverageBuilder("printers") { Total = rows.Count, Counted = active.Count }.Build());

        var series = BuildSeries(intervals, filter, zone, granularity, windowFrom, windowTo);

        return new PrintersResponse(
            filter.FromDate, filter.ToDate, filter.TimeZone, granularity.ToString(),
            costProjection.Inputs.UserCurrency,
            rows, series, fleet, maintenance, coverage.Build());
    }

    /// <summary>
    /// Candidate intervals for utilization, selected by OVERLAP with the window rather than
    /// by start-inside-the-window.
    ///
    /// The main scoped query filters on StartDate >= from, which is right for the time
    /// series (it buckets by start) but wrong here: a ten-hour print beginning a minute
    /// before the window runs for ten hours *inside* it, and dropping it reports that time
    /// as idle. IntervalUnion is built to clip exactly this case; it just never saw the row.
    ///
    /// The lookback is derived, not guessed: the longest resolved duration this tenant has
    /// recorded is the furthest back a print could still overlap `from`. That keeps the
    /// candidate set exact and translatable on both SQL Server and SQLite, where an
    /// AddSeconds() comparison inside the predicate is not.
    /// </summary>
    private async Task<List<(long PrinterId, DateTimeOffset Start, int Duration, int Count)>>
        LoadUtilizationIntervals(
            long workspaceId, AnalyticsFilter filter,
            DateTimeOffset windowFrom, DateTimeOffset windowTo, CancellationToken ct)
    {
        // Same tenant and same filters, deliberately WITHOUT the range: the range is what
        // this method has to widen.
        var unranged = AnalyticsQueryScope.ForWorkspace(
            context.Prints.AsNoTracking(), workspaceId, filter, null, null)
            .Where(p => p.StartDate != null);

        // Projected as int? so this is a plain SQL MAX that yields NULL on an empty set.
        // DefaultIfEmpty(0) reads more naturally but does not translate, and EF throws
        // rather than falling back — which would have meant materializing every print.
        var maxDurationSeconds = await unranged
            .Select(p => (int?)(p.PrintTimeInSeconds.HasValue && p.PrintTimeInSeconds > 0
                ? p.PrintTimeInSeconds.Value
                : p.EstimatedPrintTimeInSeconds.HasValue && p.EstimatedPrintTimeInSeconds > 0
                    ? p.EstimatedPrintTimeInSeconds.Value
                    : 0))
            .MaxAsync(ct) ?? 0;

        if (maxDurationSeconds <= 0) return new();

        var candidateFrom = windowFrom.AddSeconds(-maxDurationSeconds);

        var candidates = unranged
            .Where(p => p.StartDate < windowTo && p.StartDate >= candidateFrom);

        // Bounded like every other second stage. Over the cap the caller already reports
        // RowCapExceeded and suppresses utilization rather than reporting a partial figure.
        if (await candidates.CountAsync(ct) > AnalyticsService.MaxSeriesRows) return new();

        return (await candidates
            .GroupBy(p => new
            {
                p.PrinterId,
                p.StartDate,
                Duration = p.PrintTimeInSeconds.HasValue && p.PrintTimeInSeconds > 0
                    ? p.PrintTimeInSeconds.Value
                    : p.EstimatedPrintTimeInSeconds.HasValue && p.EstimatedPrintTimeInSeconds > 0
                        ? p.EstimatedPrintTimeInSeconds.Value
                        : 0,
            })
            .Select(g => new { g.Key.PrinterId, g.Key.StartDate, g.Key.Duration, Count = g.Count() })
            .ToListAsync(ct))
            .Select(x => (
                PrinterId: x.PrinterId,
                Start: x.StartDate!.Value,
                Duration: x.Duration,
                Count: x.Count))
            .ToList();
    }

    private static IReadOnlyList<PrinterSeriesBucket> BuildSeries(
        IReadOnlyList<(long PrinterId, DateTimeOffset Start, int Duration, int Count)> intervals,
        AnalyticsFilter filter, TimeZoneInfo zone, AnalyticsGranularity granularity,
        DateTimeOffset windowFrom, DateTimeOffset windowTo)
    {
        if (windowTo <= windowFrom) return Array.Empty<PrinterSeriesBucket>();

        var buckets = TimeBucketer.BuildBuckets(windowFrom, windowTo, zone, granularity, DayOfWeek.Sunday);
        var accumulator = buckets.ToDictionary(b => b.Index, _ => new Dictionary<string, long>());

        foreach (var interval in intervals)
        {
            if (interval.Duration <= 0) continue;
            var index = TimeBucketer.IndexOf(buckets, interval.Start.ToUniversalTime());
            if (index < 0) continue;

            var key = interval.PrinterId.ToString(CultureInfo.InvariantCulture);
            var slot = accumulator[buckets[index].Index];
            slot[key] = (slot.TryGetValue(key, out var n) ? n : 0) + (long)interval.Duration * interval.Count;
        }

        return buckets
            .Select(b => new PrinterSeriesBucket(
                b.Index, b.LocalStart, (IReadOnlyDictionary<string, long>)accumulator[b.Index]))
            .ToList();
    }

    /// <summary>
    /// Scoped through the printer, so ownership is enforced by the join rather than by trust.
    /// Shared by both maintenance reads so the money and the event list can never be filtered
    /// differently.
    /// </summary>
    private IQueryable<PrinterMaintenance> MaintenanceQuery(long workspaceId, AnalyticsFilter filter)
    {
        var query = context.PrinterMaintenance.AsNoTracking()
            .Where(m => m.Printer.WorkspaceId == workspaceId && m.Done);

        if (filter.PrinterIds.Count > 0)
            query = query.Where(m => filter.PrinterIds.Contains(m.PrinterId));
        if (filter.HasRange)
            query = query.Where(m => m.Date >= filter.FromDate.Value && m.Date < filter.ToDate.Value);

        return query;
    }

    /// <summary>
    /// Per-printer maintenance spend over EVERY matching row — no cap. Two columns only, so
    /// the read stays cheap even for a heavy maintenance log. A pure SQL SUM is impossible:
    /// PriceValue is free text and must go through ParseInvariant.
    /// </summary>
    private async Task<Dictionary<long, decimal?>> LoadMaintenanceTotals(
        long workspaceId, AnalyticsFilter filter, CoverageBuilder coverage, CancellationToken ct)
    {
        var query = MaintenanceQuery(workspaceId, filter);

        // Uncapped relative to the 500-event DISPLAY limit, but still bounded: "we removed
        // one cap" is not a licence to materialize without limit (spec §6.4). Two narrow
        // columns make the ceiling generous, and exceeding it is reported rather than
        // silently truncating the money.
        var total = await query.CountAsync(ct);
        if (ShouldSkipMaintenanceTotals(total))
        {
            coverage.Exclude(ExclusionReason.RowCapExceeded, total);
            return new Dictionary<long, decimal?>();
        }

        var rows = await query
            .Select(m => new { m.PrinterId, m.PriceValue })
            .ToListAsync(ct);

        // Entered but unreadable is a different fact from never entered, and the Costs tab
        // already reports it this way.
        coverage.Exclude(
            ExclusionReason.PriceMissing,
            rows.Count(r => !string.IsNullOrWhiteSpace(r.PriceValue)
                && PrintCostCalculator.ParseInvariant(r.PriceValue) is null));

        return rows
            .Select(r => new { r.PrinterId, Cost = PrintCostCalculator.ParseInvariant(r.PriceValue) })
            .GroupBy(r => r.PrinterId)
            .ToDictionary(
                g => g.Key,
                g => g.Any(r => r.Cost.HasValue) ? g.Sum(r => r.Cost ?? 0m) : (decimal?)null);
    }

    private async Task<IReadOnlyList<MaintenanceEvent>> LoadMaintenance(
        long workspaceId, AnalyticsFilter filter, TimeZoneInfo zone, CoverageBuilder coverage, CancellationToken ct)
    {
        var query = MaintenanceQuery(workspaceId, filter);

        var total = await query.CountAsync(ct);
        if (total > MaxMaintenanceEvents)
            coverage.Exclude(ExclusionReason.RowCapExceeded, total - MaxMaintenanceEvents);

        var rows = await query
            .OrderByDescending(m => m.Date).ThenBy(m => m.Id)
            .Take(MaxMaintenanceEvents)
            .Select(m => new { m.Id, m.PrinterId, m.Date, m.Category, m.Description, m.PriceValue })
            .ToListAsync(ct);

        return rows
            .Select(m => new MaintenanceEvent(
                m.Id.ToString(),
                m.PrinterId,
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(m.Date, zone).DateTime),
                m.Category,
                m.Description,
                // ParseInvariant, not decimal.Parse: invariant culture, finite and
                // non-negative are already settled rules, and PriceValue is a free-text
                // string column that users can and do fill with anything.
                PrintCostCalculator.ParseInvariant(m.PriceValue)))
            .ToList();
    }
}
