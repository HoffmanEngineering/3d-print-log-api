using Microsoft.ApplicationInsights;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PrintLogApi.Models;
using PrintLogApi.Services;
using PrintLogApi.Users;
using PrintLogApi.Workspaces;
using Xunit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Every user has one personal workspace, and every owned row gets its owner's personal workspace
/// when it is saved without one: at sign-up, on SaveChanges, and from the startup catch-up for
/// rows the previous app version wrote during a deploy.
/// </summary>
public class PersonalWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory = factory;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CreateUserFromAuthId_CreatesPersonalWorkspaceWithOwnerMembership()
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserService>();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();

        var user = await users.CreateUserFromAuthId($"auth0|ws-personal-{Guid.NewGuid():N}");

        var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.CreatedById == user.Id, Ct);
        Assert.Equal(WorkspaceKind.Personal, workspace.Kind);
        Assert.Equal("Personal", workspace.Name);
        var membership = await db.Memberships.AsNoTracking().SingleAsync(m => m.UserId == user.Id, Ct);
        Assert.Equal(workspace.Id, membership.WorkspaceId);
        Assert.Equal(WorkspaceRole.Owner, membership.Role);
        Assert.True(membership.NotifyPrinterEvents);
    }

    [Fact]
    public async Task GetOrCreate_ForUserWithoutWorkspace_CreatesExactlyOne()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db, displayName: "  Maker Space  ", lastSpoolNumber: 9);

        var first = await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);
        var second = await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);

        Assert.Equal(first, second);
        var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.CreatedById == user.Id, Ct);
        Assert.Equal(first, workspace.Id);
        Assert.Equal("Maker Space", workspace.Name);
        Assert.Equal(9, workspace.LastSpoolNumber);
        Assert.Equal(1, await db.Memberships.CountAsync(m => m.UserId == user.Id && m.Role == WorkspaceRole.Owner, Ct));
    }

    [Fact]
    public async Task PersonalWorkspace_SecondForSameUser_Throws()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);

        db.Workspaces.Add(new Workspace { Kind = WorkspaceKind.Personal, Name = "Again", CreatedById = user.Id, CreatedDate = DateTime.UtcNow });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task SaveChanges_PrinterAddedWithOnlyUserId_GetsOwnersPersonalWorkspace()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        var personal = await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);

        var printer = NewPrinter(user.Id);
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(personal, printer.WorkspaceId);
    }

    [Fact]
    public async Task SaveChanges_PrintersForOwnerWithoutWorkspace_CreateOneWorkspace()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);

        var a = NewPrinter(user.Id);
        var b = NewPrinter(user.Id);
        db.Printers.AddRange(a, b);
        await db.SaveChangesAsync(Ct);

        var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.CreatedById == user.Id, Ct);
        Assert.Equal(WorkspaceKind.Personal, workspace.Kind);
        Assert.Equal(workspace.Id, a.WorkspaceId);
        Assert.Equal(workspace.Id, b.WorkspaceId);
        Assert.Equal(1, await db.Memberships.CountAsync(m => m.UserId == user.Id && m.WorkspaceId == workspace.Id && m.Role == WorkspaceRole.Owner, Ct));
    }

    [Fact]
    public async Task SaveChanges_UserAndPrinterAddedTogether_GetsNewPersonalWorkspace()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|ws-graph-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        var printer = new Printer { Name = "Graph printer", IsActive = true, User = user };
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);

        var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.CreatedById == user.Id, Ct);
        Assert.Equal(workspace.Id, printer.WorkspaceId);
    }

    [Fact]
    public void SaveChanges_Sync_PrinterAddedWithOnlyUserId_GetsOwnersPersonalWorkspace()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = new User { OAuthUserId = $"auth0|ws-sync-{Guid.NewGuid():N}", ViewStatus = User.ProfileViewStatus.Public };
        db.Users.Add(user);
        db.SaveChanges();

        var printer = NewPrinter(user.Id);
        db.Printers.Add(printer);
        db.SaveChanges();

        var workspace = db.Workspaces.AsNoTracking().Single(w => w.CreatedById == user.Id);
        Assert.Equal(workspace.Id, printer.WorkspaceId);
    }

    [Fact]
    public async Task SaveChanges_FilamentAddedWithOnlyCreatedById_GetsOwnersPersonalWorkspace()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        var personal = await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);

        var filament = NewSpool(user.Id);
        db.Filaments.Add(filament);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(personal, filament.WorkspaceId);
    }

    [Fact]
    public async Task SaveChanges_ProjectAddedWithOnlyCreatedById_GetsOwnersPersonalWorkspace()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        var personal = await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);

        var project = NewProject(user.Id);
        db.Projects.Add(project);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(personal, project.WorkspaceId);
    }

    [Fact]
    public async Task SaveChanges_ApiKeyAdded_StaysUserKey()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);

        var key = new UserApiKey { Id = Guid.NewGuid(), UserId = user.Id, HashedKey = Guid.NewGuid().ToString("N"), HashAlgorithm = "SHA256", CreatedById = user.Id, UpdatedById = user.Id };
        db.UserApiKeys.Add(key);
        await db.SaveChangesAsync(Ct);

        Assert.Null(key.WorkspaceId);
    }

    [Fact]
    public async Task SaveChanges_PrinterAddedWithWorkspaceId_KeepsIt()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);
        var shared = new Workspace { Kind = WorkspaceKind.Shared, Name = "Farm", CreatedById = user.Id, CreatedDate = DateTime.UtcNow };
        db.Workspaces.Add(shared);
        await db.SaveChangesAsync(Ct);

        var printer = NewPrinter(user.Id);
        printer.WorkspaceId = shared.Id;
        db.Printers.Add(printer);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(shared.Id, printer.WorkspaceId);
    }

    [Fact]
    public async Task CatchUp_FillsRowsWrittenWithoutWorkspace()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var (user, printerId, filamentId, projectId) = await SeedRowsWithoutWorkspaceAsync(db);

        var result = await NewCatchUp().RunOnceAsync(Ct);

        // The number the release checklist reads from the WorkspaceCatchUp event.
        Assert.Equal(0, result.Unassigned);
        var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.CreatedById == user.Id, Ct);
        Assert.Equal(WorkspaceKind.Personal, workspace.Kind);
        Assert.Equal(1, await db.Memberships.CountAsync(m => m.UserId == user.Id && m.WorkspaceId == workspace.Id && m.Role == WorkspaceRole.Owner, Ct));
        Assert.Equal(workspace.Id, await db.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).SingleAsync(Ct));
        Assert.Equal(workspace.Id, await db.Filaments.Where(f => f.Id == filamentId).Select(f => f.WorkspaceId).SingleAsync(Ct));
        Assert.Equal(workspace.Id, await db.Projects.Where(p => p.Id == projectId).Select(p => p.WorkspaceId).SingleAsync(Ct));
    }

    [Fact]
    public async Task CatchUp_AFailingTable_StillFillsTheOthers()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var (user, printerId, filamentId, projectId) = await SeedRowsWithoutWorkspaceAsync(db);

        // Two of the user's spools carry the same number, so filling the Filaments table violates
        // the (WorkspaceId, SpoolNumber) index. The tables after it must still be filled.
        var twin = NewSpool(user.Id);
        db.Filaments.Add(twin);
        await db.SaveChangesAsync(Ct);
        await db.Filaments.Where(f => f.Id == filamentId || f.Id == twin.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.WorkspaceId, (long?)null).SetProperty(f => f.SpoolNumber, 7), Ct);
        await db.Memberships.Where(m => m.UserId == user.Id).ExecuteDeleteAsync(Ct);
        await db.Workspaces.Where(w => w.CreatedById == user.Id).ExecuteDeleteAsync(Ct);
        db.ChangeTracker.Clear();

        try
        {
            var result = await NewCatchUp().RunOnceAsync(Ct);

            // What is still unassigned is reported, so a stuck table shows up in telemetry.
            Assert.True(result.Unassigned >= 2, $"Unassigned: {result.Unassigned}");
            var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.CreatedById == user.Id, Ct);
            Assert.Equal(workspace.Id, await db.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).SingleAsync(Ct));
            Assert.Equal(workspace.Id, await db.Projects.Where(p => p.Id == projectId).Select(p => p.WorkspaceId).SingleAsync(Ct));
            Assert.Null(await db.Filaments.Where(f => f.Id == filamentId).Select(f => f.WorkspaceId).SingleAsync(Ct));
        }
        finally
        {
            // The Filaments statement covers every user's rows, so the collision would fail it in
            // the other catch-up tests on this database too.
            await db.Filaments.Where(f => f.Id == twin.Id).ExecuteDeleteAsync(Ct);
        }
    }

    [Fact]
    public async Task CatchUp_ASpoolWhoseNumberIsTakenInItsWorkspace_IsFilledWithoutTheNumber()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var (other, _, othersFilamentId, _) = await SeedRowsWithoutWorkspaceAsync(db);

        // The previous release wrote spool 6 with no workspace while this release's spool 6 was
        // already in the personal workspace. Filling it as is would violate the
        // (WorkspaceId, SpoolNumber) index and fail every user's spools with it.
        var user = await NewUserAsync(db);
        var kept = NewSpool(user.Id);
        var late = NewSpool(user.Id);
        db.Filaments.AddRange(kept, late);
        await db.SaveChangesAsync(Ct);
        await db.Filaments.Where(f => f.Id == late.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.WorkspaceId, (long?)null), Ct);
        await db.Filaments.Where(f => f.Id == kept.Id || f.Id == late.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.SpoolNumber, 6), Ct);
        var personal = await PersonalWorkspaces.FindAsync(db, user.Id, Ct);
        db.ChangeTracker.Clear();

        await NewCatchUp().RunOnceAsync(Ct);

        var filled = await db.Filaments.AsNoTracking().SingleAsync(f => f.Id == late.Id, Ct);
        Assert.Equal(personal, filled.WorkspaceId);
        Assert.Null(filled.SpoolNumber);
        Assert.Equal(6, await db.Filaments.Where(f => f.Id == kept.Id).Select(f => f.SpoolNumber).SingleAsync(Ct));
        var othersWorkspace = await PersonalWorkspaces.FindAsync(db, other.Id, Ct);
        Assert.Equal(othersWorkspace, await db.Filaments.Where(f => f.Id == othersFilamentId).Select(f => f.WorkspaceId).SingleAsync(Ct));
    }

    [Fact]
    public async Task ForUser_DeletedAccount_IsWorkspaceNotFound()
    {
        // A token outlives its account, so its requests keep arriving with the deleted user's id.
        using var scope = _factory.Services.CreateScope();
        var callers = scope.ServiceProvider.GetRequiredService<IWorkspaceCallers>();

        await Assert.ThrowsAsync<WorkspaceNotFoundException>(() => callers.ForUserAsync(long.MaxValue, null, Ct));
    }

    [Fact]
    public async Task CatchUp_IsIdempotent()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var (user, printerId, _, _) = await SeedRowsWithoutWorkspaceAsync(db);
        var catchUp = NewCatchUp();

        await catchUp.RunOnceAsync(Ct);
        var afterFirst = await db.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).SingleAsync(Ct);
        var second = await catchUp.RunOnceAsync(Ct);

        Assert.Equal((0, 0), (second.Workspaces, second.Rows));
        Assert.Equal(1, await db.Workspaces.CountAsync(w => w.CreatedById == user.Id, Ct));
        Assert.Equal(afterFirst, await db.Printers.Where(p => p.Id == printerId).Select(p => p.WorkspaceId).SingleAsync(Ct));
    }

    [Fact]
    public async Task DeleteAllDataForUser_RemovesPersonalWorkspaceAndMembership()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        db.Printers.Add(NewPrinter(user.Id));
        db.Filaments.Add(NewSpool(user.Id));
        db.Projects.Add(NewProject(user.Id));
        await db.SaveChangesAsync(Ct);
        // As the deletion job does: the method deletes with set-based statements and expects to
        // track only the user.
        db.ChangeTracker.Clear();

        var deletion = scope.ServiceProvider.GetRequiredService<IUserDeletionService>();
        await deletion.DeleteAllDataForUser(await db.Users.SingleAsync(u => u.Id == user.Id, Ct));

        Assert.Equal(0, await db.Workspaces.CountAsync(w => w.CreatedById == user.Id, Ct));
        Assert.Equal(0, await db.Memberships.CountAsync(m => m.UserId == user.Id, Ct));
        Assert.False(await db.Users.AnyAsync(u => u.Id == user.Id, Ct));
    }

    [Fact]
    public async Task PreviousRelease_DeletingTheUserRow_TakesTheirPersonalWorkspaceAndMembershipWithIt()
    {
        // The release before workspaces (still serving during the deploy, or redeployed as a
        // rollback) deletes a user's data and then the Users row, and has never heard of
        // Workspaces or Memberships. Their foreign keys must not block that last delete.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var user = await NewUserAsync(db);
        var workspaceId = await PersonalWorkspaces.GetOrCreateAsync(db, user.Id, Ct);
        db.ChangeTracker.Clear();

        await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(Ct);

        Assert.False(await db.Memberships.AnyAsync(m => m.UserId == user.Id, Ct));
        Assert.False(await db.Workspaces.AnyAsync(w => w.Id == workspaceId, Ct));
    }

    /// <summary>
    /// A user and three owned rows with no workspace at all, as the previous app version leaves
    /// them: saved through the hook, then stripped with set-based statements that bypass it.
    /// </summary>
    private async Task<(User User, long PrinterId, Guid FilamentId, Guid ProjectId)> SeedRowsWithoutWorkspaceAsync(PrintLogContext db)
    {
        var user = await NewUserAsync(db);
        var printer = NewPrinter(user.Id);
        var filament = NewSpool(user.Id);
        var project = NewProject(user.Id);
        db.AddRange(printer, filament, project);
        await db.SaveChangesAsync(Ct);

        await db.Printers.Where(p => p.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.WorkspaceId, (long?)null), Ct);
        await db.Filaments.Where(f => f.CreatedById == user.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.WorkspaceId, (long?)null), Ct);
        await db.Projects.Where(p => p.CreatedById == user.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.WorkspaceId, (long?)null), Ct);
        await db.Memberships.Where(m => m.UserId == user.Id).ExecuteDeleteAsync(Ct);
        await db.Workspaces.Where(w => w.CreatedById == user.Id).ExecuteDeleteAsync(Ct);
        db.ChangeTracker.Clear();
        return (user, printer.Id, filament.Id, project.Id);
    }

    private WorkspaceCatchUpService NewCatchUp() => new(
        _factory.Services.GetRequiredService<IServiceScopeFactory>(),
        _factory.Services.GetRequiredService<TelemetryClient>(),
        _factory.Services.GetRequiredService<IHostEnvironment>(),
        NullLogger<WorkspaceCatchUpService>.Instance);

    private static async Task<User> NewUserAsync(PrintLogContext db, string? displayName = null, int lastSpoolNumber = 0)
    {
        var user = new User
        {
            OAuthUserId = $"auth0|ws-personal-{Guid.NewGuid():N}",
            DisplayName = displayName,
            LastSpoolNumber = lastSpoolNumber,
            ViewStatus = User.ProfileViewStatus.Public,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private static Printer NewPrinter(long userId) => new() { Name = "Printer", IsActive = true, UserId = userId };

    private static Filament NewSpool(long userId) => new()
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
        CreatedById = userId,
        UpdatedById = userId,
    };

    private static Project NewProject(long userId) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Project",
        Status = Project.ProjectStatus.InProgress,
        ViewStatus = Project.ProjectViewStatus.Private,
        CreatedById = userId,
        UpdatedById = userId,
    };
}
