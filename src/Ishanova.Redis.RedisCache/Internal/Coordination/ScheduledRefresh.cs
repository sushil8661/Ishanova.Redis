using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;

namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>
/// Active refresh of one key (§9.9a): the registered factory reloads the key on a fixed interval, so readers keep
/// getting fresh values without ever waiting for a load. Each tick runs the regular forced-refresh path, so it is
/// single-flight within the process, coordinated across processes by the lease, version-checked when written, and
/// covered by fail-safe. The committed value stays readable until the new value has been loaded and written.
/// </summary>
/// <remarks>
/// Every process that registers the key ticks independently, with jitter. A tick is skipped when the entry was written
/// within the last half interval, so with several processes the key is normally reloaded about once per interval in
/// total rather than once per process.
/// </remarks>
internal sealed class ScheduledRefresh<T> : IDisposable
{
    /// <summary>An entry younger than this fraction of the interval was refreshed by another process (or a write) and is left alone.</summary>
    private const double RecentWriteRatio = 0.5;

    /// <summary>Spreads ticks of the processes sharing a key, so they do not reload in lockstep.</summary>
    private const double JitterRatio = 0.1;

    private readonly CacheContext _context;
    private readonly string? _tenant;
    private readonly string _key;
    private readonly Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> _factory;
    private readonly CacheEntryOptions? _options;
    private readonly TimeSpan _interval;
    private readonly string _entryKey;
    private readonly object _ownership;
    private readonly CancellationTokenSource _stopping;
    private int _disposed;

    private ScheduledRefresh(
        CacheContext context,
        string? tenant,
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options,
        TimeSpan interval,
        string entryKey,
        object ownership)
    {
        _entryKey = entryKey;
        _ownership = ownership;
        _context = context;
        _tenant = tenant;
        _key = key;
        _factory = factory;
        _options = options;
        _interval = interval;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(context.ShutdownToken);
    }

    /// <summary>Validates the registration and starts its loop; the first tick runs immediately, which also warms the cache.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The interval is not positive, or not shorter than the entry's expiration.</exception>
    public static ScheduledRefresh<T> Start(
        CacheContext context,
        string? tenant,
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options,
        TimeSpan interval)
    {
        var resolved = context.EntryOptions.Resolve(options, EntryOperation.Load);
        if (interval <= TimeSpan.Zero || interval >= resolved.Expiration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(interval),
                interval,
                "The refresh interval must be greater than zero and shorter than the entry's Expiration (" + resolved.Expiration + "), so the entry is reloaded before it expires.");
        }

        if (resolved.SlidingExpiration is not null)
        {
            // A scheduled refresh keeps the key loaded whether or not it is read, which contradicts "expire when unused",
            // and the age check cannot work because every touch restarts a sliding entry's TTL (limitation 6).
            throw new ArgumentException("ScheduleRefresh does not support SlidingExpiration: a scheduled key is kept loaded regardless of use. Use an absolute Expiration.", nameof(options));
        }

        var entryKey = context.Keys.ForEntry(tenant, key).EntryKey;
        // Each registration owns its slot through a token of its own, so a late cleanup of a disposed registration can
        // never remove its replacement (P2-12).
        var ownership = new object();
        if (!context.ScheduledKeys.TryAdd(entryKey, ownership))
        {
            // Two loops for one key in one process would only duplicate reads and refreshes (limitation 6).
            throw new InvalidOperationException("A scheduled refresh is already registered for this key in this cache and tenant. Dispose the existing registration first.");
        }

        var refresh = new ScheduledRefresh<T>(context, tenant, key, factory, options, interval, entryKey, ownership);

        // The loop must not inherit the caller's async-local state, such as a factory's re-entrance frame (§10.4).
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(refresh.RunAsync);
        }

        return refresh;
    }

    /// <summary>Stops future ticks. A tick already running completes normally.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Unregister();
        try
        {
            _stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The loop already ended because the cache shut down.
        }
    }

    /// <summary>Frees the key's slot only while this registration still owns it.</summary>
    private void Unregister() =>
        ((ICollection<KeyValuePair<string, object>>)_context.ScheduledKeys).Remove(new KeyValuePair<string, object>(_entryKey, _ownership));

    private async Task RunAsync()
    {
        var stoppingToken = _stopping.Token;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RefreshIfDueAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(Jittered(_interval), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Unregistered or shut down.
        }
        finally
        {
            Unregister();
            _stopping.Dispose();
        }
    }

    private async Task RefreshIfDueAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (await WasWrittenRecentlyAsync().ConfigureAwait(false))
            {
                _context.Metrics.ScheduledRefresh("skipped_recent");
                return;
            }

            await _context.Loader.RefreshAsync(_tenant, _key, _factory, _options, stoppingToken, "scheduled").ConfigureAwait(false);
            _context.Metrics.ScheduledRefresh("refreshed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The committed value is untouched; the next tick tries again. Reported, never silent (E-1).
            _context.Metrics.ScheduledRefresh("failed");
            Log.ScheduledRefreshFailed(_context.Logger, _context.Name, LogKey.Hash(_context.Keys.ForEntry(_tenant, _key).EntryKey), exception);
        }
    }

    /// <summary>
    /// Whether a live entry was written within the last half interval (age = original TTL − PTTL, from Redis). The read
    /// has no side effects: it does not count as an access (no sliding touch, LRU touch or L1 fill), so the schedule
    /// itself never keeps an entry alive (limitation 6).
    /// </summary>
    private async Task<bool> WasWrittenRecentlyAsync()
    {
        var keys = _context.Keys.ForEntry(_tenant, _key);
        var read = await _context.Redis
            .TryAsync("scheduled-check", database => _context.Reader.ReadRawAsync(database, keys, Array.Empty<string>()))
            .ConfigureAwait(false);
        if (!read.Succeeded || read.Value.LiveEnvelope is not { } envelope)
        {
            return false;
        }

        var ageMs = envelope.OriginalTtlMs - read.Value.PttlMs;
        return ageMs < _interval.TotalMilliseconds * RecentWriteRatio;
    }

    private static TimeSpan Jittered(TimeSpan interval)
    {
        var factor = 1.0 + (((ThreadSafeRandom.NextDouble() * 2) - 1) * JitterRatio);
        return TimeSpan.FromTicks((long)(interval.Ticks * factor));
    }
}
