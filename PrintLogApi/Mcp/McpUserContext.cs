using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using PrintLogApi.Extensions;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Mcp;

/// <summary>
/// Defense-in-depth accessors for the authenticated MCP user. Endpoint-level authorization
/// (McpAccess) already guarantees a mapped user; these guard the tool code paths too.
/// </summary>
public static class McpUserContext
{
    public static long RequireUserId(ClaimsPrincipal user) =>
        user.GetUserId() ?? throw McpToolException.Forbidden("A mapped user is required.");

    /// <summary>
    /// The workspace caller for an MCP request. Phase 0 acts in the personal workspace; choosing
    /// another arrives with the workspace-aware tools.
    /// </summary>
    public static Task<WorkspaceCaller> RequireCallerAsync(ClaimsPrincipal user, IWorkspaceCallers callers, CancellationToken ct) =>
        callers.ForUserAsync(RequireUserId(user), activeWorkspaceId: null, ct);

    public static bool IsCreator(long currentUserId, long recordCreatedById) =>
        currentUserId == recordCreatedById;

    /// <summary>
    /// A stable, non-reversible hash of the Auth0 subject for telemetry — never the raw
    /// subject or the internal user id.
    /// </summary>
    public static string HashSubject(ClaimsPrincipal? user)
    {
        var subject = user?.FindFirst(ClaimTypes.Upn)?.Value;
        if (string.IsNullOrEmpty(subject))
        {
            return "anonymous";
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(subject));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }
}
