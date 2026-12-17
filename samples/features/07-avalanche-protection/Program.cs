// 07 Avalanche protection: entries must not all expire, reload and hit the database at the same moment.
// Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("07 Cache avalanche protection");
var database = new ProductDatabase();

Demo.Step("TTL jitter: entries written together expire at different times");
await using (var withJitter = Create("jitter", options => options.JitterRatio = 0.10))   // the default
await using (var without = Create("no-jitter", options => options.JitterRatio = 0))
{
    var jittered = await TtlSpreadAsync(withJitter.DefaultCache);
    var fixedTtl = await TtlSpreadAsync(without.DefaultCache);
    Demo.Info($"1 000 entries with Expiration = 10 min: JitterRatio 0.10 -> TTLs {jittered.Min:mm\\:ss} to {jittered.Max:mm\\:ss}; JitterRatio 0 -> {fixedTtl.Min:mm\\:ss} to {fixedTtl.Max:mm\\:ss}");
    Demo.Check(jittered.Max - jittered.Min > TimeSpan.FromSeconds(30) && jittered.Max <= TimeSpan.FromMinutes(10), "jitter spreads expirations over the last 10 % of the lifetime (never longer than configured)");
    Demo.Check(fixedTtl.Max - fixedTtl.Min < TimeSpan.FromSeconds(5), "without jitter they would all expire together");
}

Demo.Step("Stale-while-revalidate: FreshFor");
await using (var runtime = Create("swr", _ => { }))
{
    var cache = runtime.DefaultCache;
    var options = new CacheEntryOptions { FreshFor = TimeSpan.FromSeconds(1), Expiration = TimeSpan.FromMinutes(10) };
    var refreshes = 0;
    async ValueTask<CacheFactoryResult<Product>> LoadAsync(CacheFactoryContext context, CancellationToken token)
    {
        if (context.IsBackgroundRefresh)
        {
            Interlocked.Increment(ref refreshes);
        }

        var row = await database.FindAsync(1, token);
        return CacheFactoryResult<Product>.Found(row!);
    }

    await cache.GetOrCreateAsync("product:1", LoadAsync, options);
    database.UpdatePrice(1, 77m);
    await Task.Delay(1500); // older than FreshFor, still within Expiration
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var stale = await cache.GetOrCreateAsync("product:1", LoadAsync, options);
    var elapsed = watch.Elapsed;
    Demo.Info($"after FreshFor: {stale.Status}, price {stale.Value?.Price}, answered in {elapsed.TotalMilliseconds:F0} ms (database latency {database.Latency.TotalMilliseconds} ms)");
    Demo.Check(stale.Status == CacheResultStatus.StaleHit && elapsed < database.Latency, "the old value is served at once; nobody waits for the database");
    await Task.Delay(300);
    var fresh = await cache.GetAsync<Product>("product:1");
    Demo.Check(fresh.Value?.Price == 77m && refreshes == 1, "one background refresh stored the new price");

    // EnableEarlyRefresh (XFetch) starts that refresh probabilistically shortly before FreshFor ends, so hot keys
    // are usually refreshed before anyone sees them stale. EarlyRefreshBeta tunes how early.
    database.ResetCalls();
    var early = options with { EnableEarlyRefresh = true, FreshFor = TimeSpan.FromSeconds(2) };
    await cache.RefreshAsync("product:1", LoadAsync, early);
    var staleReads = 0;
    for (var i = 0; i < 100; i++)
    {
        if ((await cache.GetOrCreateAsync("product:1", LoadAsync, early)).Status == CacheResultStatus.StaleHit)
        {
            staleReads++;
        }

        await Task.Delay(20);
    }

    Demo.Info($"early refresh: 100 reads over ~2.5 s, {database.Calls} database queries, {staleReads} stale reads");
    Demo.Check(database.Calls <= 4, "hot keys refresh once in the background instead of reloading on every read");
}

Demo.Step("Mass expiry: SourceConcurrency caps database load");
await using (var limited = Create("limited", options => options.SourceConcurrency.MaxConcurrentFactoryCalls = 4))
{
    database.ResetCalls();
    var reads = Enumerable.Range(1, 40).Select(id => limited.DefaultCache.GetOrCreateAsync("product:" + id, async (context, token) =>
        CacheFactoryResult<Product>.Found((await database.FindAsync(id, token))!)).AsTask());
    var results = await Task.WhenAll(reads);
    Demo.Info($"40 different missing keys at once: {database.Calls} queries, at most {database.MaxConcurrentQueries} at the same time");
    Demo.Check(results.All(r => r.HasValue) && database.MaxConcurrentQueries <= 4, "at most 4 concurrent factory calls per process; the rest queue (QueueTimeout)");
}

return Demo.Finish();

RedisCacheRuntime Create(string name, Action<RedisCacheOptions> configure) => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = $"sample-avalanche-{name}-{Demo.RunId}";
    options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10) };
    configure(options);
}));

static async Task<(TimeSpan Min, TimeSpan Max)> TtlSpreadAsync(IRedisCache cache)
{
    var items = Enumerable.Range(1, 1_000).Select(i => new KeyValuePair<string, int>("item:" + i, i)).ToArray();
    await cache.SetManyAsync(items);
    var ttls = new List<TimeSpan>();
    foreach (var item in items)
    {
        ttls.Add((await cache.GetTimeToLiveAsync(item.Key)) ?? TimeSpan.Zero);
    }

    return (ttls.Min(), ttls.Max());
}
