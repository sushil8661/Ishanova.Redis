// 02 Distributed caching: several instances of one application share a single Redis cache.
// Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;
using Microsoft.Extensions.Caching.Distributed;

Demo.Title("02 Distributed caching");
var database = new ProductDatabase();

// Three instances of the same application (same ApplicationId), each with its own Redis connection, as three web
// servers behind a load balancer would have. Here they run in one process so the sample is a single command.
var applicationId = "sample-distributed-" + Demo.RunId;
await using var serverA = CreateInstance();
await using var serverB = CreateInstance();
await using var serverC = CreateInstance();
IRedisCache a = serverA.DefaultCache, b = serverB.DefaultCache, c = serverC.DefaultCache;

Demo.Step("One load, shared by every instance");
var first = await a.GetOrCreateAsync("product:7", (context, token) => LoadAsync(7, token));
var second = await b.GetOrCreateAsync("product:7", (context, token) => LoadAsync(7, token));
var third = await c.GetAsync<Product>("product:7");
Demo.Info($"A: {first.Source}, B: {second.Source}, C: {third.Source}");
Demo.Check(first.Source == CacheValueSource.Factory && second.Source == CacheValueSource.RedisCache && third.HasValue, "A loads from the database; B and C read A's value from Redis");
Demo.Check(database.Calls == 1, $"{database.Calls} database query for three instances");

Demo.Step("A change made by one instance is seen by all");
// The writer updates the database first, then the cache, with the row version (sample 09 explains why).
var updated = database.UpdatePrice(7, 59m);
await b.SetAsync("product:7", updated, new CacheEntryOptions { SourceVersion = updated.Version });
Demo.Check((await a.GetAsync<Product>("product:7")).Value?.Price == 59m && (await c.GetAsync<Product>("product:7")).Value?.Price == 59m, "A and C read the price B wrote");
await c.RemoveAsync("product:7");
Demo.Check(!await a.ExistsAsync("product:7"), "a key removed by C is gone for A");

Demo.Step("Batches: one round trip, one database query for all missing keys");
database.ResetCalls();
var page = Enumerable.Range(20, 10).Select(id => "product:" + id).ToArray();
await a.SetManyAsync(page.Take(4).Select(key => new KeyValuePair<string, Product>(key, ProductFor(key))).ToArray());
var results = await c.GetOrCreateManyAsync<Product>(page, async (missingKeys, token) =>
{
    var rows = await database.FindManyAsync(missingKeys.Select(IdOf), token);
    return rows.ToDictionary(row => "product:" + row.Key, row => row.Value);
});
Demo.Info($"{results.Count(r => r.Value.Source == CacheValueSource.RedisCache)} from Redis, {results.Count(r => r.Value.Source == CacheValueSource.Factory)} loaded");
Demo.Check(results.Count == 10 && results.Values.All(r => r.HasValue) && database.Calls == 1, "GetOrCreateManyAsync loads the 6 missing keys in one query");
var all = await b.GetManyAsync<Product>(page);
Demo.Check(all.Values.All(r => r.Status == CacheResultStatus.Hit), "GetManyAsync on another instance finds all 10");
await b.RemoveManyAsync(page);
Demo.Check((await a.GetManyAsync<Product>(page)).Values.All(r => r.Status == CacheResultStatus.Miss), "RemoveManyAsync removes them for everyone");

Demo.Step("IDistributedCache for existing code (session state, output caching, other libraries)");
IDistributedCache distributedA = serverA.GetDistributedCache("default"), distributedB = serverB.GetDistributedCache("default");
await distributedA.SetStringAsync("legacy:banner", "Winter sale", new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) });
Demo.Check(await distributedB.GetStringAsync("legacy:banner") == "Winter sale", "IDistributedCache values are shared the same way");

return Demo.Finish();

RedisCacheRuntime CreateInstance() => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = applicationId;
    options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10) };
}));

async ValueTask<CacheFactoryResult<Product>> LoadAsync(int id, CancellationToken token)
{
    var row = await database.FindAsync(id, token);
    return row is null ? CacheFactoryResult<Product>.NotFound() : CacheFactoryResult<Product>.Found(row).WithSourceVersion(row.Version);
}

static int IdOf(string key) => int.Parse(key.AsSpan("product:".Length), System.Globalization.CultureInfo.InvariantCulture);

Product ProductFor(string key) => database.All().First(p => p.Id == IdOf(key));
