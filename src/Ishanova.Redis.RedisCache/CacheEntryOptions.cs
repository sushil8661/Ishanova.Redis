namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Per-call entry options. Every unset value falls back to <c>RedisCacheOptions.DefaultEntryOptions</c>,
/// and then to the library default. Invalid combinations throw <see cref="ArgumentException"/> naming the violated rule.
/// </summary>
public sealed record CacheEntryOptions
{
    /// <summary>Hard time-to-live. With <see cref="SlidingExpiration"/>, the maximum lifetime of the entry.</summary>
    public TimeSpan? Expiration { get; init; }

    /// <summary>
    /// Enables stale-while-revalidate: the entry is fresh for this long, then served as stale while one background
    /// refresh runs, until <see cref="Expiration"/>. Must be shorter than <see cref="Expiration"/>.
    /// </summary>
    public TimeSpan? FreshFor { get; init; }

    /// <summary>Sliding expiration window, capped by <see cref="Expiration"/>. Mutually exclusive with <see cref="FreshFor"/>.</summary>
    public TimeSpan? SlidingExpiration { get; init; }

    /// <summary>Time-to-live of a negative ("not found") entry.</summary>
    public TimeSpan? NotFoundExpiration { get; init; }

    /// <summary>Tags for logical group invalidation. At most <c>MaxTagsPerEntry</c>, each non-empty and at most <c>MaxTagLength</c> characters.</summary>
    public IReadOnlyCollection<string>? Tags { get; init; }

    /// <summary>
    /// For <c>SetAsync</c> only: tag versions captured with <c>CaptureTagVersionsAsync</c> before the value was loaded,
    /// so the value cannot survive an invalidation that happened during the load (G-T5). Must cover the same tags as <see cref="Tags"/>.
    /// </summary>
    public CacheTagSnapshot? TagSnapshot { get; init; }

    /// <summary>Whether a distributed lease coordinates loads of the same key across processes.</summary>
    public bool? UseDistributedLock { get; init; }

    /// <summary>Whether fresh entries may be refreshed probabilistically before they expire (XFetch).</summary>
    public bool? EnableEarlyRefresh { get; init; }

    /// <summary>
    /// Whether a stale or retained value is served when the factory fails or times out. Requires <see cref="FreshFor"/>
    /// (stale values) or <see cref="FailSafeRetention"/> (values kept after expiry).
    /// </summary>
    public bool? EnableFailSafe { get; init; }

    /// <summary>
    /// Maximum factory duration. A result that arrives later is discarded and never written.
    /// Cannot exceed the cache's default factory timeout, which sizes tombstones (G-E4).
    /// </summary>
    public TimeSpan? FactoryTimeout { get; init; }

    /// <summary>
    /// The group context the entry belongs to. Within one scope and tenant a key belongs to at most one group context at
    /// a time: the group is recorded inside the entry, so writing the key under another group moves it atomically, and
    /// <see cref="IRedisCache.InvalidateGroupAsync(string, System.Threading.CancellationToken)"/> invalidates every
    /// entry of the group in O(1). Group names follow the same rules as tags (non-empty, at most <c>MaxTagLength</c>
    /// characters) and are independent of tags: a group and a tag with the same name are unrelated.
    /// </summary>
    public string? Group { get; init; }

    /// <summary>
    /// The lifetime of a group context created by this write. When the group context expires, all its entries become
    /// invalid at once, and no entry of the group is ever stored longer than its group context lives. Applies only when
    /// the group context does not exist yet; an existing context keeps its lifetime. When unset (the default), group
    /// contexts never expire on their own and live until invalidated. Must be greater than zero and not exceed
    /// <c>MaxEntryLifetime</c>.
    /// </summary>
    public TimeSpan? GroupExpiration { get; init; }

    /// <summary>
    /// How long a value is kept after it expires, only to be served by fail-safe if a later load fails. A retained
    /// value is never returned as a hit: reads report a miss, and <c>GetOrCreateAsync</c> loads; only when that load
    /// fails or times out (and fail-safe is enabled) is the retained value returned, as a stale hit. Default zero (no
    /// retention). <see cref="Expiration"/> plus the retention must not exceed <c>MaxEntryLifetime</c>; not supported
    /// with <see cref="SlidingExpiration"/>.
    /// </summary>
    public TimeSpan? FailSafeRetention { get; init; }

    /// <summary>
    /// For <c>SetAsync</c>: the version of the source data being stored, for example a database row version or a
    /// last-modified timestamp in ticks. A write is rejected (<see cref="CacheWriteStatus.SupersededByNewerVersion"/>)
    /// when the stored entry has a higher source version, so an older value can never replace a newer one, whatever
    /// order concurrent writers finish in. For loads, return the version with
    /// <see cref="CacheFactoryResult{T}.WithSourceVersion(long)"/>.
    /// </summary>
    public long? SourceVersion { get; init; }

    /// <summary>
    /// For <c>SetAsync</c> only: write the value only if the key has no live entry
    /// (<see cref="CacheWriteCondition.IfNotExists"/>) or only if it has one (<see cref="CacheWriteCondition.IfExists"/>).
    /// The check and the write are one atomic step. A write whose condition is not met returns
    /// <see cref="CacheWriteStatus.ConditionNotMet"/>. Default <see cref="CacheWriteCondition.Always"/>.
    /// </summary>
    public CacheWriteCondition? WriteCondition { get; init; }
}
