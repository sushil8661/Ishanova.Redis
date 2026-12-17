using System.Collections.Concurrent;

namespace Ishanova.Redis.RedisCache.Samples;

/// <summary>A catalog row. <see cref="Version"/> is the row version the database increments on every change.</summary>
public sealed record Product(int Id, string Name, string Category, string Brand, decimal Price, long Version);

/// <summary>
/// Stands in for the application's database: products 1 to <c>count</c>, a configurable latency, a call counter, and a
/// switch that makes every query fail. The cache never talks to it; the sample's factories do.
/// </summary>
public sealed class ProductDatabase
{
    private static readonly string[] s_categories = { "shoes", "shirts", "laptops", "phones" };
    private static readonly string[] s_brands = { "Contoso", "Fabrikam", "Northwind", "Tailspin" };
    private readonly ConcurrentDictionary<int, Product> _rows = new();
    private int _calls;
    private int _inFlight;
    private int _maxInFlight;

    public ProductDatabase(int count = 1_000)
    {
        for (var id = 1; id <= count; id++)
        {
            var category = s_categories[id % s_categories.Length];
            _rows[id] = new Product(id, $"{s_brands[id % s_brands.Length]} {category} #{id}", category, s_brands[id % s_brands.Length], 10m + (id % 90), 1);
        }
    }

    /// <summary>Queries made so far (each call of a Find method counts once).</summary>
    public int Calls => Volatile.Read(ref _calls);

    public TimeSpan Latency { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>When true, every query throws, as an unreachable database would.</summary>
    public bool IsDown { get; set; }

    /// <summary>The highest number of queries that ran at the same time since the last reset.</summary>
    public int MaxConcurrentQueries => Volatile.Read(ref _maxInFlight);

    public void ResetCalls()
    {
        Interlocked.Exchange(ref _calls, 0);
        Interlocked.Exchange(ref _maxInFlight, 0);
    }

    public async Task<Product?> FindAsync(int id, CancellationToken cancellationToken = default)
    {
        await QueryAsync(cancellationToken);
        return _rows.TryGetValue(id, out var product) ? product : null;
    }

    public async Task<IReadOnlyDictionary<int, Product>> FindManyAsync(IEnumerable<int> ids, CancellationToken cancellationToken = default)
    {
        await QueryAsync(cancellationToken);
        var found = new Dictionary<int, Product>();
        foreach (var id in ids)
        {
            if (_rows.TryGetValue(id, out var product))
            {
                found[id] = product;
            }
        }

        return found;
    }

    /// <summary>Changes the price and increments the row version, as an UPDATE with a rowversion column would.</summary>
    public Product UpdatePrice(int id, decimal price) =>
        _rows.AddOrUpdate(id, _ => throw new KeyNotFoundException(), (_, row) => row with { Price = price, Version = row.Version + 1 });

    /// <summary>Inserts a new row (version 1).</summary>
    public Product Add(int id, string name, string category, string brand, decimal price) =>
        _rows[id] = new Product(id, name, category, brand, price, 1);

    public IEnumerable<Product> All() => _rows.Values.OrderBy(p => p.Id);

    private async Task QueryAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        var running = Interlocked.Increment(ref _inFlight);
        try
        {
            for (var seen = Volatile.Read(ref _maxInFlight); running > seen; seen = Volatile.Read(ref _maxInFlight))
            {
                Interlocked.CompareExchange(ref _maxInFlight, running, seen);
            }

            await Task.Delay(Latency, cancellationToken);
            if (IsDown)
            {
                throw new InvalidOperationException("The database is unavailable.");
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
