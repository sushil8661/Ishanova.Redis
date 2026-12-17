using System.Globalization;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Applies changed <see cref="RedisCacheOptions"/> to a running cache (configuration reload). Only settings that are
/// read at the moment of use and do not affect the layout or meaning of data in Redis are applied; every other
/// changed setting is reported and ignored until the application restarts.
/// </summary>
/// <remarks>
/// Applied at runtime: <c>ThrowOnReadFailure</c>, <c>ThrowOnWriteFailure</c>,
/// <c>JitterRatio</c>, <c>EarlyRefreshBeta</c>, <c>CircuitBreaker.*</c>, <c>InvalidationRetry.*</c>, <c>Bulk.*</c>,
/// <c>Initialization.*</c>, <c>Events.QueueCapacity</c> and <c>Maintenance.*</c>. Values are copied into the live options
/// instance one property at a time; each property is read atomically, so a reader sees either the old or the new value.
/// </remarks>
internal static class OptionsReload
{
    public static (List<string> Applied, List<string> Ignored) Apply(RedisCacheOptions live, RedisCacheOptions next)
    {
        var applied = new List<string>();
        Copy(applied, nameof(RedisCacheOptions.ThrowOnReadFailure), live.ThrowOnReadFailure, next.ThrowOnReadFailure, value => live.ThrowOnReadFailure = value);
        Copy(applied, nameof(RedisCacheOptions.ThrowOnWriteFailure), live.ThrowOnWriteFailure, next.ThrowOnWriteFailure, value => live.ThrowOnWriteFailure = value);
        Copy(applied, nameof(RedisCacheOptions.JitterRatio), live.JitterRatio, next.JitterRatio, value => live.JitterRatio = value);
        Copy(applied, nameof(RedisCacheOptions.EarlyRefreshBeta), live.EarlyRefreshBeta, next.EarlyRefreshBeta, value => live.EarlyRefreshBeta = value);

        var breaker = live.CircuitBreaker;
        Copy(applied, "CircuitBreaker.ConsecutiveFailureThreshold", breaker.ConsecutiveFailureThreshold, next.CircuitBreaker.ConsecutiveFailureThreshold, value => breaker.ConsecutiveFailureThreshold = value);
        Copy(applied, "CircuitBreaker.BreakDuration", breaker.BreakDuration, next.CircuitBreaker.BreakDuration, value => breaker.BreakDuration = value);
        Copy(applied, "CircuitBreaker.FailureRatioThreshold", breaker.FailureRatioThreshold, next.CircuitBreaker.FailureRatioThreshold, value => breaker.FailureRatioThreshold = value);
        Copy(applied, "CircuitBreaker.MinimumThroughput", breaker.MinimumThroughput, next.CircuitBreaker.MinimumThroughput, value => breaker.MinimumThroughput = value);
        Copy(applied, "CircuitBreaker.SamplingDuration", breaker.SamplingDuration, next.CircuitBreaker.SamplingDuration, value => breaker.SamplingDuration = value);

        var retry = live.InvalidationRetry;
        Copy(applied, "InvalidationRetry.MaxRetries", retry.MaxRetries, next.InvalidationRetry.MaxRetries, value => retry.MaxRetries = value);
        Copy(applied, "InvalidationRetry.BaseDelay", retry.BaseDelay, next.InvalidationRetry.BaseDelay, value => retry.BaseDelay = value);

        Copy(applied, "Bulk.MaxBatchSize", live.Bulk.MaxBatchSize, next.Bulk.MaxBatchSize, value => live.Bulk.MaxBatchSize = value);
        Copy(applied, "Bulk.MaxConcurrency", live.Bulk.MaxConcurrency, next.Bulk.MaxConcurrency, value => live.Bulk.MaxConcurrency = value);
        Copy(applied, "Initialization.LeaseDuration", live.Initialization.LeaseDuration, next.Initialization.LeaseDuration, value => live.Initialization.LeaseDuration = value);
        Copy(applied, "Initialization.WaitTimeout", live.Initialization.WaitTimeout, next.Initialization.WaitTimeout, value => live.Initialization.WaitTimeout = value);
        Copy(applied, "Events.QueueCapacity", live.Events.QueueCapacity, next.Events.QueueCapacity, value => live.Events.QueueCapacity = value);
        Copy(applied, "Maintenance.PurgeScanCount", live.Maintenance.PurgeScanCount, next.Maintenance.PurgeScanCount, value => live.Maintenance.PurgeScanCount = value);
        Copy(applied, "Maintenance.PurgeMaxKeysPerSecond", live.Maintenance.PurgeMaxKeysPerSecond, next.Maintenance.PurgeMaxKeysPerSecond, value => live.Maintenance.PurgeMaxKeysPerSecond = value);

        return (applied, RestartRequired(live, next));
    }

    /// <summary>Settings that shape keys, data or long-lived components: they take effect only after a restart.</summary>
    private static List<string> RestartRequired(RedisCacheOptions live, RedisCacheOptions next)
    {
        var ignored = new List<string>();
        Compare(ignored, nameof(RedisCacheOptions.ConnectionString), live.ConnectionString, next.ConnectionString);
        Compare(ignored, nameof(RedisCacheOptions.IncludeCommandDetailsInExceptions), live.IncludeCommandDetailsInExceptions, next.IncludeCommandDetailsInExceptions);
        Compare(ignored, nameof(RedisCacheOptions.Sharing), live.Sharing, next.Sharing);
        Compare(ignored, nameof(RedisCacheOptions.ApplicationId), live.ApplicationId, next.ApplicationId);
        Compare(ignored, nameof(RedisCacheOptions.Namespace), live.Namespace, next.Namespace);
        Compare(ignored, nameof(RedisCacheOptions.SharedScopeName), live.SharedScopeName, next.SharedScopeName);
        Compare(ignored, nameof(RedisCacheOptions.RequireTenant), live.RequireTenant, next.RequireTenant);
        Compare(ignored, nameof(RedisCacheOptions.EnableScopeInvalidation), live.EnableScopeInvalidation, next.EnableScopeInvalidation);
        Compare(ignored, nameof(RedisCacheOptions.HashKeys), live.HashKeys, next.HashKeys);
        Compare(ignored, nameof(RedisCacheOptions.ScopeEpochShards), live.ScopeEpochShards, next.ScopeEpochShards);
        Compare(ignored, nameof(RedisCacheOptions.KeyPrefix), live.KeyPrefix, next.KeyPrefix);
        Compare(ignored, nameof(RedisCacheOptions.SchemaVersion), live.SchemaVersion, next.SchemaVersion);
        Compare(ignored, nameof(RedisCacheOptions.DefaultEntryOptions), Describe(live.DefaultEntryOptions), Describe(next.DefaultEntryOptions));
        Compare(ignored, nameof(RedisCacheOptions.MaxEntryLifetime), live.MaxEntryLifetime, next.MaxEntryLifetime);
        Compare(ignored, nameof(RedisCacheOptions.TagValidation), live.TagValidation, next.TagValidation);
        Compare(ignored, nameof(RedisCacheOptions.BoundedStaleness), live.BoundedStaleness, next.BoundedStaleness);
        Compare(ignored, nameof(RedisCacheOptions.MaxPayloadBytes), live.MaxPayloadBytes, next.MaxPayloadBytes);
        Compare(ignored, nameof(RedisCacheOptions.CompressionThresholdBytes), live.CompressionThresholdBytes, next.CompressionThresholdBytes);
        Compare(ignored, nameof(RedisCacheOptions.MaxTagsPerEntry), live.MaxTagsPerEntry, next.MaxTagsPerEntry);
        Compare(ignored, nameof(RedisCacheOptions.MaxTagLength), live.MaxTagLength, next.MaxTagLength);
        Compare(ignored, nameof(RedisCacheOptions.LockWaitTimeout), live.LockWaitTimeout, next.LockWaitTimeout);
        Compare(ignored, nameof(RedisCacheOptions.LeaseSafetyMargin), live.LeaseSafetyMargin, next.LeaseSafetyMargin);
        Compare(ignored, nameof(RedisCacheOptions.MaxConcurrentBackgroundRefreshes), live.MaxConcurrentBackgroundRefreshes, next.MaxConcurrentBackgroundRefreshes);
        Compare(ignored, nameof(RedisCacheOptions.RefreshFailureBackoff), live.RefreshFailureBackoff, next.RefreshFailureBackoff);
        Compare(ignored, "SourceConcurrency.MaxConcurrentFactoryCalls", live.SourceConcurrency.MaxConcurrentFactoryCalls, next.SourceConcurrency.MaxConcurrentFactoryCalls);
        Compare(ignored, "SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded", live.SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded, next.SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded);
        Compare(ignored, "SourceConcurrency.QueueTimeout", live.SourceConcurrency.QueueTimeout, next.SourceConcurrency.QueueTimeout);
        Compare(ignored, "Events.EnableRemoteNotifications", live.Events.EnableRemoteNotifications, next.Events.EnableRemoteNotifications);
        Compare(ignored, "Events.EnableWriteNotifications", live.Events.EnableWriteNotifications, next.Events.EnableWriteNotifications);
        Compare(ignored, "FailoverRecovery.Enabled", live.FailoverRecovery.Enabled, next.FailoverRecovery.Enabled);
        Compare(ignored, "FailoverRecovery.ReplayWindow", live.FailoverRecovery.ReplayWindow, next.FailoverRecovery.ReplayWindow);
        Compare(ignored, "FailoverRecovery.JournalCapacity", live.FailoverRecovery.JournalCapacity, next.FailoverRecovery.JournalCapacity);
        Compare(ignored, "Reclaim.Enabled", live.Reclaim.Enabled, next.Reclaim.Enabled);
        Compare(ignored, "Reclaim.PollInterval", live.Reclaim.PollInterval, next.Reclaim.PollInterval);
        Compare(ignored, "Reclaim.BatchSize", live.Reclaim.BatchSize, next.Reclaim.BatchSize);
        Compare(ignored, "Reclaim.ClaimIdleTimeout", live.Reclaim.ClaimIdleTimeout, next.Reclaim.ClaimIdleTimeout);
        Compare(ignored, "Reclaim.BucketCount", live.Reclaim.BucketCount, next.Reclaim.BucketCount);
        Compare(ignored, "Reclaim.StreamMaxLength", live.Reclaim.StreamMaxLength, next.Reclaim.StreamMaxLength);
        Compare(ignored, "LocalCache.Enabled", live.LocalCache.Enabled, next.LocalCache.Enabled);
        Compare(ignored, "LocalCache.MaxAge", live.LocalCache.MaxAge, next.LocalCache.MaxAge);
        Compare(ignored, "LocalCache.SizeLimitBytes", live.LocalCache.SizeLimitBytes, next.LocalCache.SizeLimitBytes);
        Compare(ignored, "ExactLru.Enabled", live.ExactLru.Enabled, next.ExactLru.Enabled);
        Compare(ignored, "ExactLru.Capacity", live.ExactLru.Capacity, next.ExactLru.Capacity);
        Compare(ignored, "ExactLru.Partitions", live.ExactLru.Partitions, next.ExactLru.Partitions);
        return ignored;
    }

    private static void Copy<T>(List<string> applied, string name, T current, T next, Action<T> set)
    {
        if (!EqualityComparer<T>.Default.Equals(current, next))
        {
            set(next);
            applied.Add(name + "=" + Convert.ToString(next, CultureInfo.InvariantCulture));
        }
    }

    private static void Compare<T>(List<string> ignored, string name, T current, T next)
    {
        if (!EqualityComparer<T>.Default.Equals(current, next))
        {
            ignored.Add(name);
        }
    }

    /// <summary>A value comparison of entry options (records compare their tag collections by reference).</summary>
    private static string Describe(CacheEntryOptions? options) => options is null
        ? string.Empty
        : string.Join(
            "|",
            options.Expiration,
            options.FreshFor,
            options.SlidingExpiration,
            options.NotFoundExpiration,
            options.FailSafeRetention,
            options.EnableFailSafe,
            options.FactoryTimeout,
            options.UseDistributedLock,
            options.EnableEarlyRefresh,
            options.Group,
            options.GroupExpiration,
            options.Tags is null ? string.Empty : string.Join(",", options.Tags));
}
