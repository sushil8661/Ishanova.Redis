using System.Collections.Concurrent;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Samples.EnterpriseCatalog;

/// <summary>What an endpoint returns about one product, including where the value came from.</summary>
public sealed record ProductResponse(CatalogProduct? Product, string Status, string Source, bool IsFailSafe, string Instance);

/// <summary>
/// The application's catalog logic. The consumer's part: keys, entry options, factories that query the database, and
/// updating the cache after each database commit. The library's part: everything else (L1/L2, single flight, leases,
/// versions, tags, groups, tenants, notifications, failure handling).
/// </summary>
public sealed class CatalogService(IRedisCache cache, ISemanticCache semanticCache, CatalogDatabase database, InstanceInfo instance)
{
    public static readonly string[] Tenants = { "contoso", "fabrikam" };
    private const string SearchModel = "catalog-search-v1";
    private readonly ConcurrentQueue<string> _notifications = new();
    private IReadOnlyDictionary<int, CatalogIndexEntry> _index = new Dictionary<int, CatalogIndexEntry>();

    public static string ProductKey(int id) => "product:" + id;

    /// <summary>
    /// Tags and group must be known before a load starts: the cache captures their versions first, so an invalidation
    /// during the load is never lost (G-T4). The catalog therefore keeps a small product index (id to brand and category).
    /// </summary>
    public static CacheEntryOptions OptionsFor(string brand, string category) => new()
    {
        Expiration = TimeSpan.FromMinutes(10),
        FreshFor = TimeSpan.FromSeconds(3),             // stale-while-revalidate after 3 s
        FailSafeRetention = TimeSpan.FromMinutes(30),   // last good value while the database is down
        Tags = new[] { "brand:" + brand },
        Group = "category:" + category,
    };

    /// <summary>Options for SetAsync, with the row version: an older version never replaces a newer one.</summary>
    public static CacheEntryOptions VersionedOptionsFor(CatalogProduct product) => OptionsFor(product.Brand, product.Category) with { SourceVersion = product.Version };

    /// <summary>Loads the product index; called once at startup.</summary>
    public async Task LoadIndexAsync(CancellationToken token) => _index = await database.LoadIndexAsync(token);

    /// <summary>Read-through: L1, then Redis, then one database query for all concurrent callers on all instances.</summary>
    public async Task<ProductResponse> GetProductAsync(int id, string tenant, CancellationToken token)
    {
        // Unknown ids get no tag or group; their "not found" answer is cached for NotFoundExpiration.
        var options = _index.TryGetValue(id, out var entry) ? OptionsFor(entry.Brand, entry.Category) : null;
        var result = await cache.ForTenant(tenant).GetOrCreateAsync(ProductKey(id), async (context, cancellationToken) =>
        {
            var product = await database.FindAsync(id, tenant, cancellationToken);
            return product is null
                ? CacheFactoryResult<CatalogProduct>.NotFound()          // negative caching
                : CacheFactoryResult<CatalogProduct>.Found(product).WithSourceVersion(product.Version);
        }, options, token);
        return new ProductResponse(result.Value, result.Status.ToString(), result.Source.ToString(), result.IsFailSafe, instance.Name);
    }

    /// <summary>Cache-aside: the application reads the cache, queries the database on a miss and stores the row itself.</summary>
    public async Task<ProductResponse> GetProductCacheAsideAsync(int id, string tenant, CancellationToken token)
    {
        var view = cache.ForTenant(tenant);
        var cached = await view.GetAsync<CatalogProduct>(ProductKey(id), token);
        if (cached.HasValue)
        {
            return new ProductResponse(cached.Value, cached.Status.ToString(), cached.Source.ToString(), false, instance.Name);
        }

        var product = await database.FindAsync(id, tenant, token);
        if (product is not null)
        {
            await view.SetAsync(ProductKey(id), product, VersionedOptionsFor(product), token);
        }

        return new ProductResponse(product, product is null ? "NotFound" : "Loaded", "Database", false, instance.Name);
    }

    /// <summary>Commit to the database first, then update the cache of every tenant with the new row version.</summary>
    public async Task<IReadOnlyDictionary<string, string>> UpdatePriceAsync(int id, decimal price, CancellationToken token)
    {
        var row = await database.UpdatePriceAsync(id, price, token) ?? throw new KeyNotFoundException();
        var statuses = new Dictionary<string, string>();
        foreach (var tenant in Tenants)
        {
            var product = (await database.FindAsync(id, tenant, token))!;
            var write = await cache.ForTenant(tenant).SetAsync(ProductKey(id), product, VersionedOptionsFor(product), token);
            statuses[tenant] = $"{write.Status} (version {row.Version})";
        }

        return statuses;
    }

    /// <summary>A delayed change message (e.g. from a queue) carries an old version: the cache refuses it.</summary>
    public async Task<string> ApplyChangeMessageAsync(int id, string tenant, decimal price, long version, CancellationToken token)
    {
        var current = await cache.ForTenant(tenant).GetAsync<CatalogProduct>(ProductKey(id), token);
        var message = (current.Value ?? throw new KeyNotFoundException()) with { Price = price, Version = version };
        var write = await cache.ForTenant(tenant).SetAsync(ProductKey(id), message, VersionedOptionsFor(message), token);
        return write.Status.ToString();
    }

    public async Task InvalidateBrandAsync(string brand, CancellationToken token)
    {
        foreach (var tenant in Tenants)
        {
            await cache.ForTenant(tenant).InvalidateTagAsync("brand:" + brand, token);
        }
    }

    public async Task InvalidateCategoryAsync(string category, CancellationToken token)
    {
        foreach (var tenant in Tenants)
        {
            await cache.ForTenant(tenant).InvalidateGroupAsync("category:" + category, token);
        }
    }

    public async Task<IReadOnlyList<string>> CachedKeysAsync(string category, string tenant, CancellationToken token) =>
        (await cache.ForTenant(tenant).GetGroupMembersAsync("category:" + category, 100, token)).Keys;

    /// <summary>Semantic cache in front of a slow search: similar questions reuse the earlier answer.</summary>
    public async Task<object> AskAsync(string question, string tenant, CancellationToken token)
    {
        var answer = await semanticCache.ForTenant(tenant).GetOrCreateAsync(
            new SemanticCacheRequest(question, SearchModel),
            async cancellationToken => (await database.SearchAsync(question, tenant, cancellationToken)).Select(p => p.Id).ToArray(),
            new SemanticCacheEntryOptions { AllowSemanticMatch = true, Group = "search", Expiration = TimeSpan.FromMinutes(10) },
            token);
        return new { question, productIds = answer.Value, matchKind = answer.MatchKind.ToString(), similarity = answer.Similarity, source = answer.Source.ToString(), instance = instance.Name };
    }

    /// <summary>Records write notifications from the other instances (bounded, newest 100).</summary>
    public void OnRemoteWrite(CacheEvent e)
    {
        if (e.Origin != CacheEventOrigin.Remote)
        {
            return;
        }

        _notifications.Enqueue($"{e.Type} {e.Tenant}/{e.Key} version {e.Version}");
        while (_notifications.Count > 100 && _notifications.TryDequeue(out _))
        {
        }
    }

    public object Stats() => new { instance = instance.Name, databaseQueries = database.Queries, notifications = _notifications.Count };

    public IReadOnlyList<string> Notifications() => _notifications.ToArray();
}

/// <summary>The name of this API process, returned in every response.</summary>
public sealed record InstanceInfo(string Name);
