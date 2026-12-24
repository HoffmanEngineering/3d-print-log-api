using Microsoft.EntityFrameworkCore;
using PrintLogApi.Extensions;
using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// Every user has exactly one personal workspace (a filtered unique index on
/// <c>Workspaces.CreatedById</c> where <c>Kind = Personal</c> holds it), with the user as its
/// Owner. Sign-up creates it; these helpers create it for anyone who has none yet.
/// </summary>
public static class PersonalWorkspaces
{
    /// <summary>The name a personal workspace gets: the display name, else "Personal".</summary>
    public static string NameFor(string? displayName)
    {
        var name = displayName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return "Personal";
        }

        return name.Length > Workspace.NameMaxLength ? name[..Workspace.NameMaxLength] : name;
    }

    /// <summary>
    /// Adds a personal workspace and the Owner membership for <paramref name="user"/> to the
    /// change tracker, linked through navigations so it also works for a user added in the same
    /// save. Nothing is saved here.
    /// </summary>
    public static Workspace AddFor(PrintLogContext context, User user)
    {
        var workspace = NewWorkspace(user.DisplayName, user.LastSpoolNumber);
        workspace.CreatedBy = user;
        context.Workspaces.Add(workspace);
        context.Memberships.Add(NewOwnerMembership(workspace, user));
        return workspace;
    }

    /// <summary>
    /// The id of the user's personal workspace, created first if there is none. Saves the
    /// context, so call it with no other pending changes. Two concurrent first calls for one
    /// user race on the unique index; the loser reads back the winner's workspace.
    /// </summary>
    public static async Task<long> GetOrCreateAsync(PrintLogContext context, long userId, CancellationToken ct)
    {
        var existing = await FindAsync(context, userId, ct);
        if (existing is { } id)
        {
            return id;
        }

        var user = await context.Users
            .Where(u => u.Id == userId)
            .Select(u => new { u.DisplayName, u.LastSpoolNumber })
            .SingleOrDefaultAsync(ct)
            // Deleted: the user id behind a still-valid token is cached for hours after that.
            ?? throw new WorkspaceNotFoundException($"User {userId} does not exist, so has no workspace.");

        var workspace = NewWorkspace(user.DisplayName, user.LastSpoolNumber);
        workspace.CreatedById = userId;
        var membership = NewOwnerMembership(workspace, userId);
        context.Workspaces.Add(workspace);
        context.Memberships.Add(membership);

        try
        {
            await context.SaveChangesAsync(ct);
            return workspace.Id;
        }
        catch (DbUpdateException ex) when (UniqueConstraintViolation.IsUniqueViolation(ex))
        {
            return await FindAsync(context, userId, ct)
                ?? throw new InvalidOperationException($"Personal workspace for user {userId} was refused as a duplicate but cannot be read back.", ex);
        }
        finally
        {
            // Callers want the id, not tracked rows: a tracked workspace would later block
            // removing its user (a required NoAction relationship), and a refused one would be
            // sent again by the context's next save.
            context.Entry(membership).State = EntityState.Detached;
            context.Entry(workspace).State = EntityState.Detached;
        }
    }

    /// <summary>The user's personal workspace id, or null if there is none yet.</summary>
    public static Task<long?> FindAsync(PrintLogContext context, long userId, CancellationToken ct) =>
        context.Workspaces
            .Where(w => w.Kind == WorkspaceKind.Personal && w.CreatedById == userId)
            .Select(w => (long?)w.Id)
            .FirstOrDefaultAsync(ct);

    internal static Workspace NewWorkspace(string? displayName, int lastSpoolNumber) => new()
    {
        Kind = WorkspaceKind.Personal,
        Name = NameFor(displayName),
        LastSpoolNumber = lastSpoolNumber,
        CreatedDate = DateTime.UtcNow,
    };

    internal static Membership NewOwnerMembership(Workspace workspace, User user) => new()
    {
        Workspace = workspace,
        User = user,
        Role = WorkspaceRole.Owner,
        JoinedAt = workspace.CreatedDate,
        NotifyPrinterEvents = true,
    };

    internal static Membership NewOwnerMembership(Workspace workspace, long userId) => new()
    {
        Workspace = workspace,
        UserId = userId,
        Role = WorkspaceRole.Owner,
        JoinedAt = workspace.CreatedDate,
        NotifyPrinterEvents = true,
    };
}
