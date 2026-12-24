using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// The role table (spec section 5). Each role has everything the role below it has.
/// </summary>
public static class WorkspacePermissions
{
    private static readonly HashSet<WorkspaceAction> ViewerActions = [WorkspaceAction.Read];

    private static readonly HashSet<WorkspaceAction> MemberActions =
    [
        .. ViewerActions,
        WorkspaceAction.CreatePrint,
        WorkspaceAction.EditOwnPrint,
        WorkspaceAction.CreateSpool,
        WorkspaceAction.UseSpool,
        WorkspaceAction.CreateProject,
        WorkspaceAction.EditOwnProject,
    ];

    private static readonly HashSet<WorkspaceAction> AdminActions =
    [
        .. MemberActions,
        WorkspaceAction.EditAnyPrint,
        WorkspaceAction.EditSpool,
        WorkspaceAction.ManagePrinters,
        WorkspaceAction.EditAnyProject,
        WorkspaceAction.ManageIntegrations,
        WorkspaceAction.ManageMembers,
        WorkspaceAction.ManageSettings,
        WorkspaceAction.Sponsor,
    ];

    public static bool Allows(WorkspaceRole role, WorkspaceAction action) => role switch
    {
        WorkspaceRole.Owner => true,
        WorkspaceRole.Admin => AdminActions.Contains(action),
        WorkspaceRole.Member => MemberActions.Contains(action),
        WorkspaceRole.Viewer => ViewerActions.Contains(action),
        _ => false,
    };
}
