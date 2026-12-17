# Implementation guide

This guide adds the cache to an application step by step, with working C# examples. The examples come from the two
[sample applications](../samples/README.md). Both samples compile with the repository's analyzers set to treat warnings as errors, and both
ran against Redis 8.12.2 on 2026-12-15.

- Step 1: install the package and prepare Redis
- Step 2: register the cache (ASP.NET Core / Generic Host, or host-less)
- Step 3: configure it (code or `appsettings.json`)
- Step 4: read and write values
- Step 5: read-through caching with `GetOrCreateAsync`
- Step 5b: initial load (warm-up) of large data sets
- Step 6: keep the cache consistent when data changes
- Step 7: tenants, several caches and sharing
- Step 8: handle failures, and tune the circuit breaker
- Step 9: health checks, monitoring and lifecycle events
- Step 10: optional features (`IDistributedCache`, L1, semantic caching, custom serializer)
- Who does what: your responsibilities and the library's
- Checklist for production

For every option and its default, see [CONFIGURATION.md](CONFIGURATION.md). For what each operation does when Redis
fails, see [ERROR-HANDLING.md](ERROR-HANDLING.md).

## Step 1: install and prepare Redis

```shell
dotnet add package Ishanova.Redis.RedisCache
```

The package targets `netstandard2.0`, `net462` and `net8.0`. The configurations that have been verified by test runs
are listed in [COMPATIBILITY.md](COMPATIBILITY.md): .NET 10, .NET 8 and .NET Framework 4.8.1 against Redis 8
(standalone, Sentinel and Cluster). Others are expected to work but have not been tested.

**C# 9 or later is required.** The option types use init-only setters (`new CacheEntryOptions { Expiration = ... }`).
SDK-style projects on .NET 5 or later already use C# 9 or later. Classic .NET Framework projects default to C# 7.3:
add `<LangVersion>9.0</LangVersion>` (or later) to the project file.

Classic .NET Framework projects that still use `packages.config` also need
`<AutoGenerateBindingRedirects>true</AutoGenerateBindingRedirects>` in the project file and this redirect in
`App.config` (or `Web.config`). `System.ValueTuple` is built into .NET Framework 4.7 and later, but the generated
redirect points to a version that does not exist there. SDK-style projects with `PackageReference` need neither.

```xml
<runtime>
  <assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1">
    <dependentAssembly>
      <assemblyIdentity name="System.ValueTuple" publicKeyToken="cc7b13ffcd2ddd51" culture="neutral" />
      <bindingRedirect oldVersion="0.0.0.0-4.0.5.0" newVersion="4.0.0.0" />
    </dependentAssembly>
  </assemblyBinding>
</runtime>
```

Redis requirements:

- Redis or Valkey 7.2 or later. The library checks the server version at startup and refuses older servers
  (`CacheFailureReason.ServerUnsupported`).
- Semantic caching additionally needs the search module, which is part of Redis 8 and Redis Stack.
- With ACLs, the cache's user needs the commands listed in [OPERATIONS.md](OPERATIONS.md).

## Step 2: register the cache

### ASP.NET Core, worker services, any Generic Host

From `samples/Ishanova.Redis.RedisCache.Samples.WebApi/Program.cs`:

```csharp
using Ishanova.Redis.RedisCache;

var builder = WebApplication.CreateBuilder(args);

// The default cache, configured from appsettings.json (section "RedisCache"). Isolated to this application.
// AddDistributedCache() also exposes it as IDistributedCache (session state, output caching, other libraries).
builder.Services.AddIshanovaRedisCache(builder.Configuration.GetSection("RedisCache"))
                .AddDistributedCache();
```

Then inject `IRedisCache` wherever you need it:

```csharp
public sealed partial class ProductService(
    IRedisCache cache,
    [FromKeyedServices("catalog")] IRedisCache catalogCache,
    ProductRepository repository,
    ILogger<ProductService> logger)
{
    // ...
}
```

The background services (cleanup of invalidated entries, failover recovery, background refresh) run as hosted
services. Without a running host they do not start. Every API still works and correctness is unaffected, but memory
from invalidated entries is then reclaimed only when their TTL expires.

### Without a host: classic ASP.NET, WCF, Windows services, WinForms, WPF, console

From `samples/Ishanova.Redis.RedisCache.Samples.Console/Program.cs`. This code runs unchanged on .NET 8 and on .NET Framework 4.8.1:

```csharp
// Create the runtime once at startup (Main, Application_Start, OnStart) and keep it for the process lifetime.
using var runtime = IshanovaRedisCache.Create(builder =>
{
    builder.AddCache(options =>
    {
        options.ConnectionString = connectionString;
        options.ApplicationId = "console-sample"; // required without a host: it isolates this application's keys
        options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) };
        options.CircuitBreaker.ConsecutiveFailureThreshold = 5;
        options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
    });
});

IRedisCache cache = runtime.DefaultCache;
```

Dispose the runtime at shutdown (`Application_End`, `OnStop`). The runtime runs the same background services inside
your process. To send the library's logs to your logging system, call `builder.UseLoggerFactory(loggerFactory)`.

`IshanovaRedisCache.Create` does not wait for Redis. With Redis down it returned in 136 ms in our tests; operations
then report Redis as unavailable until it can be reached.

## Step 3: configure

### From `appsettings.json`

From `samples/Ishanova.Redis.RedisCache.Samples.WebApi/appsettings.json`:

```json
"RedisCache": {
  "ConnectionString": "localhost:6379,abortConnect=false,connectTimeout=2000,asyncTimeout=2000,syncTimeout=2000",
  "ApplicationId": "orders-api",
  "Namespace": "v1",
  "DefaultEntryOptions": {
    "Expiration": "00:10:00"
  },
  "CircuitBreaker": {
    "ConsecutiveFailureThreshold": 5,
    "BreakDuration": "00:00:15"
  },
  "InvalidationRetry": {
    "MaxRetries": 2
  }
}
```

### The settings to decide first

| Setting | Why it matters |
|---|---|
| `ConnectionString` (or `ConfigurationOptions` / `ConnectionFactory`) | Required. The StackExchange.Redis timeouts in it (`connectTimeout`, `asyncTimeout`, `syncTimeout`; 5 s by default) decide how long a call waits for an unreachable server before it fails. |
| `ApplicationId` | Isolates this application's keys. Defaults to the host's application name; required without a host. Keep it stable across deployments. |
| `Namespace` | Separates several caches inside one application. |
| `DefaultEntryOptions.Expiration` | 10 minutes unless you set it. Choose it for your data. |
| `CircuitBreaker` | How many consecutive failures, or what share of failed calls, stop the cache from calling Redis, and for how long (Step 8). |
| `ThrowOnWriteFailure` / `ThrowOnReadFailure` | Whether failures throw or are only reported in results (Step 8). |

Settings are validated at startup; invalid combinations throw `CacheConfigurationException` with the reason.

### Using an existing connection

If your application already has an `IConnectionMultiplexer`, pass it in. The library never disposes a connection it
did not create:

```csharp
builder.Services.AddIshanovaRedisCache(options =>
{
    options.ConnectionFactory = services => services.GetRequiredService<IConnectionMultiplexer>();
    options.ApplicationId = "orders-api";
});
```

## Step 4: read and write values

From the console sample:

```csharp
// Strings and byte arrays are stored raw; other types as JSON.
await cache.SetAsync("greeting", "hello");
var greeting = await cache.GetAsync<string>("greeting");
Console.WriteLine($"Get:            {greeting.Status}, value '{greeting.Value}'");

var write = await cache.SetAsync("customer:7", new Customer { Id = 7, Name = "Ada" }, new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(1) });
Console.WriteLine($"Set object:     {write.Status}");
var customer = await cache.GetAsync<Customer>("customer:7");

await cache.RemoveAsync("greeting");
```

Output:

```text
Get:            Hit, value 'hello'
Set object:     Written
Get object:     Hit, name 'Ada'
```

- `GetAsync` returns a `CacheResult<T>`. Check `HasValue` or `Status` (`Hit`, `StaleHit`, `Miss`, `NotFound`).
- `SetAsync` returns a `CacheWriteResult`. Check `IsSuccess` or `Status` (`Written`, `SupersededByNewerVersion`,
  `Failed`, `OutcomeUnknown`, `ConditionNotMet`).
- `UpdateAsync` changes only an existing value: `ConditionNotMet` when there is none. Its function form is a safe
  read-modify-write: it retries when another writer changed the value in between.
- `ExistsAsync` tells whether a servable value exists, without transferring it.

```csharp
var renamed = await cache.UpdateAsync<Customer>("customer:7", c => new Customer { Id = c.Id, Name = c.Name + " Lovelace" });
Console.WriteLine($"Update:         {renamed.Status}, exists: {await cache.ExistsAsync("customer:7")}");
```

- Synchronous versions exist for code that cannot be asynchronous. They are real synchronous implementations, not
  sync-over-async. Because they never wait for asynchronous work, they also do not wait for the first connection:
  before it is established they report `RedisUnavailable`. An application that uses only synchronous calls should
  connect once at startup with `await runtime.GetMaintenance("default").CheckHealthAsync()` (or the host's health check):

```csharp
cache.Set("counter", "1");
Console.WriteLine($"Sync Get:       '{cache.Get<string>("counter").Value}'");
cache.Remove("counter");
```

For the lightest possible key-value cache (one round trip per `Get` and `Set`, like plain Redis), set
`EnableScopeInvalidation = false` and omit both tags and groups. `InvalidateAllAsync` is then unavailable. See
[PERFORMANCE.md](PERFORMANCE.md).

## Step 5: read-through caching

`GetOrCreateAsync` reads the cache and calls your factory only on a miss. From
`samples/Ishanova.Redis.RedisCache.Samples.WebApi/ProductService.cs`:

```csharp
private static readonly CacheEntryOptions s_productOptions = new()
{
    Expiration = TimeSpan.FromMinutes(10), // hard limit
    FreshFor = TimeSpan.FromMinutes(1),    // afterwards: serve stale, refresh once in the background
    Tags = new[] { "products" },
};

public async Task<IResult> GetProductAsync(int id, CancellationToken cancellationToken)
{
    var result = await cache.GetOrCreateAsync(
        ProductKey(id),
        async (context, token) =>
        {
            var product = await repository.FindAsync(id, token);
            return product is null
                ? CacheFactoryResult<Product>.NotFound()                                // cached briefly: protects the database
                : CacheFactoryResult<Product>.Found(product).WithSourceVersion(product.Version); // compares against the stored source version
        },
        s_productOptions,
        cancellationToken);

    ReportIfCacheUnavailable(result.Failure);
    return result.Status == CacheResultStatus.NotFound
        ? Results.NotFound()
        : Results.Ok(new { product = result.Value, source = result.Source.ToString(), cacheFailure = result.Failure.ToString() });
}
```

This one call gives you:

- **Stampede protection.** One factory call per key, across all instances. In the sample run, 50 concurrent requests
  for an uncached product called the data source once.
- **Negative caching.** `NotFound()` is cached for `NotFoundExpiration` (30 s by default), so repeated lookups of
  missing records do not reach the database.
- **TTL jitter.** Expirations are shortened by up to 10% so entries do not expire together.
- **Stale-while-revalidate.** With `FreshFor`, older entries are served while one background refresh runs. If the
  refresh fails, the stale value keeps being served (fail-safe), and the failure is logged and counted.
- **Version safety.** With `WithSourceVersion`, Redis rejects a lower version while the higher version is stored.

If the factory only returns a value, a simpler overload exists. A `null` result is cached as "not found":

```csharp
var result = await cache.ForTenant(tenantId).GetOrCreateAsync(
    ProductKey(id),
    token => new ValueTask<Product?>(repository.FindAsync(id, token)),
    cancellationToken: cancellationToken);
```

### Batches

One data-source query for all missing keys. From the console sample:

```csharp
var page = await cache.GetOrCreateManyAsync<Customer>(
    new[] { "customer:1", "customer:2", "customer:3" },
    async (missingKeys, token) => await repository.FindManyAsync(missingKeys));
```

Keys the factory does not return are cached as "not found". Output: `customer:1=Grace, customer:2=Alan, customer:3=NotFound`.

## Step 5b: initial load (warm-up)

`InitializeAsync` fills the cache from a data set: hundreds or millions of records, streamed in batches. It is
optional; read-through caching (Step 5) works without it.

From the console sample (2 000 products, each in the group of its category):

```csharp
var catalog = Enumerable.Range(1, 2_000).Select(i => new Product(i, i % 2 == 0 ? "books" : "music", "Product " + i));
var load = await cache.InitializeAsync(
    CacheInitializationSource.FromItems(catalog, p => "product:" + p.Id, p => new CacheEntryOptions { Group = p.Category }),
    new CacheInitializationOptions { Name = "catalog" },
    new Progress<CacheInitializationProgress>(p => { /* p.RecordsWritten, p.RecordsRead, p.Status for a progress bar */ }));
Console.WriteLine($"Initial load:   {load.Status}, {load.Progress.RecordsWritten} records in {load.Progress.Elapsed.TotalMilliseconds:F0} ms");

var books = await cache.GetGroupMembersAsync("books", maxKeys: 5);
```

From the ASP.NET Core sample, as a hosted service that loads from the database at startup:

```csharp
var source = CacheInitializationSource.FromLoader<Product>(async token =>
{
    var products = await repository.GetAllAsync(token);
    return products.Select(p => new CacheInitializationRecord<Product>(
        ProductService.ProductKey(p.Id),
        p,
        new CacheEntryOptions { Group = ProductService.BrandTag(p.Brand), Tags = new[] { "products" } }));
});

var result = await cache.InitializeAsync(source, new CacheInitializationOptions { Name = "products" }, cancellationToken: stoppingToken);
```

**Sources** (`CacheInitializationSource`):

| Method | Use for |
|---|---|
| `FromItems(items, keySelector, optionsSelector?)` | Any `IEnumerable<T>`: lists, arrays, LINQ queries, EF Core queries. |
| `FromDictionary(entries, options?)` | Key/value pairs. |
| `FromRecords(records)` | `CacheInitializationRecord<T>` with per-record options. |
| `FromAsyncEnumerable(items, keySelector, optionsSelector?)` | Streaming sources (`IAsyncEnumerable<T>`, EF Core `AsAsyncEnumerable()`). |
| `FromPages(loadPage, keySelector, optionsSelector?)` | Paged APIs and keyset pagination; called with page 0, 1, 2… until a page is empty. |
| `FromLoader(loader)` | Your own callback; runs only in the instance that performs the load. |
| `FromJson(stream, keySelector, ...)`, `FromJsonFile(path, keySelector, ...)` | A JSON array, read as a stream (never all in memory). |
| `FromJsonObject(stream, ...)` | A JSON object whose property names are the keys. |

**What the library does for you:**

- **Once across all instances.** A completed load is recorded per `Name`, scope and tenant. While one instance loads
  (holding a renewed lease), the others wait and then return `Skipped`; later calls return `Skipped` at once. The
  record lives as long as the loaded data: it expires with the load's default expiration and is cleared when the
  load's tags, group, tenant or scope are invalidated, after which the next call loads again. `Force = true` loads
  again at any time.
- **Batches.** Records are written in batches of `Bulk.MaxBatchSize` (1 000), `Bulk.MaxConcurrency` (4) at a time.
  Memory stays proportional to the batch, not the data set.
- **Your groups stay your groups.** Batches are only a transport. Each record keeps the `Group` and `Tags` you give it;
  nothing puts every record into one group context.
- **Duplicates.** `DuplicateKeys`: `Overwrite` (default: the last record of a repeated key wins and replaces the value in
  Redis), `Skip` (the first record wins, and values already in Redis are kept), or `Fail` (a repeated key stops the
  load). Detection keeps every key in memory (about 50–100 bytes each); turn it off with `DetectDuplicateKeys = false`
  for very large loads whose keys are unique.
- **Policies.** Expiration, jitter, groups, tags and tenant isolation apply exactly as for `SetAsync`. Writes use the
  same version checks. These rely on [retained version state](CONSISTENCY.md#failover-eviction-and-persistence).
- **Result and progress.** `Status`: `Completed`, `CompletedWithErrors` (records that cannot be stored: no key, invalid options, too
  large, not serializable, or a key held by another Redis client; see `Failures`, up to `MaxReportedFailures`; set
  `StopOnRecordFailure` to stop instead), `Skipped`, `Failed` (with `Exception`; the load is not recorded as completed, so the next call retries),
  `Cancelled`. Progress through `IProgress<CacheInitializationProgress>` and the `Initializing`/`Initialized`/
  `InitializationFailed` events.

Measured on one laptop with Redis in WSL2: 200 000 records in 3.2 s and 1 000 000 in 14.2 s on .NET 10
([BENCHMARKS.md](BENCHMARKS.md)).

## Step 6: keep the cache consistent when data changes

Change your database first. Invalidate only **after** the transaction commits. From the Web API sample:

```csharp
public async Task<IResult> UpdatePriceAsync(int id, decimal price, CancellationToken cancellationToken)
{
    var product = await repository.UpdatePriceAsync(id, price, cancellationToken);
    if (product is null)
    {
        return Results.NotFound();
    }

    try
    {
        await cache.RemoveAsync(ProductKey(id), cancellationToken);
        await cache.InvalidateTagAsync(BrandTag(product.Brand), cancellationToken);
    }
    catch (RedisCacheException exception)
    {
        // The database change is committed; the cache may still serve the old price. Tell the caller to retry.
        LogInvalidationFailed(logger, exception, id);
        return Results.Problem("The product was saved, but the cache could not be updated. Retry the request.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Ok(product);
}
```

| Method | Effect | Cost |
|---|---|---|
| `RemoveAsync(key)` | Removes one entry. A retained tombstone blocks earlier loads. | 1 round trip |
| `InvalidateTagAsync(tag)` | Invalidates every entry with the tag. | O(1), whatever the number of entries |
| `InvalidateTagAsync(tag, CacheInvalidationMode.Soft)` | Keeps serving old values as stale while each one refreshes. | O(1) |
| `InvalidateGroupAsync(group)` | Invalidates the entries of a group context (`CacheEntryOptions.Group`). | O(1) |
| `InvalidateAllAsync()` | Everything in this cache's scope (or tenant). Never other applications' caches, never `FLUSHDB`. | O(shards) |

Removes and invalidations **throw** when Redis cannot confirm them: `CacheUnavailableException`, or
`CacheInvalidationException` with `FailedTags` and `SucceededTags`. Set `InvalidationRetry.MaxRetries` to retry
transient failures automatically before the exception is thrown.

### Storing a value loaded elsewhere

If you load a value outside `GetOrCreateAsync`, capture the tag versions **before** loading. The write is then
stored with the versions of the snapshot: if one of the tags is invalidated in the meantime, the write still
reports `Written`, but every read rejects the value, so it is never served. From the console sample:

```csharp
var snapshot = await cache.CaptureTagVersionsAsync(new[] { "prices" });
var prices = new Dictionary<string, decimal> { ["basic"] = 9.99m, ["pro"] = 29.99m };
var stored = await cache.SetAsync("prices:current", prices, new CacheEntryOptions { Tags = new[] { "prices" }, TagSnapshot = snapshot });
await cache.InvalidateTagAsync("prices");
// GetAsync<Dictionary<string, decimal>>("prices:current") now returns Miss.
```

## Step 7: tenants, several caches and sharing

### Tenants

`ForTenant` returns a view whose entries, tags and invalidations belong to that tenant only:

```csharp
IRedisCache tenantCache = cache.ForTenant(tenantId);
await tenantCache.InvalidateAllAsync(); // this tenant only
```

Set `RequireTenant = true` to make every call that forgets the tenant throw. Set `HashKeys = true` to keep keys and
tenant IDs out of Redis key names.

### Several caches, and sharing between applications

Each named cache has its own options and key scope. Caches are private to one application unless you opt in to
sharing. From the Web API sample:

```csharp
builder.Services.AddIshanovaRedisCache("catalog", options =>
{
    options.ConnectionString = builder.Configuration["RedisCache:ConnectionString"];
    options.Sharing = CacheSharing.Shared;
    options.SharedScopeName = "product-catalog"; // every participating application uses the same name and Namespace
    options.Namespace = "v1";
});
```

Inject it with `[FromKeyedServices("catalog")] IRedisCache`, or resolve it with `IRedisCacheProvider.GetCache("catalog")`.
Without a host, use `runtime.GetCache("catalog")`.

| | Isolated (default) | Shared |
|---|---|---|
| Identified by | `ApplicationId` + `Namespace` | `SharedScopeName` + `Namespace` |
| `ApplicationId` | Required (defaults to the host's application name) | Must be left unset: startup fails otherwise |
| `SharedScopeName` | Must be left unset | Required |
| Visible to | This application only | Every application with the same name and namespace |

Every application that shares a scope must use the same `SharedScopeName`, `Namespace`, `SchemaVersion` and
serializer. Tenants (`ForTenant`) work in both modes.

## Step 8: handle failures

### What happens when Redis fails

| Operation | Redis unreachable, timed out, or circuit open |
|---|---|
| `GetAsync` / `Get` | Returns a miss with `Failure` set (`RedisUnavailable`, `Timeout`, `CircuitOpen`, `AuthenticationFailed`, `PermissionDenied`, `ServerError`). Throws `CacheUnavailableException` only with `ThrowOnReadFailure = true`. |
| `GetOrCreateAsync` / `GetOrCreateManyAsync` | Calls your factory and returns its value with `Source = Factory` and `Failure` set. The failed cache write is in `WriteResult`. |
| `SetAsync` / `Set` / `UpdateAsync` / `Update` | Returns `CacheWriteResult` with `Status = Failed` (the command was not sent) or `OutcomeUnknown` (it was sent but no reply arrived). Throws `CacheWriteException` only with `ThrowOnWriteFailure = true`. |
| `RemoveAsync`, `InvalidateTagAsync`, `InvalidateGroupAsync`, `InvalidateAllAsync`, `ExistsAsync`, TTL methods, `GetGroupMembersAsync`, `CaptureTagVersionsAsync` | **Always throw** `CacheUnavailableException` (`Reason`, `IsOutcomeUnknown`) or `CacheInvalidationException`. |
| `InitializeAsync` | Returns `Status = Failed` with `Exception`; the load is not recorded as completed, so the next call retries. |
| `IDistributedCache.Set` | Throws `CacheWriteException`, as Microsoft's Redis implementation does. |
| `CheckHealthAsync` | Never throws. Returns `Unhealthy` with the reason. |

A Redis failure is never reported as a successful operation. The verified
behaviour per scenario (server stopped, unreachable endpoint, disconnect during an operation, authentication failure,
timeout) and its known gaps are in [ERROR-HANDLING.md](ERROR-HANDLING.md) and [KNOWN-LIMITATIONS.md](KNOWN-LIMITATIONS.md).

From the console sample:

```csharp
// Reads never throw by default; check Failure. Removes and invalidations throw.
var read = await cache.GetAsync<Customer>("customer:7");
if (!read.IsCacheAvailable)
{
    Console.WriteLine($"Redis could not be read ({read.Failure}); falling back to the data source.");
}

try
{
    await cache.InvalidateAllAsync(); // this application's scope only; never FLUSHDB
}
catch (RedisCacheException exception)
{
    Console.WriteLine($"InvalidateAll could not be confirmed: {exception.Message}");
}
```

Factory exceptions are never swallowed: they reach your code unchanged. `FactoryTimeout` (30 s by default) raises
`CacheFactoryTimeoutException`.

### The circuit breaker

The circuit breaker stops a failing Redis from slowing down every request:

- **Closed** (normal): every call goes to Redis. Timeouts, connection failures and cluster-transition errors
  (`READONLY`, `LOADING`, `MOVED`, `ASK`, `CLUSTERDOWN`, `TRYAGAIN`, `MASTERDOWN`) are counted. A success resets the
  count. Server errors such as `OOM`, `WRONGTYPE` or `NOPERM` are not counted, because they say nothing about
  availability.
- **Open**, after `ConsecutiveFailureThreshold` consecutive counted failures (default **10**), or when at least
  `FailureRatioThreshold` (default **0.5**) of the calls in the last `SamplingDuration` (**30 s**) failed, once there
  were at least `MinimumThroughput` (**20**) calls, or at once when Redis refuses the password: calls do not reach
  Redis for `BreakDuration` (default **10 s**). Reads miss immediately with `CircuitOpen`, read-through goes to your
  factory, writes fail with `CircuitOpen`, removes and invalidations throw.
- **Half-open**, after the break: exactly one call probes Redis. The others stay on the open path. If the probe
  succeeds, the circuit closes and normal operation resumes. If it fails, the circuit opens for another
  `BreakDuration`.

Recovery is automatic; nothing needs to be restarted. In our tests the first successful call came 3 s after Redis
returned (break 2 s).

While the circuit is open, every miss goes to your data source. `SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded`
(default 32 per process) caps those calls; callers beyond the cap wait up to `SourceConcurrency.QueueTimeout` (2 s) and
then get `CacheSourceOverloadedException`.

```csharp
builder.Services.AddIshanovaRedisCache(options =>
{
    options.ConnectionString = "redis:6379,connectTimeout=2000,asyncTimeout=2000,syncTimeout=2000";
    options.ApplicationId = "orders-api";

    options.CircuitBreaker.ConsecutiveFailureThreshold = 5;          // default 10
    options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15); // default 10 s
    options.CircuitBreaker.FailureRatioThreshold = 0.5;              // default 0.5 (0 turns the ratio rule off)

    options.SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded = 16; // default 32
    options.SourceConcurrency.QueueTimeout = TimeSpan.FromSeconds(1);     // default 2 s

    options.InvalidationRetry.MaxRetries = 2; // default 0
    options.ThrowOnWriteFailure = false;      // default false: failed writes are reported in results, logs, metrics
    options.ThrowOnReadFailure = false;       // default false: failed reads are misses with Failure set
});
```

Until the threshold is reached, each failing call waits for the StackExchange.Redis timeout. The timeouts in the
connection string therefore matter as much as the breaker. On connections it creates, the library sets a 200 ms
timeout heartbeat, so a call ends close to the configured timeout (under 900 ms for 500 ms in the tests).

## Step 9: health checks and monitoring

```csharp
builder.Services.AddHealthChecks().AddIshanovaRedisCache(tags: new[] { "ready" });
app.MapHealthChecks("/health");
```

Or call it directly, for example at startup or from a status page:

```csharp
var health = await runtime.GetMaintenance("default").CheckHealthAsync();
Console.WriteLine($"Health:         {health.Status} ({health.Description})");
```

Results:

- `Healthy`: Redis answered the health ping.
- `Degraded`: Redis answered, but the circuit breaker has not closed yet, or the server check has not completed.
- `Unhealthy`: Redis did not answer (including while the circuit is open, which rejects the ping), or the server is
  unsupported. `Failure` gives the reason.

The health check never throws.

Logs, metrics (`cache.circuit.state`, hits, misses, failures) and traces are described in [OPERATIONS.md](OPERATIONS.md).

### Lifecycle events

Subscribe to `cache.Events` for notifications: hits and misses, refreshes, writes, removes, invalidations,
evictions, initial loads, circuit-breaker changes, connection loss and failover. They cost nothing until you subscribe.

From the ASP.NET Core sample:

```csharp
using var subscription = cache.Events.Subscribe(
    CacheEventTypes.CircuitStateChanged | CacheEventTypes.ConnectionLost | CacheEventTypes.ConnectionRestored | CacheEventTypes.RefreshFailed,
    e => LogCacheEvent(logger, e.Type, e.Key, e.Status, e.CircuitState));
```

Handlers may be asynchronous (`Subscribe(types, async (e, token) => ...)`). Each subscription has its own bounded
queue; a slow or failing handler never slows down or breaks cache operations. Events are in-process and at most
once, and `Expired` is raised only when a read finds an expired entry. Read [EVENTS.md](EVENTS.md) before you rely on
them.

## Step 10: optional features

### `IDistributedCache`

`.AddDistributedCache()` registers the cache as `IDistributedCache`, used by ASP.NET Core session state and many
libraries. It lives in the same isolated scope. Without a host, use `runtime.GetDistributedCache("default")`.

### In-process L1 cache

```csharp
options.TagValidation = TagValidationMode.Bounded; // required by the L1 cache
options.LocalCache.Enabled = true;                 // entries are served from memory for up to LocalCache.MaxAge (5 s)
```

In the benchmarks, the median read latency fell from 164 µs to 18 µs. Invalidations reach other instances through
Redis pub/sub. Read [CONSISTENCY.md](CONSISTENCY.md) for the staleness this allows.

### Semantic caching of LLM responses

Register any `Microsoft.Extensions.AI` embedding generator, then add the semantic cache. From the console sample
(host-less):

**1. Configure the permission.** `AllowSemanticSearch` (default `true`) permits similarity search; policies can
forbid it per tenant or group. With `false`, the cache matches exact prompts only and needs neither a generator nor
the search module.

```csharp
builder.UseEmbeddingGenerator(new DemoEmbeddingGenerator());
cacheBuilder.AddSemanticCache(semantic =>
{
    semantic.AllowSemanticSearch = true; // permission (1 of 2): the call must also ask for similarity matching
    semantic.Dimensions = DemoEmbeddingGenerator.Dimensions;
    semantic.MaxResults = 5;
    // Responses of the "internal" group are matched by exact prompt only: never embedded, never indexed.
    semantic.GroupPolicies["internal"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
});
```

**2. Read through.** Exact prompts only, unless the call sets `AllowSemanticMatch` (permission 2 of 2):

```csharp
var semanticCache = runtime.GetSemanticCache("default");
var request = new SemanticCacheRequest("What is the capital of France?", "demo-model");
var answer = await semanticCache.GetOrCreateAsync(request, _ => new ValueTask<string>("Paris"));
```

**3. Warm up** with prepared answers; each batch is embedded in one generator call:

```csharp
var crm = new SemanticCacheEntryOptions { Group = "crm" };
var warmup = await semanticCache.InitializeAsync(new[]
{
    new SemanticInitializationRecord<string>(new SemanticCacheRequest("customer id", "demo-model"), "CustomerId", crm),
    new SemanticInitializationRecord<string>(new SemanticCacheRequest("customer name", "demo-model"), "CustomerName", crm),
}, new SemanticInitializationOptions { Name = "crm-fields" });
```

**4. Search** for several answers and choose:

```csharp
var search = await semanticCache.SearchAsync<string>(
    new SemanticCacheRequest("customer", "demo-model"),
    new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.8, MaxResults = 5, Group = "crm" });
foreach (var match in search.Matches)
{
    Console.WriteLine($"{match.Prompt} -> {match.Value} (similarity {match.Similarity:F3}, group {match.Group})");
}
```

The console sample prints (demo embeddings; real models give other scores):

```
Semantic search: Similarity, 4 matches
                customer name -> CustomerName (similarity 0.930, group crm, Semantic)
                customer id -> CustomerId (similarity 0.927, group crm, Semantic)
                customer email -> CustomerEmailId (similarity 0.909, group crm, Semantic)
                customer phone number -> CustomerPhoneNumber (similarity 0.831, group crm, Semantic)
```

With a host, register the generator as `IEmbeddingGenerator<string, Embedding<float>>` and call
`.AddSemanticCache(...)` on the builder returned by `AddIshanovaRedisCache`. Read
[SEMANTIC-CACHING.md](SEMANTIC-CACHING.md) before you enable similarity matching.

### Custom serializer

`System.Text.Json` is the default. To use another format, implement `ICacheSerializer` and register it:

```csharp
builder.Services.AddIshanovaRedisCache(options => { /* ... */ })
                .UseSerializer(new MyMessagePackSerializer());
```

Entries written by another serializer, or for another type, are read as misses, never as wrong values. See the
extensibility section of [ARCHITECTURE.md](../ARCHITECTURE.md#17-extensibility-and-dynamic-data-support).

## Who does what

**You provide:**

- A Redis server (Redis or Valkey 7.2 or later, tested on Redis 8.12.2; Redis 8 or Redis Stack for semantic caching), its security (ACL user,
  password, TLS) and its memory policy.
- The connection string, a stable `ApplicationId`, and the expirations that suit your data.
- The data: factories for read-through (`GetOrCreateAsync`), sources for initial loads, values for `SetAsync`.
  Factories should be idempotent: in rare cases (a lock-wait timeout, a failover) the same key is loaded twice.
- The calls that keep the cache consistent with your database: `RemoveAsync` or `Invalidate*Async` **after** each
  committed change, with handling for their exceptions.
- Your decisions on failures: whether a read that could not use Redis (`Failure` set) is acceptable, and whether a
  failed invalidation should fail the request.
- For semantic caching: an embedding generator and a similarity threshold tuned for it.

**The library does:**

- Key naming, application and tenant isolation, serialization, compression and versioned envelopes.
- Stampede protection (one load per key across processes), "not found" caching, TTL jitter, early and background
  refresh, fail-safe, and source concurrency limits.
- Consistency checks depend on [retaining version fences and tombstones](CONSISTENCY.md#failover-eviction-and-persistence).
- Tags, groups and scope invalidation in O(1); cleanup of invalidated entries; LRU; the L1 cache.
- Initial loads: batching, duplicate handling, one load across instances, progress and status.
- Resilience: error classification, the circuit breaker, timeouts, retries of invalidations, failover replay,
  health checks, logs, metrics, traces and lifecycle events.

## Checklist for production

- [ ] `ApplicationId` is set and stable across deployments.
- [ ] `DefaultEntryOptions.Expiration` is chosen for your data.
- [ ] Connection-string timeouts and the circuit breaker suit your latency budget (Step 8).
- [ ] Removes and invalidations run **after** your database commits, and their exceptions are handled.
- [ ] You check `result.Failure`, or log it, where a silent fallback to the database would hide an outage.
- [ ] If the application uses only synchronous calls, it connects at startup (`CheckHealthAsync`).
- [ ] The Redis `default` user is disabled or has a password, so a wrong password is detected.
- [ ] Factories are idempotent.
- [ ] Redis has `maxmemory` and an eviction policy set ([OPERATIONS.md](OPERATIONS.md)).
- [ ] The health check is part of your readiness probe.
- [ ] You have read [KNOWN-LIMITATIONS.md](KNOWN-LIMITATIONS.md).
