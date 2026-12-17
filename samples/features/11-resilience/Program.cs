// 11 Resilience: what each call does when Redis or the database fails, the circuit breaker, and recovery.
// Usage: dotnet run -- [redis-connection]
using System.Diagnostics;
using Ishanova.Redis.RedisCache.Samples;
using Ishanova.Redis.RedisCache.Samples.Resilience;
using StackExchange.Redis;

Demo.Title("11 Resilience and failure recovery");
var database = new ProductDatabase();
var redisEndpoint = ConfigurationOptions.Parse(Demo.Connection(args)).EndPoints[0];
var (redisHost, redisPort) = redisEndpoint switch
{
    System.Net.DnsEndPoint dns => (dns.Host, dns.Port),
    System.Net.IPEndPoint ip => (ip.Address.ToString(), ip.Port),
    _ => ("localhost", 6379),
};

ValueTask<CacheFactoryResult<Product>> LoadAsync(int id, CancellationToken token) => LoadProductAsync(database, id, token);

Demo.Step("Redis unreachable: every call reports it; nothing pretends to succeed");
await using (var down = Create("unreachable", "127.0.0.1:1,abortConnect=false,connectTimeout=500"))
{
    var cache = down.DefaultCache;
    var events = new List<string>();
    using var subscription = cache.Events.Subscribe(CacheEventTypes.CircuitStateChanged, e => { lock (events) { events.Add($"{e.PreviousCircuitState} -> {e.CircuitState} ({e.Status})"); } });

    var read = await cache.GetAsync<Product>("product:1");
    Demo.Info($"GetAsync         -> {read.Status}, Failure {read.Failure}, IsCacheAvailable {read.IsCacheAvailable}");
    Demo.Check(read.Status == CacheResultStatus.Miss && read.Failure != CacheFailureReason.None, "a read returns a miss with Failure set (no exception by default; ThrowOnReadFailure changes that)");

    var readThrough = await cache.GetOrCreateAsync("product:1", (context, token) => LoadAsync(1, token));
    Demo.Info($"GetOrCreateAsync -> {readThrough.Status} from {readThrough.Source}, Failure {readThrough.Failure}");
    Demo.Check(readThrough.HasValue && readThrough.Source == CacheValueSource.Factory, "read-through falls back to the data source and returns its value");

    var write = await cache.SetAsync("product:1", readThrough.Value);
    Demo.Info($"SetAsync         -> {write.Status}, IsSuccess {write.IsSuccess}, reason {write.FailureReason}");
    Demo.Check(write.Status == CacheWriteStatus.Failed && !write.IsSuccess, "a write returns Failed");

    try
    {
        await cache.RemoveAsync("product:1");
        Demo.Check(false, "a remove throws when Redis cannot confirm it");
    }
    catch (CacheUnavailableException exception)
    {
        Demo.Info($"RemoveAsync      -> {exception.GetType().Name}: {exception.Reason}");
        Demo.Check(true, "a remove throws when Redis cannot confirm it (an invalidation that silently failed would leave stale data)");
    }

    for (var i = 0; i < 5; i++)
    {
        await cache.GetAsync<Product>("product:1");
    }

    var watch = Stopwatch.StartNew();
    var fast = await cache.GetAsync<Product>("product:1");
    Demo.Info($"circuit: {string.Join("; ", events)}; next read failed in {watch.Elapsed.TotalMilliseconds:F1} ms ({fast.Failure})");
    Demo.Check(events.Any(e => e.Contains("-> Open", StringComparison.Ordinal)) && fast.Failure == CacheFailureReason.CircuitOpen, "after 3 consecutive failures the circuit opens and calls fail fast");
    var health = await down.GetMaintenance("default").CheckHealthAsync();
    Demo.Info($"health: {health.Status} ({health.Description})");
    Demo.Check(health.Status == CacheHealthStatus.Unhealthy, "the health check reports Unhealthy");
}

Demo.Step("The database fails: fail-safe serves the last good value");
await using (var runtime = Create("failsafe", Demo.Connection(args)))
{
    var cache = runtime.DefaultCache;
    // The entry expires after 1 s, but is kept 10 more minutes for fail-safe use only (FailSafeRetention).
    var options = new CacheEntryOptions { Expiration = TimeSpan.FromSeconds(1), FailSafeRetention = TimeSpan.FromMinutes(10), EnableFailSafe = true };
    await cache.GetOrCreateAsync("product:2", (context, token) => LoadAsync(2, token), options);
    await Task.Delay(1500);
    database.IsDown = true;
    var degraded = await cache.GetOrCreateAsync("product:2", (context, token) => LoadAsync(2, token), options);
    Demo.Info($"expired entry, database down: {degraded.Status}, IsFailSafe {degraded.IsFailSafe}, price {degraded.Value?.Price}");
    Demo.Check(degraded.HasValue && degraded.IsFailSafe && degraded.Value?.Id == 2, "the reload fails, so the last committed value is served, marked IsFailSafe");
    var plainRead = await cache.GetAsync<Product>("product:2");
    Demo.Check(!plainRead.HasValue, "a plain GetAsync never returns the retained value: it is only a fallback for failed reloads");
    database.IsDown = false;
    var healed = await cache.GetOrCreateAsync("product:2", (context, token) => LoadAsync(2, token), options);
    Demo.Check(healed.Source == CacheValueSource.Factory && !healed.IsFailSafe, "once the database is back, the next read reloads normally");
}

Demo.Step("A factory that takes too long");
await using (var runtime = Create("timeout", Demo.Connection(args)))
{
    var watch = Stopwatch.StartNew();
    try
    {
        await runtime.DefaultCache.GetOrCreateAsync("report:slow", async token =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token); // a slow report query
            return "report";
        }, new CacheEntryOptions { FactoryTimeout = TimeSpan.FromMilliseconds(300) });
        Demo.Check(false, "FactoryTimeout ends the wait");
    }
    catch (CacheFactoryTimeoutException exception)
    {
        Demo.Info($"after {watch.ElapsedMilliseconds} ms: {exception.GetType().Name} ({exception.Message})");
        Demo.Check(watch.Elapsed < TimeSpan.FromSeconds(2), "FactoryTimeout ends the wait with CacheFactoryTimeoutException when no cached value can be served");
    }
}

Demo.Step("The network to Redis fails and comes back");
await using var network = new NetworkSwitch(redisHost, redisPort);
await using (var runtime = Create("recovery", $"127.0.0.1:{network.Port},abortConnect=false,connectTimeout=1000,syncTimeout=1000,asyncTimeout=1000"))
{
    var cache = runtime.DefaultCache;
    var events = new List<string>();
    using var subscription = cache.Events.Subscribe(
        CacheEventTypes.ConnectionLost | CacheEventTypes.ConnectionRestored | CacheEventTypes.CircuitStateChanged,
        e => { lock (events) { events.Add(e.Type == CacheEventTypes.CircuitStateChanged ? $"Circuit {e.CircuitState}" : e.Type.ToString()); } });
    await cache.SetAsync("product:3", (await database.FindAsync(3))!);
    Demo.Check((await cache.GetAsync<Product>("product:3")).HasValue, "connected: the value is read from Redis");

    network.Disconnect();
    for (var i = 0; i < 5; i++)
    {
        await cache.GetAsync<Product>("product:3");
    }

    var during = await cache.GetAsync<Product>("product:3");
    Demo.Info($"disconnected: {during.Status}, Failure {during.Failure}");
    Demo.Check(!during.HasValue && during.Failure != CacheFailureReason.None, "while the network is down, reads report the failure");

    network.Reconnect();
    var watch = Stopwatch.StartNew();
    while (!(await cache.GetAsync<Product>("product:3")).HasValue && watch.Elapsed < TimeSpan.FromSeconds(60))
    {
        await Task.Delay(250);
    }

    Demo.Info($"recovered after {watch.Elapsed.TotalSeconds:F1} s; events: {string.Join(", ", events.Distinct())}");
    Demo.Check((await cache.GetAsync<Product>("product:3")).HasValue, "after the network returns, the connection and the circuit recover by themselves");
}

return Demo.Finish();

RedisCacheRuntime Create(string name, string connection) => IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = connection;
    options.ApplicationId = $"sample-resilience-{name}-{Demo.RunId}";
    options.CircuitBreaker.ConsecutiveFailureThreshold = 3;     // default 10
    options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(2); // default 10 s; then one probe call decides
}));

static async ValueTask<CacheFactoryResult<Product>> LoadProductAsync(ProductDatabase database, int id, CancellationToken token)
{
    var row = await database.FindAsync(id, token);
    return row is null ? CacheFactoryResult<Product>.NotFound() : CacheFactoryResult<Product>.Found(row);
}
