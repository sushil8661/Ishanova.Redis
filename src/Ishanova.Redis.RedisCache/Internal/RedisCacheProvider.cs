using System.Collections.Concurrent;
using Ishanova.Redis.RedisCache.Internal.Semantic;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>Resolves named caches without keyed-service support (§4.9). Root views are created once per name.</summary>
internal sealed class RedisCacheProvider : IRedisCacheProvider
{
    private readonly CacheRegistry _registry;
    private readonly ConcurrentDictionary<string, IRedisCache> _caches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ISemanticCache> _semanticCaches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IRedisCacheMaintenance> _maintenance = new(StringComparer.Ordinal);

    public RedisCacheProvider(CacheRegistry registry)
    {
        _registry = registry;
    }

    public IRedisCache GetCache(string name) =>
        _caches.GetOrAdd(DependencyInjection.CacheRegistrations.Normalize(name), key => new RedisCacheView(_registry.Get(key), tenant: null));

    public ISemanticCache GetSemanticCache(string name) =>
        _semanticCaches.GetOrAdd(DependencyInjection.CacheRegistrations.Normalize(name), key =>
        {
            var context = _registry.Get(key);
            var engine = context.Semantic
                ?? throw new InvalidOperationException("Semantic caching is not enabled for cache '" + context.Name + "'. Call AddSemanticCache when registering it.");
            return new SemanticCacheView(context, engine, tenant: null);
        });

    public IRedisCacheMaintenance GetMaintenance(string name) =>
        _maintenance.GetOrAdd(DependencyInjection.CacheRegistrations.Normalize(name), key => new RedisCacheMaintenance(_registry.Get(key)));
}
