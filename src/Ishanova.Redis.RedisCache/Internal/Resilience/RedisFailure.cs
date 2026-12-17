namespace Ishanova.Redis.RedisCache.Internal.Resilience;

/// <summary>A classified Redis failure (ARCHITECTURE.md §12.1).</summary>
internal sealed class RedisFailure
{
    public static readonly RedisFailure CircuitOpen = new(CacheWriteFailureReason.CircuitOpen, outcomeUnknown: false, countsTowardCircuit: false, null);

    public static readonly RedisFailure Unsupported = new(CacheWriteFailureReason.ServerUnsupported, outcomeUnknown: false, countsTowardCircuit: false, null);

    /// <summary>A synchronous call arrived before the connection was established; nothing was sent.</summary>
    public static readonly RedisFailure NotConnected = new(CacheWriteFailureReason.RedisUnavailable, outcomeUnknown: false, countsTowardCircuit: false, null);

    public RedisFailure(CacheWriteFailureReason reason, bool outcomeUnknown, bool countsTowardCircuit, Exception? exception)
    {
        Reason = reason;
        OutcomeUnknown = outcomeUnknown;
        CountsTowardCircuit = countsTowardCircuit;
        Exception = exception;
    }

    public CacheWriteFailureReason Reason { get; }

    /// <summary>The command was sent before the failure, so it may have been applied.</summary>
    public bool OutcomeUnknown { get; }

    public bool CountsTowardCircuit { get; }

    public Exception? Exception { get; }

    /// <summary>The server rejected the command for a reason other than load or availability, or replied unexpectedly, which suggests a defect.</summary>
    public bool IsServerDefect { get; init; }

    public bool IsOutOfMemory { get; init; }

    /// <summary>Opens the circuit on the first occurrence (refused credentials), instead of counting toward the threshold.</summary>
    public bool OpensCircuitImmediately { get; init; }

    /// <summary>The reason reported on read results (<see cref="CacheResult{T}.Failure"/>).</summary>
    public CacheFailureReason ReadFailure => Reason switch
    {
        CacheWriteFailureReason.CircuitOpen => CacheFailureReason.CircuitOpen,
        CacheWriteFailureReason.Timeout => CacheFailureReason.Timeout,
        CacheWriteFailureReason.ServerUnsupported => CacheFailureReason.ServerUnsupported,
        CacheWriteFailureReason.ForeignValue => CacheFailureReason.ServerError,
        CacheWriteFailureReason.AuthenticationFailed => CacheFailureReason.AuthenticationFailed,
        CacheWriteFailureReason.PermissionDenied => CacheFailureReason.PermissionDenied,
        _ when IsServerDefect || IsOutOfMemory => CacheFailureReason.ServerError,
        _ => CacheFailureReason.RedisUnavailable,
    };

    /// <summary>
    /// Whether retrying the same command could succeed: not for an open circuit, an unsupported server, refused
    /// credentials, missing permissions or a defect.
    /// </summary>
    public bool IsTransient => (CountsTowardCircuit && !OpensCircuitImmediately) || IsOutOfMemory;

    public CacheWriteResult ToWriteResult() =>
        OutcomeUnknown ? CacheWriteResult.Unknown(Reason, Exception) : CacheWriteResult.Failed(Reason, Exception);

    public string Describe() => Reason switch
    {
        CacheWriteFailureReason.AuthenticationFailed => "Redis refused the connection's credentials (AuthenticationFailed)",
        CacheWriteFailureReason.PermissionDenied => "the Redis ACL user lacks permission for this command or key (PermissionDenied)",
        _ => OutcomeUnknown ? "outcome unknown, " + Reason : Reason.ToString(),
    };
}
