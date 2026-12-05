using PrintLogApi.Models;
using PrintLogApi.Workspaces;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Builds a <see cref="WorkspaceCaller"/> for a user from the test's own scope, synchronously, so
/// a test that called a service with a user id can pass a caller in the same place (inside a
/// non-async lambda too). Creates the user's personal workspace when they have none yet, as their
/// first request would.
/// </summary>
public static class TestCallers
{
    public static WorkspaceCaller For(IServiceProvider services, long userId, long? activeWorkspaceId = null)
    {
        var db = services.GetRequiredService<PrintLogContext>();
        var personal = PersonalWorkspaces.GetOrCreateAsync(db, userId, CancellationToken.None).GetAwaiter().GetResult();
        var roles = db.Memberships
            .Where(m => m.UserId == userId && m.Workspace.DeletedAt == null)
            .Select(m => new { m.WorkspaceId, m.Role })
            .ToDictionary(m => m.WorkspaceId, m => m.Role);
        return new WorkspaceCaller(userId, personal, activeWorkspaceId ?? personal, roles);
    }
}
