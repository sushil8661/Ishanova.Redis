using Ishanova.Redis.RedisCache.Internal.Entries;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>Classification of a read (§9.1).</summary>
internal enum ReadStatus
{
    Miss,
    Fresh,
    Stale,
    NotFound,

    /// <summary>
    /// A value past its logical expiry, still stored for its retention period. Never served as a hit; a load serves it
    /// only as a fail-safe fallback when the factory fails and <c>FailSafeRetention</c> allows it.
    /// </summary>
    Expired,
}

/// <summary>The outcome of reading one entry, typed after deserialization.</summary>
internal sealed class EntryRead<T>
{
    public EntryRead(ReadStatus status, CacheValueSource source, T? value, EntryEnvelope? envelope, EntryState observed, long pttlMs, CacheFailureReason failure = CacheFailureReason.None)
    {
        Status = status;
        Source = source;
        Value = value;
        Envelope = envelope;
        Observed = observed;
        PttlMs = pttlMs;
        Failure = failure;
    }

    public ReadStatus Status { get; }

    public CacheValueSource Source { get; }

    public T? Value { get; }

    public EntryEnvelope? Envelope { get; }

    /// <summary>The stored state seen by this read; a later load-then-write expects exactly this state (§10.2).</summary>
    public EntryState Observed { get; }

    public long PttlMs { get; }

    /// <summary><see langword="false"/> when Redis could not be read (circuit open, failure, unsupported server).</summary>
    public bool RedisAvailable => Failure == CacheFailureReason.None;

    /// <summary>Why Redis could not be read, or <see cref="CacheFailureReason.None"/>.</summary>
    public CacheFailureReason Failure { get; }

    public bool HasValue => Status is ReadStatus.Fresh or ReadStatus.Stale;

    /// <summary>Whether the read is an answer the cache serves: a value (fresh or stale) or a not-found entry.</summary>
    public bool IsServable => Status is ReadStatus.Fresh or ReadStatus.Stale or ReadStatus.NotFound;

    /// <summary>Whether a value exists that fail-safe could serve: a stale value or an expired value still retained.</summary>
    public bool HasFallbackValue => Status is ReadStatus.Stale or ReadStatus.Expired;

    /// <summary>The <c>result</c> tag of the request metric.</summary>
    public string MetricResult => Status switch
    {
        ReadStatus.Fresh => "hit",
        ReadStatus.Stale => "stale_hit",
        ReadStatus.NotFound => "not_found",
        _ => "miss",
    };

    public static EntryRead<T> Miss(EntryState observed) =>
        new(ReadStatus.Miss, CacheValueSource.None, default, null, observed, 0);

    public static EntryRead<T> Unavailable(CacheFailureReason failure) =>
        new(ReadStatus.Miss, CacheValueSource.None, default, null, EntryState.Absent, 0, failure);

    public CacheResult<T> ToResult() => Status switch
    {
        ReadStatus.Fresh => new CacheResult<T>(CacheResultStatus.Hit, Source, Value),
        ReadStatus.Stale => new CacheResult<T>(CacheResultStatus.StaleHit, Source, Value),
        ReadStatus.NotFound => new CacheResult<T>(CacheResultStatus.NotFound, Source, default),
        _ => RedisAvailable ? CacheResult<T>.Miss() : CacheResult<T>.Unavailable(Failure),
    };
}
