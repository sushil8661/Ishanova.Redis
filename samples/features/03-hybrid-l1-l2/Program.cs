// 03 Hybrid caching: an in-process L1 cache in front of Redis (L2), kept consistent across instances.
// Usage: dotnet run -- [redis-connection]
using System.Diagnostics;
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("03 Hybrid L1/L2 caching");
var database = new ProductDatabase();
var applicationId = "sample-hybrid-" + Demo.RunId;

// Two instances with L1 enabled. L1 requires TagValidation = Bounded: tag and group versions are trusted locally for
// up to BoundedStaleness. L1 entries live at most LocalCache.MaxAge, and every write anywhere evicts the key from
// every instance's L1 through the cache's Redis pub/sub channel.
await using var serverA = CreateInstance(withL1: true);
await using var serverB = CreateInstance(withL1: true);
IRedisCache a = serverA.DefaultCache, b = serverB.DefaultCache;

Demo.Step("Where a value comes from");
var load = await a.GetOrCreateAsync("product:1", (context, token) => LoadAsync(1, token));
var again = await a.GetAsync<Product>("product:1");
var otherFirst = await b.GetAsync<Product>("product:1");
var otherSecond = await b.GetAsync<Product>("product:1");
Demo.Info($"A: {load.Source}, then {again.Source}; B: {otherFirst.Source}, then {otherSecond.Source}");
Demo.Check(load.Source == CacheValueSource.Factory && again.Source == CacheValueSource.LocalCache, "A loads once, then serves from its own memory");
Demo.Check(otherFirst.Source == CacheValueSource.RedisCache && otherSecond.Source == CacheValueSource.LocalCache, "B reads Redis once, then serves from its own memory");

Demo.Step("Read latency: L1 versus Redis");
await using (var redisOnly = CreateInstance(withL1: false, applicationId + "-l2"))
{
    await redisOnly.DefaultCache.SetAsync("product:1", load.Value);
    var l1 = await AverageMicrosecondsAsync(a);
    var l2 = await AverageMicrosecondsAsync(redisOnly.DefaultCache);
    Demo.Info($"average read: L1 {l1:F1} us, Redis {l2:F1} us");
    Demo.Check(l1 < l2, "an L1 hit avoids the network round trip");
}

Demo.Step("Consistency across instances");
var changed = database.UpdatePrice(1, 42m);
await b.SetAsync("product:1", changed, new CacheEntryOptions { SourceVersion = changed.Version });
var seen = await WaitForAsync(async () => (await a.GetAsync<Product>("product:1")).Value?.Price == 42m);
Demo.Info($"A read the new price after {seen.TotalMilliseconds:F0} ms");
Demo.Check(seen < TimeSpan.FromSeconds(2), "a write on B evicts the key from A's L1 (pub/sub), so A reads the new value");
await a.SetAsync("product:4", await database.FindAsync(4), new CacheEntryOptions { Group = "shoes" });
await b.InvalidateGroupAsync("shoes");
var afterGroup = await WaitForAsync(async () => !(await a.GetAsync<Product>("product:4")).HasValue);
Demo.Check(afterGroup < TimeSpan.FromSeconds(3), $"a group invalidated on B is invalid on A within BoundedStaleness ({afterGroup.TotalMilliseconds:F0} ms)");

Demo.Step("Bounded memory in Redis: exact LRU (optional)");
await using (var lru = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = applicationId + "-lru";
    options.ExactLru.Enabled = true;   // one extra script per read hit: only for caches that need a hard entry limit
    options.ExactLru.Capacity = 100;
    options.ExactLru.Partitions = 1;   // the capacity is split across partitions; one partition gives exact global order
})))
{
    var evicted = new List<string>();
    using var subscription = lru.DefaultCache.Events.Subscribe(CacheEventTypes.Evicted, e => { lock (evicted) { evicted.Add(e.Key!); } });
    for (var id = 1; id <= 100; id++)
    {
        await lru.DefaultCache.SetAsync("product:" + id, id);
    }

    await Task.Delay(500);                                    // usage is recorded in the background
    await lru.DefaultCache.GetAsync<int>("product:1");        // product:1 becomes the most recently used
    await Task.Delay(500);
    await lru.DefaultCache.SetAsync("product:101", 101);      // the 101st entry evicts the least recently used one
    await WaitForAsync(async () => !await lru.DefaultCache.ExistsAsync("product:2"));
    Demo.Info($"Evicted events: {string.Join(", ", evicted)}");
    Demo.Check(!await lru.DefaultCache.ExistsAsync("product:2") && await lru.DefaultCache.ExistsAsync("product:1"), "the least recently used entry (product:2) is evicted, the recently read product:1 stays");
}

return Demo.Finish();

RedisCacheRuntime CreateInstance(bool withL1, string? id = null) => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = id ?? applicationId;
    options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10) };
    if (withL1)
    {
        options.TagValidation = TagValidationMode.Bounded;
        options.BoundedStaleness = TimeSpan.FromSeconds(1);
        options.LocalCache.Enabled = true;
        options.LocalCache.MaxAge = TimeSpan.FromSeconds(30);
        options.LocalCache.SizeLimitBytes = 16 * 1024 * 1024;
    }
}));

async ValueTask<CacheFactoryResult<Product>> LoadAsync(int id, CancellationToken token)
{
    var row = await database.FindAsync(id, token);
    return row is null ? CacheFactoryResult<Product>.NotFound() : CacheFactoryResult<Product>.Found(row).WithSourceVersion(row.Version);
}

static async Task<double> AverageMicrosecondsAsync(IRedisCache cache)
{
    const int Reads = 2_000;
    var watch = Stopwatch.StartNew();
    for (var i = 0; i < Reads; i++)
    {
        await cache.GetAsync<Product>("product:1");
    }

    return watch.Elapsed.TotalMilliseconds * 1000 / Reads;
}

static async Task<TimeSpan> WaitForAsync(Func<Task<bool>> condition)
{
    var watch = Stopwatch.StartNew();
    while (!await condition() && watch.Elapsed < TimeSpan.FromSeconds(5))
    {
        await Task.Delay(20);
    }

    return watch.Elapsed;
}
