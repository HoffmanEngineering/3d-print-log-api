using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Workspaces;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Which workspace a request acts in: the device or Spoolman claim, else the X-Workspace header,
/// else the caller's personal workspace. A workspace the caller is not a member of is a 404,
/// the same as a resource that does not exist.
/// </summary>
public class WorkspaceContextTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory = factory;
    private readonly HttpClient _client = factory.CreateClient();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NoHeader_ActiveIsPersonal()
    {
        var user = await NewUserAsync();
        using var scope = _factory.Services.CreateScope();

        var caller = await ContextFor(scope, user.Id).GetCallerAsync(Ct);

        Assert.NotNull(caller);
        Assert.Equal(user.Id, caller.UserId);
        Assert.Equal(user.PersonalWorkspaceId, caller.PersonalWorkspaceId);
        Assert.Equal(user.PersonalWorkspaceId, caller.ActiveWorkspaceId);
        Assert.Equal(WorkspaceRole.Owner, caller.RoleIn(user.PersonalWorkspaceId));
    }

    [Fact]
    public async Task HeaderWithOwnPersonalId_ActiveIsThatId()
    {
        var user = await NewUserAsync();
        var shared = await NewSharedWorkspaceAsync(user.Id, WorkspaceRole.Member);
        using var scope = _factory.Services.CreateScope();

        var personal = await ContextFor(scope, user.Id, header: user.PersonalWorkspaceId.ToString()).GetCallerAsync(Ct);
        using var scope2 = _factory.Services.CreateScope();
        var inShared = await ContextFor(scope2, user.Id, header: shared.ToString()).GetCallerAsync(Ct);

        Assert.Equal(user.PersonalWorkspaceId, personal!.ActiveWorkspaceId);
        Assert.Equal(shared, inShared!.ActiveWorkspaceId);
        Assert.Equal(WorkspaceRole.Member, inShared.RoleIn(shared));
    }

    [Fact]
    public async Task ClaimAndDifferentHeader_Throws()
    {
        var user = await NewUserAsync();
        var shared = await NewSharedWorkspaceAsync(user.Id, WorkspaceRole.Member);
        using var scope = _factory.Services.CreateScope();

        var context = ContextFor(scope, user.Id, header: user.PersonalWorkspaceId.ToString(), claim: shared.ToString());

        await Assert.ThrowsAsync<WorkspaceNotFoundException>(() => context.GetCallerAsync(Ct));
    }

    [Fact]
    public async Task ClaimWithoutHeader_ActiveIsTheClaim()
    {
        var user = await NewUserAsync();
        var shared = await NewSharedWorkspaceAsync(user.Id, WorkspaceRole.Viewer);
        using var scope = _factory.Services.CreateScope();

        var caller = await ContextFor(scope, user.Id, claim: shared.ToString()).GetCallerAsync(Ct);

        Assert.Equal(shared, caller!.ActiveWorkspaceId);
    }

    [Fact]
    public async Task HeaderWithAnotherUsersWorkspace_Returns404()
    {
        var user = await NewUserAsync();
        var other = await NewUserAsync();

        var own = await GetSummaryAsync(user, user.PersonalWorkspaceId.ToString());
        var foreign = await GetSummaryAsync(user, other.PersonalWorkspaceId.ToString());

        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("application/problem+json", foreign.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task HeaderNotANumber_Returns404()
    {
        var user = await NewUserAsync();

        var response = await GetSummaryAsync(user, "my-farm");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Anonymous_NoCaller()
    {
        using var scope = _factory.Services.CreateScope();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider } };
        var context = new WorkspaceContext(accessor, scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>());

        Assert.Null(await context.GetCallerAsync(Ct));
    }

    [Fact]
    public async Task Memberships_AreCachedAcrossRequests_UntilInvalidated()
    {
        var user = await NewUserAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>().ForUserAsync(user.Id, null, Ct);
        }

        // A membership written behind the cache's back is not seen by the next request...
        var shared = await NewSharedWorkspaceAsync(user.Id, WorkspaceRole.Admin);
        using (var scope = _factory.Services.CreateScope())
        {
            var callers = scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>();
            var cached = await callers.ForUserAsync(user.Id, null, Ct);
            Assert.False(cached.IsMember(shared));
            await Assert.ThrowsAsync<WorkspaceNotFoundException>(() => callers.ForUserAsync(user.Id, shared, Ct));

            // ...until the membership cache is invalidated.
            await callers.InvalidateAsync(user.Id, Ct);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var fresh = await scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>().ForUserAsync(user.Id, shared, Ct);
            Assert.Equal(WorkspaceRole.Admin, fresh.RoleIn(shared));
        }
    }

    [Fact]
    public async Task ForUser_WithoutPersonalWorkspace_CreatesIt()
    {
        long userId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
            var user = new User { OAuthUserId = $"auth0|ws-ctx-bare-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
            userId = user.Id;
        }

        using var scope2 = _factory.Services.CreateScope();
        var caller = await scope2.ServiceProvider.GetRequiredService<IWorkspaceCallers>().ForUserAsync(userId, null, Ct);

        var db2 = scope2.ServiceProvider.GetRequiredService<PrintLogContext>();
        Assert.Equal(await db2.Workspaces.Where(w => w.CreatedById == userId).Select(w => w.Id).SingleAsync(Ct), caller.ActiveWorkspaceId);
    }

    private static WorkspaceContext ContextFor(IServiceScope scope, long userId, string? header = null, string? claim = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        if (claim is not null)
        {
            claims.Add(new Claim(WorkspaceClaimTypes.WorkspaceId, claim));
        }

        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
        };
        if (header is not null)
        {
            http.Request.Headers[WorkspaceHeader.Name] = header;
        }

        return new WorkspaceContext(new HttpContextAccessor { HttpContext = http }, scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>());
    }

    private async Task<HttpResponseMessage> GetSummaryAsync(TestUser user, string workspaceHeader)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/Printers/summary");
        request.Headers.Add(TestAuthHandler.TestUserIdHeader, user.OAuthUserId);
        request.Headers.Add(WorkspaceHeader.Name, workspaceHeader);
        return await _client.SendAsync(request, Ct);
    }

    private sealed record TestUser(long Id, string OAuthUserId, long PersonalWorkspaceId);

    private async Task<TestUser> NewUserAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|ws-ctx-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        var workspace = PersonalWorkspaces.AddFor(db, user);
        await db.SaveChangesAsync(Ct);
        return new TestUser(user.Id, user.OAuthUserId, workspace.Id);
    }

    /// <summary>A shared workspace someone else owns, with <paramref name="userId"/> in it.</summary>
    private async Task<long> NewSharedWorkspaceAsync(long userId, WorkspaceRole role)
    {
        var owner = await NewUserAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var workspace = new Workspace { Kind = WorkspaceKind.Shared, Name = "Farm", CreatedById = owner.Id, CreatedDate = DateTime.UtcNow };
        db.Workspaces.Add(workspace);
        db.Memberships.Add(new Membership { Workspace = workspace, UserId = owner.Id, Role = WorkspaceRole.Owner, JoinedAt = DateTime.UtcNow });
        db.Memberships.Add(new Membership { Workspace = workspace, UserId = userId, Role = role, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        return workspace.Id;
    }
}
