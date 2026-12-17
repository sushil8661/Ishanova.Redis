// 09 Version-aware consistency and atomic updates. Usage: dotnet run -- [redis-connection]
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("09 Version-aware consistency and atomic updates");
var database = new ProductDatabase();
var applicationId = "sample-consistency-" + Demo.RunId;
await using var serverA = CreateInstance();
await using var serverB = CreateInstance();
IRedisCache a = serverA.DefaultCache, b = serverB.DefaultCache;

Demo.Step("Source versions: an older value never replaces a newer one");
var version1 = (await database.FindAsync(1))!;
var version2 = database.UpdatePrice(1, 25m);
var newer = await a.SetAsync("product:1", version2, new CacheEntryOptions { SourceVersion = version2.Version });
var older = await b.SetAsync("product:1", version1, new CacheEntryOptions { SourceVersion = version1.Version }); // e.g. a delayed message
Demo.Info($"write version 2 -> {newer.Status}; late write of version 1 -> {older.Status} (IsSuccess {older.IsSuccess})");
Demo.Check(older.Status == CacheWriteStatus.SupersededByNewerVersion && (await a.GetAsync<Product>("product:1")).Value?.Price == 25m, "the late, older write is refused; the cache keeps version 2");
Demo.Info("Note: SupersededByNewerVersion counts as IsSuccess (the cache holds data at least as new). Check Status when it matters.");

Demo.Step("A slow load cannot overwrite a change made while it ran");
await a.RemoveAsync("product:1");
var slowLoad = a.GetOrCreateAsync("product:1", async (context, token) =>
{
    var row = (await database.FindAsync(1, token))!;   // reads version 2
    await Task.Delay(500, token);                       // ... and is slow to finish
    return CacheFactoryResult<Product>.Found(row).WithSourceVersion(row.Version);
}).AsTask();
await Task.Delay(150);
var version3 = database.UpdatePrice(1, 30m);           // meanwhile another server commits version 3
await b.SetAsync("product:1", version3, new CacheEntryOptions { SourceVersion = version3.Version });
var loaded = await slowLoad;
Demo.Info($"the slow load returned price {loaded.Value?.Price} to its caller; its write: {loaded.WriteResult?.Status}");
Demo.Check((await a.GetAsync<Product>("product:1")).Value?.Price == 30m, "the cache keeps version 3, not the slow load's version 2");

Demo.Step("Conditional writes: exactly one worker claims a job");
var claims = await Task.WhenAll(Enumerable.Range(1, 20).Select(worker =>
    (worker % 2 == 0 ? a : b).SetAsync("job:42:owner", "worker-" + worker, new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfNotExists }).AsTask()));
var owner = (await a.GetAsync<string>("job:42:owner")).Value;
Demo.Info($"20 concurrent claims: {claims.Count(c => c.Status == CacheWriteStatus.Written)} Written, {claims.Count(c => c.Status == CacheWriteStatus.ConditionNotMet)} ConditionNotMet; owner {owner}");
Demo.Check(claims.Count(c => c.Status == CacheWriteStatus.Written) == 1, "IfNotExists: one winner");
var notThere = await a.SetAsync("job:43:owner", "worker-1", new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfExists });
Demo.Check(notThere.Status == CacheWriteStatus.ConditionNotMet, "IfExists: no write when the key is absent");

Demo.Step("Atomic read-modify-write across instances");
await a.SetAsync("counter:visits", 0);
var updates = await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
{
    var statuses = new List<CacheWriteStatus>();
    for (var i = 0; i < 25; i++)
    {
        statuses.Add((await (worker % 2 == 0 ? a : b).UpdateAsync<int>("counter:visits", n => n + 1)).Status);
    }

    return statuses;
})));
var written = updates.SelectMany(s => s).Count(s => s == CacheWriteStatus.Written);
var total = (await a.GetAsync<int>("counter:visits")).Value;
Demo.Info($"4 workers x 25 increments: {written} written, counter = {total}");
Demo.Check(total == written, "no lost update: every successful increment is counted exactly once");
Demo.Info("UpdateAsync retries on conflicts (up to 8 times); under heavy contention it can give up, so check its Status.");

Demo.Step("Tag snapshot: a value loaded outside GetOrCreate");
var snapshot = await a.CaptureTagVersionsAsync(new[] { "prices" });   // capture BEFORE reading the database
var row5 = await database.FindAsync(5);
await b.InvalidateTagAsync("prices");                                 // prices changed while we were loading
var stored = await a.SetAsync("product:5", row5, new CacheEntryOptions { Tags = new[] { "prices" }, TagSnapshot = snapshot });
Demo.Info($"write with an outdated snapshot -> {stored.Status}: the value is stored with the tag versions of the snapshot, which are");
Demo.Info("already outdated, so every read rejects it (docs/CONSISTENCY.md, G-T4).");
Demo.Check(!(await a.GetAsync<Product>("product:5")).HasValue, "a value loaded before the invalidation is never served after it");

Demo.Info("");
Demo.Info("Contract: commit the database first, then update the cache (SetAsync with SourceVersion) or remove the key.");
Demo.Info("Redis replication is asynchronous: a failover can lose the latest cache write. The database stays the source of truth.");

return Demo.Finish();

RedisCacheRuntime CreateInstance() => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = applicationId;
}));
