using PrintLogApi.Models.DTOs.Analytics;

namespace PrintLogApi.Services.Analytics;

public interface ICostAnalyticsService
{
    /// <summary>Over the prints in <paramref name="workspaceId"/>; cost settings are <paramref name="userId"/>'s.</summary>
    Task<CostsResponse> GetCosts(long userId, long workspaceId, AnalyticsFilter filter, CancellationToken ct);
}
