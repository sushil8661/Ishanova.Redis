# Samples

Small, independently runnable applications that use the library the way an application would. Each has a README
with its configuration, how to run it and its expected output. The feature samples check their own expectations and
exit with code 0 only when every check held, so they double as executable documentation.

They reference the library project so they build from a clone. A real application references the package instead:

```shell
dotnet add package Ishanova.Redis.RedisCache
```

**Prerequisites:** the .NET 8 SDK or later, and a Redis (or Valkey) 7.2+ server. Samples 05 and 15, and the console
sample's `--semantic` part, also need the search module (Redis 8 or Redis Stack). Every sample takes the Redis
connection string as an argument (default `localhost:6379`).

## Feature samples (`samples/features`)

| # | Sample | Shows |
|---|---|---|
| 01 | [Basic caching](features/01-basic-caching/README.md) | Get, set, update, remove, exists, cache-aside vs read-through, TTL, sliding expiration, synchronous calls, custom serializer |
| 02 | [Distributed caching](features/02-distributed-caching/README.md) | Several instances sharing one cache, batches, `IDistributedCache` |
| 03 | [Hybrid L1/L2](features/03-hybrid-l1-l2/README.md) | In-process L1 in front of Redis, cross-instance L1 eviction, exact LRU |
| 04 | [Isolation](features/04-isolation/README.md) | The same key in different applications, namespaces, shared scopes and tenants; `RequireTenant`; `HashKeys`; tenant purge; logical isolation vs security |
| 05 | [Semantic caching](features/05-semantic-caching/README.md) | Exact and similarity lookups (double opt-in), multi-result search, groups, tenants, policies, batches |
| 06 | [Stampede protection](features/06-stampede-protection/README.md) | 200 concurrent requests on two instances, one database query |
| 07 | [Avalanche protection](features/07-avalanche-protection/README.md) | TTL jitter, stale-while-revalidate, early refresh, source concurrency limits |
| 08 | [Penetration protection](features/08-penetration-protection/README.md) | Cached "not found" answers, random-ID floods |
| 09 | [Consistency](features/09-consistency/README.md) | Source versions, conditional writes, atomic updates, tag snapshots |
| 10 | [Invalidation](features/10-invalidation/README.md) | Tags, groups, group lifetime, soft and hard, tenant and scope, remote events |
| 11 | [Resilience](features/11-resilience/README.md) | Behaviour of every call when Redis fails, circuit breaker, fail-safe, factory timeouts, recovery |
| 12 | [Bulk initialization](features/12-bulk-initialization/README.md) | Initial load of any size, every source type, one loader across instances, scheduled refresh |
| 13 | [Write notifications](features/13-write-notifications/README.md) | Cross-instance `Added`/`Updated` events and their guarantees |
| 14 | [Manufacturing M2M](features/14-manufacturing-m2m/README.md) | Two stations exchanging nutrunner results, with catch-up for lost notifications |
| 15 | [Enterprise catalog](features/15-enterprise-catalog/README.md) | A product catalog API in three processes combining all of the above |

```shell
dotnet run --project samples/features/01-basic-caching -- localhost:6379
```

The feature samples share three helper files (`features/Shared`): console output with checked expectations, a
simulated product database, and an offline stand-in embedding generator. They are compiled into each sample, so every
sample stays independent.

## Integration samples

| Sample | Shows |
|---|---|
| [ASP.NET Core Web API](Ishanova.Redis.RedisCache.Samples.WebApi/README.md) | `appsettings.json` binding, dependency injection, keyed named caches, `IDistributedCache`, health checks, warm-up hosted service |
| [Host-less console](Ishanova.Redis.RedisCache.Samples.Console/README.md) | `IshanovaRedisCache.Create` without a host; the same code on .NET 8 and .NET Framework 4.8.1 |

## Who does what

| The application | The library |
|---|---|
| Provides Redis and the connection string, and an `ApplicationId` (or a shared scope) | Key scoping, tenants, serialization, compression |
| Chooses keys, expirations, tags and groups (known before a load) | L1/L2, single flight, distributed leases, stampede, avalanche and penetration protection |
| Writes the factories that query its data source | Versions, conditional and atomic writes, tag and group invalidation |
| Commits to the database first, then updates or invalidates the cache | Circuit breaker, fail-safe, failure results, health checks, events, metrics |
| For semantic caching: provides the embedding generator | Embedding, vector index and search, with scope, tenant and group boundaries |

## Capability coverage

Every public capability is shown in at least one sample. Options that need no code beyond setting them (operational
tuning such as `MaxPayloadBytes`, `CompressionThresholdBytes`, `Reclaim`, `Maintenance`, `FailoverRecovery`,
`InvalidationRetry`, `LockWaitTimeout`, `SchemaVersion`) are described in [CONFIGURATION.md](../docs/CONFIGURATION.md).

| Capability | Samples |
|---|---|
| `IshanovaRedisCache.Create` (host-less) | 01–14, console |
| `AddIshanovaRedisCache` (dependency injection, `IConfiguration`), keyed named caches | Web API, 15 |
| Named caches (`GetCache`) | 04, Web API |
| `IDistributedCache` (`AddDistributedCache`, `GetDistributedCache`) | 02, Web API |
| Health checks (`AddIshanovaRedisCache` on `IHealthChecksBuilder`, `CheckHealthAsync`) | 11, 15, Web API, console |
| `PurgeScopeAsync` | 04 |
| `UseSerializer` (`ICacheSerializer`) | 01 |
| `UseEmbeddingGenerator`, `AddSemanticCache` | 05, 15, console |
| `Get`/`GetAsync`, `Set`/`SetAsync`, `Exists`/`ExistsAsync`, `Remove`/`RemoveAsync`, `Update`/`UpdateAsync` | 01, 09 |
| `GetOrCreateAsync` (plain and `CacheFactoryResult`, `NotFound`, `WithSourceVersion`) | 01, 02, 06, 08, 15 |
| `GetManyAsync`, `SetManyAsync`, `RemoveManyAsync`, `GetOrCreateManyAsync` | 02, 06 |
| `RefreshAsync`, `ScheduleRefresh` | 07, 12 |
| `GetTimeToLive(Async)`, `SetTimeToLive(Async)`, `Touch(Async)`, `SlidingExpiration` | 01 |
| `InitializeAsync` (every `CacheInitializationSource`), progress, duplicates, `Force` | 12, 10 |
| Tags, `InvalidateTagAsync`, `InvalidateTagsAsync`, soft mode | 10, 15 |
| Groups, `GroupExpiration`, `GetGroupMembersAsync`, `GetGroupTimeToLiveAsync`, `InvalidateGroupAsync` | 10, 12, 15 |
| `InvalidateAllAsync` (scope, tenant) | 04, 10 |
| `CaptureTagVersionsAsync`, `TagSnapshot` | 09 |
| `SourceVersion`, `WriteCondition` | 09, 13, 14, 15 |
| `ForTenant`, `RequireTenant`, `Scope` | 04, 10, 14, 15 |
| `Sharing`, `SharedScopeName`, `Namespace`, `HashKeys` | 04, 14 |
| `LocalCache`, `TagValidation`, `BoundedStaleness` | 03, 15 |
| `ExactLru`, `Evicted` events | 03 |
| `JitterRatio`, `FreshFor`, `EnableEarlyRefresh` | 07 |
| `NotFoundExpiration` | 08, 15 |
| `UseDistributedLock` | 06 |
| `SourceConcurrency` | 07, 08, 15 |
| `CircuitBreaker`, `FactoryTimeout`, `EnableFailSafe`, `FailSafeRetention` | 11, 15 |
| Lifecycle events (`Events.Subscribe`) | 03, 10, 11, 12, 13, console |
| `Events.EnableRemoteNotifications` | 10 |
| `Events.EnableWriteNotifications` | 13, 14, 15 |
| `Bulk` | 12 |
| Semantic: `GetOrCreateAsync`, `GetAsync`, `SetAsync`, `SearchAsync`, `InitializeAsync`, `GetManyAsync`, `SetManyAsync`, `RemoveAsync`, `ExistsAsync`, TTL, invalidation, `ForTenant`, policies | 05, 15, console |
| Exceptions: `CacheUnavailableException`, `CacheFactoryTimeoutException`, `CacheSourceOverloadedException` (queue timeout) | 11, 08 |

## Verified runs

On 2026-12-17 every sample was built (0 warnings, 0 errors) and run against Redis 8.12.2; logs are in
`tests/results/2026-12-17-samples/`.

| Sample | Result |
|---|---|
| 01–13, 15 | exit code 0, every check passed (13, 8, 6, 13, 20, 4, 6, 5, 6, 10, 13, 15, 6 and 16 checks) |
| 12 with `--records=200000` | 200 000 records in 6.6 s (about 30 000 records/s), managed memory +17.7 MB |
| 14 | 6 of 6 job attempts processed |
| Console, .NET 8 and .NET Framework 4.8.1 | exit code 0, identical output (4 semantic matches) |
| Web API | 13 of 13 requests answered as listed in its README (two 404s for product 99, one data-source call) |
