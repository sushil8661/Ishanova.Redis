using Ishanova.Redis.RedisCache.Internal.Diagnostics;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// A factory requested the key it is loading, directly or through a cycle of factories.
/// Without this check the call would wait for itself forever.
/// </summary>
/// <remarks>
/// A programming error, not a transient failure. The message contains only a hash of the key (the same hash the
/// library's logs use); the key itself is available in <see cref="Key"/> for applications that choose to log it.
/// </remarks>
public sealed partial class CacheReentrancyException : RedisCacheException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="key">The key that was requested re-entrantly.</param>
    public CacheReentrancyException(string key)
        : base("A cache factory requested the key it is loading, directly or through a cycle of factories. Key hash: " + LogKey.Hash(key ?? string.Empty) + ".")
    {
        Key = key ?? string.Empty;
    }

    /// <summary>The key that was requested re-entrantly, as passed by the application.</summary>
    public string Key { get; }
}
