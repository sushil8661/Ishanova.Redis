# Ishanova.Redis.RedisCache

**Complete Redis cache management for .NET in one NuGet package.** It handles stampedes, stale data, invalidation,
multi-tenant isolation, outages and semantic (LLM response) caching. Your code supplies only what is specific to
your application: how to load data, when it changes, and which cache scope it belongs to.

> **Status:** 1.0.0, implemented and tested, not yet released on NuGet. Verified on .NET 10, .NET 8 and .NET
> Framework 4.8.1 against Redis 8 (standalone, Sentinel and Cluster). See [compatibility](docs/COMPATIBILITY.md) and
> [known limitations](docs/KNOWN-LIMITATIONS.md).

## The problems it solves

A plain `GET`/`SET` cache is easy to write. Making it correct under load and failure is not:

| Problem | What goes wrong with a naive cache | What this library does |
|---|---|---|
| **Cache stampede** | A popular key expires and hundreds of requests hit the database at once | One load per key across all processes; everyone else waits for its result |
| **Cache penetration** | Requests for records that do not exist always reach the database | "Not found" answers are cached briefly |
| **Cache avalanche** | Many keys written together expire together | Expirations are randomized (jitter) |
| **Stale data after updates** | A slow load finishes after an update and caches old data | Version checks reject stale loads while Redis retains the relevant entry, tombstone or version fence |
| **Invalidating groups of entries** | Finding every key for a customer or product requires scans or fragile key lists | Tags, groups and scope-wide invalidation in O(1), whatever the number of entries |
| **Redis outages** | Every request waits for timeouts, or errors are swallowed and stale data is served | A circuit breaker, a fallback to your data source with a concurrency limit, and failures that are always reported |
| **Shared Redis servers** | Applications and tenants overwrite or flush each other's keys | Every application and tenant has its own scope. The library never sends `FLUSHDB`, `FLUSHALL` or `KEYS`. |
| **Repeated LLM calls** | The same or similar prompts are paid for again and again | Semantic caching by exact prompt or by similarity, isolated per tenant, model and parameters |

## Features

- **Caching patterns:** get/set/update/remove/exists, read-through `GetOrCreateAsync`, batches, synchronous API
  (real synchronous code, no sync-over-async), `IDistributedCache` adapter, any .NET type (raw `byte[]`/`string`, JSON by default, or your own serializer).
- **Initial load (warm-up):** load collections, dictionaries, JSON files and streams, paged queries or your own
  callback. Batched and streamed (1 million records in 14 s on a laptop), once across all instances, with your own
  groups preserved, duplicate handling, progress, status and cancellation.
- **Lifecycle events:** 18 strongly typed notifications (hits, misses, refreshes, writes, removes, invalidations,
  evictions, initial loads, circuit breaker, connection and failover), asynchronous handlers, bounded queues, no cost
  when unused.
- **Freshness:** absolute and sliding expiration, stale-while-revalidate, probabilistic early refresh, scheduled
  refresh, fail-safe (serve the last value when the source fails), negative caching, TTL jitter.
- **Invalidation:** remove, hard and soft tag invalidation, group contexts (with member listing and fixed lifetimes),
  scope and tenant invalidation, tag snapshots
  for values loaded elsewhere, conditional and source-versioned writes, TTL management.
- **Isolation:** per application by default; opt-in sharing between applications; tenants; several named caches;
  dedicated servers; optional hashing of keys.
- **Resilience:** circuit breaker (consecutive and failure-ratio rules), classified failures (timeouts, outages,
  authentication, permissions), source concurrency limits, explicit failure results, retries for invalidations,
  automatic replay of invalidations after a failover.
- **Performance options:** optional in-process L1 cache, Bounded tag validation, a lightweight one-round-trip path,
  compression of large values.
- **Configuration:** code or `appsettings.json`; circuit-breaker, retry, bulk and event settings change at runtime on
  configuration reload.
- **Operations:** health checks, metrics, traces and structured logs (never containing keys or values), active cleanup
  of invalidated entries, scoped purge, optional exact LRU.
- **Semantic caching** of LLM responses through any `Microsoft.Extensions.AI` embedding generator, with Redis 8 or
  Redis Stack: similarity search only under double opt-in (configuration and call), per-tenant and per-group policies,
  multi-result search with prompt, value and similarity score, searches that never cross application, namespace, tenant
  or group, warm-up, batches, groups, TTL management, cached "no answer" results and soft invalidation. Exact-only
  semantic caching needs no embedding generator and no search module.
- **Every .NET:** one package for .NET Framework 4.6.2+ and .NET Core 3.1/.NET 5+ (`netstandard2.0`, `net462`,
  `net8.0`), with or without the Generic Host.

## Installation

```shell
dotnet add package Ishanova.Redis.RedisCache
```

You need Redis or Valkey 7.2 or later. Semantic similarity search also needs the search module (Redis 8 or Redis Stack).

On .NET Framework, use C# 9 or later (`<LangVersion>9.0</LangVersion>`; classic projects default to C# 7.3), because
the option types use init-only setters. Projects that still use `packages.config` also need
`<AutoGenerateBindingRedirects>true</AutoGenerateBindingRedirects>` and one `System.ValueTuple` redirect
([implementation guide, Step 1](docs/IMPLEMENTATION-GUIDE.md#step-1-install-and-prepare-redis)).

## Quick start

### ASP.NET Core and other Generic Host applications

```csharp
using Ishanova.Redis.RedisCache;

builder.Services.AddIshanovaRedisCache(options =>
{
    options.ConnectionString = "localhost:6379";
    options.ApplicationId = "orders-api"; // isolates this application's keys
});
```

Inject `IRedisCache` and use it:

```csharp
public sealed class ProductService(IRedisCache cache, ProductRepository repository)
{
    public async Task<Product?> GetProductAsync(int id, CancellationToken cancellationToken)
    {
        var result = await cache.GetOrCreateAsync(
            "product:" + id,
            token => new ValueTask<Product?>(repository.FindAsync(id, token)), // called only on a miss
            new CacheEntryOptions
            {
                Expiration = TimeSpan.FromMinutes(10),
                FreshFor = TimeSpan.FromMinutes(1), // after that: serve stale, refresh in the background
                Tags = new[] { "products" },
            },
            cancellationToken);

        return result.Value;
    }

    public async Task UpdateProductAsync(Product product, CancellationToken cancellationToken)
    {
        await repository.SaveAsync(product, cancellationToken);          // change the database first
        await cache.RemoveAsync("product:" + product.Id, cancellationToken); // throws if it cannot be confirmed
        await cache.InvalidateTagAsync("products", cancellationToken);   // O(1), however many entries are tagged
    }
}
```

That `GetOrCreateAsync` call gives you stampede protection across instances, a cached "not found" when the repository
returns `null`, randomized expiration, stale-while-revalidate, and version-checked writes.
Redis eviction can remove the tombstone that protects a deleted key. An earlier load that saw a miss can then
restore stale data. Use `noeviction` with sufficient memory when you rely on this protection.

### Warm the cache at startup (optional)

```csharp
var result = await cache.InitializeAsync(
    CacheInitializationSource.FromItems(products, p => "product:" + p.Id, p => new CacheEntryOptions { Group = p.Brand }),
    new CacheInitializationOptions { Name = "products" }); // runs once across all instances; the others report Skipped
```

### Applications without the Generic Host

Classic ASP.NET, WCF, Windows services, WinForms, WPF and console applications use the host-less runtime. It runs the
same background services inside your process:

```csharp
// At startup (Application_Start, Main, OnStart)
var runtime = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = "localhost:6379";
    options.ApplicationId = "billing-web"; // required without a host
}));
IRedisCache cache = runtime.DefaultCache;

// At shutdown (Application_End, OnStop)
runtime.Dispose();
```

### When Redis fails

Reads never throw by default: they return a miss with `result.Failure` set, and `GetOrCreateAsync` returns your data
source's value. Removes and invalidations **throw** when Redis cannot confirm them, so a lost invalidation is never
silent. After repeated or frequent failures, or a refused password, the circuit breaker stops calling Redis for a
while, and recovers by itself. See
[error handling](docs/ERROR-HANDLING.md).

## Next step: the implementation guide

**[docs/IMPLEMENTATION-GUIDE.md](docs/IMPLEMENTATION-GUIDE.md)** takes you through installation, configuration from
`appsettings.json`, reading and writing, read-through caching, initial loads, invalidation, tenants, named and shared
caches, failure handling, the circuit breaker, health checks, lifecycle events, the L1 cache, semantic caching, who is
responsible for what, and a production checklist. It has working C#
examples, taken from the [sample applications](samples/README.md).

**[samples/README.md](samples/README.md)** has one small runnable sample per feature (basic, distributed and L1/L2
caching, isolation, semantic caching, stampede, avalanche and penetration protection, consistency, invalidation,
resilience, bulk loading, write notifications), a machine-to-machine example and a three-process product catalog API
that combines them. Each sample checks its own expected output.

## Documentation

| Topic | Document |
|---|---|
| Step-by-step setup with working examples | [Implementation guide](docs/IMPLEMENTATION-GUIDE.md) |
| One runnable sample per feature | [Samples](samples/README.md) |
| Every option, its default and why | [Configuration](docs/CONFIGURATION.md) |
| Every public type and member | [API reference](docs/api/index.md) |
| What each operation does when something fails | [Error handling](docs/ERROR-HANDLING.md) |
| Lifecycle events and their delivery guarantees | [Events](docs/EVENTS.md) |
| What the cache guarantees under concurrency | [Consistency](docs/CONSISTENCY.md) |
| Round trips and complexity of each operation | [Performance](docs/PERFORMANCE.md) |
| Redis settings, ACLs, memory, monitoring | [Operations](docs/OPERATIONS.md) |
| LLM response caching | [Semantic caching](docs/SEMANTIC-CACHING.md) |
| Verified servers and frameworks | [Compatibility](docs/COMPATIBILITY.md) |
| Measured results | [Benchmarks](docs/BENCHMARKS.md) |
| What is not done or not verified yet | [Known limitations](docs/KNOWN-LIMITATIONS.md) |
| How it works inside | [Architecture](ARCHITECTURE.md) |
| Building, testing and contributing | [Contributing](CONTRIBUTING.md), [Security policy](SECURITY.md), [Changelog](CHANGELOG.md) |

## Support & Appreciation

Ishanova.Redis is completely free and open source under the MIT License, including for commercial use.

If you find this library useful, a GitHub star ⭐ is all I ask for.

And if you're impressed by the engineering behind it, I'm always open to exciting professional opportunities. 😉

## License

MIT. Copyright (c) Ishanova Labs. See [LICENSE](LICENSE).

A credit in your application's documentation or about page is appreciated but not required, for example:
"Caching by Ishanova.Redis.RedisCache (Ishanova Labs)".
