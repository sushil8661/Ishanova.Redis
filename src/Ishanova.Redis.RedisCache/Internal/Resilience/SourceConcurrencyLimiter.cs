using Ishanova.Redis.RedisCache.Internal.Diagnostics;

namespace Ishanova.Redis.RedisCache.Internal.Resilience;

/// <summary>A held factory slot; disposing it releases the slot.</summary>
internal readonly struct SourceSlot : IDisposable
{
    private readonly SemaphoreSlim? _semaphore;

    public SourceSlot(SemaphoreSlim? semaphore)
    {
        _semaphore = semaphore;
    }

    public void Dispose() => _semaphore?.Release();
}

/// <summary>
/// Caps concurrent factory calls per process, with separate consumer-configurable limits while Redis is healthy
/// (default unlimited) and while the circuit is open (default 32), so synchronized expiry or a Redis outage
/// does not become a data-source outage (§12.3). The semaphores are never disposed: callers still holding a slot at
/// shutdown must be able to release it (E-6), and they own no unmanaged resources.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "The semaphores must outlive the cache so in-flight callers can release their slots (E-6); they own no unmanaged resources because their wait handles are never requested.")]
internal sealed class SourceConcurrencyLimiter
{
    private const string HealthyMode = "healthy";
    private const string DegradedMode = "degraded";

    private readonly SemaphoreSlim? _healthy;
    private readonly SemaphoreSlim _degraded;
    private readonly TimeSpan _queueTimeout;
    private readonly CacheMetrics _metrics;

    public SourceConcurrencyLimiter(SourceConcurrencyOptions options, CacheMetrics metrics)
    {
        _healthy = options.MaxConcurrentFactoryCalls is int healthyLimit ? new SemaphoreSlim(healthyLimit, healthyLimit) : null;
        _degraded = new SemaphoreSlim(options.MaxConcurrentFactoryCallsWhileDegraded, options.MaxConcurrentFactoryCallsWhileDegraded);
        _queueTimeout = options.QueueTimeout;
        _metrics = metrics;
    }

    /// <exception cref="CacheSourceOverloadedException">No slot became free within the queue timeout.</exception>
    public async ValueTask<SourceSlot> AcquireAsync(bool degraded, CancellationToken cancellationToken)
    {
        var semaphore = degraded ? _degraded : _healthy;
        if (semaphore is null)
        {
            return default;
        }

        if (!await semaphore.WaitAsync(_queueTimeout, cancellationToken).ConfigureAwait(false))
        {
            _metrics.SourceRejected(degraded ? DegradedMode : HealthyMode);
            throw new CacheSourceOverloadedException(degraded, _queueTimeout);
        }

        return new SourceSlot(semaphore);
    }
}
