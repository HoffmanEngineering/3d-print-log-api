using Microsoft.EntityFrameworkCore;
using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// EF configuration for workspaces, memberships and the <c>WorkspaceId</c> columns. The foreign
/// keys to <c>Workspaces</c> are <see cref="DeleteBehavior.NoAction"/>: the owner tables already
/// cascade from <c>Users</c>, so a cascade from <c>Workspaces</c> would be a second path (SQL
/// Server error 1785), and account deletion removes these rows explicitly.
///
/// <para>Two keys to <c>Users</c> cascade: a membership's user and a workspace's creator. The
/// release before workspaces (during a deploy, or redeployed as a rollback) deletes a user's data
/// and then the Users row, and knows nothing of these tables; with NoAction that last delete
/// failed for every account. Account deletion still removes them explicitly first. Phase 1 must
/// reassign a shared workspace's creator before the user row goes (spec 9.2); the cascade then
/// finds only the personal workspace.</para>
/// </summary>
public static class WorkspaceModelConfiguration
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Workspace>(w =>
        {
            w.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Cascade);
            w.HasOne(x => x.SponsorUser).WithMany().HasForeignKey(x => x.SponsorUserId).OnDelete(DeleteBehavior.NoAction);
            w.HasIndex(x => x.Slug).IsUnique().HasFilter("[Slug] IS NOT NULL");
            // One sponsorship per user.
            w.HasIndex(x => x.SponsorUserId).IsUnique().HasFilter("[SponsorUserId] IS NOT NULL");
            // One personal workspace per user. Lookups by creator are only ever for the
            // personal one, so this is the only CreatedById index.
            w.HasIndex(x => x.CreatedById).IsUnique().HasFilter("[Kind] = 0");
        });

        modelBuilder.Entity<Membership>(m =>
        {
            m.HasOne(x => x.Workspace).WithMany(x => x.Memberships).HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
            m.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            m.HasOne(x => x.InvitedBy).WithMany().HasForeignKey(x => x.InvitedById).OnDelete(DeleteBehavior.NoAction);
            m.HasIndex(x => new { x.WorkspaceId, x.UserId }).IsUnique();
            // Every request resolves the caller's memberships by user.
            m.HasIndex(x => x.UserId).IncludeProperties(x => new { x.WorkspaceId, x.Role });
        });

        modelBuilder.Entity<Printer>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<Printer>().HasIndex(x => x.WorkspaceId);

        modelBuilder.Entity<Filament>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<Filament>().HasIndex(x => x.WorkspaceId);
        // Spool numbers are unique per workspace. DropPerUserSpoolNumberIndex made the old
        // (CreatedById, SpoolNumber) index non-unique, so the release before workspaces (during a
        // deploy, or after a rollback) has no uniqueness in the database: reserving on the shared
        // Users.LastSpoolNumber row (FilamentService.ReserveSpoolNumberAsync) is what keeps its
        // numbers apart from this release's.
        modelBuilder.Entity<Filament>()
            .HasIndex(x => new { x.WorkspaceId, x.SpoolNumber })
            .IsUnique()
            .HasFilter("[SpoolNumber] IS NOT NULL AND [WorkspaceId] IS NOT NULL")
            .HasDatabaseName("IX_Filaments_WorkspaceId_SpoolNumber");

        modelBuilder.Entity<Project>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<Project>().HasIndex(x => x.WorkspaceId);

        modelBuilder.Entity<DeviceGrant>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<DeviceGrant>().HasIndex(x => x.WorkspaceId);

        modelBuilder.Entity<Connection>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<Connection>().HasIndex(x => x.WorkspaceId);

        modelBuilder.Entity<SpoolmanConnection>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<SpoolmanConnection>().HasIndex(x => x.WorkspaceId);

        modelBuilder.Entity<WebhookSubscription>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<WebhookSubscription>().HasIndex(x => x.WorkspaceId);

        modelBuilder.Entity<UserApiKey>().HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<UserApiKey>().HasIndex(x => x.WorkspaceId);
    }
}
