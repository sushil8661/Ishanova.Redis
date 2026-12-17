namespace Ishanova.Redis.RedisCache;

/// <summary>The outcome of a cache write.</summary>
public enum CacheWriteStatus
{
    /// <summary>The value was stored.</summary>
    Written,

    /// <summary>
    /// Not a failure: a newer version already exists (a later write, load or remove, or an entry with a higher
    /// <see cref="CacheEntryOptions.SourceVersion"/>), so this older write was correctly rejected (ARCHITECTURE.md §10.2).
    /// </summary>
    SupersededByNewerVersion,

    /// <summary>The write was not applied.</summary>
    Failed,

    /// <summary>
    /// A timeout or connection loss happened after the command was sent, so the write may or may not have been applied.
    /// </summary>
    OutcomeUnknown,

    /// <summary>Not a failure: the <see cref="CacheEntryOptions.WriteCondition"/> was not met, so nothing was written.</summary>
    ConditionNotMet,
}

/// <summary>Why a write failed or has an unknown outcome.</summary>
public enum CacheWriteFailureReason
{
    /// <summary>No failure.</summary>
    None,

    /// <summary>Redis could not be reached, rejected the command, or ran out of memory.</summary>
    RedisUnavailable,

    /// <summary>The circuit breaker is open, so Redis was not contacted.</summary>
    CircuitOpen,

    /// <summary>The command timed out.</summary>
    Timeout,

    /// <summary>The serialized value exceeds <c>RedisCacheOptions.MaxPayloadBytes</c>.</summary>
    PayloadTooLarge,

    /// <summary>The serializer threw while serializing the value.</summary>
    SerializationFailed,

    /// <summary>The Redis server failed the capability check, so the cache does not write to it.</summary>
    ServerUnsupported,

    /// <summary>
    /// The key holds a value written by another client (another Redis type, or a string the library did not write). The
    /// library never overwrites or deletes data it did not write; remove the foreign key or change <c>KeyPrefix</c>.
    /// </summary>
    ForeignValue,

    /// <summary>Redis refused the connection's credentials (wrong or missing user or password).</summary>
    AuthenticationFailed,

    /// <summary>The connection's ACL user lacks permission for the command or the cache's keys (<c>NOPERM</c>).</summary>
    PermissionDenied,
}

/// <summary>Reports the outcome of a cache write. Instances are immutable and thread-safe.</summary>
/// <remarks>The public constructor exists for test doubles of <see cref="IRedisCache"/>.</remarks>
public sealed partial class CacheWriteResult
{
    private static readonly CacheWriteResult s_written = new(CacheWriteStatus.Written, CacheWriteFailureReason.None, null);
    private static readonly CacheWriteResult s_superseded = new(CacheWriteStatus.SupersededByNewerVersion, CacheWriteFailureReason.None, null);
    private static readonly CacheWriteResult s_conditionNotMet = new(CacheWriteStatus.ConditionNotMet, CacheWriteFailureReason.None, null);

    /// <summary>Creates a write result. Intended for test doubles of <see cref="IRedisCache"/>.</summary>
    /// <param name="status">The write outcome.</param>
    /// <param name="failureReason">Why the write failed, or <see cref="CacheWriteFailureReason.None"/>.</param>
    /// <param name="exception">The underlying exception, if any.</param>
    public CacheWriteResult(CacheWriteStatus status, CacheWriteFailureReason failureReason = CacheWriteFailureReason.None, Exception? exception = null)
    {
        Status = status;
        FailureReason = failureReason;
        Exception = exception;
    }

    /// <summary>The write outcome.</summary>
    public CacheWriteStatus Status { get; }

    /// <summary>The reason for a <see cref="CacheWriteStatus.Failed"/> or <see cref="CacheWriteStatus.OutcomeUnknown"/> outcome.</summary>
    public CacheWriteFailureReason FailureReason { get; }

    /// <summary>The underlying exception, when one caused the failure.</summary>
    public Exception? Exception { get; }

    /// <summary>
    /// <see langword="true"/> unless the write failed or its outcome is unknown: <see cref="CacheWriteStatus.Written"/>,
    /// <see cref="CacheWriteStatus.SupersededByNewerVersion"/> and <see cref="CacheWriteStatus.ConditionNotMet"/>.
    /// </summary>
    public bool IsSuccess => Status is CacheWriteStatus.Written or CacheWriteStatus.SupersededByNewerVersion or CacheWriteStatus.ConditionNotMet;

    /// <inheritdoc />
    public override string ToString() =>
        FailureReason == CacheWriteFailureReason.None ? Status.ToString() : Status + " (" + FailureReason + ")";

    internal static CacheWriteResult Written => s_written;

    internal static CacheWriteResult Superseded => s_superseded;

    internal static CacheWriteResult ConditionNotMet => s_conditionNotMet;

    internal static CacheWriteResult Failed(CacheWriteFailureReason reason, Exception? exception = null) =>
        new(CacheWriteStatus.Failed, reason, exception);

    internal static CacheWriteResult Unknown(CacheWriteFailureReason reason, Exception? exception) =>
        new(CacheWriteStatus.OutcomeUnknown, reason, exception);
}
