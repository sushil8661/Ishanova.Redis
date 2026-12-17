namespace Ishanova.Redis.RedisCache;

/// <summary>
/// The source concurrency limit was reached and the call could not start a factory within <c>SourceConcurrency.QueueTimeout</c>.
/// This protects the data source when many entries expire together or Redis is unavailable.
/// </summary>
/// <remarks>Transient. Retry with backoff, or return a degraded response; raising the limit moves the load to the source.</remarks>
public sealed partial class CacheSourceOverloadedException : RedisCacheException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="whileDegraded">Whether the degraded-mode limit applied.</param>
    /// <param name="queueTimeout">How long the call waited for a slot.</param>
    public CacheSourceOverloadedException(bool whileDegraded, TimeSpan queueTimeout)
        : base(whileDegraded
            ? "The degraded-mode source concurrency limit was reached while Redis is unavailable."
            : "The source concurrency limit was reached.")
    {
        WhileDegraded = whileDegraded;
        QueueTimeout = queueTimeout;
    }

    /// <summary><see langword="true"/> when the degraded-mode limit (circuit open) applied.</summary>
    public bool WhileDegraded { get; }

    /// <summary>How long the call waited for a slot.</summary>
    public TimeSpan QueueTimeout { get; }
}
