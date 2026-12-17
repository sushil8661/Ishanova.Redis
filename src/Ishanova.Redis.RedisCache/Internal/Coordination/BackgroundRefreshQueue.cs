using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>
/// Runs stale-while-revalidate and early refreshes in the background (§9.9). At most
/// <c>MaxConcurrentBackgroundRefreshes</c> run at once; when full, a refresh is skipped and the stale value keeps being
/// served. A key whose refresh failed is not retried until <c>RefreshFailureBackoff</c> has passed.
/// </summary>
internal sealed class BackgroundRefreshQueue : IDisposable
{
    /// <summary>Bounds the backoff markers kept in memory.</summary>
    private const long MaxBackoffEntries = 10_000;

    private readonly SemaphoreSlim _slots;
    private readonly MemoryCache _backoff;
    private readonly TimeSpan _backoffDuration;
    private readonly CacheMetrics _metrics;
    private readonly ILogger _logger;
    private readonly string _cacheName;
    private readonly CancellationToken _shutdown;

    public BackgroundRefreshQueue(int maxConcurrent, TimeSpan backoffDuration, CacheMetrics metrics, ILogger logger, string cacheName, CancellationToken shutdown)
    {
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _backoff = new MemoryCache(new MemoryCacheOptions { SizeLimit = MaxBackoffEntries });
        _backoffDuration = backoffDuration;
        _metrics = metrics;
        _logger = logger;
        _cacheName = cacheName;
        _shutdown = shutdown;
    }

    public bool IsBackingOff(string loadKey) => _backoff.TryGetValue(loadKey, out _);

    /// <summary>Schedules <paramref name="refresh"/> unless the key is backing off or every slot is busy.</summary>
    /// <param name="loadKey">The key whose entry is refreshed.</param>
    /// <param name="refresh">Returns <see langword="true"/> when the factory succeeded.</param>
    public void TrySchedule(string loadKey, Func<Task<bool>> refresh)
    {
        if (_shutdown.IsCancellationRequested || IsBackingOff(loadKey))
        {
            return;
        }

        if (!_slots.Wait(0))
        {
            _metrics.BackgroundRefreshSkipped();
            return;
        }

        // The refresh must not inherit the caller's async-local state: a refresh started inside a factory would otherwise
        // carry that factory's re-entrance frame and could be rejected as a false cycle (§10.4).
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => RunAsync(loadKey, refresh));
        }
    }

    /// <summary>Disposes the backoff markers only; the slot semaphore stays usable so refreshes still running can release their slots (E-6).</summary>
    public void Dispose() => _backoff.Dispose();

    private async Task RunAsync(string loadKey, Func<Task<bool>> refresh)
    {
        try
        {
            if (!await refresh().ConfigureAwait(false))
            {
                MarkBackoff(loadKey);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Application shutdown; nothing to report.
        }
        catch (Exception exception)
        {
            MarkBackoff(loadKey);
            Log.BackgroundRefreshFailed(_logger, _cacheName, LogKey.Hash(loadKey), exception);
        }
        finally
        {
            _slots.Release();
        }
    }

    private void MarkBackoff(string loadKey)
    {
        // A zero backoff (allowed) means "retry at once": no marker, because the memory cache rejects a zero lifetime.
        if (_backoffDuration > TimeSpan.Zero)
        {
            _backoff.Set(loadKey, true, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = _backoffDuration, Size = 1 });
        }
    }
}
