// 01 Basic caching: the everyday calls of IRedisCache. Usage: dotnet run -- [redis-connection]
using System.Buffers;
using System.Text.Json;
using Ishanova.Redis.RedisCache.Samples;

Demo.Title("01 Basic caching");
var database = new ProductDatabase();

// One runtime per process, created at startup and disposed at shutdown. ApplicationId isolates this application's keys.
await using var runtime = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = Demo.Connection(args);
    options.ApplicationId = "sample-basic-" + Demo.RunId;
    options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) };
}));
var cache = runtime.DefaultCache;

Demo.Step("Set, Get, Exists");
var write = await cache.SetAsync("product:1", await database.FindAsync(1));
var read = await cache.GetAsync<Product>("product:1");
Demo.Info($"SetAsync -> {write.Status}; GetAsync -> {read.Status} from {read.Source}: {read.Value?.Name}");
Demo.Check(write.IsSuccess && read.Status == CacheResultStatus.Hit && read.Value?.Id == 1, "a stored value is read back as a Hit");
Demo.Check(await cache.ExistsAsync("product:1") && !await cache.ExistsAsync("product:999999"), "ExistsAsync tells stored keys from absent ones");
Demo.Check((await cache.GetAsync<Product>("product:2")).Status == CacheResultStatus.Miss, "an absent key is a Miss (never an exception)");

Demo.Step("Update and Remove");
var replaced = await cache.UpdateAsync("product:1", read.Value! with { Price = 99m });
var missing = await cache.UpdateAsync("product:2", read.Value!);
var functional = await cache.UpdateAsync<Product>("product:1", p => p with { Price = p.Price + 1 });
Demo.Info($"Update existing -> {replaced.Status}; Update absent -> {missing.Status}; functional Update -> {functional.Status}");
Demo.Check(missing.Status == CacheWriteStatus.ConditionNotMet, "Update only changes keys that exist");
Demo.Check((await cache.GetAsync<Product>("product:1")).Value?.Price == 100m, "the functional Update is a read-modify-write (99 + 1)");
await cache.RemoveAsync("product:1");
Demo.Check(!await cache.ExistsAsync("product:1"), "RemoveAsync deletes the key");

Demo.Step("Cache-aside versus read-through");
// Cache-aside: the application checks the cache, queries the database on a miss and stores the result itself.
database.ResetCalls();
for (var i = 0; i < 3; i++)
{
    var cached = await cache.GetAsync<Product>("product:3");
    if (!cached.HasValue)
    {
        await cache.SetAsync("product:3", await database.FindAsync(3));
    }
}

Demo.Check(database.Calls == 1, $"cache-aside: 3 reads, {database.Calls} database query");

// Read-through: one call; the factory runs only on a miss, and concurrent callers share one load (see sample 06).
database.ResetCalls();
CacheResult<Product> loaded = default;
for (var i = 0; i < 3; i++)
{
    loaded = await cache.GetOrCreateAsync("product:4", async (context, token) =>
    {
        var row = await database.FindAsync(4, token);
        return row is null ? CacheFactoryResult<Product>.NotFound() : CacheFactoryResult<Product>.Found(row);
    });
}

Demo.Info($"last GetOrCreateAsync -> {loaded.Status} from {loaded.Source}");
Demo.Check(database.Calls == 1 && loaded.Source == CacheValueSource.RedisCache, $"read-through: 3 reads, {database.Calls} database query");

Demo.Step("Time to live");
var ttl = await cache.GetTimeToLiveAsync("product:4");
Demo.Info($"TTL with the 5 min default (shortened by up to 10 % jitter, see sample 07): {ttl:mm\\:ss}");
Demo.Check(ttl > TimeSpan.FromMinutes(4) && ttl <= TimeSpan.FromMinutes(5), "the entry expires after the configured expiration");
await cache.SetTimeToLiveAsync("product:4", TimeSpan.FromMinutes(1));
Demo.Check(await cache.GetTimeToLiveAsync("product:4") <= TimeSpan.FromMinutes(1), "SetTimeToLiveAsync changes the remaining lifetime");

// Sliding expiration: every read (or Touch) restarts the window; Expiration still caps the total lifetime.
await cache.SetAsync("session:42", "basket=3 items", new CacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(30), Expiration = TimeSpan.FromMinutes(5) });
await Task.Delay(1500);
var beforeTouch = await cache.GetTimeToLiveAsync("session:42");
await cache.TouchAsync("session:42");
var afterTouch = await cache.GetTimeToLiveAsync("session:42");
Demo.Info($"sliding entry: {beforeTouch?.TotalSeconds:F1} s left, after Touch {afterTouch?.TotalSeconds:F1} s");
Demo.Check(afterTouch > beforeTouch, "TouchAsync restarts a sliding window");

Demo.Step("Synchronous calls (real synchronous I/O, no blocking on async code)");
cache.Set("greeting", "hello");
Demo.Info($"Get -> '{cache.Get<string>("greeting").Value}', Exists -> {cache.Exists("greeting")}, TTL -> {cache.GetTimeToLive("greeting"):mm\\:ss}");
cache.Update<string>("greeting", g => g + ", world");
Demo.Check(cache.Get<string>("greeting").Value == "hello, world", "Set, Get, Update and Exists also exist as synchronous methods");
cache.Remove("greeting");

Demo.Step("Custom serializer (optional; JSON with System.Text.Json is the default)");
await using (var custom = IshanovaRedisCache.Create(builder => builder
    .AddCache(options =>
    {
        options.ConnectionString = Demo.Connection(args);
        options.ApplicationId = "sample-basic-serializer-" + Demo.RunId;
    })
    .UseSerializer(new WebJsonSerializer())))
{
    await custom.DefaultCache.SetAsync("product:5", await database.FindAsync(5));
    var roundTrip = await custom.DefaultCache.GetAsync<Product>("product:5");
    Demo.Check(roundTrip.Value?.Id == 5 && WebJsonSerializer.Calls >= 2, $"values go through the registered ICacheSerializer ({WebJsonSerializer.Calls} calls)");
}

return Demo.Finish();

/// <summary>A minimal ICacheSerializer: System.Text.Json with web defaults (camelCase names).</summary>
internal sealed class WebJsonSerializer : ICacheSerializer
{
    private static readonly JsonSerializerOptions s_options = new(JsonSerializerDefaults.Web);
    private static int s_calls;

    public static int Calls => Volatile.Read(ref s_calls);

    // Stored as a fingerprint in every entry: entries written with another serializer read as misses, never as garbage.
    public string Name => "web-json-v1";

    public void Serialize<T>(T value, IBufferWriter<byte> destination)
    {
        Interlocked.Increment(ref s_calls);
        using var writer = new Utf8JsonWriter(destination);
        JsonSerializer.Serialize(writer, value, s_options);
    }

    public T Deserialize<T>(ReadOnlySequence<byte> source)
    {
        Interlocked.Increment(ref s_calls);
        var reader = new Utf8JsonReader(source);
        return JsonSerializer.Deserialize<T>(ref reader, s_options)!;
    }
}
