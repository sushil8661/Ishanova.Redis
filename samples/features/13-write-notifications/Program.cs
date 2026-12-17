// 13 Distributed write notifications: other instances learn that a key was written and read its current value.
// Usage: dotnet run -- [redis-connection]
using System.Collections.Concurrent;
using System.Diagnostics;
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("13 Distributed write notifications");
var database = new ProductDatabase();
var applicationId = "sample-notify-" + Demo.RunId;

// Every instance that writes or listens sets Events.EnableWriteNotifications (off by default).
await using var priceService = CreateInstance(notifications: true);
await using var storefront = CreateInstance(notifications: true);
await using var reporting = CreateInstance(notifications: false);   // an instance without the option

var localVersions = new ConcurrentQueue<string>();
using var own = priceService.DefaultCache.Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, e => localVersions.Enqueue(e.Version!));

// The notification carries the key, tenant, type and version, never the value: the handler reads the current value.
var received = new ConcurrentQueue<(CacheEventTypes Type, string Key, string Version, decimal? Price)>();
using var listener = storefront.DefaultCache.Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, async (e, token) =>
{
    if (e.Origin != CacheEventOrigin.Remote || e.Key is null)
    {
        return;
    }

    var current = await storefront.DefaultCache.GetAsync<Product>(e.Key, token);   // validate: it may have changed again
    received.Enqueue((e.Type, e.Key, e.Version!, current.Value?.Price));
});
var ignored = 0;
using var other = reporting.DefaultCache.Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, e => Interlocked.Increment(ref ignored));
await storefront.DefaultCache.ExistsAsync("connect");
await reporting.DefaultCache.ExistsAsync("connect");
await Task.Delay(500); // let the pub/sub subscriptions start

Demo.Step("A write on one instance is announced to the others");
await priceService.DefaultCache.SetAsync("product:1", (await database.FindAsync(1))!);
var changed = database.UpdatePrice(1, 19.99m);
await priceService.DefaultCache.SetAsync("product:1", changed, new CacheEntryOptions { SourceVersion = changed.Version });
await WaitUntilAsync(() => received.Count >= 2);
foreach (var (type, key, version, price) in received)
{
    Demo.Info($"storefront: {type} {key} version {version} -> read price {price}");
}

var events = received.ToArray();
Demo.Check(events.Length == 2 && events[0].Type == CacheEventTypes.Added && events[1].Type == CacheEventTypes.Updated, "the storefront receives Added, then Updated");
Demo.Check(events[1].Price == 19.99m, "reading the key returns the price the price service wrote");
Demo.Check(events.Select(e => e.Version).SequenceEqual(localVersions), "the Version matches the writer's own Added/Updated event (same write)");

Demo.Step("Writes that change nothing are not announced");
var conditional = await priceService.DefaultCache.SetAsync("product:1", changed, new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfNotExists });
var older = await priceService.DefaultCache.SetAsync("product:1", changed with { Price = 5m }, new CacheEntryOptions { SourceVersion = 1 });
await Task.Delay(500);
Demo.Info($"IfNotExists on an existing key -> {conditional.Status}; older SourceVersion -> {older.Status}");
Demo.Check(received.Count == 2, "refused and superseded writes send no notification");

Demo.Step("Several keys written concurrently");
await Task.WhenAll(Enumerable.Range(10, 4).Select(id => Task.Run(async () =>
{
    for (var i = 0; i < 10; i++)
    {
        await priceService.DefaultCache.SetAsync("product:" + id, (await database.FindAsync(id))! with { Price = 100 + i });
    }
})));
await WaitUntilAsync(() => received.Count >= 42);
Demo.Info($"40 writes to 4 keys: {received.Count - 2} notifications, {received.Skip(2).Select(e => e.Version).Distinct().Count()} distinct versions");
Demo.Check(received.Count == 42, "every write was announced once (expected on a healthy connection; not guaranteed)");
Demo.Check(Volatile.Read(ref ignored) == 0, "an instance without EnableWriteNotifications ignores them");

Demo.Info("");
Demo.Info("Best effort: at most once, possibly out of order, lost while a listener is disconnected, never replayed.");
Demo.Info("Treat a notification as a hint to read the key. A consumer that must not miss a change also catches up");
Demo.Info("(list a group, or read the keys it expects) at startup, after ConnectionRestored and periodically.");
Demo.Info("Sample 14 (manufacturing) shows that pattern across processes.");

return Demo.Finish();

RedisCacheRuntime CreateInstance(bool notifications) => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = applicationId;
    options.Events.EnableWriteNotifications = notifications;
}));

static async Task WaitUntilAsync(Func<bool> condition)
{
    var watch = Stopwatch.StartNew();
    while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(10))
    {
        await Task.Delay(20);
    }
}
