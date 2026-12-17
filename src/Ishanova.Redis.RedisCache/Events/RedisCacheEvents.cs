using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// The lifecycle notifications of one named cache, shared by its root view and all tenant views
/// (<see cref="IRedisCache.Events"/>). Subscribing is optional; without subscribers, raising an event costs one bit
/// test and allocates nothing.
/// </summary>
/// <remarks>
/// Each subscription has its own bounded queue and delivers in order on a thread-pool thread, so a slow handler never
/// slows down cache operations or other subscriptions; it only loses its own excess events. See <see cref="CacheEvent"/>
/// for the delivery guarantees.
/// </remarks>
/// <example>
/// <code language="csharp">
/// using var subscription = cache.Events.Subscribe(
///     CacheEventTypes.Removed | CacheEventTypes.Invalidated,
///     async (e, ct) => await audit.WriteAsync($"{e.Type} {e.Key ?? e.Tag ?? e.Group}", ct));
/// </code>
/// </example>
public sealed class RedisCacheEvents
{
    private static readonly AsyncLocal<bool> s_inHandler = new();

    private readonly object _gate = new();
    private readonly string _cacheName;
    private readonly string _application;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly LogThrottle _dropLogThrottle;
    private Subscription[] _subscriptions = Array.Empty<Subscription>();
    private long _mask;
    private long _dropped;
    private int _queueCapacity;

    internal RedisCacheEvents(string cacheName, string application, int queueCapacity, ILogger logger, TimeProvider timeProvider)
    {
        _cacheName = cacheName;
        _application = application;
        _queueCapacity = queueCapacity;
        _logger = logger;
        _timeProvider = timeProvider;
        _dropLogThrottle = new LogThrottle(timeProvider, TimeSpan.FromSeconds(1));
    }

    /// <summary>The events at least one handler is subscribed to.</summary>
    public CacheEventTypes SubscribedTypes => (CacheEventTypes)Volatile.Read(ref _mask);

    /// <summary>Events dropped because a subscription's queue was full, since the cache was created.</summary>
    public long DroppedEventCount => Interlocked.Read(ref _dropped);

    /// <summary>
    /// Subscribes a synchronous handler. Keep it short: it runs on the subscription's delivery thread, and while it
    /// runs further events for this subscription queue up.
    /// </summary>
    /// <param name="types">The events to receive; any combination of <see cref="CacheEventTypes"/>.</param>
    /// <param name="handler">The handler. Exceptions are caught and logged.</param>
    /// <returns>The subscription; dispose it to unsubscribe. Events still queued for it are discarded.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="types"/> is <see cref="CacheEventTypes.None"/> or has unknown bits.</exception>
    public IDisposable Subscribe(CacheEventTypes types, Action<CacheEvent> handler)
    {
        Guard.NotNull(handler, nameof(handler));

        return Subscribe(types, (e, _) =>
        {
            handler(e);
            return default;
        });
    }

    /// <summary>
    /// Subscribes an asynchronous handler. Events of this subscription are delivered one at a time: the next event is
    /// delivered after the returned task completes.
    /// </summary>
    /// <param name="types">The events to receive; any combination of <see cref="CacheEventTypes"/>.</param>
    /// <param name="handler">The handler. The token is cancelled when the subscription is disposed. Exceptions are caught and logged.</param>
    /// <returns>The subscription; dispose it to unsubscribe. Events still queued for it are discarded.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="types"/> is <see cref="CacheEventTypes.None"/> or has unknown bits.</exception>
    public IDisposable Subscribe(CacheEventTypes types, Func<CacheEvent, CancellationToken, ValueTask> handler)
    {
        Guard.NotNull(handler, nameof(handler));

        if (types == CacheEventTypes.None || (types & ~CacheEventTypes.All) != 0)
        {
            throw new ArgumentException("Subscribe to at least one known CacheEventTypes value.", nameof(types));
        }

        var subscription = new Subscription(this, types, handler, Volatile.Read(ref _queueCapacity));
        lock (_gate)
        {
            var updated = new Subscription[_subscriptions.Length + 1];
            Array.Copy(_subscriptions, updated, _subscriptions.Length);
            updated[_subscriptions.Length] = subscription;
            Publish(updated);
        }

        return subscription;
    }

    /// <summary>Whether raising <paramref name="type"/> would reach a handler. Checked before an event is built.</summary>
    internal bool IsEnabled(CacheEventTypes type) => (Volatile.Read(ref _mask) & (long)type) != 0 && !s_inHandler.Value;

    internal string CacheName => _cacheName;

    internal string Application => _application;

    internal DateTimeOffset Now => _timeProvider.GetUtcNow();

    /// <summary>Queues an event for every matching subscription. Never blocks and never throws.</summary>
    internal void Raise(CacheEvent cacheEvent)
    {
        var subscriptions = Volatile.Read(ref _subscriptions);
        foreach (var subscription in subscriptions)
        {
            if ((subscription.Types & cacheEvent.Type) != 0)
            {
                subscription.Enqueue(cacheEvent);
            }
        }
    }

    /// <summary>Applies a changed queue capacity to subscriptions made from now on.</summary>
    internal void Reconfigure(int queueCapacity) => Volatile.Write(ref _queueCapacity, queueCapacity);

    /// <summary>Ends every subscription when the cache is disposed.</summary>
    internal void Close()
    {
        Subscription[] subscriptions;
        lock (_gate)
        {
            subscriptions = _subscriptions;
            Publish(Array.Empty<Subscription>());
        }

        foreach (var subscription in subscriptions)
        {
            subscription.Stop();
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_gate)
        {
            var index = Array.IndexOf(_subscriptions, subscription);
            if (index < 0)
            {
                return;
            }

            var updated = new Subscription[_subscriptions.Length - 1];
            Array.Copy(_subscriptions, 0, updated, 0, index);
            Array.Copy(_subscriptions, index + 1, updated, index, _subscriptions.Length - index - 1);
            Publish(updated);
        }
    }

    /// <summary>Replaces the subscription list and its combined mask. Called under the gate.</summary>
    private void Publish(Subscription[] subscriptions)
    {
        long mask = 0;
        foreach (var subscription in subscriptions)
        {
            mask |= (long)subscription.Types;
        }

        Volatile.Write(ref _subscriptions, subscriptions);
        Volatile.Write(ref _mask, mask);
    }

    private void OnDropped()
    {
        var dropped = Interlocked.Increment(ref _dropped);
        if (_dropLogThrottle.TryEnter())
        {
            Log.EventsDropped(_logger, _cacheName, Volatile.Read(ref _queueCapacity), dropped);
        }
    }

    /// <summary>One handler: a bounded queue drained by at most one delivery loop at a time.</summary>
    private sealed class Subscription : IDisposable
    {
        private readonly RedisCacheEvents _owner;
        private readonly Func<CacheEvent, CancellationToken, ValueTask> _handler;
        private readonly int _capacity;
        private readonly System.Collections.Concurrent.ConcurrentQueue<CacheEvent> _queue = new();
        private readonly CancellationTokenSource _stopping = new();
        private int _count;
        private int _draining;

        public Subscription(RedisCacheEvents owner, CacheEventTypes types, Func<CacheEvent, CancellationToken, ValueTask> handler, int capacity)
        {
            _owner = owner;
            Types = types;
            _handler = handler;
            _capacity = capacity;
        }

        public CacheEventTypes Types { get; }

        public void Enqueue(CacheEvent cacheEvent)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            // Drop-newest when full: the queue never grows beyond its capacity and the producer never waits.
            if (Interlocked.Increment(ref _count) > _capacity)
            {
                Interlocked.Decrement(ref _count);
                _owner.OnDropped();
                return;
            }

            _queue.Enqueue(cacheEvent);
            if (Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
            {
                // The delivery loop runs without the raising caller's ExecutionContext (no AsyncLocal or activity leaks).
                using (ExecutionContext.SuppressFlow())
                {
                    _ = Task.Run(DrainAsync);
                }
            }
        }

        public void Dispose()
        {
            _owner.Remove(this);
            Stop();
        }

        public void Stop()
        {
            try
            {
                _stopping.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already stopped.
            }
        }

        private async Task DrainAsync()
        {
            s_inHandler.Value = true;
            while (true)
            {
                while (_queue.TryDequeue(out var cacheEvent))
                {
                    Interlocked.Decrement(ref _count);
                    if (_stopping.IsCancellationRequested)
                    {
                        continue;
                    }

                    await DeliverAsync(cacheEvent).ConfigureAwait(false);
                }

                Volatile.Write(ref _draining, 0);

                // An event enqueued after the last TryDequeue but before the flag was cleared must not be stranded.
                if (_queue.IsEmpty || Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
                {
                    return;
                }
            }
        }

        private async ValueTask DeliverAsync(CacheEvent cacheEvent)
        {
            try
            {
                await _handler(cacheEvent, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                // Unsubscribed while the handler ran.
            }
            catch (Exception exception)
            {
                Log.EventHandlerFailed(_owner._logger, _owner._cacheName, cacheEvent.Type.ToString(), exception);
            }
        }
    }
}
