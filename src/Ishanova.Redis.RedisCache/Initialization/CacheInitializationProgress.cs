namespace Ishanova.Redis.RedisCache;

/// <summary>The state of an initial load.</summary>
public enum CacheInitializationStatus
{
    /// <summary>Records are being loaded.</summary>
    Running,

    /// <summary>Every record was processed and written (duplicate keys skipped by policy are not errors).</summary>
    Completed,

    /// <summary>Every record was processed, but some could not be written (see <see cref="CacheInitializationResult.Failures"/>).</summary>
    CompletedWithErrors,

    /// <summary>
    /// Nothing was loaded: this initialization already completed (in this or another instance) and is still current, or
    /// another instance finished it while this one waited.
    /// </summary>
    Skipped,

    /// <summary>The load stopped: the source threw, Redis became unavailable, or the duplicate-key policy is <c>Fail</c>.</summary>
    Failed,

    /// <summary>The load was cancelled by the caller's token; records written before cancellation stay cached.</summary>
    Cancelled,
}

/// <summary>A snapshot of an initial load's progress, reported through <see cref="IProgress{T}"/> and events.</summary>
public sealed class CacheInitializationProgress
{
    internal CacheInitializationProgress(
        string name,
        CacheInitializationStatus status,
        long recordsRead,
        long recordsWritten,
        long duplicateKeys,
        long recordsFailed,
        TimeSpan elapsed)
    {
        Name = name;
        Status = status;
        RecordsRead = recordsRead;
        RecordsWritten = recordsWritten;
        DuplicateKeys = duplicateKeys;
        RecordsFailed = recordsFailed;
        Elapsed = elapsed;
    }

    /// <summary>The initialization name (<see cref="CacheInitializationOptions.Name"/>).</summary>
    public string Name { get; }

    /// <summary>The state.</summary>
    public CacheInitializationStatus Status { get; }

    /// <summary>Records read from the source so far.</summary>
    public long RecordsRead { get; }

    /// <summary>Records stored in Redis so far.</summary>
    public long RecordsWritten { get; }

    /// <summary>Records whose key repeated an earlier key in the same load, or already existed in Redis with the <c>Skip</c> policy.</summary>
    public long DuplicateKeys { get; }

    /// <summary>Records that could not be stored (serialization errors, invalid keys, write failures).</summary>
    public long RecordsFailed { get; }

    /// <summary>Time since the load started.</summary>
    public TimeSpan Elapsed { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        Name + ": " + Status + ", read " + RecordsRead + ", written " + RecordsWritten + ", duplicates " + DuplicateKeys + ", failed " + RecordsFailed + ", " + Elapsed;
}

/// <summary>A record of an initial load that could not be stored.</summary>
public sealed class CacheInitializationFailure
{
    internal CacheInitializationFailure(string? key, string reason, Exception? exception)
    {
        Key = key;
        Reason = reason;
        Exception = exception;
    }

    /// <summary>The record's key, or <see langword="null"/> when the key itself could not be determined.</summary>
    public string? Key { get; }

    /// <summary>A short description of the failure.</summary>
    public string Reason { get; }

    /// <summary>The underlying exception, if any.</summary>
    public Exception? Exception { get; }
}

/// <summary>The outcome of <c>InitializeAsync</c>.</summary>
public sealed class CacheInitializationResult
{
    internal CacheInitializationResult(CacheInitializationProgress progress, IReadOnlyList<CacheInitializationFailure> failures, Exception? exception)
    {
        Progress = progress;
        Failures = failures;
        Exception = exception;
    }

    /// <summary>The final counts and status.</summary>
    public CacheInitializationProgress Progress { get; }

    /// <summary>The final state.</summary>
    public CacheInitializationStatus Status => Progress.Status;

    /// <summary>Whether the cache now holds this initialization's data: <see cref="CacheInitializationStatus.Completed"/> or <see cref="CacheInitializationStatus.Skipped"/>.</summary>
    public bool Succeeded => Status is CacheInitializationStatus.Completed or CacheInitializationStatus.Skipped;

    /// <summary>The first records that could not be stored, at most <see cref="CacheInitializationOptions.MaxReportedFailures"/>.</summary>
    public IReadOnlyList<CacheInitializationFailure> Failures { get; }

    /// <summary>Why the load stopped, for <see cref="CacheInitializationStatus.Failed"/> and <see cref="CacheInitializationStatus.Cancelled"/>.</summary>
    public Exception? Exception { get; }
}
