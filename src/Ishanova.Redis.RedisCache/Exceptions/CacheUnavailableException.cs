namespace Ishanova.Redis.RedisCache;

/// <summary>
/// An operation that must not fail silently (a remove, invalidation, TTL change or snapshot, or any read when
/// <c>ThrowOnReadFailure</c> is enabled) could not be confirmed because Redis is unavailable, the circuit is open,
/// the command timed out or the server rejected it.
/// </summary>
/// <remarks>
/// Removes, invalidations and TTL changes are always safe to retry: each produces a new version and never restores
/// old data. <see cref="Exception.InnerException"/> carries the StackExchange.Redis exception, whose message can contain
/// key names when the connection's <c>IncludeDetailInExceptions</c> is on (see <c>RedisCacheOptions.IncludeCommandDetailsInExceptions</c>).
/// </remarks>
public sealed partial class CacheUnavailableException : RedisCacheException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="isOutcomeUnknown">Whether the command may have been applied.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    public CacheUnavailableException(string message, bool isOutcomeUnknown, Exception? innerException = null)
        : this(message, isOutcomeUnknown, CacheFailureReason.RedisUnavailable, innerException)
    {
    }

    /// <summary>Creates the exception with a specific failure reason.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="isOutcomeUnknown">Whether the command may have been applied.</param>
    /// <param name="reason">Why the cache was unavailable.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    public CacheUnavailableException(string message, bool isOutcomeUnknown, CacheFailureReason reason, Exception? innerException = null)
        : base(message, innerException)
    {
        IsOutcomeUnknown = isOutcomeUnknown;
        Reason = reason;
    }

    /// <summary>
    /// <see langword="true"/> when the command may have been applied (it was sent before the failure).
    /// Retrying a remove or invalidation is always safe.
    /// </summary>
    public bool IsOutcomeUnknown { get; }

    /// <summary>Why the cache was unavailable.</summary>
    public CacheFailureReason Reason { get; }
}
