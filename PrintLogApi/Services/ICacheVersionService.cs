namespace PrintLogApi.Services;

/// <summary>
/// Service for managing cache versions per user to enable efficient cache invalidation.
/// </summary>
public interface ICacheVersionService
{
    /// <summary>
    /// Gets the current cache version for a user.
    /// </summary>
    /// <param name="userId">The user ID to get the cache version for.</param>
    /// <returns>The current cache version string.</returns>
    string GetUserCacheVersion(long userId);

    /// <summary>
    /// Invalidates all cached data for a user by generating a new cache version.
    /// </summary>
    /// <param name="userId">The user ID to invalidate the cache for.</param>
    void InvalidateUserCache(long userId);

    /// <summary>
    /// Gets the current cache version for a workspace. Keys for cached workspace data carry it
    /// alongside the reader's user version (<see cref="WorkspaceAndUserVersion"/>).
    /// </summary>
    string GetWorkspaceCacheVersion(long workspaceId);

    /// <summary>
    /// Invalidates all cached data of a workspace, for every member, by generating a new version.
    /// </summary>
    void InvalidateWorkspaceCache(long workspaceId);

    /// <summary>
    /// <c>w{workspace version}_u{user version}</c>: a write to the workspace and a change to the
    /// reader's own settings (units, currency) both change it.
    /// </summary>
    string WorkspaceAndUserVersion(long workspaceId, long userId) =>
        $"w{GetWorkspaceCacheVersion(workspaceId)}_u{GetUserCacheVersion(userId)}";

    /// <summary>
    /// After a write: bumps the acting user's version (as every write did before workspaces) and,
    /// when the resource is in one, its workspace's, so every member's cached reads go stale.
    /// </summary>
    void InvalidateResourceCaches(long userId, long? workspaceId)
    {
        InvalidateUserCache(userId);
        if (workspaceId is { } id)
        {
            InvalidateWorkspaceCache(id);
        }
    }
}
