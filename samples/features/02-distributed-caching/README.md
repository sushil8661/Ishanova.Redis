# 02 Distributed caching

Three instances of one application (same `ApplicationId`, each with its own Redis connection, as three web servers
behind a load balancer) share one cache: a value loaded by one instance is read by the others, a change or removal by
one is seen by all. Also: batches (`SetManyAsync`, `GetManyAsync`, `GetOrCreateManyAsync`, `RemoveManyAsync`) and
`IDistributedCache` for existing code.

## Configuration

Every instance uses the same settings; nothing else is needed for sharing within one application:

```csharp
options.ConnectionString = "redis.internal:6379";
options.ApplicationId = "catalog-api";   // the same on every instance
```

Sharing between *different* applications is an explicit opt-in (`Sharing = CacheSharing.Shared`), see sample 04.

## Run

```shell
dotnet run --project samples/features/02-distributed-caching -- localhost:6379
```

The three instances run in one process for convenience; samples 13, 14 and 15 run separate processes.

## Expected output (abridged)

```text
-- One load, shared by every instance
   A: Factory, B: RedisCache, C: RedisCache
   [ok]   1 database query for three instances
-- Batches: one round trip, one database query for all missing keys
   4 from Redis, 6 loaded
   [ok]   GetOrCreateManyAsync loads the 6 missing keys in one query
All 8 checks passed.
```
