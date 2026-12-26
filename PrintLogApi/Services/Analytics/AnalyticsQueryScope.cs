using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.Analytics;

namespace PrintLogApi.Services.Analytics;

/// <summary>
/// The one place the analytics tenant boundary and the shared filter clauses are expressed.
///
/// Every analytics endpoint starts here. Divergence between two endpoints' scoping is a
/// tenant-isolation bug, not a cosmetic one, so the rule is written once and tested once.
/// The boundary is a workspace: every member's prints on the workspace's printers (a print
/// belongs to its printer's workspace). Filter ids outside the workspace are NOT rejected: they
/// simply match nothing, which is what stops the endpoint being used to probe whether another
/// workspace's printer exists.
/// </summary>
public static class AnalyticsQueryScope
{
    public static IQueryable<Print> ForWorkspace(
        IQueryable<Print> prints,
        long workspaceId,
        AnalyticsFilter filter,
        DateTimeOffset? from,
        DateTimeOffset? to)
    {
        var scoped = prints.Where(p => p.Printer.WorkspaceId == workspaceId);

        // Half-open [from, to). Undated prints fall out of a ranged query by construction,
        // because a null StartDate satisfies neither comparison.
        if (from.HasValue && to.HasValue)
            scoped = scoped.Where(p => p.StartDate >= from.Value && p.StartDate < to.Value);

        // Each id filter carries its OWN workspace predicate rather than trusting that the
        // parent print's workspace implies a spool in it. The write paths do validate it, so a
        // cross-workspace reference should not exist — but matching that habit is what keeps a
        // future write path, an import, or a manual data fix from silently turning one of these
        // filters into a probe for another workspace's ids.
        if (filter.PrinterIds.Count > 0)
            scoped = scoped.Where(p =>
                p.Printer.WorkspaceId == workspaceId && filter.PrinterIds.Contains(p.PrinterId));
        if (filter.ProjectIds.Count > 0)
            scoped = scoped.Where(p => p.ProjectId.HasValue && filter.ProjectIds.Contains(p.ProjectId.Value));
        if (filter.Statuses.Count > 0)
            scoped = scoped.Where(p => filter.Statuses.Contains(p.Status));
        if (filter.FilamentIds.Count > 0)
            scoped = scoped.Where(p => p.FilamentUsage!.Any(pf =>
                pf.FilamentId.HasValue
                && pf.Filament!.WorkspaceId == workspaceId
                && filter.FilamentIds.Contains(pf.FilamentId.Value)));

        return scoped;
    }
}
