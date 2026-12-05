namespace PrintLogApi.Workspaces;

public sealed class WorkspaceAccess : IWorkspaceAccess
{
    public bool Can(WorkspaceCaller caller, long? workspaceId, WorkspaceAction action) =>
        workspaceId is { } id
        && caller.RoleIn(id) is { } role
        && WorkspacePermissions.Allows(role, action);

    public bool CanEdit(WorkspaceCaller caller, long? workspaceId, long createdById, WorkspaceAction own, WorkspaceAction any) =>
        Can(caller, workspaceId, any)
        || (createdById == caller.UserId && Can(caller, workspaceId, own));
}
