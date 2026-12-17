namespace Ishanova.Redis.RedisCache;

/// <summary>
/// The lifecycle notifications of a cache. A flags enum: subscribe to any combination, for example
/// <c>CacheEventTypes.Removed | CacheEventTypes.Invalidated</c>, or <see cref="All"/>. Every <see cref="CacheEvent"/>
/// carries exactly one of these values.
/// </summary>
[Flags]
public enum CacheEventTypes : long
{
    /// <summary>No events.</summary>
    None = 0,

    /// <summary>An initial load (<c>InitializeAsync</c>) started in this process.</summary>
    Initializing = 1L << 0,

    /// <summary>An initial load completed, or was skipped because another instance already completed it.</summary>
    Initialized = 1L << 1,

    /// <summary>An initial load failed or was cancelled.</summary>
    InitializationFailed = 1L << 2,

    /// <summary>A read returned a cached answer: a value, a stale value or a cached not-found answer (see <see cref="CacheEvent.Status"/>).</summary>
    CacheHit = 1L << 3,

    /// <summary>A read found no servable answer.</summary>
    CacheMiss = 1L << 4,

    /// <summary>
    /// A read found an entry whose lifetime had ended but which Redis still retained (fail-safe or consistency
    /// retention). Observed lazily on reads only; Redis key expiry itself is not observed (see the remarks of <see cref="CacheEvent"/>).
    /// </summary>
    Expired = 1L << 5,

    /// <summary>A refresh started: background, early, scheduled or a manual <c>RefreshAsync</c>.</summary>
    Refreshing = 1L << 6,

    /// <summary>A refresh stored a new value (or a not-found answer).</summary>
    Refreshed = 1L << 7,

    /// <summary>A refresh failed: the factory threw or timed out, or the write failed.</summary>
    RefreshFailed = 1L << 8,

    /// <summary>A write stored a value for a key that had no live value.</summary>
    Added = 1L << 9,

    /// <summary>A write replaced a live value.</summary>
    Updated = 1L << 10,

    /// <summary>A key was removed (<c>Remove</c>, <c>RemoveMany</c>), locally or, with remote notifications, by another instance.</summary>
    Removed = 1L << 11,

    /// <summary>A tag, group, tenant or the whole scope was invalidated (see <see cref="CacheEvent.Tag"/>, <see cref="CacheEvent.Group"/>, <see cref="CacheEvent.Status"/>).</summary>
    Invalidated = 1L << 12,

    /// <summary>An entry was evicted by the cache itself: exact LRU capacity, or the in-process L1 cache.</summary>
    Evicted = 1L << 13,

    /// <summary>The circuit breaker changed state (see <see cref="CacheEvent.CircuitState"/>).</summary>
    CircuitStateChanged = 1L << 14,

    /// <summary>A connection to a Redis server was lost.</summary>
    ConnectionLost = 1L << 15,

    /// <summary>A connection to a Redis server was restored.</summary>
    ConnectionRestored = 1L << 16,

    /// <summary>The Redis topology changed (a failover, a configuration broadcast or server maintenance).</summary>
    Failover = 1L << 17,

    /// <summary>The per-key events: hits, misses, expiry, refreshes, writes, removes and evictions.</summary>
    KeyEvents = CacheHit | CacheMiss | Expired | Refreshing | Refreshed | RefreshFailed | Added | Updated | Removed | Evicted,

    /// <summary>The cache-wide events: initialization, invalidation, circuit and connection changes.</summary>
    CacheWideEvents = Initializing | Initialized | InitializationFailed | Invalidated | CircuitStateChanged | ConnectionLost | ConnectionRestored | Failover,

    /// <summary>Every event.</summary>
    All = KeyEvents | CacheWideEvents,
}

/// <summary>Where an event happened.</summary>
public enum CacheEventOrigin
{
    /// <summary>In this process.</summary>
    Local,

    /// <summary>
    /// In another process of the same cache, relayed through Redis pub/sub (<c>Events.EnableRemoteNotifications</c>
    /// for removes and invalidations, <c>Events.EnableWriteNotifications</c> for writes).
    /// Delivery is at most once and may be lost; see the remarks of <see cref="CacheEvent"/>.
    /// </summary>
    Remote,
}

/// <summary>The state of a cache's circuit breaker.</summary>
public enum CacheCircuitState
{
    /// <summary>Redis is used normally.</summary>
    Closed,

    /// <summary>Redis calls are skipped until the break duration ends.</summary>
    Open,

    /// <summary>One probe call is testing whether Redis has recovered.</summary>
    HalfOpen,
}
