namespace PrintLogApi.Workspaces;

/// <summary>
/// The request named a workspace the caller is not a member of, or one that is not a workspace
/// id at all. Answered with a 404, the same as a resource that does not exist, so a caller
/// cannot tell the two apart.
/// </summary>
public sealed class WorkspaceNotFoundException(string message) : Exception(message)
{
    public static WorkspaceNotFoundException NotAMember(long workspaceId) =>
        new($"Not a member of workspace {workspaceId}.");
}
