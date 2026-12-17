using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Entry point for applications that do not use the .NET Generic Host: ASP.NET Web Forms, MVC 5, Web API 2, WCF,
/// Windows Services, WinForms, WPF and console applications (§4.9).
/// </summary>
public static class IshanovaRedisCache
{
    /// <summary>
    /// Creates a runtime that owns the configured caches, their connections and their background services. Create one
    /// per application (for example in <c>Application_Start</c>) and dispose it on shutdown.
    /// </summary>
    /// <param name="configure">Adds caches and optional services.</param>
    /// <returns>The started runtime. Background services start without blocking the caller.</returns>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">A cache's options are invalid.</exception>
    /// <exception cref="CacheConfigurationException">Two caches would share a key space by accident, or a required service is missing.</exception>
    public static RedisCacheRuntime Create(Action<RedisCacheRuntimeBuilder> configure)
    {
        Guard.NotNull(configure, nameof(configure));
        var builder = new RedisCacheRuntimeBuilder();
        configure(builder);
        return new RedisCacheRuntime(builder.Services);
    }
}
