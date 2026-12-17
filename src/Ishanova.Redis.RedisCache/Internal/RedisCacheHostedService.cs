using Microsoft.Extensions.Hosting;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>
/// Starts and stops the background work of every registered cache inside the consumer's process (§3.1). Creating the
/// caches here also surfaces configuration errors at startup instead of on first use.
/// </summary>
internal sealed class RedisCacheHostedService : IHostedService
{
    private readonly CacheRegistry _registry;

    public RedisCacheHostedService(CacheRegistry registry)
    {
        _registry = registry;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var contexts = new List<CacheContext>();
        foreach (var name in _registry.Names)
        {
            contexts.Add(_registry.Get(name));
        }

        foreach (var context in contexts)
        {
            await context.StartAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var context in _registry.Created)
        {
            await context.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
