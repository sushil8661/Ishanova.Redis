using Ishanova.Redis.RedisCache.Configuration;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Circuit breaker settings (ARCHITECTURE.md §12.3). The circuit opens when either rule trips: consecutive failures, or
/// a failure ratio over a sliding window. Refused credentials open it at once. Every setting can change at runtime.
/// </summary>
public sealed class CircuitBreakerOptions
{
    /// <summary>Consecutive classified Redis failures that open the circuit. Default 10. At least 1.</summary>
    public int ConsecutiveFailureThreshold { get; set; } = RedisCacheDefaults.CircuitBreakerFailureThreshold;

    /// <summary>How long the circuit stays open before one probe is allowed. Default 10 seconds. Greater than zero.</summary>
    public TimeSpan BreakDuration { get; set; } = RedisCacheDefaults.CircuitBreakerBreakDuration;

    /// <summary>
    /// Fraction of failed Redis calls within <see cref="SamplingDuration"/> that opens the circuit, so a server that
    /// fails intermittently (which keeps resetting the consecutive count) is also detected. Default 0.5. Between 0 and
    /// 1; 0 disables the ratio rule.
    /// </summary>
    public double FailureRatioThreshold { get; set; } = RedisCacheDefaults.CircuitBreakerFailureRatio;

    /// <summary>
    /// The ratio rule applies only when at least this many calls were made within <see cref="SamplingDuration"/>, so a
    /// few failures at low traffic do not open the circuit. Default 20. At least 1.
    /// </summary>
    public int MinimumThroughput { get; set; } = RedisCacheDefaults.CircuitBreakerMinimumThroughput;

    /// <summary>The sliding window of the ratio rule. Default 30 seconds. Greater than zero.</summary>
    public TimeSpan SamplingDuration { get; set; } = RedisCacheDefaults.CircuitBreakerSamplingDuration;
}

/// <summary>Per-process limits on concurrent factory calls (ARCHITECTURE.md §12.3).</summary>
public sealed class SourceConcurrencyOptions
{
    /// <summary>Cap while Redis is healthy. Default <see langword="null"/> (unlimited), because single-flight already collapses duplicate loads.</summary>
    public int? MaxConcurrentFactoryCalls { get; set; }

    /// <summary>Cap while the circuit is open, so a Redis outage does not become a source outage. Default 32.</summary>
    public int MaxConcurrentFactoryCallsWhileDegraded { get; set; } = RedisCacheDefaults.MaxConcurrentFactoryCallsWhileDegraded;

    /// <summary>How long a call waits for a slot before <see cref="CacheSourceOverloadedException"/>. Default 2 seconds.</summary>
    public TimeSpan QueueTimeout { get; set; } = RedisCacheDefaults.SourceQueueTimeout;
}

/// <summary>Limits of bulk operations (<c>GetMany</c>, <c>SetMany</c>, <c>RemoveMany</c>, <c>GetOrCreateMany</c>, initial load, semantic batches).</summary>
public sealed class BulkOptions
{
    /// <summary>
    /// The most keys sent in one pipelined batch; larger calls are split into batches of this size, so a large call never
    /// becomes one huge burst of commands. Default 1 000. From 1 to 100 000.
    /// </summary>
    public int MaxBatchSize { get; set; } = RedisCacheDefaults.BulkMaxBatchSize;

    /// <summary>The most batches (or semantic operations) in flight at once for one call. Default 4. From 1 to 64.</summary>
    public int MaxConcurrency { get; set; } = RedisCacheDefaults.BulkMaxConcurrency;
}

/// <summary>Cache-wide settings of <c>InitializeAsync</c> (initial loads).</summary>
public sealed class InitializationOptions
{
    /// <summary>
    /// The lifetime of the cross-instance initialization lease. The loading instance renews it every third of this
    /// period, so it only matters when that instance dies: then another instance can take over after at most this long.
    /// Default 30 seconds. From 1 second to 1 hour.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = RedisCacheDefaults.InitializationLeaseDuration;

    /// <summary>
    /// How long an instance waits for another instance that is loading the same initialization before giving up with
    /// <see cref="CacheInitializationStatus.Failed"/> (a <see cref="TimeoutException"/>). Default 10 minutes. Greater than zero.
    /// </summary>
    public TimeSpan WaitTimeout { get; set; } = RedisCacheDefaults.InitializationWaitTimeout;
}

/// <summary>Lifecycle notification settings (<see cref="RedisCacheEvents"/>).</summary>
public sealed class EventOptions
{
    /// <summary>
    /// Events buffered per subscription; when a handler falls this far behind, newer events for it are dropped and
    /// counted. Default 1 024. From 16 to 1 000 000. Applies to subscriptions made after a change.
    /// </summary>
    public int QueueCapacity { get; set; } = RedisCacheDefaults.EventQueueCapacity;

    /// <summary>
    /// Whether removes and invalidations made by other instances are delivered as <see cref="CacheEventOrigin.Remote"/>
    /// events, through Redis pub/sub. Adds one subscription per connection and one PUBLISH per remove. At-most-once:
    /// messages sent while disconnected are lost. Default <see langword="false"/>. Read at startup.
    /// </summary>
    public bool EnableRemoteNotifications { get; set; }

    /// <summary>
    /// Whether successful writes are announced to the other instances of the same cache, which raise them as
    /// <see cref="CacheEventTypes.Added"/> or <see cref="CacheEventTypes.Updated"/> events with
    /// <see cref="CacheEventOrigin.Remote"/> and the written <see cref="CacheEvent.Version"/>.
    /// The key and tenant are available for readable identifiers. Both are null for hashed identifiers,
    /// including those hashed automatically (see <see cref="CacheEvent.Key"/>).
    /// Uses the same pub/sub channel as <see cref="EnableRemoteNotifications"/>: one PUBLISH per successful write, sent
    /// after the write. Best effort and at most once: messages sent while an instance is disconnected are lost, never
    /// replayed, and may arrive after a later change. A notification says that a value was written; read the key to get
    /// the current value. Set it on every instance that writes or listens. Default <see langword="false"/>. Read at
    /// startup.
    /// </summary>
    public bool EnableWriteNotifications { get; set; }
}

/// <summary>Failover recovery journal settings (ARCHITECTURE.md §12.3.1).</summary>
public sealed class FailoverRecoveryOptions
{
    /// <summary>Whether removes and invalidations are replayed after reconnects and failovers. Default <see langword="true"/>.</summary>
    public bool Enabled { get; set; } = RedisCacheDefaults.FailoverRecoveryEnabled;

    /// <summary>How far back operations are replayed. Default 60 seconds.</summary>
    public TimeSpan ReplayWindow { get; set; } = RedisCacheDefaults.FailoverReplayWindow;

    /// <summary>Maximum journaled operations; on overflow the replay invalidates the whole scope. Default 10 000.</summary>
    public int JournalCapacity { get; set; } = RedisCacheDefaults.FailoverJournalCapacity;
}

/// <summary>Active cleanup (reclaimer) settings (ARCHITECTURE.md §9.7).</summary>
public sealed class ReclaimOptions
{
    /// <summary>Whether invalidated entries are deleted in the background. Default <see langword="true"/>.</summary>
    public bool Enabled { get; set; } = RedisCacheDefaults.ReclaimEnabled;

    /// <summary>Interval between polls of the job stream. Default 5 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = RedisCacheDefaults.ReclaimPollInterval;

    /// <summary>Members processed per Redis call. Default 100.</summary>
    public int BatchSize { get; set; } = RedisCacheDefaults.ReclaimBatchSize;

    /// <summary>Jobs pending longer than this are taken over from crashed workers. Default 2 minutes.</summary>
    public TimeSpan ClaimIdleTimeout { get; set; } = RedisCacheDefaults.ReclaimClaimIdleTimeout;

    /// <summary>Number of expiry buckets per tag; bucket width = MaxEntryLifetime / BucketCount. Default 64.</summary>
    public int BucketCount { get; set; } = RedisCacheDefaults.ReclaimBucketCount;

    /// <summary>Approximate maximum length of the job stream. Default 10 000.</summary>
    public int StreamMaxLength { get; set; } = RedisCacheDefaults.ReclaimStreamMaxLength;
}

/// <summary>In-process L1 cache settings (ARCHITECTURE.md §9.11). Requires <see cref="TagValidationMode.Bounded"/>.</summary>
public sealed class LocalCacheOptions
{
    /// <summary>Whether the L1 cache is used. Default <see langword="false"/>.</summary>
    public bool Enabled { get; set; } = RedisCacheDefaults.LocalCacheEnabled;

    /// <summary>Longest an L1 entry is served without consulting Redis. Default 5 seconds.</summary>
    public TimeSpan MaxAge { get; set; } = RedisCacheDefaults.LocalCacheMaxAge;

    /// <summary>Memory budget in bytes. Default 64 MiB.</summary>
    public long SizeLimitBytes { get; set; } = RedisCacheDefaults.LocalCacheSizeLimitBytes;
}

/// <summary>Exact LRU eviction settings (ARCHITECTURE.md §9.10).</summary>
public sealed class ExactLruOptions
{
    /// <summary>Whether entries are evicted in exact LRU order beyond <see cref="Capacity"/>. Default <see langword="false"/>.</summary>
    public bool Enabled { get; set; } = RedisCacheDefaults.ExactLruEnabled;

    /// <summary>Maximum entries of this scope; required when enabled.</summary>
    public int? Capacity { get; set; }

    /// <summary>Partitions; ordering is exact within each. Use 1 for globally exact order (a single hot key). Default 16.</summary>
    public int Partitions { get; set; } = RedisCacheDefaults.ExactLruPartitions;
}

/// <summary>Limits of the scope purge maintenance operation (ARCHITECTURE.md §9.15).</summary>
public sealed class MaintenanceOptions
{
    /// <summary>SCAN COUNT hint. Default 1000.</summary>
    public int PurgeScanCount { get; set; } = RedisCacheDefaults.PurgeScanCount;

    /// <summary>Maximum deletions per second. Default 5000.</summary>
    public int PurgeMaxKeysPerSecond { get; set; } = RedisCacheDefaults.PurgeMaxKeysPerSecond;
}

/// <summary>Bounded retries of removes and invalidations, which are always safe to repeat (each produces a newer version).</summary>
public sealed class RetryOptions
{
    /// <summary>Retries after a transient failure. Default 0: StackExchange.Redis already queues commands during brief reconnects, and retries add latency during outages.</summary>
    public int MaxRetries { get; set; }

    /// <summary>Delay before the first retry; doubled per attempt with ±20% jitter. Default 100 ms.</summary>
    public TimeSpan BaseDelay { get; set; } = RedisCacheDefaults.InvalidationRetryBaseDelay;
}
