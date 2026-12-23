namespace PrintLogApi.Models;

/// <summary>Ordered by power; compare only through <c>WorkspacePermissions</c>.</summary>
public enum WorkspaceRole
{
    Viewer = 0,
    Member = 1,
    Admin = 2,
    Owner = 3,
}
