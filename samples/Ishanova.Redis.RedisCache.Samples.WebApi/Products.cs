using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ishanova.Redis.RedisCache.Samples.WebApi;

/// <summary>A product as stored in the data source. <see cref="Version"/> increases with every change.</summary>
public sealed record Product(int Id, string Name, string Brand, decimal Price, long Version);

/// <summary>
/// Stands in for a database. Each call waits 50 ms, so the effect of caching is visible, and counts the calls, so you can
/// see that concurrent requests for the same key reach the data source once.
/// </summary>
public sealed class ProductRepository
{
    private static readonly TimeSpan s_latency = TimeSpan.FromMilliseconds(50);
    private readonly ConcurrentDictionary<int, Product> _products = new(new Dictionary<int, Product>
    {
        [1] = new(1, "Trail shoe", "northwind", 89.00m, 1),
        [2] = new(2, "Rain jacket", "northwind", 129.00m, 1),
        [3] = new(3, "Day pack", "contoso", 59.00m, 1),
    });

    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public async Task<Product?> FindAsync(int id, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        await Task.Delay(s_latency, cancellationToken);
        return _products.TryGetValue(id, out var product) ? product : null;
    }

    public async Task<IReadOnlyList<Product>> FindByBrandAsync(string brand, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        await Task.Delay(s_latency, cancellationToken);
        return _products.Values.Where(p => p.Brand == brand).OrderBy(p => p.Id).ToList();
    }

    /// <summary>Every product, read once at startup by the cache warm-up.</summary>
    public async Task<IEnumerable<Product>> GetAllAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        await Task.Delay(s_latency, cancellationToken);
        return _products.Values.OrderBy(p => p.Id).ToList();
    }

    public async Task<Product?> UpdatePriceAsync(int id, decimal price, CancellationToken cancellationToken)
    {
        await Task.Delay(s_latency, cancellationToken);
        while (_products.TryGetValue(id, out var current))
        {
            var updated = current with { Price = price, Version = current.Version + 1 };
            if (_products.TryUpdate(id, updated, current))
            {
                return updated;
            }
        }

        return null;
    }
}
