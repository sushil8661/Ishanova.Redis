namespace Ishanova.Redis.RedisCache;

/// <summary>A factory exceeded its timeout and no stale value was available. Its late result is discarded.</summary>
/// <remarks>Retrying is safe. A factory that regularly exceeds its timeout needs a longer <c>FactoryTimeout</c> or a faster source.</remarks>
public sealed partial class CacheFactoryTimeoutException : RedisCacheException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="timeout">The factory timeout that was exceeded.</param>
    public CacheFactoryTimeoutException(TimeSpan timeout)
        : base("The cache factory did not complete within " + timeout + ".")
    {
        Timeout = timeout;
    }

    /// <summary>The factory timeout that was exceeded.</summary>
    public TimeSpan Timeout { get; }
}
