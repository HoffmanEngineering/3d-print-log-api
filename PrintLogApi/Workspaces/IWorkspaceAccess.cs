namespace PrintLogApi.Workspaces;

/// <summary>Whether a caller may do something in a workspace.</summary>
public interface IWorkspaceAccess
{
    /// <summary>False for a null workspace or one the caller is not a member of.</summary>
    bool Can(WorkspaceCaller caller, long? workspaceId, WorkspaceAction action);

    /// <summary>
    /// For a row someone created: <paramref name="any"/> allows it outright, <paramref name="own"/>
    /// only when the caller created it.
    /// </summary>
    bool CanEdit(WorkspaceCaller caller, long? workspaceId, long createdById, WorkspaceAction own, WorkspaceAction any);
}
