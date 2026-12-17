namespace Ishanova.Redis.RedisCache.Configuration;

/// <summary>
/// Default option values (ARCHITECTURE.md §5). These are initial engineering choices, not performance claims;
/// revisit them once benchmark baselines exist.
/// </summary>
internal static class RedisCacheDefaults
{
    /// <summary>Short, to save memory per key; identifies library keys in SCAN and monitoring.</summary>
    public const string KeyPrefix = "isc";

    /// <summary>Separates caches within one application when no namespace is configured.</summary>
    public const string Namespace = "default";

    /// <summary>Bumped by consumers when cached types change incompatibly; old and new deployments coexist.</summary>
    public const int SchemaVersion = 1;

    /// <summary>O(1) scope invalidation is part of the default feature set; the lightweight path is opt-in.</summary>
    public const bool EnableScopeInvalidation = true;

    /// <summary>The first retry delay of removes and invalidations.</summary>
    public static readonly TimeSpan InvalidationRetryBaseDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Spreads the per-read scope-epoch check across slots, so no single key is read by every request.</summary>
    public const int ScopeEpochShards = 16;

    /// <summary>A moderate default; applications should set their own.</summary>
    public static readonly TimeSpan Expiration = TimeSpan.FromMinutes(10);

    /// <summary>Short enough that new records appear quickly; long enough to absorb repeated lookups of missing keys.</summary>
    public static readonly TimeSpan NotFoundExpiration = TimeSpan.FromSeconds(30);

    /// <summary>Protects the source on cold keys across instances; costs one extra command on a miss only.</summary>
    public const bool UseDistributedLock = true;

    /// <summary>Extra source calls should be opt-in.</summary>
    public const bool EnableEarlyRefresh = false;

    /// <summary>Availability: serve known-stale data rather than fail. Active only when FreshFor is set.</summary>
    public const bool EnableFailSafe = true;

    /// <summary>Bounds factory runs, and with them lease and tombstone lifetimes (§10).</summary>
    public static readonly TimeSpan FactoryTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound for every TTL; sizes tag-key TTLs and membership buckets.</summary>
    public static readonly TimeSpan MaxEntryLifetime = TimeSpan.FromHours(24);

    /// <summary>TTLs are reduced by up to 10% (never extended), which spreads synchronized expiry.</summary>
    public const double JitterRatio = 0.10;

    /// <summary>Bounded mode only: the longest a cached tag version is trusted.</summary>
    public static readonly TimeSpan BoundedStaleness = TimeSpan.FromSeconds(1);

    /// <summary>Large values block Redis's single command thread and the multiplexer pipeline.</summary>
    public const int MaxPayloadBytes = 1024 * 1024;

    /// <summary>Below this size compression CPU rarely pays for itself.</summary>
    public const int CompressionThresholdBytes = 4 * 1024;

    /// <summary>Keeps the per-read tag check O(1) by bound.</summary>
    public const int MaxTagsPerEntry = 16;

    /// <summary>Bounds key size.</summary>
    public const int MaxTagLength = 128;

    /// <summary>
    /// Retained values cost memory for every entry, so fail-safe beyond the fresh period is opt-in. The consistency
    /// window (the load window plus a margin) is always kept regardless (§10.2).
    /// </summary>
    public static readonly TimeSpan FailSafeRetention = TimeSpan.Zero;

    /// <summary>Lease TTL = factory timeout + this margin.</summary>
    public static readonly TimeSpan LeaseSafetyMargin = TimeSpan.FromSeconds(5);

    /// <summary>Additional tombstone lifetime beyond the lease TTL, covering command latency around a load.</summary>
    public static readonly TimeSpan TombstoneExtraMargin = TimeSpan.FromSeconds(5);

    /// <summary>Stops synchronized soft expiry from flooding the source.</summary>
    public const int MaxConcurrentBackgroundRefreshes = 32;

    /// <summary>After a failed background refresh, keep serving stale data without retrying on every request.</summary>
    public static readonly TimeSpan RefreshFailureBackoff = TimeSpan.FromSeconds(5);

    /// <summary>The standard XFetch parameter.</summary>
    public const double EarlyRefreshBeta = 1.0;

    /// <summary>Write failures are reported in results, logs and metrics; throwing is opt-in.</summary>
    public const bool ThrowOnWriteFailure = false;

    /// <summary>Consecutive classified failures that open the circuit.</summary>
    public const int CircuitBreakerFailureThreshold = 10;

    /// <summary>How long the circuit stays open before a probe.</summary>
    public static readonly TimeSpan CircuitBreakerBreakDuration = TimeSpan.FromSeconds(10);

    /// <summary>Half of the calls in the sampling window failing opens the circuit.</summary>
    public const double CircuitBreakerFailureRatio = 0.5;

    /// <summary>Below this many calls in the window, the ratio rule does not apply.</summary>
    public const int CircuitBreakerMinimumThroughput = 20;

    /// <summary>The ratio rule's sliding window.</summary>
    public static readonly TimeSpan CircuitBreakerSamplingDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The StackExchange.Redis heartbeat interval of library-owned connections. Timeouts are detected on the heartbeat,
    /// so the default of 1 second let a call overrun its timeout by up to a second (known limitation 5).
    /// </summary>
    /// <summary>Keys per pipelined batch in bulk operations.</summary>
    public const int BulkMaxBatchSize = 1_000;

    /// <summary>Batches in flight at once in one bulk call.</summary>
    public const int BulkMaxConcurrency = 4;

    /// <summary>Lifetime of the initialization lease.</summary>
    public static readonly TimeSpan InitializationLeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>How long an instance waits for another instance's initialization.</summary>
    public static readonly TimeSpan InitializationWaitTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Events buffered per subscription.</summary>
    public const int EventQueueCapacity = 1_024;

    public static readonly TimeSpan ConnectionHeartbeatInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Per-process cap on concurrent factory calls while the circuit is open.</summary>
    public const int MaxConcurrentFactoryCallsWhileDegraded = 32;

    /// <summary>How long a factory call waits for a source-concurrency slot.</summary>
    public static readonly TimeSpan SourceQueueTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Automatic replay of recent removes and invalidations after failover (§12.3.1).</summary>
    public const bool FailoverRecoveryEnabled = true;

    /// <summary>Covers typical replication lag plus failover detection.</summary>
    public static readonly TimeSpan FailoverReplayWindow = TimeSpan.FromSeconds(60);

    /// <summary>Journal entries kept per cache; overflow falls back to scope-wide invalidation.</summary>
    public const int FailoverJournalCapacity = 10_000;

    /// <summary>Active cleanup is on by default.</summary>
    public const bool ReclaimEnabled = true;

    /// <summary>Interval between reclaimer polls.</summary>
    public static readonly TimeSpan ReclaimPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>Bounded work per Redis call.</summary>
    public const int ReclaimBatchSize = 100;

    /// <summary>Jobs pending longer than this are taken over from crashed workers.</summary>
    public static readonly TimeSpan ReclaimClaimIdleTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Membership bucket width = MaxEntryLifetime / BucketCount.</summary>
    public const int ReclaimBucketCount = 64;

    /// <summary>Approximate trim length of the reclaim job stream.</summary>
    public const int ReclaimStreamMaxLength = 10_000;

    /// <summary>The L1 cache is opt-in (D5).</summary>
    public const bool LocalCacheEnabled = false;

    /// <summary>Longest an L1 entry is served without consulting Redis.</summary>
    public static readonly TimeSpan LocalCacheMaxAge = TimeSpan.FromSeconds(5);

    /// <summary>L1 memory budget.</summary>
    public const long LocalCacheSizeLimitBytes = 64L * 1024 * 1024;

    /// <summary>Exact LRU is opt-in (D7); native Redis eviction is the default.</summary>
    public const bool ExactLruEnabled = false;

    /// <summary>Spreads LRU load across slots; ordering is exact within a partition.</summary>
    public const int ExactLruPartitions = 16;

    /// <summary>SCAN COUNT hint used by PurgeScopeAsync.</summary>
    public const int PurgeScanCount = 1000;

    /// <summary>Bounds the load PurgeScopeAsync puts on Redis.</summary>
    public const int PurgeMaxKeysPerSecond = 5000;

    /// <summary>Conservative, to limit false positives. Must be tuned per embedding model.</summary>
    public const double SemanticMinSimilarity = 0.95;

    /// <summary>KNN candidates checked in order (tag validity, content presence).</summary>
    public const int SemanticCandidateCount = 3;

    /// <summary>Matches returned by <c>SearchAsync</c> when neither the call nor a policy sets a limit.</summary>
    public const int SemanticMaxResults = 5;

    /// <summary>Upper bound of <c>MaxResults</c>: every match costs validation and content reads.</summary>
    public const int SemanticMaxResultsLimit = 100;

    /// <summary>Search-module default, made explicit.</summary>
    public const int SemanticHnswM = 16;

    /// <summary>Search-module default, made explicit.</summary>
    public const int SemanticHnswEfConstruction = 200;

    /// <summary>Default time-to-live of semantic cache responses.</summary>
    public static readonly TimeSpan SemanticDefaultExpiration = TimeSpan.FromHours(1);
}
