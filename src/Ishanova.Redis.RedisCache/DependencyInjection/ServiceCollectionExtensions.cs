using Ishanova.Redis.RedisCache.Configuration;
using Ishanova.Redis.RedisCache.DependencyInjection;
using Ishanova.Redis.RedisCache.Internal;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Ishanova.Redis.RedisCache;

/// <summary>Registers Ishanova Redis caches in an <see cref="IServiceCollection"/> (ARCHITECTURE.md §4.6).</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the default cache, injected as <see cref="IRedisCache"/>. The cache is isolated to this application by
    /// default; <c>ApplicationId</c> defaults to the host's application name.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the cache options.</param>
    /// <returns>A builder for optional features.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A cache with the same name is already registered.</exception>
    /// <remarks>Options are validated when the application starts (<c>ValidateOnStart</c>); invalid options throw <c>OptionsValidationException</c> listing every violated rule.</remarks>
    public static IRedisCacheBuilder AddIshanovaRedisCache(this IServiceCollection services, Action<RedisCacheOptions> configure) =>
        AddIshanovaRedisCache(services, CacheRegistrations.DefaultName, configure);

    /// <summary>
    /// Registers a named cache, injected with <c>[FromKeyedServices(name)] IRedisCache</c> or resolved through
    /// <see cref="IRedisCacheProvider.GetCache(string)"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The cache name; <c>""</c> or <c>"default"</c> registers the default cache.</param>
    /// <param name="configure">Configures the cache options.</param>
    /// <returns>A builder for optional features.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A cache with the same name is already registered.</exception>
    /// <remarks>Options are validated when the application starts (<c>ValidateOnStart</c>); invalid options throw <c>OptionsValidationException</c> listing every violated rule.</remarks>
    public static IRedisCacheBuilder AddIshanovaRedisCache(this IServiceCollection services, string name, Action<RedisCacheOptions> configure)
    {
        Guard.NotNull(services, nameof(services));
        Guard.NotNull(name, nameof(name));
        Guard.NotNull(configure, nameof(configure));
        var cacheName = CacheRegistrations.Normalize(name);
        services.AddOptions<RedisCacheOptions>(cacheName).Configure(configure).ValidateOnStart();
        return Register(services, cacheName);
    }

    /// <summary>Registers the default cache with options bound from configuration.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration section holding <see cref="RedisCacheOptions"/> values.</param>
    /// <returns>A builder for optional features.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A cache with the same name is already registered.</exception>
    /// <remarks>Options are validated when the application starts (<c>ValidateOnStart</c>); invalid options throw <c>OptionsValidationException</c> listing every violated rule.</remarks>
    public static IRedisCacheBuilder AddIshanovaRedisCache(this IServiceCollection services, IConfiguration configuration) =>
        AddIshanovaRedisCache(services, CacheRegistrations.DefaultName, configuration);

    /// <summary>Registers a named cache with options bound from configuration.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The cache name; <c>""</c> or <c>"default"</c> registers the default cache.</param>
    /// <param name="configuration">The configuration section holding <see cref="RedisCacheOptions"/> values.</param>
    /// <returns>A builder for optional features.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A cache with the same name is already registered.</exception>
    /// <remarks>Options are validated when the application starts (<c>ValidateOnStart</c>); invalid options throw <c>OptionsValidationException</c> listing every violated rule.</remarks>
    public static IRedisCacheBuilder AddIshanovaRedisCache(this IServiceCollection services, string name, IConfiguration configuration)
    {
        Guard.NotNull(services, nameof(services));
        Guard.NotNull(name, nameof(name));
        Guard.NotNull(configuration, nameof(configuration));
        var cacheName = CacheRegistrations.Normalize(name);
        services.AddOptions<RedisCacheOptions>(cacheName).Bind(configuration).ValidateOnStart();
        return Register(services, cacheName);
    }

    private static RedisCacheBuilder Register(IServiceCollection services, string name)
    {
        var registrations = GetOrAddRegistrations(services);
        if (registrations.TryGet(name, out _))
        {
            throw new InvalidOperationException("A cache named '" + (name.Length == 0 ? CacheRegistrations.DefaultAlias : name) + "' is already registered.");
        }

        var registration = registrations.GetOrAdd(name);
        services.TryAddSingleton<CacheRegistry>();
        services.TryAddSingleton<IRedisCacheProvider, RedisCacheProvider>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RedisCacheOptions>, RedisCacheOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SemanticCacheOptions>, SemanticCacheOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<RedisCacheOptions>, ApplicationIdDefaults>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RedisCacheHostedService>());

        if (name.Length == 0)
        {
            services.AddSingleton<IRedisCache>(provider => provider.GetRequiredService<IRedisCacheProvider>().GetCache(name));
            services.AddSingleton<IRedisCacheMaintenance>(provider => provider.GetRequiredService<IRedisCacheProvider>().GetMaintenance(name));
        }
        else
        {
            services.AddKeyedSingleton<IRedisCache>(name, (provider, _) => provider.GetRequiredService<IRedisCacheProvider>().GetCache(name));
            services.AddKeyedSingleton<IRedisCacheMaintenance>(name, (provider, _) => provider.GetRequiredService<IRedisCacheProvider>().GetMaintenance(name));
        }

        return new RedisCacheBuilder(services, registration);
    }

    private static CacheRegistrations GetOrAddRegistrations(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(CacheRegistrations) && descriptor.ImplementationInstance is CacheRegistrations existing)
            {
                return existing;
            }
        }

        var registrations = new CacheRegistrations();
        services.AddSingleton(registrations);
        return registrations;
    }
}
