# Known limitations

This page lists what the library does not do, does not do well, or has not been verified to do, as of 2026-12-15
(final verification after the semantic and scope changes). Each item says what is known and what you can do about it.

Contents:

- The ten reviewed limitations
- Remaining limitations and behaviours to know
- Resolved in the final campaign
- What has not been verified
- Framework and dependency limitations (L-1 to L-9)
- Design trade-offs (by intent)
- Limits of Redis itself

## The ten reviewed limitations

The owner's list of ten limitations was reviewed in the final campaign. Six were resolved in code and are covered by
tests; four are properties of a distributed cache on Redis and are documented here instead of being "fixed" with
guarantees that cannot hold.

| # | Limitation | Outcome |
|---|---|---|
| 1 | Remove tombstones and expiry fences have a consistency window (42 s with the defaults). | **Documented (by design).** The window is `DefaultEntryOptions.FactoryTimeout` (30 s) + `SourceConcurrency.QueueTimeout` (2 s) + `LeaseSafetyMargin` (5 s) + 5 s. The extra Redis memory protects against late loads only while the version state survives (G-E4, G-E5). Lower `FactoryTimeout` to shorten the window. |
| 2 | Fail-safe retention could exceed its configured duration (by up to the consistency window). | **Resolved.** A stale value is served only while its age is within `FailSafeRetention`, measured when it would be served. Test L2. |
| 3 | No way to list the members of a group. | **Resolved.** `GetGroupMembersAsync(group, maxKeys)` returns the live member keys (verified one by one), `IsComplete`, and the count of members whose key was hashed and cannot be shown. `GetGroupTimeToLiveAsync` returns the group's remaining lifetime. Tests L3. |
| 4 | `CacheTagSnapshot` did not cover the entry's group, so a group invalidation between capture and write was missed. | **Resolved.** `CaptureTagVersionsAsync(CacheEntryOptions)` captures the group too; a snapshot for another group is rejected. Tests L4. |
| 5 | Extending an entry's TTL (`SetTimeToLive`, `Touch`, sliding expiration) could outlive a fixed group lifetime. | **Resolved.** Every extension is capped by the group's remaining lifetime. Tests L5. |
| 6 | Scheduled refresh: two registrations for one key both ran; sliding expiration conflicted with it. | **Resolved.** A second registration for the same key throws `InvalidOperationException` until the first is disposed; `SlidingExpiration` is rejected (`ArgumentException`). Refreshes raise `Refreshing`/`Refreshed` events with status `scheduled`. Test L6. |
| 7 | The data source can be called more than once for one key after a lock-wait timeout or a failover. | **Documented (fundamental).** The distributed lease is an optimization, not a guarantee: a caller that waits longer than `LockWaitTimeout`, or a lease lost in a failover (asynchronous replication), lets a second process call the source. Correctness does not depend on it, because every load writes with a version check (G-E3). Make factories idempotent; size `LockWaitTimeout` for your slowest source. Multi-process test M-01 measured 1 factory call for 100 callers in 4 processes under normal latency. |
| 8 | Semantic caching did not support groups. | **Resolved.** `SemanticCacheEntryOptions.Group` and `GroupExpiration`, `InvalidateGroupAsync`, group-capped TTL, group-level search policies, and similarity searches confined to the caller's group. Tests S20, S34, S35. |
| 9 | The application must invalidate after its database commit, and Redis replication is asynchronous. | **Documented (fundamental).** The library cannot see your database transaction: call `RemoveAsync`/`Invalidate*Async` **after** the commit succeeds, and treat a thrown `CacheUnavailableException` as "the cache may still hold the old value" (retry, use an outbox, or rely on the TTL). An acknowledged remove or invalidation can be lost if the primary fails before replicating it; the issuing process replays it after a reconnect within `FailoverRecovery.ReplayWindow` (60 s), but not if it stops first (G-F1 in [CONSISTENCY.md](CONSISTENCY.md)). |
| 10 | The entry header (envelope) format and compatibility. | **Documented.** Every value starts with `IC` and a format version (`2`). A reader treats a value with another format version as a miss but still reads its version token, so version-checked writes stay safe. Consequence: during a rolling upgrade **between format versions**, old and new instances treat each other's entries as misses and reload them (more source calls, never wrong data). Values written by other Redis clients are "foreign" and never overwritten silently. .NET Framework 4.8.1 and .NET 10 read each other's entries (test X-04). |

## Remaining limitations and behaviours to know

| Topic | What happens | What to do |
|---|---|---|
| Synchronous calls before the first connection | Synchronous methods (`Get`, `Set`, `Exists`, `Update`, …) never wait for asynchronous work, so before the connection is first established they fail fast with `RedisUnavailable` (reported, not hidden). | Await `GetMaintenance(name).CheckHealthAsync()` once at startup if the application uses only synchronous calls. |
| Timeouts under thread-pool starvation | Calls return within the configured timeout plus a small margin (test X23: under 900 ms for a 500 ms timeout). When the application's thread pool is starved, timeout callbacks are delayed too: one run of the full parallel test suite on .NET Framework measured 1.8 s. | Avoid blocking thread-pool threads; on .NET Framework consider raising `ThreadPool.SetMinThreads`. |
| Wrong password with an open `default` user | If the Redis `default` user is enabled **without a password**, Redis refuses a wrong `AUTH` but the connection stays usable as `default`, so every command succeeds. This is Redis and StackExchange.Redis behaviour; the library cannot detect it. | Disable the `default` user (`ACL SETUSER default off`) or give it a password. With that, a wrong password is reported as `AuthenticationFailed` and opens the circuit at once (test X20). |
| Event delivery | Events are in-process notifications. Local events are delivered at most once per subscription, in order, from a bounded queue that drops the newest event when full (`DroppedEventCount`). Remote events (`EnableRemoteNotifications` for removes and invalidations, `EnableWriteNotifications` for writes) come from Redis pub/sub: at most once, lost during disconnects, possibly out of order, and without the value. Consumers of write notifications must read and validate the current value, and catch up after reconnects. `Expired` is raised only when a read finds an expired entry; Redis expirations are not observed. | Use events for observability and cache warming, never as a source of truth. |
| Initial load memory traffic | About 7.4 KB of short-lived allocations per record on .NET 10 (1 M records: 7.4 GB allocated, 258 MB peak working set). | None needed for correctness; prefer streaming sources (`FromAsyncEnumerable`, `FromPages`, `FromJson`). |
| Asynchronous-only operations | Initial load, invalidation and group listing have no synchronous forms (they are multi-step and would block a thread for many round trips). | Call them from asynchronous code. |
| `RemoveManyAsync` batching | Not split by `Bulk.MaxBatchSize`, so its exception reports every key exactly. | Split very large removes yourself. |
| Semantic cache on a server without search | With `AllowSemanticSearch = true` (the default), it puts the whole named cache in the unsupported state, including its key-value operations (test I-22). | Use `AllowSemanticSearch = false` (exact-only semantic caching, no search module needed), or a separate named cache for semantic caching. |
| Semantic exact lookups and groups | `GetAsync`/`GetOrCreateAsync` return the answer stored for the identical prompt whatever its group, as a key lookup does in the regular cache; only similarity matches are confined to the group. `SearchAsync` returns the exact answer only if it belongs to the searched group. | Put the group into the model ID or a parameter if identical prompts in different groups must never share an answer. |
| Semantic thresholds | Similarity scores depend on the embedding model; spelling, word order and partial phrases match only as far as the model scores them. | Tune `MinSimilarity` per model on labelled prompt pairs ([SEMANTIC-CACHING.md](SEMANTIC-CACHING.md)). |
| Semantic index schema `semantic-v2` | The index gained a group field. An index of the earlier schema (`…:semantic`) is not reused or deleted; documents stored before the change are found by exact lookups only, until they expire. | Pre-release only: drop the old index with `FT.DROPINDEX <prefix>:semantic` if you ran a pre-release build. |
| Shared key layout | The shared scope segment now includes `Namespace` (`s<len>-<name>-<namespace>`). Data stored by a pre-release build under the old layout (`s-<name>`) is not read. | Pre-release only: it expires by TTL, or purge it. |
| Factories that block synchronously | A factory that blocks its calling thread before returning its first task (for example `Thread.Sleep` or a synchronous database call) delays its caller past `FactoryTimeout`: the library does not move factories to another thread, because that would change their synchronization context. The late result is still discarded and reported as `CacheFactoryTimeoutException`, and the factory keeps its `SourceConcurrency` slot until it really ends. | Write factories asynchronously, or honour the cancellation token they receive. |
| Initialization markers from pre-release builds | Semantic initialization markers now use their own identifier prefix, so a regular and a semantic initialization never suppress each other. Markers written by a pre-release build are not recognised: each semantic initialization runs once more after the upgrade. Until such an old marker expires, a regular initialization named `semantic:<name>` can still see it and return `Skipped`. | Pre-release only: pass `Force = true` once, or purge the scope. |
| Initialization lease | The completion marker is written only after the run confirms it still owns its lease. The confirmation and the marker write are two commands, so a lease taken over in between (only possible if it expired, which renewals every third of `LeaseDuration` prevent) could still be marked by the old owner; the data written is correct either way. | Keep `Initialization.LeaseDuration` well above a Redis round trip (the default is far above it). |
| Group listing with a limit | Listing reads candidates in pages and stops at `maxKeys`. When the limit is reached and unread hints may remain, `IsComplete` is `false` even if every remaining hint turns out to be invalid. | Call again with a higher limit when you need a definite answer. |
| Allocations on the hot path | Encoding a 256-byte value allocates about 4.9 KB; decoding a 64 KiB value about 7 times the payload (micro-benchmarks). | Candidates for optimization; no effect on correctness. |
| Benchmark environment | All measurements come from one laptop with Redis in WSL2 on the same machine, one run per row. Through `127.0.0.1`, WSL2 localhost forwarding adds multi-millisecond tails to every client, raw StackExchange.Redis included; on battery power, timeouts. The published final set therefore uses the VM address. | Re-measure on your own hardware and network before relying on the numbers ([BENCHMARKS.md](BENCHMARKS.md)). |

## Resolved in the final campaign

Each has a regression test. Evidence: `tests/results/2026-12-15-final-campaign/`.

| Defect | Fix |
|---|---|
| `PurgeScopeAsync` could throw a raw `RedisTimeoutException`. | Purge runs through the library's command path; failures throw `CacheUnavailableException`. |
| Authentication failures looked like an outage. | Classified as `AuthenticationFailed` (reads, writes, health, exceptions), logged (event 1107), and the circuit opens at once. |
| `NOPERM` was reported inconsistently, health said Healthy, and a refused `SCRIPT LOAD` marked the server "unsupported". | Classified as `PermissionDenied` everywhere (event 1108); the health probe reads an entry key, so it reports Unhealthy; a refused capability check is a permission problem, retried every 30 s. |
| Server replies prefixed with `Error: ` (for example `Error: NOAUTH`) were not classified. | The prefix is removed before classification (unit test C07). |
| The circuit breaker never opened for intermittent failures. | Failure-ratio rule (`FailureRatioThreshold` 0.5 over `SamplingDuration` 30 s, at least `MinimumThroughput` 20 calls) in addition to the consecutive rule. |
| Calls overran the timeout by up to about 1 s. | 200 ms heartbeat on connections the library creates (test X23). |
| Semantic cache: the first reload after `InvalidateAllAsync` was discarded. | Lazy deletes leave a tombstone with the deleted version, so the reload is stored (test S21). |
| `IDistributedCache.Set` failures were silent. | It throws `CacheWriteException` when the write failed or its outcome is unknown (test D01). |
| Every write ran one extra Redis command to tell `Added` from `Updated`, even without event subscribers (found by the benchmark rerun: +1 command per write). | The check runs only while an `Added` or `Updated` handler is subscribed. |
| **A read that started after a completed invalidation could return the invalidated value** (found by the multi-process history checker M-02). | A caller that joins an in-process load after the load made its observations re-reads instead of taking the shared result. |
| `Namespace` was ignored in `Shared` mode. | The shared scope segment includes the namespace; `ApplicationId` must be unset in `Shared` mode (tests U01, Z05). |
| Semantic documents written before the startup index existed could be missed by similarity search. | Vector writes wait for the index (tests S30 to S37, stable over 6 runs). |
| Similarity searches returned at most 10 neighbours (`FT.SEARCH` default `LIMIT`). | Searches pass `LIMIT 0 K` (test S33). |
| The load-test harness counted only exceptions as failures. | Reported failures count as failures, with their reason (`operationsFailedReportedByLibraryResult`). |
| Test U06 raced on slow machines (one failure on .NET Framework). | The test now waits for the cancellation before completing the load. |

## What has not been verified

Anything not listed in [COMPATIBILITY.md](COMPATIBILITY.md) is unverified. That does not mean it is unsupported.

**Servers:** Redis 7.2, Valkey 7.2 and 8, Redis Stack 7.2, managed services, and semantic caching on Redis Cluster.
Only Redis 8.12.2 (standalone, Sentinel, Cluster) has been tested.

**Runtimes:** .NET 9; .NET 5, 6 and 7; .NET Core 3.1; .NET Framework 4.6.2, 4.7.2 and 4.8. Only .NET 10, .NET 8 and
.NET Framework 4.8.1 run the full suite. The package's `netstandard2.0` asset ran the full suite on .NET 10, .NET 8 and .NET Framework 4.8.1
hosts (2026-12-16 and 2026-12-17) and the package tests on a clean `net6.0` consumer run on .NET 10 with roll-forward;
it has not run on a real .NET Core 3.1 or .NET 5–7 runtime. For the final release candidate (`packages-rc-final`), the
`netstandard2.0` asset on a .NET Framework 4.8.1 host is **unverified**: the test harness's assembly binding
(`netstandard` 2.1 and `System.Memory` version mismatches in the test program) stopped the run before any test. .NET
Framework applications receive the `net462` asset, which passed the full suite and the package tests
([COMPATIBILITY.md](COMPATIBILITY.md)).

**Builds are not byte-reproducible for `netstandard2.0`:** the compiler-generated polyfill types can be emitted in a
different order between builds. The disassembled code is identical; only the type order and metadata tokens differ.
The `net8.0` and `net462` builds were byte-identical when rebuilt.

**Tests still not implemented** (details in [ARCHITECTURE.md §16.0](../ARCHITECTURE.md#160-how-tests-run-and-their-status)):
failover-journal replay (I-27) and partial `InvalidateAllAsync` failure in Cluster (Z-08), which this environment could
not reproduce; I-22 covers the missing search module but not a server with Lua disabled.

**Packaging:** packed and tested from a local feed on 2026-12-16 and again on 2026-12-17 (package validation, contents, clean consumers on
.NET 10, .NET 8, `net6.0` and .NET Framework 4.8.1, Generic Host, ASP.NET Core and `packages.config`; see
[COMPATIBILITY.md](COMPATIBILITY.md#package-installation)). Not yet done: SourceLink (the repository is not under
source control yet) and a repository or project URL in the package metadata.

**Benchmarks:** exact LRU (B5), semantic paths (B6, B7), invalidation and reclaim under load (B8), and comparisons with
HybridCache and FusionCache (R1) have not been run. All measurements ran on one machine with Redis in WSL2.

**Production use:** none yet.

## Framework and dependency limitations (L-1 to L-9)

| # | Limitation | Status |
|---|---|---|
| L-1 | .NET Framework 4.6.1 and earlier are not supported: the Microsoft.Extensions 8.x dependencies require 4.6.2. | By design. Not testable here. |
| L-2 | .NET Core 3.1, .NET 5–7, .NET 8 and .NET 9 are out of Microsoft support. The package's own dependencies are on the supported 10.0 LTS line (to November 2028), but a future dependency line may drop `netstandard2.0` or `net462`. StackExchange.Redis 2.13.23 itself still brings System.IO.Hashing and System.IO.Pipelines from older lines. | Not testable here. |
| L-3 | .NET Core 3.1 and .NET 5–7 consumers get build warnings from Microsoft.Extensions and System.* packages. | **Confirmed** (X-06): 20 warnings per target on .NET Core 3.1 and .NET 5; 2 on `net6.0` (System.IO.Hashing, Microsoft.Bcl.AsyncInterfaces). Suppress them with `SuppressTfmSupportBuildWarnings=true`. |
| L-4 | .NET Framework projects using `packages.config` need assembly binding redirects, and one manual redirect for `System.ValueTuple`. | **Verified** (X-07, .NET Framework 4.7.2 project, 10.0.16 dependencies): `AutoGenerateBindingRedirects` is required (without it startup fails with `FileLoadException`), but it generates a `System.ValueTuple` redirect to 4.0.5.0, a version that .NET Framework 4.7+ does not have (it is built in), and startup fails with `FileNotFoundException`. A redirect to 4.0.0.0 in the project's `App.config` fixes it and survives rebuilds (IMPLEMENTATION-GUIDE.md, Step 1). This comes from System.ValueTuple 4.6.2, which the Microsoft.Extensions 10.0 packages bring, not from this library. SDK-style projects with `PackageReference` (verified on `net472` and `net481`) need neither. |
| L-5 | Background services (cleanup, failover replay, background refresh) need the Generic Host or the host-less runtime. | **Verified** working with and without a host. |
| L-6 | Embedding-provider packages may not support .NET Framework. | **Verified:** semantic caching works on .NET Framework 4.8.1 with an application-provided `IEmbeddingGenerator`. |
| L-7 | StackExchange.Redis 3.x. | The 2026-12-15 build passed on .NET 10, .NET 8 and .NET Framework 4.8.1 with 3.5.0 (X-20 skipped). See [tested revisions](COMPATIBILITY.md#stackexchangeredis-versions). Applications that upgrade must also reference System.Text.Json 10.0.16 or later. |
| L-8 | .NET Framework 4.7.2 and 4.8 need separate machines to test. | Not testable here. |
| L-9 | Native AOT and trimming are not claimed. | By design. |
| L-10 | **C# 9 is the minimum consumer language version.** Option types (`CacheEntryOptions`, `CacheInitializationOptions`, the semantic options and requests) use init-only setters. Classic .NET Framework projects default to C# 7.3. | **By design** (owner decision, 2026-12-16; the API is not changed for C# 7.3). Verified (X-07): C# 7.3 fails with CS8370; `<LangVersion>9.0</LangVersion>` or later works on .NET Framework 4.7.2. |

## Design trade-offs (by intent)

- **Every entry carries metadata.** A versioned envelope (version token, type and serializer fingerprints, tag
  snapshot) makes the consistency guarantees possible. It costs about 160 bytes per untagged record, more with tags.
- **Strict tag validation costs a round trip.** Bounded mode removes it, at the cost of a bounded staleness window.
- **The L1 cache requires Bounded mode.** In Strict mode a local copy could miss an invalidation.
- **Values are not readable by other Redis clients.** The binary envelope is specific to this library.
- **Removed keys stay for a while** (limitation 1).
- **Redis and Valkey only.** Lua scripts and Redis data types are fundamental to the design. For simple
  single-application caching where stale reads until expiry are acceptable, HybridCache, FusionCache or plain
  StackExchange.Redis are simpler.

## Limits of Redis itself

No client library can remove these:

- **Asynchronous replication.** Acknowledged writes can be lost in a failover (limitation 9).
- **One key lives on one shard.** A hot key is limited by one node.
- **No atomicity across Cluster slots.** Batches, and entry-plus-tag reads, are not atomic. The guarantees are written
  to tolerate this (ARCHITECTURE.md §11.4).
- **`SCAN` is proportional to the whole key space.** `PurgeScopeAsync` is O(keys in the database); it is rate-limited
  and never on a request path.
- **Vector search depends on the search module** and on its Cluster support.
- **Early eviction can allow stale data.** A load that originally saw a miss can repopulate a removed key
  if Redis evicts its tombstone or version fence. See [G-F2](CONSISTENCY.md#failover-eviction-and-persistence).
