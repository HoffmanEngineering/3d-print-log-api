using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// Who is asking and where: the user, their personal workspace, the workspace this request acts
/// in, and their role in every workspace they belong to. Services take this in place of a bare
/// user id.
/// </summary>
public sealed record WorkspaceCaller(
    long UserId,
    long PersonalWorkspaceId,
    long ActiveWorkspaceId,
    IReadOnlyDictionary<long, WorkspaceRole> Roles)
{
    public WorkspaceRole? RoleIn(long workspaceId) =>
        Roles.TryGetValue(workspaceId, out var role) ? role : null;

    public bool IsMember(long? workspaceId) =>
        workspaceId is { } id && Roles.ContainsKey(id);

    public IReadOnlyCollection<long> WorkspaceIds => [.. Roles.Keys];
}
