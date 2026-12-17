// 10 Advanced invalidation: tags, groups, group lifetime, soft and hard, tenants and the whole scope.
// Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("10 Advanced invalidation");
var database = new ProductDatabase(count: 40);
var applicationId = "sample-invalidation-" + Demo.RunId;
await using var admin = CreateInstance(remoteEvents: false);
await using var storefront = CreateInstance(remoteEvents: true);   // receives invalidations made by other processes
IRedisCache cache = admin.DefaultCache;
var remote = new List<string>();
using var subscription = storefront.DefaultCache.Events.Subscribe(CacheEventTypes.Invalidated, e =>
{
    lock (remote)
    {
        remote.Add($"{e.Status} {e.Tag ?? e.Group ?? e.Tenant ?? "(scope)"} ({e.Origin})");
    }
});
await storefront.DefaultCache.ExistsAsync("warm-up");

// Every product carries a brand tag, sale items a "sale" tag, and each belongs to the group of its category.
await cache.InitializeAsync(CacheInitializationSource.FromItems(database.All(), p => Key(p.Id), p => new CacheEntryOptions
{
    Tags = p.Id % 5 == 0 ? new[] { "brand:" + p.Brand, "sale" } : new[] { "brand:" + p.Brand },
    Group = "category:" + p.Category,
}), new CacheInitializationOptions { Name = "catalog" });

Demo.Step("Tags: many entries, one O(1) call");
await cache.InvalidateTagAsync("sale");
Demo.Check(await CountAsync(p => p.Id % 5 == 0) == 0 && await CountAsync(p => p.Id % 5 != 0) == 32, "the 8 sale items are invalid, the other 32 untouched");
await cache.InvalidateTagsAsync(new[] { "brand:Contoso", "brand:Fabrikam" });
Demo.Check(await CountAsync(p => p.Brand is "Contoso" or "Fabrikam") == 0, "InvalidateTagsAsync invalidates several tags at once");

Demo.Step("Groups: list and invalidate a business group");
await Reload();
var shoes = await cache.GetGroupMembersAsync("category:shoes");
Demo.Info($"group category:shoes: {shoes.Count} keys ({string.Join(", ", shoes.Keys.OrderBy(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).Take(5))}, ...), complete: {shoes.IsComplete}");
Demo.Check(shoes.Count == 10, "GetGroupMembersAsync lists the members of a group");
await cache.InvalidateGroupAsync("category:shoes");
Demo.Check(await CountAsync(p => p.Category == "shoes") == 0 && await CountAsync(p => p.Category != "shoes") == 30, "InvalidateGroupAsync drops the group, nothing else");

Demo.Step("Group lifetime: a flash sale that ends for all its entries at once");
var flashSale = new CacheEntryOptions { Group = "flash-sale", GroupExpiration = TimeSpan.FromSeconds(3), Expiration = TimeSpan.FromMinutes(10) };
await cache.SetAsync("deal:1", "50 % off", flashSale);
await cache.SetAsync("deal:2", "2 for 1", flashSale);
Demo.Info($"group TTL: {(await cache.GetGroupTimeToLiveAsync("flash-sale"))?.TotalSeconds:F1} s; entry TTL capped to {(await cache.GetTimeToLiveAsync("deal:1"))?.TotalSeconds:F1} s");
await Task.Delay(3500);
Demo.Check(!(await cache.GetAsync<string>("deal:1")).HasValue && !(await cache.GetAsync<string>("deal:2")).HasValue, "when GroupExpiration ends, every entry of the group ends with it");

Demo.Step("Soft invalidation: keep serving the old value while it refreshes");
var options = new CacheEntryOptions { Tags = new[] { "prices" } };
await cache.GetOrCreateAsync("price:1", (context, token) => new ValueTask<CacheFactoryResult<decimal>>(CacheFactoryResult<decimal>.Found(10m)), options);
await cache.InvalidateTagAsync("prices", CacheInvalidationMode.Soft);
var soft = await cache.GetOrCreateAsync("price:1", async (context, token) => { await Task.Delay(200, token); return CacheFactoryResult<decimal>.Found(12m); }, options);
Demo.Info($"right after a soft invalidation: {soft.Status} {soft.Value}");
await Task.Delay(500);
var refreshed = await cache.GetAsync<decimal>("price:1");
Demo.Check(soft.Status == CacheResultStatus.StaleHit && soft.Value == 10m && refreshed.Value == 12m, "the old price is served without waiting, then replaced by the refreshed one");
await cache.InvalidateTagAsync("prices"); // hard (the default): the old value is never served again
Demo.Check(!(await cache.GetAsync<decimal>("price:1")).HasValue, "a hard invalidation makes the entry a miss");

Demo.Step("Tenant and scope");
await cache.ForTenant("contoso").SetAsync("banner", "Contoso sale");
await cache.ForTenant("fabrikam").SetAsync("banner", "Fabrikam news");
await cache.ForTenant("contoso").InvalidateAllAsync();
Demo.Check(!(await cache.ForTenant("contoso").GetAsync<string>("banner")).HasValue && (await cache.ForTenant("fabrikam").GetAsync<string>("banner")).HasValue, "InvalidateAllAsync on a tenant view affects only that tenant");
await cache.InvalidateAllAsync();
Demo.Check(await CountAsync(_ => true) == 0 && !(await cache.ForTenant("fabrikam").GetAsync<string>("banner")).HasValue, "InvalidateAllAsync on the root view clears the whole scope (this application only, never FLUSHDB)");

Demo.Step("Other processes are told (Events.EnableRemoteNotifications)");
await Task.Delay(500);
lock (remote)
{
    foreach (var line in remote)
    {
        Demo.Info(line);
    }

    Demo.Check(remote.Count >= 5, "the storefront instance received the invalidations as Remote events (best effort, at most once)");
}

return Demo.Finish();

static string Key(int id) => "product:" + id;

async Task<int> CountAsync(Func<Product, bool> filter)
{
    var keys = database.All().Where(filter).Select(p => Key(p.Id)).ToArray();
    return keys.Length == 0 ? 0 : (await cache.GetManyAsync<Product>(keys)).Count(r => r.Value.HasValue);
}

async Task Reload() => await cache.InitializeAsync(CacheInitializationSource.FromItems(database.All(), p => Key(p.Id), p => new CacheEntryOptions
{
    Tags = new[] { "brand:" + p.Brand },
    Group = "category:" + p.Category,
}), new CacheInitializationOptions { Name = "catalog", Force = true });

RedisCacheRuntime CreateInstance(bool remoteEvents) => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = applicationId;
    options.Events.EnableRemoteNotifications = remoteEvents;
}));
