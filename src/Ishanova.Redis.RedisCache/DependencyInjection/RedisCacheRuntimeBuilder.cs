using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Configures a <see cref="RedisCacheRuntime"/> for applications without the .NET Generic Host. It uses the same
/// registration code as <c>AddIshanovaRedisCache</c>, so both paths behave identically.
/// </summary>
public sealed class RedisCacheRuntimeBuilder
{
    internal RedisCacheRuntimeBuilder()
    {
    }

    internal IServiceCollection Services { get; } = new ServiceCollection();

    /// <summary>Adds the default cache. Without a host, <see cref="RedisCacheOptions.ApplicationId"/> must be set for isolated caches.</summary>
    /// <param name="configure">Configures the cache options.</param>
    /// <returns>A builder for optional features of the cache.</returns>
    public IRedisCacheBuilder AddCache(Action<RedisCacheOptions> configure) => Services.AddIshanovaRedisCache(configure);

    /// <summary>Adds a named cache.</summary>
    /// <param name="name">The cache name.</param>
    /// <param name="configure">Configures the cache options.</param>
    /// <returns>A builder for optional features of the cache.</returns>
    public IRedisCacheBuilder AddCache(string name, Action<RedisCacheOptions> configure) => Services.AddIshanovaRedisCache(name, configure);

    /// <summary>Sends the caches' logs to the given logger factory. Without it, nothing is logged.</summary>
    /// <param name="loggerFactory">The logger factory; the runtime does not dispose it.</param>
    /// <returns>This builder.</returns>
    public RedisCacheRuntimeBuilder UseLoggerFactory(ILoggerFactory loggerFactory)
    {
        Guard.NotNull(loggerFactory, nameof(loggerFactory));
        Services.AddSingleton(loggerFactory);
        return this;
    }

    /// <summary>Supplies the embedding generator used by every cache with semantic caching.</summary>
    /// <param name="generator">The generator; the runtime does not dispose it.</param>
    /// <returns>This builder.</returns>
    public RedisCacheRuntimeBuilder UseEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> generator)
    {
        Guard.NotNull(generator, nameof(generator));
        Services.AddSingleton(generator);
        return this;
    }
}
