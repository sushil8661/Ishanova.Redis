// 06 Stampede protection: many concurrent requests for a missing key cause one data-source query, across instances.
// Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("06 Cache stampede protection");
var database = new ProductDatabase { Latency = TimeSpan.FromMilliseconds(500) }; // a slow query makes the stampede visible
var applicationId = "sample-stampede-" + Demo.RunId;

// Two instances of one application (separate connections), as two web servers.
await using var serverA = CreateInstance();
await using var serverB = CreateInstance();

Demo.Step("200 concurrent requests for one missing key, on two instances");
var results = await StampedeAsync("product:1", new CacheEntryOptions());
Demo.Info($"sources: {string.Join(", ", results.GroupBy(r => r.Source).Select(g => $"{g.Key} x{g.Count()}"))}");
Demo.Check(results.All(r => r.Value?.Id == 1), "every caller gets the product");
Demo.Check(database.Calls == 1, $"{database.Calls} database query: one instance loads (in-process single flight plus a distributed lease), the other waits for its result");

Demo.Step("The same stampede without the distributed lock");
database.ResetCalls();
await StampedeAsync("product:2", new CacheEntryOptions { UseDistributedLock = false });
Demo.Check(database.Calls == 2, $"{database.Calls} database queries: one per instance (in-process single flight only)");

Demo.Step("Read-through batches are protected too");
database.ResetCalls();
var keysLoaded = 0;
var keys = Enumerable.Range(100, 20).Select(id => "product:" + id).ToArray();
await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? serverA : serverB).DefaultCache.GetOrCreateManyAsync<Product>(keys, async (missing, token) =>
{
    Interlocked.Add(ref keysLoaded, missing.Count);
    var rows = await database.FindManyAsync(missing.Select(k => int.Parse(k.AsSpan(8), System.Globalization.CultureInfo.InvariantCulture)), token);
    return rows.ToDictionary(r => "product:" + r.Key, r => r.Value);
}).AsTask()));
Demo.Info($"20 concurrent GetOrCreateManyAsync calls for the same 20 keys: {database.Calls} database queries loading {keysLoaded} keys in total");
Demo.Check(keysLoaded == keys.Length, "each key is loaded exactly once: concurrent batches share loads key by key (a batch only queries the keys nobody else is loading)");

return Demo.Finish();

async Task<CacheResult<Product>[]> StampedeAsync(string key, CacheEntryOptions options)
{
    var id = int.Parse(key.AsSpan(8), System.Globalization.CultureInfo.InvariantCulture);
    var requests = Enumerable.Range(0, 200).Select(i => (i % 2 == 0 ? serverA : serverB).DefaultCache.GetOrCreateAsync(key, async (context, token) =>
    {
        var row = await database.FindAsync(id, token);
        return row is null ? CacheFactoryResult<Product>.NotFound() : CacheFactoryResult<Product>.Found(row);
    }, options).AsTask());
    return await Task.WhenAll(requests);
}

RedisCacheRuntime CreateInstance() => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = applicationId;
}));
