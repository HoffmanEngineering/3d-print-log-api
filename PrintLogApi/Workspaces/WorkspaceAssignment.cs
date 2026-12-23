using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// Runs at the start of every save: an owned row added without a <c>WorkspaceId</c> gets its
/// owner's personal workspace, created in the same save if the owner has none yet. This keeps
/// every write path, the dozens of tests and seeders that insert rows directly included,
/// correct before each service sets the workspace itself. <see cref="UserApiKey"/> is never
/// assigned: a null <c>WorkspaceId</c> there means a user key.
/// </summary>
public static class WorkspaceAssignment
{
    public static void AssignMissing(PrintLogContext context) =>
        AssignAsync(context, isAsync: false, CancellationToken.None).GetAwaiter().GetResult();

    public static Task AssignMissingAsync(PrintLogContext context, CancellationToken ct) =>
        AssignAsync(context, isAsync: true, ct);

    /// <summary>The owner key property of each entity type that belongs to a workspace.</summary>
    private static string? OwnerProperty(object entity) => entity switch
    {
        Printer or DeviceGrant or Connection or SpoolmanConnection or WebhookSubscription => "UserId",
        Filament or Project => nameof(TimestampEntity.CreatedById),
        _ => null,
    };

    private static async Task AssignAsync(PrintLogContext context, bool isAsync, CancellationToken ct)
    {
        // Entries() runs DetectChanges, so foreign keys set through navigations are fixed up.
        var pending = new List<(EntityEntry Entry, long OwnerKey, bool OwnerIsNew)>();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State != EntityState.Added || OwnerProperty(entry.Entity) is not { } ownerProperty)
            {
                continue;
            }

            if (entry.Property("WorkspaceId").CurrentValue is not null)
            {
                continue;
            }

            var owner = entry.Property(ownerProperty);
            if (owner.CurrentValue is not long ownerKey || ownerKey == 0)
            {
                continue;
            }

            pending.Add((entry, ownerKey, owner.IsTemporary));
        }

        if (pending.Count == 0)
        {
            return;
        }

        // Personal workspaces already in this save (sign-up adds one with its user).
        var tracked = context.ChangeTracker.Entries<Workspace>()
            .Where(w => w.State == EntityState.Added && w.Entity.Kind == WorkspaceKind.Personal)
            .ToList();
        Workspace? TrackedFor(long ownerKey) =>
            tracked.FirstOrDefault(w => Equals(w.Property(x => x.CreatedById).CurrentValue, ownerKey))?.Entity;

        // Owners added in this same save have only a temporary key, so nothing in the database.
        foreach (var group in pending.Where(p => p.OwnerIsNew).GroupBy(p => p.OwnerKey))
        {
            var workspace = TrackedFor(group.Key);
            if (workspace is null)
            {
                var user = context.ChangeTracker.Entries<User>()
                    .FirstOrDefault(u => Equals(u.Property(x => x.Id).CurrentValue, group.Key))?.Entity;
                if (user is null)
                {
                    continue;
                }

                workspace = PersonalWorkspaces.AddFor(context, user);
            }

            foreach (var (entry, _, _) in group)
            {
                entry.Reference("Workspace").CurrentValue = workspace;
            }
        }

        var stored = pending.Where(p => !p.OwnerIsNew).ToList();
        if (stored.Count == 0)
        {
            return;
        }

        var ownerIds = stored.Select(p => p.OwnerKey).Distinct().ToList();
        var existingQuery = context.Workspaces
            .Where(w => w.Kind == WorkspaceKind.Personal && ownerIds.Contains(w.CreatedById))
            .Select(w => new { w.CreatedById, w.Id });
        var existing = (isAsync ? await existingQuery.ToListAsync(ct) : existingQuery.ToList())
            .ToDictionary(w => w.CreatedById, w => w.Id);

        var missing = ownerIds.Where(id => !existing.ContainsKey(id) && TrackedFor(id) is null).ToList();
        var created = new Dictionary<long, Workspace>();
        if (missing.Count > 0)
        {
            var usersQuery = context.Users
                .Where(u => missing.Contains(u.Id))
                .Select(u => new { u.Id, u.DisplayName, u.LastSpoolNumber });
            foreach (var user in isAsync ? await usersQuery.ToListAsync(ct) : usersQuery.ToList())
            {
                var workspace = PersonalWorkspaces.NewWorkspace(user.DisplayName, user.LastSpoolNumber);
                workspace.CreatedById = user.Id;
                context.Workspaces.Add(workspace);
                context.Memberships.Add(PersonalWorkspaces.NewOwnerMembership(workspace, user.Id));
                created[user.Id] = workspace;
            }
        }

        foreach (var (entry, ownerKey, _) in stored)
        {
            if (existing.TryGetValue(ownerKey, out var workspaceId))
            {
                entry.Property("WorkspaceId").CurrentValue = (long?)workspaceId;
            }
            else if ((created.GetValueOrDefault(ownerKey) ?? TrackedFor(ownerKey)) is { } workspace)
            {
                entry.Reference("Workspace").CurrentValue = workspace;
            }

            // An owner id that names no user is left alone: the save fails on its foreign key.
        }
    }
}
