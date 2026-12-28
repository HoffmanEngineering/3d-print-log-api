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

    /// <summary>
    /// The workspace a credential is bound to (a device token, a Spoolman connection), or null for
    /// a sign-in or a user API key, which reach every workspace their user belongs to.
    /// </summary>
    public static long? BoundWorkspaceId(System.Security.Claims.ClaimsPrincipal user) =>
        user.FindFirst(WorkspaceId)?.Value is { } value
        && long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
}

/// <summary>The request header the web app uses to pick the active workspace.</summary>
public static class WorkspaceHeader
{
    public const string Name = "X-Workspace";
}
