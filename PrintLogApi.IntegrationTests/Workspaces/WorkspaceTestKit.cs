using System.Net.Http.Json;
using PrintLogApi.Models;
using PrintLogApi.Workspaces;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Seeding for the workspace conversion tests (Tasks 8 to 13): users with their personal
/// workspace, shared workspaces with members in given roles, and requests sent as a user in a
/// workspace. Phase 0 has no endpoint that creates a shared workspace, so they are written to the
/// database directly. Seed memberships before the user's first request: memberships are cached
/// per user for ten minutes.
/// </summary>
public sealed class WorkspaceTestKit(CustomWebApplicationFactory factory, HttpClient client)
{
    public sealed record TestUser(long Id, string OAuthUserId, long PersonalWorkspaceId);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<TestUser> NewUserAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|ws-kit-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        var workspace = PersonalWorkspaces.AddFor(db, user);
        await db.SaveChangesAsync(Ct);
        return new TestUser(user.Id, user.OAuthUserId, workspace.Id);
    }

    /// <summary>A shared workspace <paramref name="owner"/> owns, with each member in its role.</summary>
    public async Task<long> NewSharedWorkspaceAsync(TestUser owner, params (TestUser User, WorkspaceRole Role)[] members)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var workspace = new Workspace { Kind = WorkspaceKind.Shared, Name = "Farm", CreatedById = owner.Id, CreatedDate = DateTime.UtcNow };
        db.Workspaces.Add(workspace);
        db.Memberships.Add(new Membership { Workspace = workspace, UserId = owner.Id, Role = WorkspaceRole.Owner, JoinedAt = DateTime.UtcNow, NotifyPrinterEvents = true });
        foreach (var (user, role) in members)
        {
            db.Memberships.Add(new Membership { Workspace = workspace, UserId = user.Id, Role = role, JoinedAt = DateTime.UtcNow, NotifyPrinterEvents = true });
        }

        await db.SaveChangesAsync(Ct);
        return workspace.Id;
    }

    public async Task<T> WithDbAsync<T>(Func<PrintLogContext, Task<T>> action)
    {
        using var scope = factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<PrintLogContext>());
    }

    /// <summary>Sends a request as <paramref name="user"/>, in <paramref name="workspaceId"/> when given.</summary>
    public async Task<HttpResponseMessage> SendAsync(TestUser user, HttpMethod method, string url, object? body = null, long? workspaceId = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        if (workspaceId is { } id)
        {
            request.Headers.Add(WorkspaceHeader.Name, id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        return await client.SendAsync(request, Ct);
    }
}
