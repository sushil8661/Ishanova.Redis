using Ishanova.Redis.RedisCache.Configuration;
using StackExchange.Redis;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Options of one named cache. Every value has a production default (see <c>docs/CONFIGURATION.md</c>) and can be
/// overridden individually. Options are validated at startup.
/// </summary>
public sealed class RedisCacheOptions
{
    /// <summary>A StackExchange.Redis connection string. One of <see cref="ConnectionString"/>, <see cref="ConfigurationOptions"/> or <see cref="ConnectionFactory"/> is required.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>StackExchange.Redis configuration, as an alternative to <see cref="ConnectionString"/>.</summary>
    /// <remarks>Connections created from a string or configuration are owned and disposed by the library.</remarks>
    public ConfigurationOptions? ConfigurationOptions { get; set; }

    /// <summary>Supplies an existing multiplexer. A supplied connection is never disposed by the library.</summary>
    public Func<IServiceProvider, IConnectionMultiplexer>? ConnectionFactory { get; set; }

    /// <summary>Whether the key space is private to this application (default) or shared by explicit opt-in.</summary>
    public CacheSharing Sharing { get; set; } = CacheSharing.Isolated;

    /// <summary>
    /// Identifies the application in isolated scopes; <c>[A-Za-z0-9_-]{1,64}</c>. Defaults to the host's application name
    /// (with other characters replaced by '-'). Must stay stable across deployments and differ between applications;
    /// set it explicitly in production. Required in the host-less factory.
    /// </summary>
    public string? ApplicationId { get; set; }

    /// <summary>Separates caches within one application in isolated mode; <c>[A-Za-z0-9_-]{1,64}</c>. Default <c>"default"</c>.</summary>
    public string Namespace { get; set; } = RedisCacheDefaults.Namespace;

    /// <summary>Names the shared key space; required when <see cref="Sharing"/> is <see cref="CacheSharing.Shared"/>, rejected otherwise.</summary>
    public string? SharedScopeName { get; set; }

    /// <summary>When <see langword="true"/>, root (non-tenant) operations throw <see cref="InvalidOperationException"/>.</summary>
    public bool RequireTenant { get; set; }

    /// <summary>
    /// Whether entries carry scope and tenant epochs, which make <c>InvalidateAllAsync</c> an O(1) operation. Default
    /// <see langword="true"/>. Disabling it removes one pipelined GET from every read and the version capture from
    /// untagged writes (one round trip instead of two), but <c>InvalidateAllAsync</c> then throws
    /// <see cref="InvalidOperationException"/>. Toggling the option makes existing entries read as misses; it never
    /// makes an invalidated entry visible again.
    /// </summary>
    public bool EnableScopeInvalidation { get; set; } = RedisCacheDefaults.EnableScopeInvalidation;

    /// <summary>
    /// When <see langword="true"/>, cache keys, tags and tenant IDs are always hashed (SHA-256) in Redis key names, so
    /// they never appear in plain text in Redis, monitoring tools or SCAN output. Default <see langword="false"/>:
    /// short printable identifiers stay readable, which helps debugging. Changing it moves the cache to a new key space
    /// (old entries are abandoned until their TTL).
    /// </summary>
    public bool HashKeys { get; set; }

    /// <summary>Shards of the scope and tenant epoch counters used by <c>InvalidateAllAsync</c>. Default 16.</summary>
    public int ScopeEpochShards { get; set; } = RedisCacheDefaults.ScopeEpochShards;

    /// <summary>Prefix of every key, channel and stream the library uses; must not contain '{', '}' or ':'. Default <c>"isc"</c>.</summary>
    public string KeyPrefix { get; set; } = RedisCacheDefaults.KeyPrefix;

    /// <summary>Bump when cached types change incompatibly; each version has its own entry key space. Default 1.</summary>
    public int SchemaVersion { get; set; } = RedisCacheDefaults.SchemaVersion;

    /// <summary>Defaults applied to every entry; per-call <see cref="CacheEntryOptions"/> override them value by value.</summary>
    public CacheEntryOptions DefaultEntryOptions { get; set; } = new()
    {
        Expiration = RedisCacheDefaults.Expiration,
        NotFoundExpiration = RedisCacheDefaults.NotFoundExpiration,
        UseDistributedLock = RedisCacheDefaults.UseDistributedLock,
        EnableEarlyRefresh = RedisCacheDefaults.EnableEarlyRefresh,
        EnableFailSafe = RedisCacheDefaults.EnableFailSafe,
        FactoryTimeout = RedisCacheDefaults.FactoryTimeout,
    };

    /// <summary>Upper bound for every TTL. Default 24 hours.</summary>
    public TimeSpan MaxEntryLifetime { get; set; } = RedisCacheDefaults.MaxEntryLifetime;

    /// <summary>TTLs are reduced by a random fraction up to this ratio, never extended. Default 0.10.</summary>
    public double JitterRatio { get; set; } = RedisCacheDefaults.JitterRatio;

    /// <summary>How reads validate tags. Default <see cref="TagValidationMode.Strict"/>.</summary>
    public TagValidationMode TagValidation { get; set; } = TagValidationMode.Strict;

    /// <summary>Bounded mode: the longest a cached tag version is trusted. Default 1 second.</summary>
    public TimeSpan BoundedStaleness { get; set; } = RedisCacheDefaults.BoundedStaleness;

    /// <summary>Maximum serialized value size. Default 1 MiB.</summary>
    public int MaxPayloadBytes { get; set; } = RedisCacheDefaults.MaxPayloadBytes;

    /// <summary>Values at least this large are Deflate-compressed. Default 4 KiB.</summary>
    public int CompressionThresholdBytes { get; set; } = RedisCacheDefaults.CompressionThresholdBytes;

    /// <summary>Maximum tags per entry. Default 16.</summary>
    public int MaxTagsPerEntry { get; set; } = RedisCacheDefaults.MaxTagsPerEntry;

    /// <summary>Maximum tag length in characters. Default 128.</summary>
    public int MaxTagLength { get; set; } = RedisCacheDefaults.MaxTagLength;

    /// <summary>
    /// How long a caller waits for another process's load of the same key before loading by itself. When unset (the
    /// default) it equals the load window: <c>DefaultEntryOptions.FactoryTimeout</c> + <c>SourceConcurrency.QueueTimeout</c>
    /// + <see cref="LeaseSafetyMargin"/> (37 seconds with the defaults), so a slow source is still called once across all
    /// processes. A waiter stops waiting as soon as the other load publishes its value or gives up its lease. A shorter
    /// value bounds the wait but lets waiters call the source themselves while the first load is still running; that is
    /// still safe, because writes are version-checked (§10.2).
    /// </summary>
    public TimeSpan? LockWaitTimeout { get; set; }

    /// <summary>
    /// Lease TTL = factory timeout + <c>SourceConcurrency.QueueTimeout</c> + this margin, which covers command latency
    /// around a load. Default 5 seconds.
    /// </summary>
    public TimeSpan LeaseSafetyMargin { get; set; } = RedisCacheDefaults.LeaseSafetyMargin;

    /// <summary>Per-process cap on concurrent background refreshes; when full, refreshes are skipped. Default 32.</summary>
    public int MaxConcurrentBackgroundRefreshes { get; set; } = RedisCacheDefaults.MaxConcurrentBackgroundRefreshes;

    /// <summary>Pause between background refresh attempts of a key after one failed. Default 5 seconds.</summary>
    public TimeSpan RefreshFailureBackoff { get; set; } = RedisCacheDefaults.RefreshFailureBackoff;

    /// <summary>XFetch beta; higher values refresh earlier. Default 1.0.</summary>
    public double EarlyRefreshBeta { get; set; } = RedisCacheDefaults.EarlyRefreshBeta;

    /// <summary>When <see langword="true"/>, failed writes throw <see cref="CacheWriteException"/> in addition to being reported. Default <see langword="false"/>.</summary>
    public bool ThrowOnWriteFailure { get; set; } = RedisCacheDefaults.ThrowOnWriteFailure;

    /// <summary>When <see langword="true"/>, reads that cannot reach Redis throw <see cref="CacheUnavailableException"/> instead of reporting a miss (with <see cref="CacheResult{T}.Failure"/> set). Default <see langword="false"/>.</summary>
    public bool ThrowOnReadFailure { get; set; }

    /// <summary>Whether library-owned connections include command details (key names) in StackExchange.Redis exception messages. Default <see langword="false"/>, because keys can contain personal data.</summary>
    public bool IncludeCommandDetailsInExceptions { get; set; }

    /// <summary>Retries of removes and invalidations after transient failures.</summary>
    public RetryOptions InvalidationRetry { get; set; } = new();

    /// <summary>Circuit breaker settings.</summary>
    public CircuitBreakerOptions CircuitBreaker { get; set; } = new();

    /// <summary>Limits on concurrent factory calls, protecting the data source.</summary>
    public SourceConcurrencyOptions SourceConcurrency { get; set; } = new();

    /// <summary>Cross-instance coordination of initial loads.</summary>
    public InitializationOptions Initialization { get; set; } = new();

    /// <summary>Lifecycle notifications.</summary>
    public EventOptions Events { get; set; } = new();

    /// <summary>Batch size and concurrency limits of bulk operations and initial loads.</summary>
    public BulkOptions Bulk { get; set; } = new();

    /// <summary>Automatic replay of removes and invalidations after failover.</summary>
    public FailoverRecoveryOptions FailoverRecovery { get; set; } = new();

    /// <summary>Active cleanup of invalidated entries.</summary>
    public ReclaimOptions Reclaim { get; set; } = new();

    /// <summary>The optional in-process L1 cache.</summary>
    public LocalCacheOptions LocalCache { get; set; } = new();

    /// <summary>The optional exact LRU eviction strategy.</summary>
    public ExactLruOptions ExactLru { get; set; } = new();

    /// <summary>Limits of <see cref="IRedisCacheMaintenance.PurgeScopeAsync"/>.</summary>
    public MaintenanceOptions Maintenance { get; set; } = new();
}
