using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Resolves named caches without keyed-service support in the container, for example in legacy hosts.
/// Implementations are thread-safe.
/// </summary>
public interface IRedisCacheProvider
{
    /// <summary>Returns the cache registered as <paramref name="name"/> ("" or "default" for the default cache).</summary>
    /// <exception cref="InvalidOperationException">No cache is registered with that name.</exception>
    IRedisCache GetCache(string name);

    /// <summary>Returns the semantic cache of the cache registered as <paramref name="name"/>.</summary>
    /// <exception cref="InvalidOperationException">No cache with that name, or semantic caching was not added to it.</exception>
    ISemanticCache GetSemanticCache(string name);

    /// <summary>Returns the maintenance operations of the cache registered as <paramref name="name"/>.</summary>
    /// <exception cref="InvalidOperationException">No cache is registered with that name.</exception>
    IRedisCacheMaintenance GetMaintenance(string name);
}
