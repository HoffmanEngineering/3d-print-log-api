using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>The constraints the workspace tables carry in the database itself.</summary>
public class WorkspaceModelTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory = factory;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Membership_SameUserTwiceInOneWorkspace_Throws()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        var workspace = await NewWorkspaceAsync(db, user, WorkspaceKind.Shared, slug: null);
        db.Memberships.Add(new Membership { WorkspaceId = workspace.Id, UserId = user.Id, Role = WorkspaceRole.Owner, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);

        db.Memberships.Add(new Membership { WorkspaceId = workspace.Id, UserId = user.Id, Role = WorkspaceRole.Member, JoinedAt = DateTime.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Workspace_DuplicateSlug_Throws()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        var slug = $"farm-{Guid.NewGuid():N}"[..20];
        await NewWorkspaceAsync(db, user, WorkspaceKind.Shared, slug);

        db.Workspaces.Add(new Workspace { Kind = WorkspaceKind.Shared, Name = "Second", Slug = slug, CreatedById = user.Id, CreatedDate = DateTime.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Workspace_TwoNullSlugs_Allowed()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);

        await NewWorkspaceAsync(db, user, WorkspaceKind.Personal, slug: null);
        await NewWorkspaceAsync(db, user, WorkspaceKind.Shared, slug: null);

        Assert.Equal(2, await db.Workspaces.CountAsync(w => w.CreatedById == user.Id && w.Slug == null, Ct));
    }

    [Fact]
    public async Task Filament_DuplicateSpoolNumberInOneWorkspace_Throws()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var owner = await NewUserAsync(db);
        var other = await NewUserAsync(db);
        var workspace = await NewWorkspaceAsync(db, owner, WorkspaceKind.Shared, slug: null);

        // Two creators, so the old (CreatedById, SpoolNumber) index cannot be what refuses it.
        db.Filaments.Add(NewSpool(owner.Id, workspace.Id, 7));
        await db.SaveChangesAsync(Ct);
        db.Filaments.Add(NewSpool(other.Id, workspace.Id, 7));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    private async Task<User> NewUserAsync(PrintLogContext db)
    {
        var user = new User { OAuthUserId = $"auth0|ws-model-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private async Task<Workspace> NewWorkspaceAsync(PrintLogContext db, User creator, WorkspaceKind kind, string? slug)
    {
        var workspace = new Workspace { Kind = kind, Name = "Test workspace", Slug = slug, CreatedById = creator.Id, CreatedDate = DateTime.UtcNow };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(Ct);
        return workspace;
    }

    private static Filament NewSpool(long userId, long workspaceId, int spoolNumber) => new()
    {
        Id = Guid.NewGuid(),
        DisplayName = "Spool",
        MaterialType = "PLA",
        MaterialCategoryNickname = "filament",
        MaterialDensityGramPerCubicCm = 1.24,
        DiameterMm = 1.75,
        InitialNominalWeightMg = 1_000_000,
        Source = Filament.SourceMeasurement.Weight,
        IsActive = true,
        SpoolNumber = spoolNumber,
        WorkspaceId = workspaceId,
        CreatedById = userId,
        UpdatedById = userId,
    };
}
