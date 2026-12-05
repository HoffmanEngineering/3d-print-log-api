using Microsoft.Extensions.Caching.Memory;
using PrintLogApi.Caching;

namespace PrintLogApi.Services;

/// <summary>
/// Implementation of cache version service using in-memory cache.
/// Manages per-user cache versions to enable efficient cache invalidation.
///
/// <para>Deliberately still on IMemoryCache after #68, on three counts. It is the <i>source</i>
/// of the version GUIDs that every HybridCache key is built from, so putting it behind the
/// cache it feeds inverts the dependency for no gain. Its contract is synchronous and
/// HybridCache is async-only, which would push a Task up through every caller that composes a
/// cache key. And there is nothing to deduplicate: the "computation" on a miss is
/// Guid.NewGuid(), so a stampede costs a few wasted GUIDs, and two racing callers each minting
/// their own is harmless — a version nobody has cached under yet invalidates nothing.</para>
/// </summary>
public class CacheVersionService(IMemoryCache cache) : ICacheVersionService
{
    private const string VERSION_PREFIX = "cache_version_user_";
    private const string WORKSPACE_VERSION_PREFIX = "cache_version_workspace_";

    /// <inheritdoc />
    public string GetUserCacheVersion(long userId) => Get($"{VERSION_PREFIX}{userId}");

    /// <inheritdoc />
    public void InvalidateUserCache(long userId) => Renew($"{VERSION_PREFIX}{userId}");

    /// <inheritdoc />
    public string GetWorkspaceCacheVersion(long workspaceId) => Get($"{WORKSPACE_VERSION_PREFIX}{workspaceId}");

    /// <inheritdoc />
    public void InvalidateWorkspaceCache(long workspaceId) => Renew($"{WORKSPACE_VERSION_PREFIX}{workspaceId}");

    private static MemoryCacheEntryOptions Options() => new MemoryCacheEntryOptions()
        .SetSize(CacheBudget.SmallEntryBytes)
        .SetSlidingExpiration(TimeSpan.FromHours(24))
        .SetAbsoluteExpiration(TimeSpan.FromDays(7));

    private string Get(string key)
    {
        if (!cache.TryGetValue(key, out string? version))
        {
            version = Guid.NewGuid().ToString("N");
            cache.Set(key, version, Options());
        }

        // Null-forgiven: nothing ever caches a null under these keys - the miss branch above
        // assigns one, and Renew only ever stores a fresh GUID.
        return version!;
    }

    private void Renew(string key) => cache.Set(key, Guid.NewGuid().ToString("N"), Options());
}
