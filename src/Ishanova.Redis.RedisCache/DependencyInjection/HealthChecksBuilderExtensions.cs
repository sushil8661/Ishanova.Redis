using Ishanova.Redis.RedisCache.DependencyInjection;
using Ishanova.Redis.RedisCache.Internal;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ishanova.Redis.RedisCache;

/// <summary>Registers Ishanova Redis caches with ASP.NET Core health checks.</summary>
public static class HealthChecksBuilderExtensions
{
    /// <summary>The health check name used when none is given: this prefix followed by the cache name.</summary>
    public const string DefaultNamePrefix = "ishanova-redis-cache";

    /// <summary>
    /// Adds a health check for one named cache, backed by <see cref="IRedisCacheMaintenance.CheckHealthAsync"/>: one PING
    /// per check, plus the circuit breaker and server capability state.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="cacheName">The cache name; <see langword="null"/>, <c>""</c> or <c>"default"</c> for the default cache.</param>
    /// <param name="name">The health check name; defaults to <c>ishanova-redis-cache</c> or <c>ishanova-redis-cache:&lt;cacheName&gt;</c>.</param>
    /// <param name="failureStatus">The status reported when the cache is unhealthy; defaults to <see cref="HealthStatus.Unhealthy"/>.</param>
    /// <param name="tags">Tags for filtering health check endpoints.</param>
    /// <param name="timeout">Fails the check when the probe takes longer; defaults to no timeout beyond the Redis command timeout.</param>
    /// <returns>The builder.</returns>
    /// <example>
    /// <code language="csharp">
    /// builder.Services.AddIshanovaRedisCache(options =&gt; options.Configuration = "localhost:6379");
    /// builder.Services.AddHealthChecks().AddIshanovaRedisCache(tags: new[] { "ready" });
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IHealthChecksBuilder AddIshanovaRedisCache(
        this IHealthChecksBuilder builder,
        string? cacheName = null,
        string? name = null,
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null)
    {
        Guard.NotNull(builder, nameof(builder));
        var normalized = CacheRegistrations.Normalize(cacheName);
        var checkName = name ?? (normalized.Length == 0 ? DefaultNamePrefix : DefaultNamePrefix + ":" + normalized);
        return builder.Add(new HealthCheckRegistration(
            checkName,
            services => new RedisCacheHealthCheck(services.GetRequiredService<IRedisCacheProvider>().GetMaintenance(normalized), normalized.Length == 0 ? CacheRegistrations.DefaultAlias : normalized),
            failureStatus,
            tags,
            timeout));
    }
}
