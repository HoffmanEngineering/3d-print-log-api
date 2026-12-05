using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using PrintLogApi.Caching;
using PrintLogApi.Models;

namespace PrintLogApi.Workspaces;

/// <summary>
/// Every authenticated request needs the caller's memberships, so they are cached per user for
/// ten minutes. A change to a user's memberships must call <see cref="InvalidateAsync"/>.
/// </summary>
public sealed class WorkspaceCallers(HybridCache cache, CachedComputation computation) : IWorkspaceCallers
{
    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(10),
        LocalCacheExpiration = TimeSpan.FromMinutes(10),
    };

    public static string CacheKey(long userId) => $"workspace_memberships:{userId}";

    public async Task<WorkspaceCaller> ForUserAsync(long userId, long? activeWorkspaceId, CancellationToken ct)
    {
        // The factory runs in CachedComputation's scope, with HybridCache's token: its result is
        // shared with every request waiting on the key, and it may write the personal workspace.
        var memberships = await cache.GetOrCreateAsync(
            CacheKey(userId),
            (computation, userId),
            static (state, token) => state.computation.RunAsync(
                (services, t) => LoadAsync(services.GetRequiredService<PrintLogContext>(), state.userId, t),
                token),
            CacheOptions,
            cancellationToken: ct);

        var active = activeWorkspaceId ?? memberships.PersonalWorkspaceId;
        if (!memberships.Roles.ContainsKey(active))
        {
            throw WorkspaceNotFoundException.NotAMember(active);
        }

        return new WorkspaceCaller(userId, memberships.PersonalWorkspaceId, active, memberships.Roles);
    }

    public Task InvalidateAsync(long userId, CancellationToken ct) =>
        cache.RemoveAsync(CacheKey(userId), ct).AsTask();

    private static async Task<CachedMemberships> LoadAsync(PrintLogContext db, long userId, CancellationToken ct)
    {
        var personal = await PersonalWorkspaces.GetOrCreateAsync(db, userId, ct);
        var roles = await db.Memberships
            .Where(m => m.UserId == userId && m.Workspace.DeletedAt == null)
            .Select(m => new { m.WorkspaceId, m.Role })
            .ToDictionaryAsync(m => m.WorkspaceId, m => m.Role, ct);
        return new CachedMemberships(personal, roles);
    }

    /// <summary>What is cached per user. Immutable, so a cache hit hands out the stored instance.</summary>
    [ImmutableObject(true)]
    public sealed record CachedMemberships(long PersonalWorkspaceId, IReadOnlyDictionary<long, WorkspaceRole> Roles);
}
