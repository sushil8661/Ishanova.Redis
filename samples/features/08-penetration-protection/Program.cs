// 08 Penetration protection: requests for keys that do not exist must not all reach the database.
// Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("08 Cache penetration protection");
var database = new ProductDatabase(count: 1_000);

await using var runtime = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = "sample-penetration-" + Demo.RunId;
    options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10), NotFoundExpiration = TimeSpan.FromSeconds(30) };
    options.SourceConcurrency.MaxConcurrentFactoryCalls = 8; // the database never sees more than 8 queries at once
    options.SourceConcurrency.QueueTimeout = TimeSpan.FromSeconds(10); // callers wait this long for a slot, then get CacheSourceOverloadedException
}));
var cache = runtime.DefaultCache;

// The factory reports "not found" explicitly; the cache stores that answer for NotFoundExpiration.
ValueTask<CacheResult<Product>> GetProductAsync(int id) => cache.GetOrCreateAsync("product:" + id, async (context, token) =>
{
    var row = await database.FindAsync(id, token);
    return row is null ? CacheFactoryResult<Product>.NotFound() : CacheFactoryResult<Product>.Found(row);
});

Demo.Step("Repeated requests for a product that does not exist");
CacheResult<Product> missing = default;
for (var i = 0; i < 100; i++)
{
    missing = await GetProductAsync(999_999);
}

Demo.Info($"100 requests: {missing.Status} (HasValue {missing.HasValue}), {database.Calls} database query, cached answer expires in {(await cache.GetTimeToLiveAsync("product:999999"))?.TotalSeconds:F0} s");
Demo.Check(missing.Status == CacheResultStatus.NotFound && database.Calls == 1, "the 'not found' answer is cached: 1 query instead of 100");

Demo.Step("The product is created later");
database.Add(999_999, "New sneaker", "shoes", "Contoso", 120m);
Demo.Check((await GetProductAsync(999_999)).Status == CacheResultStatus.NotFound, "until NotFoundExpiration ends, the cached 'not found' answer is still served");
await cache.RemoveAsync("product:999999"); // the code that inserted the row removes the cached answer
Demo.Check((await GetProductAsync(999_999)).Value?.Name == "New sneaker", "after RemoveAsync the new product is loaded at once");

Demo.Step("A flood of random IDs that do not exist");
database.ResetCalls();
var random = new Random(7);
var ids = Enumerable.Range(0, 500).Select(_ => random.Next(2_000_000, 3_000_000)).ToArray();
await Task.WhenAll(ids.Select(id => GetProductAsync(id).AsTask()));
var second = database.Calls;
await Task.WhenAll(ids.Select(id => GetProductAsync(id).AsTask()));
Demo.Info($"500 random IDs: {second} queries, at most {database.MaxConcurrentQueries} at once; the same 500 again: {database.Calls - second} more queries");
Demo.Check(database.MaxConcurrentQueries <= 8, "SourceConcurrency keeps the database below 8 concurrent queries");
Demo.Check(database.Calls == second, "repeating the same IDs costs no database queries");
Demo.Info("Each new random ID still costs one query. Reject IDs your application can recognize as invalid (format, range)");
Demo.Info("before calling the cache; the library does not include a Bloom filter.");

return Demo.Finish();
