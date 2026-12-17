# Changelog

All notable changes to this package are documented here. The format follows Keep a Changelog, and the package uses
semantic versioning.

## [1.0.0] - Unreleased

### Fixed before release (found by the integration suite against Redis 8.12.2)

- The server capability check used a command that StackExchange.Redis allows only with `allowAdmin=true`. Without it the
  check never completed: health stayed `Degraded`, unsupported servers were never detected, and every operation
  started another check and logged an error. The check now needs no admin rights.
- The reclaim job stream was created without an expiry when the reclaimer started, leaving one permanent key per
  scope, and a scope purge never deleted it. It now gets the same lifetime as enqueued jobs, and a root purge deletes
  it (a running reclaimer recreates it). The stream and its lifetime are created in one transaction, so no stream
  exists without a lifetime even if the process stops in between.
- With StackExchange.Redis 3.x the capability check failed again: 3.x refuses `INFO` without `allowAdmin=true`, even
  as a raw command. The version is now read with `HELLO`, which needs no admin rights on any client version, with
  `INFO` as the fallback.
- Semantic lookups never matched when the application's connection used RESP3 (the default from StackExchange.Redis
  3.x, or `protocol=resp3` on 2.x): the `FT.SEARCH` reply was parsed only in its RESP2 layout. Both layouts are now
  parsed.
- (Final campaign) `PurgeScopeAsync` could throw a raw `RedisTimeoutException`; it now runs through the library's
  command path and throws `CacheUnavailableException`.
- (Final campaign) Authentication failures were reported as an outage. They are now `AuthenticationFailed` in reads,
  writes, health checks and exceptions, are logged, and open the circuit at once. Server replies prefixed with
  `Error: ` (for example `Error: NOAUTH`) are now classified too.
- (Final campaign) ACL `NOPERM` errors were reported inconsistently, the health check said Healthy, and a refused
  `SCRIPT LOAD` marked the server as unsupported. They are now `PermissionDenied` everywhere, the health probe
  exercises an entry key, and a refused capability check is retried instead of disabling the cache.
- (Final campaign) The circuit breaker never opened for intermittently failing servers; it now also opens on a failure
  ratio.
- (Final campaign) Calls could exceed their timeout by up to about 1 s; connections the library creates now use a
  200 ms heartbeat.
- (Final campaign) Semantic cache: the first reload after `InvalidateAllAsync` was discarded.
- (Final campaign) `IDistributedCache.Set` failures were reported only in logs; it now throws `CacheWriteException`.
- (Final campaign) A read that joined an in-process load could return a value invalidated before the read started
  (found by the multi-process history checker). Late joiners now re-read.
- (Final campaign, found by the benchmark rerun) Every write ran one extra Redis command (`PTTL`) to tell `Added` from
  `Updated` events, even with no subscribers. It now runs only while an `Added` or `Updated` handler is subscribed.
- (Final campaign) Fail-safe retention could exceed its configured duration; TTL extensions could outlive a fixed group
  lifetime; tag snapshots did not cover the entry's group; a key could be registered twice for scheduled refresh.
- (Final verification) Semantic documents written right after startup, before the background `FT.CREATE` finished,
  could be missed by similarity searches. Writes that store a vector now wait for the index first.
- (Final verification) Similarity searches asked for `K` neighbours without `LIMIT`, so `FT.SEARCH` silently returned at
  most 10. Searches now pass `LIMIT 0 K`.
- (Final verification) `Namespace` was ignored in `Shared` mode: two shared caches with the same `SharedScopeName` and
  different namespaces shared keys. The shared scope segment is now `s<len>-<SharedScopeName>-<Namespace>`, and
  `ApplicationId` must be unset in `Shared` mode. Data stored under the earlier shared layout is not read.
- (Final verification) The load-test harness counted only exceptions as failures; reads and writes that reported a failure
  in their result were counted as successes. Such results now count as failures, with their reason.
- (Final verification) Unit test U-06 raced on slow machines; it is now deterministic.
- (Final verification) Web API sample: a product reloaded after a price change dropped out of its brand group, because
  reads and warm-up used different entry options.

### Changed before release

- Dependency floors moved from the out-of-support 8.0 line to the 10.0 LTS line (10.0.16) for every
  Microsoft.Extensions and System.* dependency, including System.Text.Json and Microsoft.Bcl.AsyncInterfaces on
  `netstandard2.0` and `net462`. Microsoft.Extensions.AI.Abstractions stays at 9.5.0. Applications on .NET 8 receive
  these packages app-locally.
- C# 9 is the minimum consumer language version (init-only setters on the option types); documented, not changed.
- `packages.config` projects need one manual `System.ValueTuple` binding redirect with the 10.0 dependencies
  (documented in the implementation guide, Step 1).

### Fixed before release (release audit, 2026-12-17)

Each fix has a regression test in `Integration/ReleaseAuditTests.cs`.

- Functional `Update` and `UpdateAsync` (`Func<T, T>`) now add the cache's default tags to the entry's existing tags
  instead of dropping them, so invalidating either an existing tag or a default tag still removes the updated value. An
  explicit non-empty tag list still replaces them; a merged list longer than `MaxTagsPerEntry` throws
  `ArgumentException` and leaves the value unchanged.

- Tenant identifiers that contain an unpaired UTF-16 surrogate are rejected with `ArgumentException` (`ForTenant`,
  `PurgeScopeAsync`). Before, they were encoded lossily and could share keys with another tenant.
- `InitializeAsync` cancelled exactly at the end of its source no longer marks records it never wrote as loaded; a
  retry loads them.
- An initialization marker is not written when another instance has taken over the lease before the commit.
- `Update` and `UpdateAsync` no longer write their result back when `InvalidateAllAsync` ran while the transform was
  running.
- A load that started before a key was written with a fixed `GroupExpiration` can no longer store its older value
  after that grouped entry expires.
- A factory that overruns its timeout is rejected by elapsed time, even when the timeout timer has not fired yet.
- Semantic cache: set, remove, TTL change and cleanup no longer overwrite another writer's fence while the document
  is live; a load whose embedding used up its load window reports `Timeout` instead of committing; when a load lease is
  released, exactly one waiter takes it over and runs the factory.
- Build: local source paths are mapped out of the binaries and symbols (`PathMap`).
- Test scripts: the wrong-password test (X20) setup uses a single-use random password passed on stdin instead of a
  fixed password on the command line.

### Fixed before release (package tests)

- The `netstandard2.0` build is compiled against Microsoft.Bcl.AsyncInterfaces 9.0.14, which StackExchange.Redis brings
  only on its `netstandard2.0` and `net462` builds. A .NET Core 3.1/5/6/7 app gets StackExchange.Redis's own build
  without that dependency, so an older copy (8.0.0) was deployed and the app failed at startup with
  `FileNotFoundException`. The package now declares Microsoft.Bcl.AsyncInterfaces 9.0.14 for `netstandard2.0` and
  `net462`; the `net8.0` dependencies are unchanged.

### Fixed before release (independent review, 32 findings)

- Semantic cache: the root `InvalidateAllAsync` ignored `RequireTenant`; a caller that joined a load after an invalidation
  could receive that load's result; and a load that observed an earlier state could overwrite a newer response once
  the newer one expired. Each document now keeps a version fence for its lifetime plus the consistency window, and late
  joiners re-read.
- Semantic cache: data written by another client at a document or tombstone key could be overwritten or removed. It is
  now left untouched and reported as `ForeignValue`.
- Semantic cache: a factory's own `Expiration` or `NotFoundExpiration` was not validated; TTL operations accepted
  invalidated documents or documents whose content was gone; a failed similarity search was reported as an ordinary
  miss (it now sets `Failure` and honours `ThrowOnReadFailure`); cancelled reads kept the caller waiting.
- A functional `Update` (`Func<T, T>`) with `SourceVersion` could lose a concurrent change; that combination now throws
  `ArgumentException`.
- A factory that overran its timeout synchronously could still have its value stored, and a timed-out factory released
  its `SourceConcurrency` slot before it really finished. Late results are discarded, and the slot is held until the
  factory ends.
- A fixed `GroupExpiration` shortened the logical lifetime incorrectly, TTL extensions could outlive it, and extended
  or touched entries dropped out of group listings.
- Initialization: duplicate-key failures put the key or prompt into the message; a load that lost its lease kept
  writing and marked itself complete; an invalidation during the load left a current completion marker; regular and
  semantic initializations with names like `semantic:faq` and `faq` suppressed each other; cancellation was not checked
  between records of a synchronous source.
- Early refresh never ran with `UseDistributedLock`; a late success of a command admitted before the circuit opened
  closed it; a disposed scheduled refresh could unregister its replacement; an in-flight version read could repopulate
  the Bounded-mode tag cache after an invalidation; pub/sub subscriptions and owned connections could outlive disposal.
- Reclaim faulted on an instance without semantic caching; a tenant purge left membership buckets and initialization
  markers; a cancelled purge threw instead of returning `Completed = false`.
- `MaxTagsPerEntry` above 255 was accepted (the header stores one byte); `RefreshBackoff = 0` threw during failure
  handling; group listings read every candidate before applying `maxKeys`.
- Web API sample: tenant reads returned the old price after a product update.
- Test infrastructure: the WSL scripts stopped every Redis process on the host; they now stop only processes they
  started (by PID file, executable and working directory).

### Added

- Distributed write notifications (`Events.EnableWriteNotifications`, off by default): successful writes are announced
  to the other instances of the cache over its existing pub/sub channel and raised there as `Added`/`Updated` events with
  `Origin = Remote`, the key, the tenant and the new `CacheEvent.Version`. Best effort, at most once, no value in the
  event. New sample `samples/features/14-manufacturing-m2m` (two stations exchanging nutrunner results).
- A feature-wise sample portfolio (`samples/features/01` to `15`): one small, independently runnable sample per
  capability, each with a README, configuration and checked expected output, ending with a three-process product
  catalog API that combines them.
- `IRedisCache`: get, read-through get-or-create with stampede protection (in-process single-flight plus a
  distributed lease), forced refresh, set, remove, tag invalidation, tag snapshots and scope or tenant invalidation.
- Version-checked writes and remove tombstones: a load never overwrites a version it did not observe and cannot
  resurrect a removed entry.
- Stale-while-revalidate, probabilistic early refresh, fail-safe, negative caching and TTL jitter.
- Strict and Bounded tag validation, with O(1) invalidation by tag, scope and tenant.
- Active cleanup of invalidated tagged entries through a Redis stream, plus operator-initiated scope and tenant purge.
- Application, tenant and shared cache scopes. Accidental aliasing of private caches is rejected at startup.
- Optional in-process L1 cache with pub/sub invalidation, and optional exact LRU.
- Circuit breaker, source concurrency limits, write-failure reporting and failover replay of removes and invalidations.
- Semantic caching for LLM responses (`ISemanticCache`), with exact-match-first lookup, opt-in similarity matching
  and tenant-isolated, deduplicated content.
- Dependency injection (`AddIshanovaRedisCache`, named caches as keyed services, `IRedisCacheProvider`) and a
  host-less runtime (`IshanovaRedisCache.Create`) for applications without the Generic Host.
- Metrics, traces and structured logs that never contain keys, tenants or payloads.
- Lightweight path: `EnableScopeInvalidation = false` makes untagged `GetAsync` and `SetAsync` one round trip each.
  Bounded mode reuses locally cached versions when storing entries. Read-through misses with the distributed lock take
  one round trip less (lease, re-read and version capture are pipelined).
- Bulk operations: `GetManyAsync`, `SetManyAsync`, `RemoveManyAsync` and `GetOrCreateManyAsync` (one factory call for
  all missing keys).
- TTL management: `GetTimeToLiveAsync`, `SetTimeToLiveAsync`, `TouchAsync`.
- Synchronous `Get`, `Set` and `Remove`, implemented with synchronous Redis commands (no blocking on async work).
- Raw `byte[]` and `string` values, stored without serialization.
- `IDistributedCache` adapter (`AddDistributedCache()`, `RedisCacheRuntime.GetDistributedCache`).
- Soft invalidation (`CacheInvalidationMode.Soft`): entries stay servable as stale while they refresh.
- `HashKeys`: keys, tags and tenant IDs stored only as SHA-256 hashes.
- Health checks: `IRedisCacheMaintenance.CheckHealthAsync` and `AddHealthChecks().AddIshanovaRedisCache()`. Adds the
  runtime dependency `Microsoft.Extensions.Diagnostics.HealthChecks` (8.0.11, all package targets).
- `GetOrCreateAsync` with a plain factory caches a `null` result as not-found.
- Error handling:
  - `CacheResult.Failure` and `SemanticCacheResult.Failure` distinguish a failed read from a miss; `ThrowOnReadFailure`
    makes failed reads throw.
  - Fail-safe and background refresh failures are logged and counted (`cache.factory.failures`).
  - Optional retries of removes and invalidations (`InvalidationRetry`).
  - Script reply defects, foreign values and deserialization failures are classified, logged (rate-limited) and counted.
  - Background work failures are logged and counted (`cache.background.failures`).
  - Cancelled reads stop waiting immediately.
  - `IncludeCommandDetailsInExceptions` (off by default) keeps keys out of StackExchange.Redis exception messages.
  - Library exceptions are serializable on .NET Framework and have public constructors.
- Group contexts (`CacheEntryOptions.Group`, `GroupExpiration`, `InvalidateGroupAsync`): one group per key per scope and
  tenant, membership stored atomically in the entry, O(1) invalidation, optional fixed group lifetime.
- Scheduled active refresh (`ScheduleRefresh`) next to lazy (stale-while-revalidate) refresh.
- `FailSafeRetention`: serve the last committed value after expiry when a reload fails.
- Conditional writes (`CacheEntryOptions.WriteCondition`, `CacheWriteStatus.ConditionNotMet`) and source versions
  (`SourceVersion`, `CacheFactoryResult.WithSourceVersion`): the higher source version wins.
- Consistency window: entries are kept briefly after expiry so an expiry cannot let an older load overwrite newer data.
- Values written by other Redis clients under the library's prefix are never overwritten or removed.
- `LockWaitTimeout` defaults to the full load window; waiters take over when the loading process gives up its lease.
  `GetOrCreateManyAsync` uses per-key leases, so a key is loaded once across processes whether requested alone or in a
  batch.
- Documentation: implementation guide with working examples, error-handling guide (with verified behaviour per failure
  scenario), known limitations, performance characteristics, API reference index, contributing guide, security policy
  and DocFX configuration.
- Initial load (`InitializeAsync`, `CacheInitializationSource`): collections, dictionaries, records, async streams,
  pages, callbacks, JSON streams and files; batched (`Bulk` options), once across instances (`Initialization` options),
  duplicate handling, per-record failure reporting, progress, status and cancellation.
- Lifecycle events (`IRedisCache.Events`): 18 event types, synchronous and asynchronous handlers, bounded per-subscription
  queues, optional remote notifications (`Events` options).
- `UpdateAsync`/`Update` (value or read-modify-write function), `ExistsAsync`/`Exists`, synchronous `GetTimeToLive`,
  `SetTimeToLive` and `Touch`.
- `GetGroupMembersAsync` and `GetGroupTimeToLiveAsync`; `CaptureTagVersionsAsync(CacheEntryOptions)` covering the group.
- Semantic cache: `GetManyAsync`, `SetManyAsync`, `RemoveManyAsync`, `ExistsAsync`, TTL methods, groups
  (`InvalidateGroupAsync`), cached not-found answers and soft tag invalidation.
- Circuit breaker failure-ratio rule (`FailureRatioThreshold`, `MinimumThroughput`, `SamplingDuration`).
- Runtime configuration reload for circuit-breaker, retry, bulk, initialization, event, jitter and failure-policy settings;
  settings that need a restart are logged when changed.
- `CacheFailureReason` and `CacheWriteFailureReason` values `AuthenticationFailed` and `PermissionDenied`.
- Samples: an ASP.NET Core Web API (.NET 8) and a host-less console application (.NET 8 and .NET Framework 4.8.1).
- Semantic caching: double opt-in (`SemanticCacheOptions.AllowSemanticSearch` plus `AllowSemanticMatch` per call),
  per-tenant and per-group policies (`TenantPolicies`, `GroupPolicies`), `SearchAsync` returning several matches with
  prompt, value, similarity and group (`MaxResults`), similarity searches confined to the caller's group, semantic
  warm-up (`InitializeAsync`, one embedding call per batch), and exact-only semantic caching that needs no embedding
  generator and no search module.

### Known issues

- Open defects and unverified configurations are listed in [docs/KNOWN-LIMITATIONS.md](docs/KNOWN-LIMITATIONS.md).
