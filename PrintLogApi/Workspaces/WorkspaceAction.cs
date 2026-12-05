namespace PrintLogApi.Workspaces;

/// <summary>What a member may do in a workspace; <see cref="WorkspacePermissions"/> maps roles to these.</summary>
public enum WorkspaceAction
{
    Read,
    CreatePrint,
    EditOwnPrint,
    EditAnyPrint,
    CreateSpool,
    /// <summary>Adjust what remains on a spool, load it, unload it.</summary>
    UseSpool,
    /// <summary>Edit a spool's details, delete it.</summary>
    EditSpool,
    /// <summary>Add, edit and remove printers, maintenance included.</summary>
    ManagePrinters,
    CreateProject,
    EditOwnProject,
    EditAnyProject,
    ManageIntegrations,
    ManageMembers,
    ManageSettings,
    Sponsor,
    ManageOwners,
}
