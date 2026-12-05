using PrintLogApi.Models;
using PrintLogApi.Workspaces;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Builds a <see cref="WorkspaceCaller"/> for a user from the test's own scope, synchronously, so
/// a test that called a service with a user id can pass a caller in the same place (inside a
/// non-async lambda too). The user's personal workspace must exist; saving any of their
/// printers, spools or projects creates it.
/// </summary>
public static class TestCallers
{
    public static WorkspaceCaller For(IServiceProvider services, long userId, long? activeWorkspaceId = null)
    {
        var db = services.GetRequiredService<PrintLogContext>();
        var personal = db.Workspaces
            .Where(w => w.Kind == WorkspaceKind.Personal && w.CreatedById == userId)
            .Select(w => w.Id)
            .Single();
        var roles = db.Memberships
            .Where(m => m.UserId == userId && m.Workspace.DeletedAt == null)
            .Select(m => new { m.WorkspaceId, m.Role })
            .ToDictionary(m => m.WorkspaceId, m => m.Role);
        return new WorkspaceCaller(userId, personal, activeWorkspaceId ?? personal, roles);
    }
}
