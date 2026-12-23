namespace PrintLogApi.Workspaces;

/// <summary>The current request's caller and the workspace it acts in.</summary>
public interface IWorkspaceContext
{
    /// <summary>
    /// Null for an anonymous request. Throws <see cref="WorkspaceNotFoundException"/> when the
    /// request names a workspace the caller is not a member of.
    /// </summary>
    Task<WorkspaceCaller?> GetCallerAsync(CancellationToken ct);
}

/// <summary>Claims that pin a request to one workspace.</summary>
public static class WorkspaceClaimTypes
{
    /// <summary>
    /// Set by authentication that belongs to a workspace (device tokens, Spoolman). It wins over
    /// the header, and a header naming a different workspace is refused.
    /// </summary>
    public const string WorkspaceId = "printlog:workspace_id";
}

/// <summary>The request header the web app uses to pick the active workspace.</summary>
public static class WorkspaceHeader
{
    public const string Name = "X-Workspace";
}
