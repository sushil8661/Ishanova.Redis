namespace Ishanova.Redis.RedisCache;

/// <summary>How an invalidation treats the entries it affects.</summary>
/// <remarks>
/// <para>Both modes are O(1) regardless of how many entries are affected, and both are atomic per tag or epoch shard.</para>
/// <para>A soft invalidation suits data that changed but whose previous version is still acceptable for a short time,
/// such as a product catalogue after a price import: readers keep getting an answer while the new data loads. A hard
/// invalidation suits data that must never be served again, such as revoked permissions.</para>
/// </remarks>
public enum CacheInvalidationMode
{
    /// <summary>
    /// Default. Affected entries are never returned again: reads report a miss and read-through calls run the factory.
    /// Invalidated entries are deleted in the background by the reclaimer.
    /// </summary>
    Hard,

    /// <summary>
    /// Affected entries are marked stale. <c>GetAsync</c> returns them as <see cref="CacheResultStatus.StaleHit"/>;
    /// <c>GetOrCreateAsync</c> returns them as stale and refreshes them once in the background (stale-while-revalidate),
    /// and serves them under fail-safe if that refresh fails. Cached not-found entries and semantic cache entries are
    /// treated as hard-invalidated. Staleness ends at the entry's own expiration or at the next invalidation of the same
    /// tag or scope, whichever comes first.
    /// </summary>
    Soft,
}
