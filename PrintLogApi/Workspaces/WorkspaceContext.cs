using System.Globalization;
using PrintLogApi.Extensions;

namespace PrintLogApi.Workspaces;

/// <summary>
/// Resolves the caller once per request. The active workspace comes from the
/// <see cref="WorkspaceClaimTypes.WorkspaceId"/> claim, else the <see cref="WorkspaceHeader"/>
/// header, else the caller's personal workspace.
/// </summary>
public sealed class WorkspaceContext(IHttpContextAccessor accessor, IWorkspaceCallers callers) : IWorkspaceContext
{
    private Task<WorkspaceCaller?>? _caller;

    public Task<WorkspaceCaller?> GetCallerAsync(CancellationToken ct) => _caller ??= ResolveAsync(ct);

    private async Task<WorkspaceCaller?> ResolveAsync(CancellationToken ct)
    {
        var http = accessor.HttpContext;
        if (http?.User.GetUserId() is not { } userId)
        {
            return null;
        }

        var claim = http.User.FindFirst(WorkspaceClaimTypes.WorkspaceId)?.Value;
        var header = http.Request.Headers[WorkspaceHeader.Name].ToString();

        long? fromClaim = claim is null ? null : ParseOrThrow(claim);
        long? fromHeader = string.IsNullOrEmpty(header) ? null : ParseOrThrow(header);
        if (fromClaim is { } c && fromHeader is { } h && c != h)
        {
            throw new WorkspaceNotFoundException($"This credential belongs to workspace {c}, not {h}.");
        }

        return await callers.ForUserAsync(userId, fromClaim ?? fromHeader, ct);
    }

    private static long ParseOrThrow(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new WorkspaceNotFoundException("The workspace is not a workspace id.");
}
