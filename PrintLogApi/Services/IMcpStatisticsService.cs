using PrintLogApi.Mcp;
using PrintLogApi.Models;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

/// <summary>
/// Read-only, creator-only aggregate statistics for the MCP server. All aggregation runs in
/// SQL over the prints in the caller's active workspace; date ranges are inclusive UTC.
/// </summary>
public interface IMcpStatisticsService
{
    /// <summary>
    /// Per-printer statistics, paginated. Omit the date range for all-time; an explicit range is
    /// inclusive UTC and capped at 366 days. Ordering and paging happen in SQL.
    /// </summary>
    Task<McpPage<PrinterStatsItem>> GetPrinterStats(
        WorkspaceCaller caller, DateTimeOffset? from, DateTimeOffset? to, long? printerId,
        int page, int pageSize, CancellationToken ct);

    /// <summary>
    /// Print totals plus a full status breakdown. Omit the date range for all-time, which also
    /// includes prints with no start date (reported separately so the two reconcile).
    /// </summary>
    Task<PrintSummaryResult> GetPrintSummaryForMcp(
        WorkspaceCaller caller, DateTimeOffset? from, DateTimeOffset? to,
        Print.PrintStatus? status, CancellationToken ct);
}
