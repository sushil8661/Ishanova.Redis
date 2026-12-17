# 15 Combined enterprise application caching

A product catalog Web API (ASP.NET Core) run as **three independent processes** that share one Redis and one
simulated database (a JSON file with a cross-process lock and 80 ms query latency). It combines what samples 01–13
show one at a time:

| Feature | Where |
|---|---|
| L1 (in-process) + L2 (Redis), read-through | `GET /products/{id}` |
| Cache-aside | `GET /products/{id}/cache-aside` |
| Distributed stampede protection | 60 concurrent requests on 3 processes, 1 query |
| Multi-tenant data (each tenant has its own price list) | `?tenant=contoso` / `?tenant=fabrikam` |
| Version-aware price updates, delayed messages refused | `PUT /products/{id}/price/{price}`, `POST /products/{id}/change-message` |
| Cross-instance write notifications | `GET /notifications` |
| Group (category) and tag (brand) invalidation | `POST /categories/{c}/invalidate`, `POST /brands/{b}/invalidate`, `GET /categories/{c}/cached` |
| Negative caching | `GET /products/9999` |
| Semantic caching of similar searches | `GET /ask?q=...` |
| Stale-while-revalidate, fail-safe, database outage | `POST /admin/database/down` / `up` |
| Health checks | `GET /health` |

## Who does what

The application (`CatalogService.cs`) chooses keys, entry options, tags and groups; writes the factories that query
the database; and updates or invalidates the cache **after** each database commit. The library does the rest: L1/L2,
single flight and leases, versions, tags, groups, tenants, notifications, circuit breaker and fail-safe.

One rule the sample shows: **tags and the group must be known before a load starts.** The cache captures their
versions first, so an invalidation that happens during the load is never lost (docs/CONSISTENCY.md, G-T4). A factory
cannot add them afterwards (`ArgumentException`). The catalog therefore loads a small product index (id to brand and
category) at startup.

## Configuration (CatalogApi.cs)

```csharp
builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(generator);
builder.Services.AddIshanovaRedisCache(options =>
{
    options.ConnectionString = redis;
    options.ApplicationId = applicationId;                // the same in all three processes
    options.TagValidation = TagValidationMode.Bounded;    // required by L1
    options.BoundedStaleness = TimeSpan.FromSeconds(1);
    options.LocalCache.Enabled = true;
    options.Events.EnableWriteNotifications = true;
    options.SourceConcurrency.MaxConcurrentFactoryCalls = 16;
})
.AddSemanticCache(semantic => { semantic.Dimensions = 256; semantic.MinSimilarity = 0.80; });
builder.Services.AddHealthChecks().AddIshanovaRedisCache();
```

## Run the automated demo

```shell
dotnet run --project samples/features/15-enterprise-catalog -- demo localhost:6379
```

It starts the three API processes on ports 5101–5103 (`--base-port=N` to change), sends the requests, checks every
answer, and stops them. Redis 8 (or Redis Stack) is needed for the semantic search.

## Expected output (abridged)

```text
-- L1/L2: memory, then Redis, then the database
   api-1: Factory, then LocalCache; api-2: RedisCache
-- Stampede: 60 concurrent requests for one product on three processes
   [ok]   1 database query for 60 requests on 3 processes
-- Tenants: the same key, separate data
   product 5: contoso pays 25.00, fabrikam pays 20.00
-- Version-aware price update and cross-instance notifications
   PUT on api-2: contoso Written (version 2), fabrikam Written (version 2)
   a delayed change message with version 1 -> SupersededByNewerVersion
   api-1 notifications: ... | Updated contoso/product:1 version e6344805d3901376:0000000000000002 | ...
-- Group and tag invalidation
   cached shoes: product:12, product:4, product:8
-- Negative caching
   product 9999 on api-1: 404 {"product":null,"status":"NotFound","source":"Factory",...}; on api-2: 404 {...,"source":"RedisCache",...}
-- Semantic cache for similar searches
   'show me red shoes' -> Factory [20,40,60,80,100]; 'red shoes, show me' on api-3 -> Semantic (similarity 0.99999...)
-- Stale-while-revalidate and database failure
   database down, cached product: StaleHit in 1 ms
   [ok]   a product that was never cached reports the outage (503), it is not invented
All 16 checks passed.
```

## Run the processes yourself

Use the same `--app` and `--db` in three terminals (the first process creates the database file):

```shell
dotnet run --project samples/features/15-enterprise-catalog -- serve --port=5101 --app=catalog --db=catalog.json localhost:6379
dotnet run --project samples/features/15-enterprise-catalog -- serve --port=5102 --app=catalog --db=catalog.json localhost:6379
dotnet run --project samples/features/15-enterprise-catalog -- serve --port=5103 --app=catalog --db=catalog.json localhost:6379
```

Example requests:

```shell
curl http://127.0.0.1:5101/products/1                       # Factory, then LocalCache on repeat
curl http://127.0.0.1:5102/products/1?tenant=fabrikam       # the fabrikam price list
curl -X PUT http://127.0.0.1:5102/products/1/price/99       # database first, then the cache of every tenant
curl http://127.0.0.1:5101/notifications                    # Updated contoso/product:1 ... (from api-5102)
curl -X POST "http://127.0.0.1:5103/products/1/change-message?tenant=contoso&price=5&version=1"   # SupersededByNewerVersion
curl -X POST http://127.0.0.1:5101/categories/shoes/invalidate
curl "http://127.0.0.1:5103/ask?q=show%20me%20red%20shoes"
curl -X POST http://127.0.0.1:5101/admin/database/down       # cached products still served; others 503
curl http://127.0.0.1:5101/stats
```
