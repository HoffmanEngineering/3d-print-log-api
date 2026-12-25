using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using PrintLogApi.Caching;
using PrintLogApi.Models.DTOs.Achievements;
using PrintLogApi.Services;

namespace PrintLogApi.Achievements;

/// <summary>
/// The answer to <c>GET api/achievements/me</c>, kept briefly. Working it out is a full
/// reconciliation pass: it reads every print the user has and measures every metric. The print
/// list and the new-print form ask for it on every visit, and between two writes the answer is the
/// same.
/// <para>
/// Two versions are in the key, because neither covers everything alone. The user's cache version
/// changes with nearly every write, including deletes, which raise no trigger. The version kept
/// here changes after every triggered pass, which covers the writes that leave the other alone,
/// such as a comment on the user's print or a profile edit.
/// </para>
/// <para>
/// The expiry is short because the pass also reads the clock (streaks) and repairs grants that a
/// failed pass missed. Both may now wait up to <see cref="Expiration"/>.
/// </para>
/// </summary>
public sealed class MyAchievementsCache(
    HybridCache cache, CachedComputation computation, IMemoryCache versions, ICacheVersionService userVersions)
{
    public static readonly TimeSpan Expiration = TimeSpan.FromMinutes(5);

    private static readonly HybridCacheEntryOptions Options = new()
    {
        Expiration = Expiration,
        LocalCacheExpiration = Expiration,
    };

    public async Task<MyAchievementsDto> GetAsync(long userId, CancellationToken ct) =>
        await cache.GetOrCreateAsync(
            $"achievements:me:{userId}:{userVersions.GetUserCacheVersion(userId)}:{Version(userId)}",
            (computation, userId),
            static (state, token) => state.computation.RunAsync(
                (services, t) => services.GetRequiredService<IAchievementQueryService>()
                    .GetMineAsync(state.userId, honorDismissedHint: true, t), token),
            Options,
            cancellationToken: ct);

    /// <summary>Forgets the user's answer: what they hold, their progress or their hint may differ now.</summary>
    public void Invalidate(long userId) => Renew(userId);

    private string Version(long userId) =>
        versions.TryGetValue(VersionKey(userId), out string? version) ? version! : Renew(userId);

    // A fresh GUID each time, so a version that expires can never bring an old entry back.
    private string Renew(long userId) => versions.Set(
        VersionKey(userId),
        Guid.NewGuid().ToString("N"),
        new MemoryCacheEntryOptions().SetSize(CacheBudget.SmallEntryBytes).SetAbsoluteExpiration(TimeSpan.FromHours(1)));

    private static string VersionKey(long userId) => $"achievements_me_version_{userId}";
}
