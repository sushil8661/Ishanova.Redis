namespace Ishanova.Redis.RedisCache;

/// <summary>The outcome category of a cache read.</summary>
public enum CacheResultStatus
{
    /// <summary>No usable value was found and no factory produced one. Check <see cref="CacheResult{T}.Failure"/> to tell an absent key from an unavailable cache.</summary>
    Miss,

    /// <summary>A fresh value is available, from the cache or from a factory that just ran.</summary>
    Hit,

    /// <summary>A value past its fresh period, a value whose tag or scope was soft-invalidated, or a fail-safe value served because the factory failed.</summary>
    StaleHit,

    /// <summary>The source reported that the item does not exist (negative caching).</summary>
    NotFound,
}

/// <summary>Where the value (or not-found answer) of a <see cref="CacheResult{T}"/> came from.</summary>
public enum CacheValueSource
{
    /// <summary>Nothing was found.</summary>
    None,

    /// <summary>The shared Redis cache.</summary>
    RedisCache,

    /// <summary>The optional in-process L1 cache.</summary>
    LocalCache,

    /// <summary>The application's factory ran during this call (or a coalesced call for the same key).</summary>
    Factory,
}

/// <summary>Why the cache could not be consulted during a read. A cache failure is never reported as a plain missing key.</summary>
public enum CacheFailureReason
{
    /// <summary>The cache was consulted normally.</summary>
    None,

    /// <summary>Redis could not be reached, or the connection failed during the command.</summary>
    RedisUnavailable,

    /// <summary>The command timed out.</summary>
    Timeout,

    /// <summary>The circuit breaker is open after repeated failures, so Redis was not contacted.</summary>
    CircuitOpen,

    /// <summary>The Redis server failed the capability check (version, Lua scripting or a required module).</summary>
    ServerUnsupported,

    /// <summary>
    /// Redis rejected the command: out of memory, a value of another Redis type at a library key, or an unexpected
    /// reply. Logged with details at Warning or Error level.
    /// </summary>
    ServerError,

    /// <summary>
    /// Redis refused the connection's credentials (wrong or missing user or password). Logged at Error level (event
    /// 1107). Retrying does not help; correct the connection configuration.
    /// </summary>
    AuthenticationFailed,

    /// <summary>
    /// Redis rejected the command because the connection's ACL user lacks permission for the command or the cache's
    /// keys (<c>NOPERM</c>). Logged at Error level (event 1108). Grant the permissions listed in docs/OPERATIONS.md.
    /// </summary>
    PermissionDenied,
}

/// <summary>The result of a cache read or read-through operation.</summary>
/// <typeparam name="T">The cached value type.</typeparam>
/// <remarks>
/// <para><see cref="CacheResultStatus.NotFound"/> covers both a cached negative entry
/// (<see cref="Source"/> is <see cref="CacheValueSource.RedisCache"/> or <see cref="CacheValueSource.LocalCache"/>)
/// and a factory that just reported not-found (<see cref="Source"/> is <see cref="CacheValueSource.Factory"/>).</para>
/// <para>A <see cref="CacheResultStatus.Miss"/> whose <see cref="Failure"/> is not <see cref="CacheFailureReason.None"/>
/// means the cache could not be consulted, not that the key is absent.</para>
/// <para>The public constructor exists so that code depending on <see cref="IRedisCache"/> can be unit-tested with a
/// test double. The library creates every result it returns itself.</para>
/// </remarks>
/// <example>
/// <code language="csharp">
/// var result = await cache.GetAsync&lt;Product&gt;("product:42");
/// if (result.HasValue)
/// {
///     return result.Value;
/// }
///
/// if (!result.IsCacheAvailable)
/// {
///     logger.LogWarning("Cache unavailable ({Reason}); reading from the database.", result.Failure);
/// }
/// </code>
/// </example>
public readonly record struct CacheResult<T>
{
    /// <summary>Creates a result. Intended for test doubles of <see cref="IRedisCache"/>.</summary>
    /// <param name="status">The outcome category.</param>
    /// <param name="source">Where the value came from.</param>
    /// <param name="value">The value; meaningful only when <paramref name="status"/> is a hit.</param>
    /// <param name="isFailSafe">Whether a stale value was served because the factory failed.</param>
    /// <param name="writeResult">The outcome of the write after a factory ran, or <see langword="null"/>.</param>
    /// <param name="failure">Why the cache could not be consulted, or <see cref="CacheFailureReason.None"/>.</param>
    public CacheResult(
        CacheResultStatus status,
        CacheValueSource source,
        T? value,
        bool isFailSafe = false,
        CacheWriteResult? writeResult = null,
        CacheFailureReason failure = CacheFailureReason.None)
    {
        Status = status;
        Source = source;
        Value = value;
        IsFailSafe = isFailSafe;
        WriteResult = writeResult;
        Failure = failure;
    }

    /// <summary>The outcome category.</summary>
    public CacheResultStatus Status { get; }

    /// <summary>Where the value came from.</summary>
    public CacheValueSource Source { get; }

    /// <summary>The value when <see cref="HasValue"/> is <see langword="true"/>; otherwise the default of <typeparamref name="T"/>.</summary>
    public T? Value { get; }

    /// <summary><see langword="true"/> when <see cref="Status"/> is <see cref="CacheResultStatus.Hit"/> or <see cref="CacheResultStatus.StaleHit"/>.</summary>
    public bool HasValue => Status is CacheResultStatus.Hit or CacheResultStatus.StaleHit;

    /// <summary><see langword="true"/> when a stale value was returned because the factory failed or timed out. The failure is logged and counted.</summary>
    public bool IsFailSafe { get; }

    /// <summary>
    /// The outcome of the cache write when this call ran a factory and attempted to store its result;
    /// otherwise <see langword="null"/>. The loaded value is returned even when the write failed.
    /// </summary>
    public CacheWriteResult? WriteResult { get; }

    /// <summary>
    /// Why Redis could not be consulted for this call, or <see cref="CacheFailureReason.None"/>. On a
    /// <see cref="CacheResultStatus.Miss"/> the key may still exist; on a factory result the value was loaded from the
    /// source because the cache was unavailable.
    /// </summary>
    public CacheFailureReason Failure { get; }

    /// <summary><see langword="true"/> when Redis was consulted normally (<see cref="Failure"/> is <see cref="CacheFailureReason.None"/>).</summary>
    public bool IsCacheAvailable => Failure == CacheFailureReason.None;

    internal static CacheResult<T> Miss() => new(CacheResultStatus.Miss, CacheValueSource.None, default);

    internal static CacheResult<T> Unavailable(CacheFailureReason failure) =>
        new(CacheResultStatus.Miss, CacheValueSource.None, default, failure: failure);
}
