using System.IO;
using System.Text.Json;

namespace Ishanova.Redis.RedisCache.Samples.EnterpriseCatalog;

/// <summary>
/// The simulated database shared by the three API processes: one JSON file, locked for every query, with a query
/// latency, row versions, tenant price lists and an "unavailable" switch. It stands in for SQL Server or PostgreSQL;
/// the cache never touches it, only the application code does.
/// </summary>
public sealed class CatalogDatabase(string path)
{
    private static readonly TimeSpan s_latency = TimeSpan.FromMilliseconds(80);
    private static readonly string[] s_categories = { "shoes", "shirts", "laptops", "phones" };
    private static readonly string[] s_brands = { "Contoso", "Fabrikam", "Northwind", "Tailspin" };
    private static readonly string[] s_colors = { "red", "blue", "black", "white", "green" };
    private int _queries;

    /// <summary>Queries this process made (each API process counts its own).</summary>
    public int Queries => Volatile.Read(ref _queries);

    /// <summary>Creates the database file with 200 products.</summary>
    public static void Create(string path)
    {
        var rows = Enumerable.Range(1, 200).Select(id => new CatalogRow(
            id,
            $"{s_brands[id / 4 % 4]} {s_colors[id % 5]} {s_categories[id % 4].TrimEnd('s')} {id}",
            s_categories[id % 4],
            s_brands[id / 4 % 4],
            s_colors[id % 5],
            20m + (id % 80),
            1)).ToList();
        File.WriteAllText(path, JsonSerializer.Serialize(new CatalogData { Rows = rows }));
    }

    /// <summary>The product as one tenant sees it: each tenant has its own discount (its price list).</summary>
    public Task<CatalogProduct?> FindAsync(int id, string tenant, CancellationToken token) => QueryAsync(data =>
    {
        var row = data.Rows.FirstOrDefault(r => r.Id == id);
        return row is null ? null : ToProduct(row, tenant);
    }, write: false, token);

    /// <summary>Changes the base price and increments the row version (an UPDATE in a transaction).</summary>
    public Task<CatalogRow?> UpdatePriceAsync(int id, decimal price, CancellationToken token) => QueryAsync(data =>
    {
        var index = data.Rows.FindIndex(r => r.Id == id);
        if (index < 0)
        {
            return null;
        }

        data.Rows[index] = data.Rows[index] with { BasePrice = price, Version = data.Rows[index].Version + 1 };
        return data.Rows[index];
    }, write: true, token);

    /// <summary>The product index (id to brand and category): small, rarely changing, loaded once per process.</summary>
    public Task<IReadOnlyDictionary<int, CatalogIndexEntry>> LoadIndexAsync(CancellationToken token) =>
        QueryAsync<IReadOnlyDictionary<int, CatalogIndexEntry>>(data => data.Rows.ToDictionary(r => r.Id, r => new CatalogIndexEntry(r.Brand, r.Category)), write: false, token);

    /// <summary>A slow keyword search, the kind of query a semantic cache saves.</summary>
    public Task<IReadOnlyList<CatalogProduct>> SearchAsync(string query, string tenant, CancellationToken token) => QueryAsync<IReadOnlyList<CatalogProduct>>(data =>
    {
        var words = query.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return data.Rows
            .Where(r => words.Count(w => $"{r.Name} {r.Category} {r.Color}".ToUpperInvariant().Contains(w.TrimEnd('S'), StringComparison.Ordinal)) >= 2)
            .Take(5)
            .Select(r => ToProduct(r, tenant))
            .ToList();
    }, write: false, token);

    public Task SetAvailableAsync(bool available, CancellationToken token) => QueryAsync<object?>(data =>
    {
        data.Unavailable = !available;
        return null;
    }, write: true, token, ignoreOutage: true);

    private static CatalogProduct ToProduct(CatalogRow row, string tenant)
    {
        var discount = tenant == "fabrikam" ? 0.80m : 1.00m;   // fabrikam negotiated 20 % off
        return new CatalogProduct(row.Id, row.Name, row.Category, row.Brand, decimal.Round(row.BasePrice * discount, 2), row.Version, tenant);
    }

    private async Task<T> QueryAsync<T>(Func<CatalogData, T> query, bool write, CancellationToken token, bool ignoreOutage = false)
    {
        Interlocked.Increment(ref _queries);
        await Task.Delay(s_latency, token);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // An exclusive lock on the file is the "transaction" across the three processes.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var data = (await JsonSerializer.DeserializeAsync<CatalogData>(stream, cancellationToken: token))!;
                if (data.Unavailable && !ignoreOutage)
                {
                    throw new InvalidOperationException("The catalog database is unavailable.");
                }

                var result = query(data);
                if (write)
                {
                    stream.SetLength(0);
                    await JsonSerializer.SerializeAsync(stream, data, cancellationToken: token);
                }

                return result;
            }
            catch (IOException) when (attempt < 200)
            {
                await Task.Delay(5, token); // another process holds the lock
            }
        }
    }

    private sealed class CatalogData
    {
        public List<CatalogRow> Rows { get; set; } = new();

        public bool Unavailable { get; set; }
    }
}

/// <summary>What the cache needs to know about a product before loading it: its tag (brand) and group (category).</summary>
public sealed record CatalogIndexEntry(string Brand, string Category);

/// <summary>A row of the products table. <see cref="Version"/> is its rowversion.</summary>
public sealed record CatalogRow(int Id, string Name, string Category, string Brand, string Color, decimal BasePrice, long Version);

/// <summary>A product as one tenant sees it.</summary>
public sealed record CatalogProduct(int Id, string Name, string Category, string Brand, decimal Price, long Version, string Tenant);
