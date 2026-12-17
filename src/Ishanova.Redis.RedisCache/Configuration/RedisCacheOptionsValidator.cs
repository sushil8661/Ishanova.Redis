using Ishanova.Redis.RedisCache.Internal;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Microsoft.Extensions.Options;

namespace Ishanova.Redis.RedisCache.Configuration;

/// <summary>
/// Startup validation of <see cref="RedisCacheOptions"/> (ARCHITECTURE.md §5.3). Every rule failure is reported at once,
/// so a misconfigured cache fails fast with a complete list instead of one error per restart.
/// </summary>
internal sealed class RedisCacheOptionsValidator : IValidateOptions<RedisCacheOptions>
{
    /// <summary>Upper bound for epoch shards: each InvalidateAllAsync sends one command per shard.</summary>
    private const int MaxScopeEpochShards = 1024;

    /// <summary>Jitter above half the TTL would make expiry times meaningless.</summary>
    private const double MaxJitterRatio = 0.5;

    /// <summary>More retries than this only prolong an outage for the caller; failures are reported either way.</summary>
    private const int MaxInvalidationRetries = 10;

    public ValidateOptionsResult Validate(string? name, RedisCacheOptions options)
    {
        var failures = new List<string>();
        ValidateConnectionAndScope(options, failures);
        ValidateLimits(options, failures);
        ValidateFeatures(options, failures);

        try
        {
            new EntryOptionsResolver(options).ValidateDefaults();
        }
        catch (ArgumentException exception)
        {
            failures.Add("DefaultEntryOptions: " + exception.Message);
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures.ConvertAll(failure => "Cache '" + (string.IsNullOrEmpty(name) ? "default" : name) + "': " + failure));
    }

    private static void ValidateConnectionAndScope(RedisCacheOptions options, List<string> failures)
    {
        Check(
            !string.IsNullOrWhiteSpace(options.ConnectionString) || options.ConfigurationOptions is not null || options.ConnectionFactory is not null,
            "One of ConnectionString, ConfigurationOptions or ConnectionFactory is required.",
            failures);
        Check(KeySegmentEncoder.IsValidName(options.KeyPrefix), "KeyPrefix must match [A-Za-z0-9_-]{1,64}.", failures);
        Check(KeySegmentEncoder.IsValidName(options.Namespace), "Namespace must match [A-Za-z0-9_-]{1,64}.", failures);
        Check(options.SchemaVersion >= 1, "SchemaVersion must be at least 1.", failures);
        Check(options.ScopeEpochShards is >= 1 and <= MaxScopeEpochShards, "ScopeEpochShards must be between 1 and " + MaxScopeEpochShards + ".", failures);

        if (options.Sharing == CacheSharing.Shared)
        {
            Check(KeySegmentEncoder.IsValidName(options.SharedScopeName), "Sharing = Shared requires SharedScopeName matching [A-Za-z0-9_-]{1,64}.", failures);
            Check(
                options.ApplicationId is null,
                "ApplicationId must be unset when Sharing = Shared: a shared scope is identified by SharedScopeName and Namespace, so that every participating application uses the same keys.",
                failures);
        }
        else
        {
            Check(options.SharedScopeName is null, "SharedScopeName must be unset when Sharing = Isolated.", failures);
            Check(
                KeySegmentEncoder.IsValidName(options.ApplicationId),
                "Sharing = Isolated requires ApplicationId matching [A-Za-z0-9_-]{1,64}. It defaults to the host's application name; set it explicitly when there is no host.",
                failures);
        }
    }

    private static void ValidateLimits(RedisCacheOptions options, List<string> failures)
    {
        Check(options.MaxEntryLifetime > TimeSpan.Zero, "MaxEntryLifetime must be greater than zero.", failures);
        Check(options.JitterRatio is >= 0 and <= MaxJitterRatio, "JitterRatio must be between 0 and " + MaxJitterRatio + ".", failures);
        Check(options.BoundedStaleness > TimeSpan.Zero, "BoundedStaleness must be greater than zero.", failures);
        Check(options.MaxPayloadBytes > 0, "MaxPayloadBytes must be greater than zero.", failures);
        Check(options.CompressionThresholdBytes >= 0, "CompressionThresholdBytes must not be negative.", failures);
        Check(options.MaxTagsPerEntry is >= 0 and <= byte.MaxValue, "MaxTagsPerEntry must be between 0 and " + byte.MaxValue + " (the entry header stores the tag count in one byte).", failures);
        Check(options.MaxTagLength >= 1, "MaxTagLength must be at least 1.", failures);
        Check(options.LockWaitTimeout is null || options.LockWaitTimeout > TimeSpan.Zero, "LockWaitTimeout must be greater than zero when set.", failures);
        Check(options.LeaseSafetyMargin >= TimeSpan.Zero, "LeaseSafetyMargin must not be negative.", failures);
        Check(options.MaxConcurrentBackgroundRefreshes >= 1, "MaxConcurrentBackgroundRefreshes must be at least 1.", failures);
        Check(options.RefreshFailureBackoff >= TimeSpan.Zero, "RefreshFailureBackoff must not be negative.", failures);
        Check(options.EarlyRefreshBeta > 0, "EarlyRefreshBeta must be greater than zero.", failures);

        Check(options.CircuitBreaker.ConsecutiveFailureThreshold >= 1, "CircuitBreaker.ConsecutiveFailureThreshold must be at least 1.", failures);
        Check(options.CircuitBreaker.BreakDuration > TimeSpan.Zero, "CircuitBreaker.BreakDuration must be greater than zero.", failures);
        Check(options.CircuitBreaker.FailureRatioThreshold is >= 0 and <= 1, "CircuitBreaker.FailureRatioThreshold must be between 0 and 1 (0 disables the ratio rule).", failures);
        Check(options.CircuitBreaker.MinimumThroughput >= 1, "CircuitBreaker.MinimumThroughput must be at least 1.", failures);
        Check(options.CircuitBreaker.SamplingDuration > TimeSpan.Zero, "CircuitBreaker.SamplingDuration must be greater than zero.", failures);
        Check(options.InvalidationRetry.MaxRetries is >= 0 and <= MaxInvalidationRetries, "InvalidationRetry.MaxRetries must be between 0 and " + MaxInvalidationRetries + ".", failures);
        Check(options.InvalidationRetry.BaseDelay > TimeSpan.Zero, "InvalidationRetry.BaseDelay must be greater than zero.", failures);
        Check(options.SourceConcurrency.MaxConcurrentFactoryCalls is null or >= 1, "SourceConcurrency.MaxConcurrentFactoryCalls must be at least 1 when set.", failures);
        Check(options.SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded >= 1, "SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded must be at least 1.", failures);
        Check(options.SourceConcurrency.QueueTimeout >= TimeSpan.Zero, "SourceConcurrency.QueueTimeout must not be negative.", failures);
        Check(options.Bulk.MaxBatchSize is >= 1 and <= 100_000, "Bulk.MaxBatchSize must be from 1 to 100000.", failures);
        Check(options.Bulk.MaxConcurrency is >= 1 and <= 64, "Bulk.MaxConcurrency must be from 1 to 64.", failures);
        Check(options.Initialization.LeaseDuration >= TimeSpan.FromSeconds(1) && options.Initialization.LeaseDuration <= TimeSpan.FromHours(1), "Initialization.LeaseDuration must be from 1 second to 1 hour.", failures);
        Check(options.Initialization.WaitTimeout > TimeSpan.Zero, "Initialization.WaitTimeout must be greater than zero.", failures);
        Check(options.Events.QueueCapacity is >= 16 and <= 1_000_000, "Events.QueueCapacity must be from 16 to 1000000.", failures);
        Check(options.Maintenance.PurgeScanCount >= 1, "Maintenance.PurgeScanCount must be at least 1.", failures);
        Check(options.Maintenance.PurgeMaxKeysPerSecond >= 1, "Maintenance.PurgeMaxKeysPerSecond must be at least 1.", failures);
    }

    private static void ValidateFeatures(RedisCacheOptions options, List<string> failures)
    {
        var recovery = options.FailoverRecovery;
        Check(recovery.ReplayWindow > TimeSpan.Zero, "FailoverRecovery.ReplayWindow must be greater than zero.", failures);
        Check(recovery.JournalCapacity >= 1, "FailoverRecovery.JournalCapacity must be at least 1.", failures);

        var reclaim = options.Reclaim;
        Check(reclaim.PollInterval > TimeSpan.Zero, "Reclaim.PollInterval must be greater than zero.", failures);
        Check(reclaim.BatchSize >= 1, "Reclaim.BatchSize must be at least 1.", failures);
        Check(reclaim.ClaimIdleTimeout > TimeSpan.Zero, "Reclaim.ClaimIdleTimeout must be greater than zero.", failures);
        Check(reclaim.BucketCount >= 1, "Reclaim.BucketCount must be at least 1.", failures);
        Check(reclaim.StreamMaxLength >= 1, "Reclaim.StreamMaxLength must be at least 1.", failures);

        var local = options.LocalCache;
        if (local.Enabled)
        {
            // An L1 hit cannot meet the Strict guarantee, so the combination is rejected rather than silently weakened.
            Check(options.TagValidation == TagValidationMode.Bounded, "LocalCache.Enabled requires TagValidation = Bounded.", failures);
            Check(local.MaxAge > TimeSpan.Zero, "LocalCache.MaxAge must be greater than zero.", failures);
            Check(local.SizeLimitBytes > 0, "LocalCache.SizeLimitBytes must be greater than zero.", failures);
        }

        var lru = options.ExactLru;
        if (lru.Enabled)
        {
            Check(lru.Capacity is >= 1, "ExactLru.Capacity is required and must be at least 1 when ExactLru is enabled.", failures);
            Check(lru.Partitions >= 1, "ExactLru.Partitions must be at least 1.", failures);
        }
    }

    private static void Check(bool condition, string failure, List<string> failures)
    {
        if (!condition)
        {
            failures.Add(failure);
        }
    }
}
