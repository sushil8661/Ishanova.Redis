# Operations

## Redis server

- **Version:** Redis or Valkey 7.2 or later, with Lua scripting allowed. Semantic caching also needs the search module
  (Redis Stack or Redis 8). The library checks this at startup and after reconnects. An unsupported server puts the
  cache into degraded mode: reads are misses, loads go to the source, and removes and invalidations throw
  `CacheConfigurationException`. Only configurations listed in [COMPATIBILITY.md](COMPATIBILITY.md) are verified.
- **Eviction policy.** Use `noeviction` and provision enough memory for live data, tombstones and version fences
  when you rely on stale-load protection. Monitor memory and handle failed writes and invalidations when full.
  Policies such as `allkeys-lru`, `allkeys-lfu` and `volatile-*` can evict a tombstone before its TTL. A load that
  originally observed an absent key can then repopulate it after removal. Eviction can also end a lease early,
  allowing duplicate work. See [consistency limits](CONSISTENCY.md#failover-eviction-and-persistence).
- **Persistence.** A restart without persistence loses the same protection if loads remain in flight.
- **Cluster:** supported for entries, tags and invalidations. Every multi-key script uses keys in one hash slot.
  Semantic search on Cluster is not claimed until it is verified (see COMPATIBILITY.md).

## Memory

Each entry stores its payload plus a fixed metadata block (about 138 bytes) and about 18 bytes per tag, before Redis's
own per-key overhead. Membership hints for tagged entries add one sorted-set member per tag.

Invalidated entries are released:

- by the background reclaimer, for tag invalidations (when `Reclaim.Enabled`);
- by TTL or eviction, for `InvalidateAllAsync` (epoch members are deliberately not tracked);
- immediately, by `IRedisCacheMaintenance.PurgeScopeAsync`.

`PurgeScopeAsync` is an operator action. It first invalidates the scope (or tenant), then runs `SCAN` over every
primary and unlinks matching keys at `Maintenance.PurgeMaxKeysPerSecond`. Its cost grows with the whole database, not
just the scope, so run it during quiet periods. Tag and epoch version keys are kept, so version numbers never repeat.

## Background work

All background work runs inside your application process:

- the server capability check;
- the invalidation reclaimer (one per cache per process; jobs are shared through a Redis stream consumer group, so
  multiple processes split the work);
- the invalidation-event subscriber (only when L1 or Bounded mode is enabled);
- background refreshes.

Under the Generic Host this starts automatically. Without a host, use `IshanovaRedisCache.Create(...)` and dispose the
runtime on shutdown.

## Monitoring

Metrics are published on the meter `Ishanova.Redis.RedisCache`. Every instrument is tagged with the cache name and
sharing mode; instruments never carry keys, tenants or payloads.

| Instrument | Type | Tags | What it tells you |
|---|---|---|---|
| `cache.requests` | counter | operation, result | Hits, stale hits, not-found answers and misses per operation. |
| `cache.operation.duration` | histogram | operation | Latency of each public operation. |
| `cache.factory.calls` | counter | trigger | Data-source calls (foreground, background, early). |
| `cache.factory.duration` | histogram | | Data-source latency. |
| `cache.factory.failures` | counter | trigger, handling | Data-source failures; `handling=fail_safe` means a stale value was served instead. |
| `cache.stampede.coalesced` | counter | | Callers that joined a load in progress instead of calling the source. |
| `cache.writes` | counter | status, reason | Write outcomes and failure reasons. |
| `cache.invalidations` | counter | result | Removes and invalidations (`advanced`, `soft_advanced`, `removed`, `failed`, `foreign_value`). |
| `cache.retries` | counter | operation | Retries of removes and invalidations. |
| `cache.redis.failures` | counter | operation, reason | Classified Redis failures (unavailable, timeout, circuit open, server error). |
| `cache.circuit.state` | gauge | | 0 closed, 1 open, 2 half-open. |
| `cache.tag.validation.rejections` | counter | | Entries rejected because a tag or epoch changed. |
| `cache.payload.invalid` | counter | reason | Entries that could not be decoded. |
| `cache.background.failures` | counter | operation | Unexpected failures of background work. |
| `cache.background_refresh.skipped` | counter | | Refreshes skipped because the refresh limit was reached. |
| `cache.reclaim.entries` | counter | | Invalidated entries deleted by the reclaimer. |
| `cache.reclaim.pending` | gauge | | Reclaim backlog. |
| `cache.reclaim.enqueue.failures` | counter | | Invalidations whose cleanup job was lost (cleanup falls back to TTL). |
| `cache.membership.write.failures` | counter | | Cleanup hints that could not be written. |
| `cache.source.rejected` | counter | mode | Factory calls rejected by the source concurrency limit. |
| `cache.failover.replays` | counter | result | Failover journal replays. |
| `cache.l1.size_bytes` | gauge | | Approximate L1 size. |
| `cache.lru.evictions` | counter | | Exact-LRU evictions. |
| `cache.semantic.lookups` | counter | match | Semantic lookups by match kind. |
| `cache.semantic.embedding.failures` | counter | | Embedding generator failures. |
| `cache.scheduled_refresh` | counter | result | Scheduled refresh ticks: `refreshed`, `skipped_recent`, `failed`. |

Suggested alerts: `cache.circuit.state` not 0; a rising `cache.redis.failures`, `cache.factory.failures` or
`cache.background.failures`; `cache.reclaim.pending` growing without bound.

Traces use the activity source `Ishanova.Redis.RedisCache`. Logs use the category `Ishanova.Redis.RedisCache`. Keys
appear in logs only as an 8-byte SHA-256 prefix; payloads, prompts, tenant IDs and credentials are never logged.
Repeated warnings about the same condition (invalid payloads, foreign values, server errors) are limited to one per
second so a bad deployment cannot flood your logs; the metrics still count every occurrence.

## Health checks

`IRedisCacheMaintenance.CheckHealthAsync` sends one `PING` and reports `Healthy`, `Degraded` (circuit recovering or
capability check pending) or `Unhealthy` (Redis unreachable, circuit open, or server unsupported). It never throws
because Redis is down. For ASP.NET Core:

```csharp
builder.Services.AddHealthChecks().AddIshanovaRedisCache(tags: new[] { "ready" });
```

Use it for readiness, not liveness: your application keeps working without Redis, only slower.

## Security

- Configure TLS and authentication through StackExchange.Redis options (`ConnectionString` or `ConfigurationOptions`).
- `SystemTextJsonCacheSerializer` does not enable polymorphic type-name handling.
- `MaxPayloadBytes`, tag limits and the short negative-cache TTL bound memory abuse. Rate limiting lookups of
  high-cardinality keys is the application's responsibility.
- The cache needs **no admin rights**: do not set `allowAdmin=true` for it.

### Restricting the Redis user to the cache's keys (ACL)

Every key and channel of an isolated cache starts with `isc:a<length>-<ApplicationId>-` (for a shared scope:
`isc:s<length>-<SharedScopeName>-<Namespace>:`). A Redis 7.2+ ACL can therefore confine an application to its own scope. This user was
verified against Redis 8.12.2 by test Z-11 (`AclTests`), which runs the whole API, including tags, groups, tenants,
`InvalidateAllAsync`, the reclaimer, health checks and `PurgeScopeAsync`, and fails on any denied command:

```text
ACL SETUSER orders-api on >strong-password resetkeys resetchannels
    ~isc:a10-orders-api-* &isc:a10-orders-api-*
    -@all +@read +@write +@keyspace +@string +@hash +@sortedset +@stream +@scripting +@pubsub
    +@connection +@transaction -@dangerous +info +time
    -script|flush -script|kill -function
```

- `+info` lets the server capability check read the server version; `+time` is used by the Lua scripts.
- Add `tiebreaker=,configChannel=` to the connection string. StackExchange.Redis otherwise reads a tie-breaker key
  and subscribes to a configuration channel, both outside the cache's namespace.
- StackExchange.Redis also sends `CLUSTER NODES` and `CONFIG GET` (3.x also `CLUSTER SLOTS`) while connecting. The ACL denies them and the
  client continues normally; they appear in `ACL LOG` and can be ignored, or allowed.
- For a semantic cache, also allow `+FT.CREATE +FT.INFO +FT.SEARCH +FT._LIST`. Search-module commands are not in the
  categories above. Verified by the semantic variant of Z-11 on Redis 8.12.2.
