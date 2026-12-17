using Microsoft.Extensions.Configuration;
using Ishanova.Redis.RedisCache.Internal;
using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Semantic;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

namespace Ishanova.Redis.RedisCache.DependencyInjection;

internal sealed class RedisCacheBuilder : IRedisCacheBuilder
{
    private readonly CacheRegistration _registration;

    public RedisCacheBuilder(IServiceCollection services, CacheRegistration registration)
    {
        Services = services;
        _registration = registration;
    }

    public string Name => _registration.Name;

    public IServiceCollection Services { get; }

    public IRedisCacheBuilder UseSerializer<TSerializer>()
        where TSerializer : class, ICacheSerializer
    {
        _registration.SerializerFactory = static services => ActivatorUtilities.GetServiceOrCreateInstance<TSerializer>(services);
        return this;
    }

    public IRedisCacheBuilder UseSerializer(ICacheSerializer serializer)
    {
        Guard.NotNull(serializer, nameof(serializer));
        _registration.SerializerFactory = _ => serializer;
        return this;
    }

    public IRedisCacheBuilder AddSemanticCache(Action<SemanticCacheOptions> configure)
    {
        Guard.NotNull(configure, nameof(configure));
        Services.AddOptions<SemanticCacheOptions>(Name).Configure(configure).ValidateOnStart();
        return RegisterSemanticCache();
    }

    public IRedisCacheBuilder AddSemanticCache(IConfiguration configuration, Action<SemanticCacheOptions>? configure = null)
    {
        Guard.NotNull(configuration, nameof(configuration));
        var options = Services.AddOptions<SemanticCacheOptions>(Name).Bind(configuration);
        if (configure is not null)
        {
            options.Configure(configure);
        }

        options.ValidateOnStart();
        return RegisterSemanticCache();
    }

    private RedisCacheBuilder RegisterSemanticCache()
    {
        _registration.SemanticEnabled = true;

        var name = Name;
        if (name.Length == 0)
        {
            Services.AddSingleton<ISemanticCache>(services => services.GetRequiredService<IRedisCacheProvider>().GetSemanticCache(name));
        }
        else
        {
            Services.AddKeyedSingleton<ISemanticCache>(name, (services, _) => services.GetRequiredService<IRedisCacheProvider>().GetSemanticCache(name));
        }

        return this;
    }

    public IRedisCacheBuilder AddDistributedCache()
    {
        var name = Name;
        if (name.Length == 0)
        {
            Services.AddSingleton<IDistributedCache>(services => CreateDistributedCache(services, name));
        }
        else
        {
            Services.AddKeyedSingleton<IDistributedCache>(name, (services, _) => CreateDistributedCache(services, name));
        }

        return this;
    }

    private static RedisDistributedCache CreateDistributedCache(IServiceProvider services, string name)
    {
        var context = services.GetRequiredService<CacheRegistry>().Get(name);
        return new RedisDistributedCache(new RedisCacheView(context, tenant: null), context.TimeProvider, context.Options.MaxEntryLifetime);
    }
}
