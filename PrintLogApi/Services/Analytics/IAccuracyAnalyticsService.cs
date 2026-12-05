using PrintLogApi.Models.DTOs.Analytics;

namespace PrintLogApi.Services.Analytics;

public interface IAccuracyAnalyticsService
{
    /// <summary>Over the prints in <paramref name="workspaceId"/>; cost settings are <paramref name="userId"/>'s.</summary>
    Task<AccuracyResponse> GetAccuracy(long userId, long workspaceId, AnalyticsFilter filter, CancellationToken ct);
}
