namespace Ishanova.Redis.RedisCache;

/// <summary>A lifecycle notification, delivered to the handlers subscribed with <see cref="RedisCacheEvents.Subscribe(CacheEventTypes, Action{CacheEvent})"/>.</summary>
/// <remarks>
/// <para><b>Delivery.</b> Events are delivered asynchronously, after the operation that raised them, on a thread-pool
/// thread, in order per subscription. Each subscription has a bounded queue (<c>Events.QueueCapacity</c>); when a
/// handler falls behind, new events for it are dropped and counted (<see cref="RedisCacheEvents.DroppedEventCount"/>,
/// log event 1801), never blocking the cache. Events are notifications, not a transaction log: do not use them as the
/// only record of a change.</para>
/// <para><b>Local and remote.</b> Events are raised in the process where the operation happened. With
/// <c>Events.EnableRemoteNotifications</c>, removes and invalidations made by other instances are also delivered, with
/// <see cref="Origin"/> = <see cref="CacheEventOrigin.Remote"/>; with <c>Events.EnableWriteNotifications</c>, so are
/// their successful writes (<see cref="CacheEventTypes.Added"/>, <see cref="CacheEventTypes.Updated"/>). Pub/sub
/// delivery is at most once, so remote events can be lost (for example during a disconnect) and are never replayed;
/// read the cache for the current state.</para>
/// <para><b>Expiration.</b> Redis removes expired keys silently. <see cref="CacheEventTypes.Expired"/> is raised only
/// when a read finds a value whose lifetime ended while Redis still retained it; a key that expires without being read
/// raises no event. Keyspace notifications are not used, because they are disabled by default, unsupported on many
/// managed services and not delivered reliably.</para>
/// <para><b>Duplicates.</b> A write that is retried, or a change seen both locally and through pub/sub, may raise more
/// than one event. Handlers should be idempotent.</para>
/// <para><b>Handler rules.</b> Exceptions thrown by a handler are caught and logged (event 1800); they never reach
/// the cache operation. Cache calls made inside a handler raise no events, so a handler cannot start an event loop.</para>
/// </remarks>
public sealed class CacheEvent
{
    internal CacheEvent(RedisCacheEvents source, CacheEventTypes type, string? tenant)
    {
        Type = type;
        CacheName = source.CacheName;
        Application = source.Application;
        Tenant = tenant;
        Timestamp = source.Now;
    }

    /// <summary>What happened: exactly one <see cref="CacheEventTypes"/> value.</summary>
    public CacheEventTypes Type { get; }

    /// <summary>The name of the cache (<c>RedisCacheOptions.Name</c>).</summary>
    public string CacheName { get; }

    /// <summary>The application isolation prefix (<c>RedisCacheOptions.KeyPrefix</c>).</summary>
    public string Application { get; }

    /// <summary>The tenant, or <see langword="null"/> for the root view, cache-wide events and remote writes with hashed identifiers.</summary>
    public string? Tenant { get; }

    /// <summary>When the event was raised, from the cache's <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>Where the event happened.</summary>
    public CacheEventOrigin Origin { get; internal init; }

    /// <summary>
    /// The application key, for per-key events. <see langword="null"/> for cache-wide events, and for remote events
    /// about hashed identifiers. Remote writes lose both key and tenant when <c>HashKeys</c> is enabled or the
    /// combined tenant and key exceed 256 UTF-8 bytes or contain braces or control characters.
    /// </summary>
    public string? Key { get; internal init; }

    /// <summary>
    /// The version written, for <see cref="CacheEventTypes.Added"/> and <see cref="CacheEventTypes.Updated"/>: an
    /// opaque value that changes with every write of the key. Two events with the same version describe the same write,
    /// so a handler can ignore repeats. It does not order writes, and it is not the <c>SourceVersion</c>. Otherwise
    /// <see langword="null"/>.
    /// </summary>
    public string? Version { get; internal init; }

    /// <summary>The group: the invalidated group, or the group named in the entry options of a write.</summary>
    public string? Group { get; internal init; }

    /// <summary>The invalidated tag, for <see cref="CacheEventTypes.Invalidated"/> by tag.</summary>
    public string? Tag { get; internal init; }

    /// <summary>
    /// A short machine-readable detail. Hits: <c>hit</c>, <c>stale_hit</c> or <c>not_found</c>. Invalidated:
    /// <c>hard</c> or <c>soft</c>, plus the target (<c>tag</c>, <c>group</c>, <c>tenant</c> or <c>scope</c>), for example
    /// <c>soft:tag</c>. Refreshes: the trigger (<c>background</c>, <c>early</c>, <c>scheduled</c>, <c>manual</c>).
    /// Evicted: <c>lru</c> or <c>l1</c>. Connection events: the endpoint. Otherwise <see langword="null"/>.
    /// </summary>
    public string? Status { get; internal init; }

    /// <summary>The new circuit state, for <see cref="CacheEventTypes.CircuitStateChanged"/>.</summary>
    public CacheCircuitState? CircuitState { get; internal init; }

    /// <summary>The previous circuit state, for <see cref="CacheEventTypes.CircuitStateChanged"/>.</summary>
    public CacheCircuitState? PreviousCircuitState { get; internal init; }

    /// <summary>Why Redis failed, when the event reports a Redis failure; otherwise <see cref="CacheFailureReason.None"/>.</summary>
    public CacheFailureReason Failure { get; internal init; }

    /// <summary>The exception of a failure event (<see cref="CacheEventTypes.RefreshFailed"/>, <see cref="CacheEventTypes.InitializationFailed"/>, connection loss), if any.</summary>
    public Exception? Exception { get; internal init; }

    /// <summary>The progress of the initial load, for the three initialization events.</summary>
    public CacheInitializationProgress? Initialization { get; internal init; }

    /// <inheritdoc/>
    public override string ToString() =>
        Type + " cache=" + CacheName + (Tenant is null ? string.Empty : " tenant=" + Tenant) + (Key is null ? string.Empty : " key=" + Key)
        + (Status is null ? string.Empty : " status=" + Status) + " origin=" + Origin;
}
