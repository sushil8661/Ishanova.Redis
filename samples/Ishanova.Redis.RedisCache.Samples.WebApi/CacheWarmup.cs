using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Samples.WebApi;

/// <summary>
/// Loads every product into the cache at startup and logs cache lifecycle events. With several instances, only one
/// performs the load; the others wait for it and report <see cref="CacheInitializationStatus.Skipped"/>.
/// </summary>
public sealed partial class CacheWarmup(IRedisCache cache, ProductRepository repository, ILogger<CacheWarmup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Events are optional and cost nothing until subscribed. Handlers run off the request path.
        using var subscription = cache.Events.Subscribe(
            CacheEventTypes.CircuitStateChanged | CacheEventTypes.ConnectionLost | CacheEventTypes.ConnectionRestored | CacheEventTypes.RefreshFailed,
            e => LogCacheEvent(logger, e.Type, e.Key, e.Status, e.CircuitState));

        // The loader runs only in the instance that wins the initialization lease. Records use the same options as
        // read-through loads, so a product reloaded later stays in the "products" group.
        var source = CacheInitializationSource.FromLoader<Product>(async token =>
        {
            var products = await repository.GetAllAsync(token);
            return System.Linq.Enumerable.Select(products, p => new CacheInitializationRecord<Product>(
                ProductService.ProductKey(p.Id),
                p,
                ProductService.ProductOptions));
        });

        var result = await cache.InitializeAsync(source, new CacheInitializationOptions { Name = "products" }, cancellationToken: stoppingToken);
        LogWarmup(logger, result.Status, result.Progress.RecordsWritten, result.Exception);

        await Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cache warm-up {Status}: {Written} products written.")]
    private static partial void LogWarmup(ILogger logger, CacheInitializationStatus status, long written, Exception? exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache event {Type} key={Key} status={Status} circuit={Circuit}")]
    private static partial void LogCacheEvent(ILogger logger, CacheEventTypes type, string? key, string? status, CacheCircuitState? circuit);
}
