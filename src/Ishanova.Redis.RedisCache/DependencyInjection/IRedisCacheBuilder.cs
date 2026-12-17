using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Ishanova.Redis.RedisCache;

/// <summary>Configures optional features of one named cache. Returned by <c>AddIshanovaRedisCache</c> and <c>RedisCacheRuntimeBuilder.AddCache</c>.</summary>
public interface IRedisCacheBuilder
{
    /// <summary>The cache name; empty for the default cache.</summary>
    string Name { get; }

    /// <summary>The service collection the cache is registered in.</summary>
    IServiceCollection Services { get; }

    /// <summary>Uses a serializer resolved from (or created by) the service provider instead of <see cref="SystemTextJsonCacheSerializer"/>.</summary>
    /// <typeparam name="TSerializer">The serializer type.</typeparam>
    /// <returns>This builder.</returns>
    IRedisCacheBuilder UseSerializer<TSerializer>()
        where TSerializer : class, ICacheSerializer;

    /// <summary>Uses the given serializer instance instead of <see cref="SystemTextJsonCacheSerializer"/>.</summary>
    /// <param name="serializer">The serializer. Its <see cref="ICacheSerializer.Name"/> must be stable across deployments.</param>
    /// <returns>This builder.</returns>
    IRedisCacheBuilder UseSerializer(ICacheSerializer serializer);

    /// <summary>
    /// Adds semantic caching to this cache. Requires an <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c>
    /// (keyed by the cache name, or unkeyed) and a server with the search module.
    /// </summary>
    /// <param name="configure">Configures the semantic options; <see cref="SemanticCacheOptions.Dimensions"/> is required.</param>
    /// <returns>This builder.</returns>
    IRedisCacheBuilder AddSemanticCache(Action<SemanticCacheOptions> configure);

    /// <summary>
    /// Enables semantic caching with options bound from configuration (for example the <c>"Semantic"</c> section under
    /// the cache's section). The embedding generator is a service and is always registered in code.
    /// </summary>
    /// <param name="configuration">The configuration section to bind <see cref="SemanticCacheOptions"/> from.</param>
    /// <param name="configure">Optional code configuration applied after binding.</param>
    /// <returns>This builder.</returns>
    /// <example>
    /// <code language="csharp">
    /// builder.Services.AddIshanovaRedisCache(builder.Configuration.GetSection("RedisCache"))
    ///     .AddSemanticCache(builder.Configuration.GetSection("RedisCache:Semantic"));
    /// </code>
    /// </example>
    IRedisCacheBuilder AddSemanticCache(IConfiguration configuration, Action<SemanticCacheOptions>? configure = null);

    /// <summary>
    /// Also exposes this cache as <c>Microsoft.Extensions.Caching.Distributed.IDistributedCache</c>: unkeyed for the default
    /// cache, keyed by name for a named cache. Components written against <c>IDistributedCache</c> (session state, output
    /// caching, third-party libraries) then share this cache's scope, isolation and failure policy.
    /// </summary>
    /// <remarks>
    /// <para>Values are stored as raw bytes. Absolute expirations map to <c>Expiration</c>, sliding expirations to
    /// <c>SlidingExpiration</c>; a sliding entry without an absolute expiration lives at most <c>MaxEntryLifetime</c>.
    /// Without any expiration, <c>DefaultEntryOptions</c> apply. A <c>DefaultEntryOptions.FreshFor</c> cannot be combined
    /// with sliding expirations requested through the adapter (the options are mutually exclusive).</para>
    /// <para>Registering replaces any earlier unkeyed <c>IDistributedCache</c> registration for the default cache.
    /// <c>Refresh</c> and <c>Remove</c> throw <see cref="CacheUnavailableException"/> when Redis cannot confirm them;
    /// <c>Get</c> and <c>Set</c> follow <c>ThrowOnReadFailure</c> and <c>ThrowOnWriteFailure</c>.</para>
    /// </remarks>
    /// <returns>This builder.</returns>
    IRedisCacheBuilder AddDistributedCache();
}
