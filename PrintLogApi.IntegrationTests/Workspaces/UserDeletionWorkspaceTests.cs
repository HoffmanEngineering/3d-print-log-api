using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;
using PrintLogApi.Services;
using Xunit;
using static PrintLogApi.IntegrationTests.Workspaces.WorkspaceTestKit;

namespace PrintLogApi.IntegrationTests.Workspaces;

/// <summary>
/// Task 14: account deletion removes the user's memberships, their personal workspace and any
/// shared workspace where they are the only member (spec section 9.2), and stays safe to run again
/// after a partly finished attempt, as the deletion job does.
/// </summary>
public class UserDeletionWorkspaceTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly WorkspaceTestKit _kit = new(factory, factory.CreateClient());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DeleteAllDataForUser_RemovesPersonalWorkspaceAndMembership()
    {
        var user = await _kit.NewUserAsync();
        var soleMemberShared = await _kit.NewSharedWorkspaceAsync(user);

        await DeleteAsync(user);

        Assert.False(await _kit.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == user.Id, Ct)));
        Assert.False(await _kit.WithDbAsync(db => db.Memberships.AnyAsync(m => m.UserId == user.Id, Ct)));
        Assert.False(await _kit.WithDbAsync(db => db.Workspaces.AnyAsync(w => w.Id == user.PersonalWorkspaceId || w.Id == soleMemberShared, Ct)));
    }

    [Fact]
    public async Task DeleteAllDataForUser_RunTwice_Succeeds()
    {
        var user = await _kit.NewUserAsync();
        var soleMemberShared = await _kit.NewSharedWorkspaceAsync(user);

        // An earlier attempt got as far as the workspace rows and stopped before the user row.
        await _kit.WithDbAsync(async db =>
        {
            await db.Memberships.Where(m => m.UserId == user.Id).ExecuteDeleteAsync(Ct);
            return await db.Workspaces.Where(w => w.Id == user.PersonalWorkspaceId || w.Id == soleMemberShared).ExecuteDeleteAsync(Ct);
        });

        await DeleteAsync(user);

        Assert.False(await _kit.WithDbAsync(db => db.Users.AnyAsync(u => u.Id == user.Id, Ct)));
    }

    [Fact]
    public async Task PreviousRelease_DeletingTheUserRow_TakesTheirPersonalWorkspaceAndMembershipWithIt()
    {
        // The release before workspaces (still serving during the deploy, or redeployed as a
        // rollback) deletes a user's data and then the Users row, and has never heard of
        // Workspaces or Memberships. Their foreign keys must not block that last delete.
        var user = await _kit.NewUserAsync();

        await _kit.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(Ct));

        Assert.False(await _kit.WithDbAsync(db => db.Memberships.AnyAsync(m => m.UserId == user.Id, Ct)));
        Assert.False(await _kit.WithDbAsync(db => db.Workspaces.AnyAsync(w => w.Id == user.PersonalWorkspaceId, Ct)));
    }

    [Fact]
    public async Task DeleteAllDataForUser_LeavesOtherUsersWorkspacesAlone()
    {
        var owner = await _kit.NewUserAsync();
        var member = await _kit.NewUserAsync();
        var shared = await _kit.NewSharedWorkspaceAsync(owner, (member, WorkspaceRole.Member));
        var ownersPrinter = await _kit.WithDbAsync(async db =>
        {
            var printer = new Printer { Name = "Farm printer", UserId = owner.Id, WorkspaceId = shared, IsActive = true };
            db.Printers.Add(printer);
            await db.SaveChangesAsync(Ct);
            return printer.Id;
        });

        await DeleteAsync(member);

        Assert.Equal(2, await _kit.WithDbAsync(db => db.Workspaces.CountAsync(w => w.Id == shared || w.Id == owner.PersonalWorkspaceId, Ct)));
        Assert.Equal(2, await _kit.WithDbAsync(db => db.Memberships.CountAsync(m => m.UserId == owner.Id, Ct)));
        Assert.False(await _kit.WithDbAsync(db => db.Memberships.AnyAsync(m => m.UserId == member.Id, Ct)));
        Assert.True(await _kit.WithDbAsync(db => db.Printers.AnyAsync(p => p.Id == ownersPrinter && p.WorkspaceId == shared, Ct)));
    }

    private async Task DeleteAsync(TestUser user)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PrintLogContext>();
        var tracked = await db.Users.SingleAsync(u => u.Id == user.Id, Ct);
        await scope.ServiceProvider.GetRequiredService<IUserDeletionService>().DeleteAllDataForUser(tracked);
    }
}
