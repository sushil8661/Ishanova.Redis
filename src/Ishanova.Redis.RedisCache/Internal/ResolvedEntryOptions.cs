namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>Entry options after per-call values, cache defaults and library defaults were merged and validated (§5.3).</summary>
internal sealed record ResolvedEntryOptions
{
    public TimeSpan Expiration { get; init; }

    public TimeSpan? FreshFor { get; init; }

    public TimeSpan? SlidingExpiration { get; init; }

    public TimeSpan NotFoundExpiration { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    public CacheTagSnapshot? TagSnapshot { get; init; }

    public bool UseDistributedLock { get; init; }

    public bool EnableEarlyRefresh { get; init; }

    public string? Group { get; init; }

    public TimeSpan? GroupExpiration { get; init; }

    /// <summary>How long a value is kept after its logical expiry for fail-safe; zero when retention is off.</summary>
    public TimeSpan FailSafeRetention { get; init; }

    public long? SourceVersion { get; init; }

    public CacheWriteCondition WriteCondition { get; init; }

    /// <summary>Effective fail-safe: requested and possible (a fresh period or a retention period exists, so a fallback value can exist).</summary>
    public bool EnableFailSafe { get; init; }

    public TimeSpan FactoryTimeout { get; init; }
}
