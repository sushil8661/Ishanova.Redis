# Performance characteristics

This page states the **algorithmic cost** of every operation: network round trips, Redis commands and complexity.
These follow from the code and the Redis command complexities. They are **not measured latencies**; measured results
are published only in [BENCHMARKS.md](BENCHMARKS.md), with their environment.

A round trip (RTT) is one request/response exchange with Redis. Commands sent together without waiting (pipelined)
share a round trip. In Redis Cluster, pipelined commands for different nodes go out in parallel and still count as one
round trip of waiting.

## Per-operation cost

These are estimates for a warm connection, cached scripts and an initialized search index. Counts assume a
successful operation without contention, retries or an L1 hit unless stated. They count sequential Redis
exchanges on the request path. Factory work, embedding calls and background work are separate. Pipelined batches
can span multiple network packets.

A dependency is a tag, group, scope epoch or tenant epoch. With scope invalidation enabled, an untagged,
ungrouped root entry has one epoch and a tenant entry has two. Let **d** be the number of dependencies and
**n** the batch size. The read estimates below refer to live entries. A missing entry takes one read round.

| Operation | Redis round trips | Redis work | Explanation |
|---|---|---|---|
| `GetAsync`, Strict | 1–2 | O(d + 1) | Epoch reads are pipelined with the entry. Tags or a group discovered during decoding require one more batch. |
| `GetAsync`, Bounded | 1–2 | O(d + 1) | Uncached versions are fetched together after decoding. |
| `Get`, synchronous | 1 + uncached version reads | O(d + 1) | Sequential validation. Strict reads all d versions, so an untagged, ungrouped root hit normally costs 2 RTTs and a tenant hit 3. |
| `GetAsync`, L1 hit | 0–1 | O(d + 1) | Zero when all required versions are local. Otherwise validation uses a batch of reads. |
| `GetOrCreateAsync`, fresh or stale hit | 1–2 | O(d + 1) | Strict prefetches known dependencies with the entry. Additional versions may need another round. Refresh runs in the background. |
| `GetOrCreateAsync`, cold miss with lock | 3 | O(d + 1) | Initial read, then lease plus re-read and capture together, then conditional write. |
| `GetOrCreateAsync`, cold miss without lock | 2–3 | O(d + 1) | Read, optional version capture, conditional write. |
| `SetAsync` | 1–2 | O(d + 1) | Optional pipelined capture, then write. A supplied snapshot can still require a group capture. |
| `Set`, synchronous | 1 + required captures | O(d + 1) | Each required tag, group and epoch capture runs sequentially before the write. |
| `GetManyAsync` | 1–2 | O(n × (d + 1)) | Entry reads overlap, as do any follow-up version reads. |
| `SetManyAsync` | 1–2 | O(n × (d + 1)) | Optional capture phase and pipelined writes. |
| `GetOrCreateManyAsync`, cold misses | 3–4 with locks, 2–3 without | O(n × (d + 1)) | Read batch, optional lease and re-read batch, separate capture batch if needed, then writes. Contention adds polling and can split the factory calls. |
| `RemoveAsync` / `Remove` | 1 | O(1) | Writes a tombstone. |
| `RemoveManyAsync` | 1 | O(n) | Pipelined, each remove atomic on its own. |
| `InvalidateTagAsync` | 1 | O(1) | Logical invalidation independent of the number of entries. |
| `InvalidateTagsAsync` (k tags) | 1 | O(k) | Pipelined. |
| `InvalidateAllAsync` | 1 | O(scope epoch shards) | Independent of entry count. |
| `GetTimeToLiveAsync` | 1–2 | O(d + 1) | Same read and version validation as `GetAsync` without L1. |
| `SetTimeToLiveAsync` | 2–4 for a live entry | O(d + 1) | Validated read, group TTL if grouped, then conditional change. |
| `TouchAsync` | 1–4 | O(d + 1) | Validated read. Sliding entries also need a group TTL if grouped and a conditional touch. |
| `CaptureTagVersionsAsync` | 0–1 | O(tags + epoch shards + 1) | Captures all requested versions together, including any group. |
| Semantic `GetAsync`, exact hit | 2–3 | O(d + 1) | Pipelined document and fence, optional version validation, then content. |
| Semantic similarity lookup after an absent exact document | 2 before candidate reads | HNSW search plus candidate validation | Exact miss, embedding call, then search. Each candidate can add one validation round and one content fetch, processed sequentially until a match or exhaustion. |
| `CheckHealthAsync` | 1 | O(1) | Pipelined `PING` and entry-script probe. |
| `PurgeScopeAsync` | many | O(whole keyspace) | Rate-limited `SCAN` on every primary. |

## The lightweight configuration

For simple key-value caching, configure the cache so that it does exactly what plain Redis `GET` and `SET` would:

```csharp
services.AddIshanovaRedisCache(options =>
{
    options.ConnectionString = "localhost:6379";
    options.EnableScopeInvalidation = false; // no epoch reads or captures
});
```

For untagged, ungrouped entries with no scope epochs, the Redis path costs

- `GetAsync` / `Get`: **1 round trip**, one script call.
- `SetAsync` / `Set`: **1 round trip**, one script call.
- `RemoveAsync`: 1 round trip.

What you keep: isolation, version-checked writes, tombstones, stampede protection on `GetOrCreateAsync`, negative
caching, jitter, stale-while-revalidate, fail-safe and the circuit breaker. What you give up: `InvalidateAllAsync`,
which throws `InvalidOperationException` in this configuration. Tags remain available per entry; tagged entries pay
for their tags only.

## Overhead compared with direct Redis

Compared with `StringGet` / `StringSet` on StackExchange.Redis:

- **Server side:** reads and writes run as Lua scripts (`EVALSHA`) instead of plain commands. They are O(1), but a
  script call costs more server CPU than `GET`. Measured numbers will be published in [BENCHMARKS.md](BENCHMARKS.md).
- **Client side:** each entry carries a fixed metadata block (about 171 bytes) plus about 18 bytes per tag, which is
  encoded and decoded on every write and read. Values are serialized with `System.Text.Json` unless they are `byte[]`
  or `string`, which are stored raw.
- **Round trips:** as in the table above. Every extra round trip buys a stated guarantee (see
  [CONSISTENCY.md](CONSISTENCY.md)); the lightweight configuration removes the ones you do not need.

## Memory per entry

| Component | Size | Notes |
|---|---|---|
| Metadata block | about 138 bytes | Version token, timestamps, freshness, fingerprints, snapshot. |
| Per tag | about 18 bytes in the entry, plus one sorted-set member in the membership index | The membership index is written only when the reclaimer is enabled. |
| Payload | serialized size | Compressed at `CompressionThresholdBytes` and above. |
| Group context | about 2 bytes + group ID + 24 bytes in the entry, plus one membership member | One version key per group, shared by all its entries. |
| Retention (time, not size) | retention normally adds 42 s plus `FailSafeRetention` after expiry | About 7% more resident entries with a 10-minute TTL and steady writes; proportionally more for short TTLs. Fixed-lifetime groups can cap retention. [G-E4/G-E5](CONSISTENCY.md#single-entry) require retained version state. |
| Redis per-key overhead | Redis-specific | Not controlled by the library. |

Sizes are derived from the entry format, not measured; see the benchmark method for memory measurement.

## Synchronous APIs

`Get`, `Set` and `Remove` use StackExchange.Redis's synchronous commands. They never block on asynchronous work, but
they hold the calling thread across all required round trips. Before the connection is first established, synchronous calls
fail fast (`CacheFailureReason.RedisUnavailable`) instead of waiting for it. Prefer the asynchronous APIs wherever
possible.
