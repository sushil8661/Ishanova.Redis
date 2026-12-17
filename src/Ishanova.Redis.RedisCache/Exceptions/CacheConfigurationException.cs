namespace Ishanova.Redis.RedisCache;

/// <summary>
/// The Redis server does not support a required capability (Lua scripting, version 7.2 or later, the search module
/// for semantic caching), or the configuration does not match the server or embedding generator.
/// </summary>
/// <remarks>Not transient: fix the server or configuration. Retrying without a change fails again.</remarks>
public sealed partial class CacheConfigurationException : RedisCacheException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    public CacheConfigurationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
