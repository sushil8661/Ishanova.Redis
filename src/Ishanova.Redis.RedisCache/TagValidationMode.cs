namespace Ishanova.Redis.RedisCache;

/// <summary>How reads check whether an entry's tags (and scope epochs) were invalidated (ARCHITECTURE.md §9.6, §11.2).</summary>
public enum TagValidationMode
{
    /// <summary>
    /// Default. Current tag versions are read from Redis on every read. After an invalidation returns,
    /// reads that start later never return invalidated entries (G-T1). The read is not atomic (G-T2) but is safe.
    /// </summary>
    Strict,

    /// <summary>
    /// Tag versions are cached in-process for at most <c>BoundedStaleness</c> and updated through pub/sub.
    /// Invalidations become visible within that bound (G-T6). Required for the L1 cache.
    /// </summary>
    Bounded,
}
