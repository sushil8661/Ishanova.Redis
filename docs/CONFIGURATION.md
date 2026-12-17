# Configuration

Each named cache has its own `RedisCacheOptions`. All options are validated at startup. Every failure is reported at
once, with the cache name. The defaults are initial engineering choices, not performance claims.

## Connection and scope

| Option | Default | Notes |
|---|---|---|
| `ConnectionString` / `ConfigurationOptions` / `ConnectionFactory` | one required | A connection created from `ConnectionString` or `ConfigurationOptions` is owned and disposed by the library (`AbortOnConnectFail` is forced to `false`). A `ConnectionFactory` connection is never disposed by the library. |
| `Sharing` | `Isolated` | `Isolated`: the cache belongs to one application (`ApplicationId`). `Shared`: several applications use the same cache, named by `SharedScopeName`. Sharing is an explicit opt-in. |
| `ApplicationId` | host application name | `[A-Za-z0-9_-]{1,64}`. **Isolated mode:** required; without a Generic Host it must be set (startup fails otherwise). Must stay stable across deployments and differ between applications; setting it explicitly in production is recommended. **Shared mode:** must be left unset (startup fails otherwise), because a shared cache is identified by `SharedScopeName` and `Namespace` only. |
| `Namespace` | `"default"` | `[A-Za-z0-9_-]{1,64}`. Separates caches in both modes: within one application (Isolated), or within one shared name (Shared). Every participant of a shared cache must use the same `Namespace`. |
| `SharedScopeName` | — | Required for `Shared`, rejected for `Isolated`. Every participant must use the same name, `Namespace`, `SchemaVersion` and serializer. |
| `RequireTenant` | `false` | When `true`, calls on the root view throw `InvalidOperationException`; use `ForTenant(id)`. |
| `KeyPrefix` | `"isc"` | Short prefix shared by all keys the library writes. |
| `SchemaVersion` | `1` | Increase when cached types change incompatibly; old and new deployments then use separate keys. |
| `ScopeEpochShards` | `16` | Shards of the scope and tenant epoch used by `InvalidateAllAsync`. More shards spread read load across Cluster slots; `InvalidateAllAsync` sends one command per shard. |
| `EnableScopeInvalidation` | `true` | Enables `InvalidateAllAsync` for the scope and each tenant. A root entry uses one epoch and a tenant entry uses two. Strict async entry reads pipeline epoch reads, while synchronous reads and captures check each epoch separately. Set `false` for the lightweight path: untagged, ungrouped `Get` and `Set` then cost one round trip each, and `InvalidateAllAsync` throws `InvalidOperationException`. Changing it makes existing entries read as misses once, never as stale data. |
| `HashKeys` | `false` | When `true`, every key, tag and tenant ID is stored as a SHA-256 hash instead of readable text, so they never appear in Redis key names (privacy, compliance). Costs one hash per call; existing entries read as misses after changing it. |

Two caches in one process that resolve to the same scope on the same connection fail at startup, unless both are
`Shared` under the same name and namespace. This prevents two "private" caches from accidentally sharing keys.

| Mode | Identified by (key scope segment) | Who sees the data |
|---|---|---|
| Isolated | `ApplicationId` + `Namespace` (`a<len>-<ApplicationId>-<Namespace>`) | Only that application. |
| Shared | `SharedScopeName` + `Namespace` (`s<len>-<SharedScopeName>-<Namespace>`) | Every application configured with the same name and namespace. |

Tenants (`ForTenant(id)`) subdivide either mode; a tenant never sees another tenant's data. The scope segment also
names the semantic search index, so semantic searches never leave their scope.

## Entries (`DefaultEntryOptions`, overridable per call)

| Option | Default | Notes |
|---|---|---|
| `Expiration` | 10 min | Logical TTL (after jitter). Must not exceed `MaxEntryLifetime`. Retained entries or version fences protect against older loads for a consistency window (42 s by default) unless the version state is lost early, for example through eviction. |
| `FreshFor` | — | When set, entries older than this are served stale while one background refresh runs. `0 < FreshFor < Expiration`. |
| `SlidingExpiration` | — | Mutually exclusive with `FreshFor`; must not exceed `Expiration`, which also caps the total lifetime. |
| `NotFoundExpiration` | 30 s | TTL of cached "not found" answers. |
| `Tags` | — | At most `MaxTagsPerEntry`, each at most `MaxTagLength` characters. |
| `UseDistributedLock` | `true` | On a miss, one process per key loads while the others wait for its result (see `LockWaitTimeout`). Applies to `GetOrCreateManyAsync` too. |
| `EnableEarlyRefresh` | `false` | Probabilistic early refresh (XFetch) before the fresh period ends. |
| `EnableFailSafe` | `true` | Serves the last committed value when a reload fails or times out. Effective only with `FreshFor` or `FailSafeRetention`. |
| `FailSafeRetention` | 0 (off) | Keeps a value this long after it expires, served **only** by fail-safe when a reload fails. ≥ 0; `Expiration + FailSafeRetention ≤ MaxEntryLifetime`; not with `SlidingExpiration`. Costs memory for every entry. |
| `Group` | — | Group context of the entry (one per key per scope and tenant). Invalidate it with `InvalidateGroupAsync`. Non-empty, at most `MaxTagLength` characters. Independent of tags. |
| `GroupExpiration` | — (renewed by use, lives until invalidated) | Fixed lifetime of a group context, set when the context is created and never extended. Entries in it become invalid when it expires: an entry's logical lifetime is capped at the group's remaining lifetime, its fail-safe retention fits in what is left, and `SetTimeToLive`, `Touch` and sliding expiration never extend it beyond the group. `0 < GroupExpiration ≤ MaxEntryLifetime`. |
| `SourceVersion` | — | `SetAsync` only; a functional `Update`/`UpdateAsync` rejects it with `ArgumentException`. Version of the data from your source (row version, modification counter). A write with a lower version than the stored entry is rejected (`SupersededByNewerVersion`). Factories set it with `CacheFactoryResult.WithSourceVersion`. |
| `WriteCondition` | `Always` | `SetAsync` only. `IfNotExists` writes only when no live entry exists; `IfExists` only when one does. Unmet → `CacheWriteStatus.ConditionNotMet`. |
| `FactoryTimeout` | 30 s | A per-call value may not exceed the cache default, because the default sizes remove tombstones (G-E4). |

## Limits

| Option | Default | Notes |
|---|---|---|
| `MaxEntryLifetime` | 24 h | Upper bound for every TTL; sizes version-key TTLs and cleanup buckets. |
| `JitterRatio` | 0.10 | TTLs are shortened by up to this fraction, never extended. Sliding entries are not jittered. |
| `MaxPayloadBytes` | 1 MiB | Larger values are not cached (`CacheWriteFailureReason.PayloadTooLarge`). |
| `CompressionThresholdBytes` | 4 KiB | Payloads at least this large are compressed. |
| `MaxTagsPerEntry` / `MaxTagLength` | 16 / 128 | `MaxTagsPerEntry` 0–255 (the entry header stores the count in one byte); `MaxTagLength` ≥ 1. |

## Validation of invalidations

| Option | Default | Notes |
|---|---|---|
| `TagValidation` | `Strict` | Strict reads current versions from Redis on every read. Bounded trusts a local copy for up to `BoundedStaleness`. |
| `BoundedStaleness` | 1 s | Bounded mode only. |

## Coordination and resilience

| Option | Default | Notes |
|---|---|---|
| `LockWaitTimeout` | unset = `FactoryTimeout + SourceConcurrency.QueueTimeout + LeaseSafetyMargin` (37 s) | How long a caller waits for another process that is loading the same key. Waiting ends early when that process publishes its value, or gives up its lease (then one waiter takes over). After this, the caller loads by itself (still safe, may call the source twice). Set a shorter value to bound latency; must be > 0. |
| `LeaseSafetyMargin` | 5 s | Lease TTL = `FactoryTimeout + SourceConcurrency.QueueTimeout + LeaseSafetyMargin`. Also part of the consistency window. |
| `MaxConcurrentBackgroundRefreshes` | 32 | Per process. When full, refreshes are skipped and stale values keep being served. |
| `RefreshFailureBackoff` | 5 s | After a failed background refresh, the key is not refreshed again for this long. |
| `EarlyRefreshBeta` | 1.0 | XFetch parameter; higher refreshes earlier. |
| `ThrowOnWriteFailure` | `false` | When `true`, failed cache writes throw `CacheWriteException`. They are always reported in results, logs and metrics. |
| `ThrowOnReadFailure` | `false` | When `true`, reads that cannot reach Redis throw `CacheUnavailableException` instead of reporting a miss with `Failure` set. |
| `IncludeCommandDetailsInExceptions` | `false` | Lets StackExchange.Redis include command and key details in its exception messages. Off so keys stay out of logs. Applies only to connections the library creates. |
| `InvalidationRetry.MaxRetries` / `BaseDelay` | 0 / 100 ms | Retries removes and invalidations after transient failures, doubling the delay with ±20% jitter. 0–10. Reads and writes are never retried. |
| `CircuitBreaker.ConsecutiveFailureThreshold` / `BreakDuration` | 10 / 10 s | Opens after this many consecutive failures; stays open this long. While open, reads are misses and loads go to the source. ≥ 1 / > 0. |
| `CircuitBreaker.FailureRatioThreshold` / `MinimumThroughput` / `SamplingDuration` | 0.5 / 20 / 30 s | Also opens when at least this share of the calls in the sampling window failed (needs at least `MinimumThroughput` calls). 0–1 (0 disables) / ≥ 1 / > 0. See [ERROR-HANDLING.md](ERROR-HANDLING.md#the-circuit-breaker). |
| `SourceConcurrency.MaxConcurrentFactoryCalls` | unlimited | Per process cap on concurrent factory calls while Redis is healthy. Set it to protect a fragile data source. |
| `SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded` | 32 | Per process cap while the circuit is open. |
| `SourceConcurrency.QueueTimeout` | 2 s | Waiting longer throws `CacheSourceOverloadedException`. |
| `FailoverRecovery.Enabled` / `ReplayWindow` / `JournalCapacity` | `true` / 60 s / 10 000 | Replays this process's recent removes and invalidations after reconnects. |

## Cleanup, L1, LRU and maintenance

| Option | Default | Notes |
|---|---|---|
| `Reclaim.Enabled` | `true` | Deletes invalidated tagged entries in the background instead of waiting for TTL. |
| `Reclaim.PollInterval` / `BatchSize` / `ClaimIdleTimeout` | 5 s / 100 / 2 min | |
| `Reclaim.BucketCount` / `StreamMaxLength` | 64 / 10 000 | |
| `LocalCache.Enabled` | `false` | In-process L1. Requires `TagValidation = Bounded`. |
| `LocalCache.MaxAge` / `SizeLimitBytes` | 5 s / 64 MiB | |
| `ExactLru.Enabled` | `false` | Exact LRU within partitions. Adds one script execution per read hit. |
| `ExactLru.Capacity` / `Partitions` | required / 16 | |
| `Maintenance.PurgeScanCount` / `PurgeMaxKeysPerSecond` | 1000 / 5000 | Bounds the load of `PurgeScopeAsync`. |

## Bulk operations and initial load

| Option | Default | Notes |
|---|---|---|
| `Bulk.MaxBatchSize` | 1 000 | Keys per Redis batch in `GetManyAsync`, `SetManyAsync`, `GetOrCreateManyAsync` and `InitializeAsync`; larger calls are split. 1–100 000. `RemoveManyAsync` is not split. |
| `Bulk.MaxConcurrency` | 4 | Batches in flight at once for one call. 1–64. |
| `Initialization.LeaseDuration` | 30 s | Lease that lets one process at a time run a named initial load; renewed every third of it while the load runs. If a renewal finds another owner, or three renewals in a row fail, the load stops dispatching batches (batches already sent finish), returns `Failed` and writes no completion marker. The marker also records the versions captured before the first record: an invalidation during the load leaves it not current, so the next call reloads. 1 s–1 h. |
| `Initialization.WaitTimeout` | 10 min | How long another process waits for the running load before giving up (`Failed`). > 0. |

## Lifecycle events

| Option | Default | Notes |
|---|---|---|
| `Events.QueueCapacity` | 1 024 | Events buffered per subscription; when full, the newest event is dropped and counted (`DroppedEventCount`). 16–1 000 000. |
| `Events.EnableRemoteNotifications` | `false` | Also raise `Removed` and `Invalidated` for removes and invalidations made by other processes (origin `Remote`), from the library's Redis pub/sub channel. At most once. Read at startup. |
| `Events.EnableWriteNotifications` | `false` | Distributed write notifications: every successful write (`Set`, `Update`, loads, refreshes, `SetMany`, initial load) publishes one message on the same channel, and other processes with this option raise `Added` or `Updated` (origin `Remote`) with `Version`. [Hashed identifiers](EVENTS.md#distributed-write-notifications) yield a null key and tenant, including when hashing is automatic. Not for cached "not found" answers or failed, refused or superseded writes. Best effort, at most once: a hint to read the key, never the data itself. Set it on writers and listeners. Read at startup. |

Events cost nothing until you subscribe. See [EVENTS.md](EVENTS.md).

## Semantic caching (`AddSemanticCache`)

| Option | Default | Notes |
|---|---|---|
| `AllowSemanticSearch` | `true` | Permission for similarity search in this cache. `false`: exact prompt matching only; nothing is embedded, no vector is stored, no search index is created, and neither an embedding generator nor the Redis search module is required. It only forbids: callers must still request similarity per call (double opt-in). |
| `Dimensions` | required when `AllowSemanticSearch` | Must match the embedding generator. A mismatch throws `CacheConfigurationException`. |
| `MinSimilarity` | 0.95 | Cosine similarity threshold, in (0, 1]. Tune it per embedding model. |
| `MaxResults` | 5 | Most matches `SearchAsync` returns, 1–100. |
| `CandidateCount` | 3 | Extra nearest neighbours fetched beyond the requested matches (some may turn out invalidated or expired), 1–20. |
| `TenantPolicies` | empty | Per tenant ID: `AllowSemanticSearch`, `MinSimilarity`, `MaxResults` (see below). |
| `GroupPolicies` | empty | Per group name: `AllowSemanticSearch`, `MinSimilarity`, `MaxResults` (see below). |
| `HnswM` / `HnswEfConstruction` | 16 / 200 | Index parameters. |
| `DefaultExpiration` | 1 h | |

Options are bound from configuration with `AddSemanticCache(configuration.GetSection("..."))`; the embedding generator
is registered in code (`UseEmbeddingGenerator`). All semantic options are read once when the cache is created: a change
needs a restart.

**Permission (double opt-in).** Similarity search runs only when both are true:

1. The configuration permits it: `AllowSemanticSearch` is `true`, and neither the tenant's policy nor the group's
   policy sets `AllowSemanticSearch = false`. Policies can only restrict; they cannot enable what the cache forbids.
2. The call requests it: `AllowSemanticMatch = true` (in `SemanticCacheEntryOptions` or `SemanticSearchOptions`).

Otherwise only the exact prompt is looked up, and the result reports why (`SemanticSearchMode`). Where the
configuration does not permit similarity search, writes (`SetAsync`, `SetManyAsync`, `GetOrCreateAsync`,
`InitializeAsync`) store the response without embedding its prompt, and the search index never contains it.

**Threshold and result limit.** The per-call value wins; otherwise the group policy, then the tenant policy, then the
cache setting.

```json
"Semantic": {
  "AllowSemanticSearch": true,
  "Dimensions": 1536,
  "MinSimilarity": 0.92,
  "MaxResults": 5,
  "TenantPolicies": { "regulated-tenant": { "AllowSemanticSearch": false } },
  "GroupPolicies": {
    "legal": { "AllowSemanticSearch": false },
    "faq": { "MinSimilarity": 0.85, "MaxResults": 10 }
  }
}
```

Per-entry options (`SemanticCacheEntryOptions`, passed per call):

| Option | Default | Notes |
|---|---|---|
| `AllowSemanticMatch` | `false` | The caller's request for similarity matching. Takes effect only where the configuration permits it. |
| `MinSimilarity` | cache setting | Per-call threshold. |
| `Expiration` | `DefaultExpiration` | Lifetime of the answer. |
| `Tags` | — | Invalidate with `InvalidateTagAsync` (hard or soft). |
| `Group` / `GroupExpiration` | — | Group context of the answer, as for key-value entries: `InvalidateGroupAsync` removes every answer of the group, exact and similar; the answer never outlives a fixed group lifetime. Similarity matches never cross groups: a lookup with a group matches only that group's answers, a lookup without one only ungrouped answers. The group's policy applies. |
| `NotFoundExpiration` | 30 s | Lifetime of a cached "no answer" (`CacheFactoryResult.NotFound()`); never matched semantically. |

## Binding from configuration

```csharp
services.AddIshanovaRedisCache(configuration.GetSection("Ishanova:RedisCache"));
```

```json
{
  "Ishanova": {
    "RedisCache": {
      "ConnectionString": "localhost:6379",
      "Namespace": "orders",
      "DefaultEntryOptions": { "Expiration": "00:10:00" },
      "Reclaim": { "PollInterval": "00:00:05" }
    }
  }
}
```

## Changing settings at runtime

When options are bound from `IConfiguration` (`AddIshanovaRedisCache(configuration.GetSection(...))`), a configuration
reload (for example an edited `appsettings.json` with `reloadOnChange`) is applied to the running cache. The new
options are validated first; invalid options are rejected as a whole and logged (event 1007), and the cache keeps
its current settings.

**Applied immediately** (event 1005 lists them): `ThrowOnReadFailure`, `ThrowOnWriteFailure`, `JitterRatio`,
`EarlyRefreshBeta`, every `CircuitBreaker.*` setting, `InvalidationRetry.*`, `Bulk.*`, `Initialization.*`,
`Events.QueueCapacity`, `Maintenance.*`.

**Need a restart** (a change is logged as ignored, event 1006): `ConnectionString`, `IncludeCommandDetailsInExceptions`,
`Sharing`, `ApplicationId`, `Namespace`, `SharedScopeName`, `RequireTenant`, `EnableScopeInvalidation`, `HashKeys`,
`ScopeEpochShards`, `KeyPrefix`, `SchemaVersion`, `DefaultEntryOptions`, `MaxEntryLifetime`, `TagValidation`,
`BoundedStaleness`, `MaxPayloadBytes`, `CompressionThresholdBytes`, `MaxTagsPerEntry`, `MaxTagLength`,
`LockWaitTimeout`, `LeaseSafetyMargin`, `MaxConcurrentBackgroundRefreshes`, `RefreshFailureBackoff`,
`SourceConcurrency.*`, `Events.EnableRemoteNotifications`, `Events.EnableWriteNotifications`, `FailoverRecovery.*`, `Reclaim.*`, `LocalCache.*`,
`ExactLru.*`, and every semantic option (`SemanticCacheOptions`, including the policies). These shape key names, stored data or long-lived components; changing them in a running process would
mix old and new data.

Delegates and object instances (`ConnectionFactory`, `ConfigurationOptions`, serializers, embedding generators,
`TimeProvider`) cannot come from configuration: register them in code. Code-only configuration
(`AddIshanovaRedisCache(options => ...)`) is fixed at startup.

## Choosing a configuration

| Goal | Settings |
|---|---|
| Simple key-value caching, minimum overhead | `EnableScopeInvalidation = false`; no tags. See [PERFORMANCE.md](PERFORMANCE.md). |
| Strongest invalidation guarantees (default) | `TagValidation = Strict`, `EnableScopeInvalidation = true`. |
| Fewer round trips for tagged entries, short staleness acceptable | `TagValidation = Bounded`, `BoundedStaleness` as tolerated. |
| Lowest read latency | `TagValidation = Bounded`, `LocalCache.Enabled = true`. |
| Fail when the cache is down | `ThrowOnReadFailure = true`, `ThrowOnWriteFailure = true`. |
| Protect a fragile data source | `SourceConcurrency.MaxConcurrentFactoryCalls`, `FreshFor` with `EnableFailSafe`. |
| Keep identifiers out of Redis | `HashKeys = true`. |
| Ride out short network glitches on invalidations | `InvalidationRetry.MaxRetries = 2` or `3`. |

## Active refresh

`IRedisCache.ScheduleRefresh(key, factory, interval, options)` reloads a key now and then every `interval` (±10%
jitter), through the same single-flight, lease and version-checked path as `RefreshAsync`. Readers keep getting the
committed value until the new one is written; a failed refresh keeps the old value and is retried next interval.
`0 < interval < Expiration`. Dispose the returned registration to stop. Each process that wants active refresh registers
its own factory; a tick is skipped when the entry was refreshed within the last half interval, so several registered
processes still call the source about once per interval.

## Expiration timeline of one entry

```text
write ──── fresh ────┬──── stale (FreshFor set) ────┬──── retained ─────────────────────────────┬─ deleted by Redis
                 FreshFor                      Expiration      consistency window (42 s) + FailSafeRetention
hit                   stale hit + background refresh       miss (fail-safe value only if FailSafeRetention > 0)
```
