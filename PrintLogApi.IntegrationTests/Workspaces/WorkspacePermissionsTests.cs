using PrintLogApi.Models;
using PrintLogApi.Workspaces;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>The role table in spec section 5, one row per role and action.</summary>
public class WorkspacePermissionsTests
{
    [Theory]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.Read, true)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.CreatePrint, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.EditOwnPrint, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.EditAnyPrint, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.CreateSpool, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.UseSpool, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.EditSpool, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.ManagePrinters, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.CreateProject, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.EditOwnProject, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.EditAnyProject, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.ManageIntegrations, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.ManageMembers, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.ManageSettings, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.Sponsor, false)]
    [InlineData(WorkspaceRole.Viewer, WorkspaceAction.ManageOwners, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.Read, true)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.CreatePrint, true)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.EditOwnPrint, true)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.EditAnyPrint, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.CreateSpool, true)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.UseSpool, true)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.EditSpool, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.ManagePrinters, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.CreateProject, true)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.EditOwnProject, true)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.EditAnyProject, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.ManageIntegrations, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.ManageMembers, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.ManageSettings, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.Sponsor, false)]
    [InlineData(WorkspaceRole.Member, WorkspaceAction.ManageOwners, false)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.Read, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.CreatePrint, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.EditOwnPrint, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.EditAnyPrint, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.CreateSpool, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.UseSpool, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.EditSpool, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.ManagePrinters, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.CreateProject, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.EditOwnProject, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.EditAnyProject, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.ManageIntegrations, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.ManageMembers, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.ManageSettings, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.Sponsor, true)]
    [InlineData(WorkspaceRole.Admin, WorkspaceAction.ManageOwners, false)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.Read, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.CreatePrint, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.EditOwnPrint, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.EditAnyPrint, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.CreateSpool, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.UseSpool, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.EditSpool, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.ManagePrinters, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.CreateProject, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.EditOwnProject, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.EditAnyProject, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.ManageIntegrations, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.ManageMembers, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.ManageSettings, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.Sponsor, true)]
    [InlineData(WorkspaceRole.Owner, WorkspaceAction.ManageOwners, true)]
    public void Allows_MatchesTheRoleTable(WorkspaceRole role, WorkspaceAction action, bool expected)
    {
        Assert.Equal(expected, WorkspacePermissions.Allows(role, action));
    }

    [Fact]
    public void Table_CoversEveryRoleAndAction()
    {
        Assert.Equal(4, Enum.GetValues<WorkspaceRole>().Length);
        Assert.Equal(16, Enum.GetValues<WorkspaceAction>().Length);
    }
}
