# Ishanova.Redis.RedisCache: Architecture

| | |
|---|---|
| **Status** | 1.0.0, implemented and tested; not yet released. Verified configurations: [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md). Known limitations: [docs/KNOWN-LIMITATIONS.md](docs/KNOWN-LIMITATIONS.md). |
| **Package** | `Ishanova.Redis.RedisCache`, MIT, Sushil Kumar Singh |
| **Solution** | `Ishanova.Redis.sln` |
| **Frameworks** | One package, multi-targeted `netstandard2.0; net462; net8.0` (§1.7). C#, StackExchange.Redis. |
| **Last updated** | 2026-12-15 |

This is the single authoritative description of how the library works: its goals, public contracts, Redis data
layout, algorithms, concurrency protocols, consistency guarantees, failure handling and design decisions. It describes
the implementation as built. Consumer-facing guides live in [docs/](docs/index.md); start with the
[implementation guide](docs/IMPLEMENTATION-GUIDE.md).

The words "MUST" and "never" state invariants of the implementation. Tests enforce them (§16), and changes that break
them are defects. Contributors: see [CONTRIBUTING.md](CONTRIBUTING.md) for coding standards and the release process.

---

## Contents

1. [Goals, scope and principles](#1-goals-scope-and-principles)
2. [Architecture overview](#2-architecture-overview)
3. [Repository and folder structure](#3-repository-and-folder-structure)
4. [Public API contracts](#4-public-api-contracts)
5. [Configuration and defaults](#5-configuration-and-defaults)
6. [Redis key structures](#6-redis-key-structures)
7. [Entry envelope format](#7-entry-envelope-format)
8. [Lua scripts](#8-lua-scripts)
9. [Algorithms and operation sequences](#9-algorithms-and-operation-sequences)
10. [Concurrency protocols](#10-concurrency-protocols)
11. [Consistency guarantees](#11-consistency-guarantees)
12. [Failure handling](#12-failure-handling)
13. [Complexity and round-trip reference](#13-complexity-and-round-trip-reference)
14. [Observability](#14-observability)
15. [Benchmarks](#15-benchmarks)
16. [Test plan and status](#16-test-plan-and-status)
17. [Extensibility and Dynamic Data Support](#17-extensibility-and-dynamic-data-support)
18. [Design decision record](#18-design-decision-record)

---

## 1. Goals, scope and principles

### 1.1 Goals

- One NuGet package with simple DI setup. Consumers do not implement caching mechanics themselves.
- **O(1) with respect to the number of cached records (N)** for every routine request-path operation. Where O(1) is impossible, the minimum achievable complexity is documented and expensive work is moved off the request path (§13).
- Integrated handling of stampede, penetration, avalanche, consistency, lazy and active cleanup, stale data, distributed coordination, invalidation, races, memory, partial failure, recovery, orphaned metadata and Redis availability.
- Extensible to new caching strategies without redesign (resolver/store layering, §2).
- Correctness, readability, maintainability and performance carry equal weight.

### 1.2 In scope for 1.0.0 (all of it ships; nothing is deferred)

Key-value and object caching, API-response caching (by consumer-chosen keys), group (tag) caching and invalidation, distributed coordination, exact-match LLM caching, semantic caching, stale-while-revalidate, fail-safe, negative caching, TTL jitter, sliding expiration, optional in-process L1, optional exact LRU, active reclamation worker, multi-tenancy, observability.

### 1.3 Key decisions

The decisions that shape the design are recorded, with their reasons, in §18. In short:

- Stable 1.0.0 in one package, with no feature split into add-on packages.
- Redis or Valkey 7.2+ with Lua scripting. The search module (Redis 8, Redis Stack) is needed only for semantic caching.
- Strict tag validation by default. Bounded validation, the L1 cache and exact LRU are opt-in.
- Reads fail open to the data source under a concurrency limit. Failed removes and invalidations always throw.
- Only configurations that pass the test suite are claimed in `docs/COMPATIBILITY.md`.

### 1.4 Mandatory product principles

**PP-1 Unified Caching Solution: one NuGet package, complete cache management.**

- Consumers install **only** `Ishanova.Redis.RedisCache`. Semantic caching additionally needs an embedding provider of the consumer's choice, because that is application-specific.
- The developer experience is limited to four steps: install, configure, register through DI, and call the cache API.
- Every supported caching strategy, protection mechanism, lifecycle task, isolation/sharing mode, distributed coordination mechanism and resilience policy is built into this package.
  - Consumers never implement stampede, penetration, avalanche, cleanup, locking or invalidation algorithms themselves.
  - Optional features are switched on through options, never through extra packages.
- Production-ready defaults (§5) apply out of the box. Every default can be overridden individually.
- Consumers provide **only application-specific information**:
  - data-source factories (callbacks)
  - the cache scope (§1.5)
  - invalidation triggers (`RemoveAsync` / `InvalidateTagAsync` / `InvalidateAllAsync`)
  - tags
  - the embedding provider, when semantic caching is enabled
- The public API stays small (§4). Internal sophistication never leaks into it: no public resolver, store, script, lease or reclaimer types.

**PP-2 Consumer-configurable isolation and sharing.**

- The consumer chooses the cache scope through configuration and public APIs (§6.3). Supported scopes:
  - application-level isolation
  - tenant-level isolation
  - shared namespaces
  - hybrid private/shared caching
  - dedicated Redis instances
- **Isolated per application is the default.** Sharing requires explicit opt-in.
- **Every operation respects the selected scope:** lookup, insertion, refresh, deletion, tag and scope invalidation, locking, pub/sub events, semantic search, membership, LRU and background reclamation.
- Refreshing or invalidating one isolated application **never** affects another application's cache.
- `FLUSHALL`, `FLUSHDB` and `KEYS` are **never** issued by the library. Scope-wide invalidation is logical and O(1) (§9.14). Physical purge is an explicit, scope-prefix-limited, rate-limited maintenance operation (§9.15).

### 1.5 Scope model summary

`isc` is the default `KeyPrefix`. Exact key layouts are in §6.

| Scope | How the consumer selects it | Key space |
|---|---|---|
| Application-isolated (default) | `options.ApplicationId` (defaults to `IHostEnvironment.ApplicationName`) + `options.Namespace` | `isc:a<len>-<ApplicationId>-<Namespace>:…` |
| Tenant-isolated | `cache.ForTenant(id)`; `options.RequireTenant = true` makes non-tenant calls throw | Tenant included in every entry, tag, epoch, lease and semantic scope ID |
| Shared namespace (opt-in) | `options.Sharing = CacheSharing.Shared` + `options.SharedScopeName` + `options.Namespace` (`ApplicationId` must be unset) | `isc:s<len>-<SharedScopeName>-<Namespace>:…`, same for every application that opts in with the same name and namespace |
| Hybrid private/shared | Register several named caches (keyed services), e.g. a private `"orders"` and a shared `"catalog"`; within one cache, `ForTenant` (tenant-private) vs root (shared across that cache's tenants) | Separate scope segments |
| Dedicated Redis instance | Give a named cache its own `ConnectionString` / `ConnectionFactory` | Separate server; the scope rules still apply |

### 1.6 Target frameworks and compatibility (summary)

See §1.7. The library ships one package with three assets (`netstandard2.0`, `net462`, `net8.0`) built from one shared codebase. All features are available on every supported framework.

### 1.7 Target frameworks and compatibility

Legacy enterprise applications are first-class consumers. The dependency facts below were **verified against nuget.org nuspec metadata on 2026-12-14**. Runtime behaviour on each framework is verified by the X-suite (§16.8).

#### 1.7.1 Target frameworks of the package

| Package asset (`lib/…`) | Serves consumers on | Why this asset exists |
|---|---|---|
| `netstandard2.0` | .NET Core 3.1, .NET 5, 6, 7; any other netstandard2.0 platform | The broadest portable asset. Every dependency has a `netstandard2.0` asset (verified). |
| `net462` | .NET Framework 4.6.2, 4.7.x, **4.7.2, 4.8, 4.8.1** | Microsoft recommends an explicit .NET Framework asset rather than relying on `netstandard2.0` facades on .NET Framework, which avoids facade and binding problems in legacy apps. Every dependency has a `net462` (or `net461`) asset (verified). |
| `net8.0` | .NET 8, 9, **10** and later | Uses inbox `TimeProvider`, `System.Text.Json`, `System.Diagnostics.Metrics`, `Task.WaitAsync`, one-shot hashing and `Random.Shared`, with fewer package dependencies and fewer polyfills. |

**Evaluated and not added:**

- **`netstandard2.1`:** its consumers (.NET Core 3.x, .NET 5, Mono/Xamarin/Unity) are already served by `netstandard2.0`. The only API it would contribute here is Brotli, and Brotli is deliberately not used (§7.2, cross-framework interop). It would add a build and test target with no functional gain.
- **`net6.0`:** .NET 6/7 consume the `netstandard2.0` asset. A separate asset would add a conditional compilation branch for a small allocation gain on out-of-support runtimes.
- **`net10.0`:** .NET 10 consumes the `net8.0` asset. No .NET 10-only API is needed. It can be added later without breaking consumers (§18.2, OD-10).

#### 1.7.2 Runtime support matrix

"Verified" means the full test suite passed on that runtime; only verified rows are listed as supported in
`docs/COMPATIBILITY.md`. The other rows are served by the package's assets but have not been run.

| Runtime | Asset used | Status (2026-12-15) |
|---|---|---|
| .NET 10 | net8.0 | **Verified** (10.0.12) |
| .NET 9 | net8.0 | Expected to work; not run |
| .NET 8 | net8.0 | **Verified** (8.0.x) |
| .NET 5, 6, 7 | netstandard2.0 | Expected to work; not run (runtimes not installed) |
| .NET Core 3.1 | netstandard2.0 | Builds with 20 dependency warnings per target (L-3); not run |
| .NET Framework 4.8.1 | net462 | **Verified** |
| .NET Framework 4.6.2, 4.7.2, 4.8 | net462 | Expected to work; not run (in-place framework upgrades need separate machines) |
| .NET Framework ≤ 4.6.1 | — | Not supported: below the dependency floor (Microsoft.Extensions.* 8.x require 4.6.2) |
| Mono / Xamarin / Unity | netstandard2.0 | Not claimed |

#### 1.7.3 Dependency strategy (verified)

**Rule: reference the lowest dependency versions that (a) have assets for every package TFM, (b) have no known vulnerabilities per NuGet Audit and (c) are still in Microsoft support.** Consumers on newer frameworks unify upward automatically.

**Revised 2026-12-16 (owner request before release):** the 8.0 and 9.0 lines of Microsoft.Extensions and System.* left Microsoft support in November 2026, so a floor on them would deploy unpatched assemblies to every .NET Framework and `netstandard2.0` application that does not override them. The floors are now the 10.0 LTS line (10.0.16, supported to November 2028), which still ships net462, netstandard2.0 and net8.0 assets. Trade-off accepted: applications on .NET 8 and on ASP.NET Core 8 receive these 10.0 packages app-locally (verified with the ASP.NET Core 8 sample).

| Dependency | Floor (candidate) | Verified assets of that version | Notes |
|---|---|---|---|
| StackExchange.Redis | **2.13.23** (latest 2.x) | net461, net472, netstandard2.0, net6.0, net8.0, net10.0 | **3.x exists** (latest 3.5.0; adds `RESPite`; floors at Microsoft.Extensions.Logging.Abstractions / System.Text.Json **10.0.13**; no net6.0 asset). See OD-11. |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.16 | net462, netstandard2.0/2.1, net8.0, net9.0, net10.0 | Keyed services |
| Microsoft.Extensions.DependencyInjection | 10.0.16 | net462, netstandard2.0/2.1, net8.0, net9.0, net10.0 | Needed only by the host-less factory (§4.9) |
| Microsoft.Extensions.Options / .ConfigurationExtensions | 10.0.16 | net462, netstandard2.0, net8.0, net9.0, net10.0 | |
| Microsoft.Extensions.Logging.Abstractions | 10.0.16 | net462, netstandard2.0, net8.0, net9.0, net10.0 | |
| Microsoft.Extensions.Hosting.Abstractions | 10.0.16 | net462, netstandard2.0/2.1, net8.0, net9.0, net10.0 | `BackgroundService` |
| Microsoft.Extensions.Caching.Memory | 10.0.16 | net462, netstandard2.0, net8.0, net9.0, net10.0 | L1 |
| Microsoft.Extensions.Diagnostics.HealthChecks | 10.0.16 | net462, netstandard2.0, net10.0 | net8.0 applications use its netstandard2.0 asset |
| **Microsoft.Extensions.AI.Abstractions** | **9.5.0** (first stable) | **net462, netstandard2.0**, net8.0, net9.0 | **Semantic caching is available on every supported framework**, including .NET Framework. Depends on System.Text.Json 8.0.5 for net462/netstandard2.0, raised to 10.0.16 by the floor below. Kept at 9.5.0 deliberately: it is the API embedding providers implement, and a major-version floor would force 10.x on every provider. |
| System.Text.Json | 10.0.16 | net462, netstandard2.0, net8.0, net9.0, net10.0 | **netstandard2.0 / net462 only**; inbox on net8.0 |
| Microsoft.Bcl.TimeProvider | 10.0.16 | net462, netstandard2.0, net8.0 | **netstandard2.0 / net462 only**; inbox on net8.0 |
| System.Diagnostics.DiagnosticSource | 10.0.16 | net462, netstandard2.0, net8.0, net9.0, net10.0 | `Meter`/`ActivitySource`; **netstandard2.0 / net462 only** |
| Microsoft.Bcl.AsyncInterfaces | 10.0.16 | net462, netstandard2.0/2.1 | `IAsyncEnumerable`/`IAsyncDisposable` on legacy targets. **netstandard2.0 / net462 only**, declared directly: as a transitive dependency it was missing for .NET Core 3.1/5/6/7 applications (package tests, 2026-12-16). |

**Development-only:** `PolySharp` 1.17.x (source-generated language polyfills such as `IsExternalInit`, nullable attributes and `required`; ships nothing), `Microsoft.NETFramework.ReferenceAssemblies` 1.0.3 (reproducible `net462` builds; this machine lacks the 4.6.2 targeting pack), `Microsoft.CodeAnalysis.PublicApiAnalyzers`, SourceLink. All with `PrivateAssets=all`.

#### 1.7.4 Shared codebase rules (no duplicated business logic)

- **One source tree compiles for all three TFMs.** `#if` is permitted **only** in `Internal/Compatibility/`, which holds small polyfill helpers: `TaskExtensions.WaitAsync`, `Hashing.Sha256`, `ThreadSafeRandom`, `BufferWriter` helpers, `ValueStopwatch`. It is also permitted in the `.csproj` for conditional package references. Business logic, algorithms, Lua scripts and the envelope format are identical across targets. The release checks scan for `#if` outside the allowed locations (CONTRIBUTING.md).
- **Wire format is framework-neutral:**
  - The envelope (§7) uses explicit little-endian `BinaryPrimitives`.
  - Compression is **Deflate** (`System.IO.Compression.DeflateStream`, available on every target) instead of Brotli, which has no .NET Framework/netstandard2.0 implementation.
  - JSON comes from System.Text.Json on every target.

  An entry written by a .NET Framework 4.7.2 application is readable by a .NET 10 application in the same shared scope, and vice versa (X-04).
- `LangVersion` is pinned to the SDK's current C# version for all targets. Language features that need runtime support (default interface members, static abstract members) are **not used**, because .NET Framework cannot run them. Features that only need attributes or types (`init`, records, nullable annotations, `required`) are enabled through PolySharp.
- `CheckEolTargetFramework=false`, with a comment: supporting end-of-life runtimes is a product requirement, and the SDK's EOL warning would otherwise fail the build under `TreatWarningsAsErrors`.

#### 1.7.5 Feature availability per framework

**All features are available on all supported frameworks.** The differences are in hosting and dependencies, not in functionality:

| Area | Behaviour |
|---|---|
| Caching engine, all strategies, scopes, invalidation, coordination, resilience | Identical on every target |
| DI registration (`AddIshanovaRedisCache`) | Every target, via Microsoft.Extensions.DependencyInjection.Abstractions 8.x |
| Keyed named caches (`[FromKeyedServices]`) | Requires a container that implements keyed services (Microsoft.Extensions.DependencyInjection ≥ 8.0, or a third-party container with keyed support). **Fallback on every target:** `IRedisCacheProvider.GetCache(name)` (§4.9). |
| Background services (reclaimer, capability check, pub/sub) | Run automatically under the Generic Host. **Legacy hosts without the Generic Host** (ASP.NET Web Forms/MVC 5/Web API 2, WCF, Windows Services, WinForms/WPF, console) use the host-less factory `IshanovaRedisCache.Create(...)` (§4.9), which starts and stops the same background services. No separate application is required. |
| Semantic caching | Available on every target (Microsoft.Extensions.AI.Abstractions 9.5.0 has net462/netstandard2.0 assets). **Limitation outside this library:** the consumer's *embedding provider* package must itself support their framework. Several provider integrations are published for modern .NET only, so .NET Framework consumers may need to implement `IEmbeddingGenerator` over their provider's HTTP API. This is documented with an example in `docs/SEMANTIC-CACHING.md`. |
| Performance | The netstandard2.0/net462 assets use polyfills and may allocate more. **No per-framework performance claims.** Benchmarks run per framework (§15). |

#### 1.7.6 Framework and dependency limitations

The limitations L-1 to L-9 (framework floor, end-of-life runtimes, build warnings on old runtimes, `packages.config`
binding redirects, hosting without the Generic Host, embedding providers on .NET Framework, StackExchange.Redis 3.x,
runtime verification of .NET Framework 4.7.2/4.8, Native AOT) are listed with their current verification status in
[docs/KNOWN-LIMITATIONS.md](docs/KNOWN-LIMITATIONS.md), together with the behavioural limitations found in testing.

### 1.8 Non-goals for 1.0.0

- Physically separate Redis instances *within one named cache*. Separation per named cache is supported (§18.2, OD-1).
- Native AOT / trimming compatibility claims (§18.2, OD-3).
- Cross-region replication semantics beyond what Redis itself provides.
- Durable storage: Redis is treated as a cache, so data loss degrades to misses.

---

## 2. Architecture overview

### 2.1 Layering

Every public call goes through a thin view, then a per-cache engine, and reaches Redis through a single command path,
`RedisExecutor`. The names below are the actual internal types (all `internal sealed`). None of them is part of the
public API.

```text
Consumer
  │  IRedisCache · ISemanticCache · IRedisCacheMaintenance · IDistributedCache        (public)
  ▼
Views ─────────────────── RedisCacheView (root and ForTenant views), SemanticCacheView,
                          RedisCacheMaintenance, RedisDistributedCache (IDistributedCache adapter)
  │
CacheContext (one per named cache: options, keys, codecs, executor, background services)
  │
  ├── Operations ──────── EntryReader (Get), EntryWriter (Set), EntryLoader (GetOrCreate, Refresh),
  │                       BulkOperations (batches), Invalidator (Remove, tags, groups, scope epochs),
  │                       EntryOptionsResolver, EntryLifetime (jitter, freshness, retention)
  ├── Semantic ────────── SemanticEngine, SemanticIndex (FT.CREATE / FT.SEARCH), SemanticStore,
  │                       PromptNormalizer, SemanticScope
  ├── Coordination ────── SingleFlight, LeasePolling (distributed lease), FactoryRunner, ReentrancyGuard,
  │                       BackgroundRefreshQueue, EarlyRefreshPolicy (XFetch), ScheduledRefresh
  ├── Tags ────────────── TagValidator (Strict | Bounded), TagVersionStore, TagVersionCache
  ├── Entries ─────────── EntryStore, EntryEnvelopeCodec, EnvelopeLayout, VersionToken, SnapshotCodec
  ├── Cleanup ─────────── MembershipIndex, InvalidationReclaimer, ScopePurger
  ├── Local ───────────── LocalCache (L1), InvalidationBus (pub/sub)
  ├── Eviction ────────── ExactLruTracker (optional)
  ├── Resilience ──────── RedisCircuitBreaker, RedisErrorClassifier, RedisFailure,
  │                       SourceConcurrencyLimiter, FailoverRecoveryJournal
  ├── Serialization ───── PayloadCodec (raw bytes/strings, ICacheSerializer, Deflate), TypeFingerprint
  ├── Keys ────────────── CacheKeyBuilder, EntryKeys, KeySegmentEncoder, StableHash
  ├── Scripts ─────────── LuaScripts (embedded *.lua, loaded once, NOSCRIPT recovery)
  ├── Connection ──────── RedisExecutor (single command path: capability check → breaker → classification),
  │                       RedisConnectionProvider, ServerCapabilityCheck
  └── Diagnostics ─────── CacheMetrics (Meter), CacheActivitySource, Log (LoggerMessage), LogThrottle, BackgroundWork
  ▼
Redis (StackExchange.Redis IConnectionMultiplexer)
```

Hosting: `RedisCacheHostedService` starts the background services under the Generic Host. `RedisCacheRuntime`
(created by `IshanovaRedisCache.Create`) starts the same services without a host. `CacheRegistry` and
`RedisCacheProvider` resolve named caches.

The original design idea of an *index* store and a *context* store survives as a logical separation. The key
resolution (`CacheKeyBuilder`, `SemanticIndex`) and the payload storage (`EntryStore`, `SemanticStore`) are separate
components. Both use the same connection of a named cache (§2.3).

### 2.2 Core design principles

1. **One Redis key per cache record.** Payloads are never grouped into pages.
2. **Every key the library writes has a TTL**, including metadata. Orphans therefore expire by themselves, and no routine operation needs an O(N) scan.
3. **Logical invalidation, physical reclamation later.** Tag invalidation is one O(1) atomic increment. Physical deletion happens in the background (and through TTL) and is never required for correctness.
4. **Correctness never depends on locks.** Distributed leases only reduce duplicate work. Correctness comes from version-conditional writes executed atomically in Lua.
5. **Correctness never depends on application clocks.** Freshness is derived from Redis `PTTL`. Versions and timestamps come from Redis `TIME` inside scripts.
6. **Version checks depend on retained state.** Missing tag versions invalidate entries. Losing a tombstone or fence can let an older load repopulate a key (§11.5).
7. **No multi-key atomicity is assumed across hash slots.** Every multi-key sequence is listed in §11.4 with the reason it is safe.
8. **Every key, channel, stream and index belongs to exactly one scope** and is built only by `CacheKeyBuilder` from the scope segment (§6.1). No code path builds keys by hand, and no command operates outside the caller's scope. `FLUSHALL`, `FLUSHDB` and `KEYS` are prohibited. The release checks scan `src` and the Lua scripts for them, and the command audit (Z-10) confirms at runtime that they are never sent.

### 2.3 Alternatives considered and rejected

The first draft of this design used two physical Redis stores, payload pages, a reverse index and linked-list usage
tracking. An independent review rejected those structures before implementation. The table records why, so the
reasoning is not lost.

| Original proposal | 1.0.0 design | Reason |
|---|---|---|
| Two physical Redis stores (an index store and a context store) | Logical resolver/store layering on one connection per named cache | Two stores mean at least two sequential round trips per read, no atomicity across instances, two dependencies in series for availability, and an index that eviction can make wrong. Physical separation is still possible per named cache. |
| Logical pages of payloads | One key per record. **Paging is reused for metadata:** tag membership is bucketed by expiry time (timing-wheel pages) | Payload pages cause write amplification, hot keys and a shared TTL. Expiry-bucketed metadata pages expire by themselves, which keeps cleanup O(1) amortized. |
| Reverse index (group → members) as the source of truth for invalidation | Tag version counters (logical truth) + membership buckets (physical hint only) | A membership set can be evicted or partially written, and it races with invalidation. Invalidating through it can report success while stale entries remain. A version counter makes invalidation O(1) and exact. |
| Linked-list usage tracking | Optional exact LRU (O(1) Lua over per-partition hash-linked lists). Native eviction by default. | Exact LRU costs extra writes on every read, so it is opt-in. |
| Sorted set of expiration candidates | Native Redis TTL + expiry-bucketed membership | A global sorted set is O(log N), a hot key and a big key. |
| Distributed lock as the safety mechanism | Version-conditional writes in Lua; the lease only reduces duplicate work | Locks expire, and a paused process can resume after its lock has passed to another one. Only a version check at write time is safe. |

**Where plain Redis remains better.** Plain `GET`/`SET` with native TTL is simpler and faster when stale reads until
TTL are acceptable. That covers point reads in latency-critical paths, very high throughput of small values, and
Redis used as more than a cache (counters, queues, streams, rate limiting). The library's lightest path
(`EnableScopeInvalidation = false`, untagged entries) costs one round trip per `Get` and `Set`, but every entry still
carries a versioned envelope (§7). The measured costs are in §15.

---

## 3. Repository and folder structure

```text
Ishanova.Redis/
├── Ishanova.Redis.sln                  # classic .sln format, for older Visual Studio versions (§18.2, OD-2)
├── global.json                         # pins the .NET SDK
├── Directory.Build.props               # shared build settings (CONTRIBUTING.md)
├── Directory.Packages.props            # central package management
├── .editorconfig                       # naming and style rules, enforced in the build
├── README.md                           # introduction, features, installation, quick start (also the NuGet readme)
├── ARCHITECTURE.md                     # this document
├── CHANGELOG.md
├── CONTRIBUTING.md                     # building, testing, coding standards, release process
├── SECURITY.md
├── LICENSE                             # MIT, Sushil Kumar Singh
├── docs/                               # consumer documentation (index: docs/index.md)
│   ├── IMPLEMENTATION-GUIDE.md         # step-by-step configuration with working examples
│   ├── CONFIGURATION.md                # every option, its default and why
│   ├── api/index.md                    # API reference (per-member pages generated by DocFX)
│   ├── ERROR-HANDLING.md               # behaviour of every operation under failure
│   ├── CONSISTENCY.md                  # consumer-facing version of §11
│   ├── PERFORMANCE.md                  # round trips and complexity per operation
│   ├── OPERATIONS.md                   # Redis settings, ACLs, memory, monitoring
│   ├── SEMANTIC-CACHING.md
│   ├── COMPATIBILITY.md                # verified configurations only
│   ├── BENCHMARKS.md                   # measured results only
│   ├── KNOWN-LIMITATIONS.md
│   └── docfx.json, toc.yml, index.md   # documentation site
├── src/
│   └── Ishanova.Redis.RedisCache/      # the library: the only packable project
│       ├── *.cs                        # public contracts: IRedisCache, results, options, enums
│       ├── Semantic/                   # public semantic types
│       ├── Configuration/              # RedisCacheOptions, nested options, defaults, validators
│       ├── DependencyInjection/        # AddIshanovaRedisCache, IRedisCacheBuilder, host-less runtime, health checks
│       ├── Exceptions/                 # RedisCacheException and derived types
│       ├── Serialization/              # SystemTextJsonCacheSerializer (public), PayloadCodec, TypeFingerprint
│       ├── PublicAPI.*.txt             # public API baselines (PublicAPI/net462/ for the .NET Framework asset)
│       └── Internal/                   # everything else (§2.1); Internal/Compatibility/ holds the only #if code
├── tests/
│   ├── Ishanova.Redis.RedisCache.Tests/   # one xUnit v3 project: net10.0; net8.0; net481
│   │   ├── Unit/                          # no Redis needed
│   │   ├── Integration/                   # real Redis: basic, consistency, features, reclaim, scope isolation,
│   │   │                                  # semantic, topology (Cluster, Sentinel), fault injection (Toxiproxy), ACL
│   │   └── Infrastructure/                # TestEnvironment (endpoint discovery), Toxiproxy client, test helpers
│   ├── compatibility/LegacyConsumer/      # consumer build check for .NET Core 3.1 / .NET 5 (X-06)
│   ├── infrastructure/
│   │   ├── test-endpoints.json            # local endpoint file (git-ignored)
│   │   └── wsl/                           # scripts that install and configure the Redis 8 test servers
│   └── results/2026-12-15-wsl2/           # logs of the verification campaign (§16)
├── samples/                            # consumer applications (§3.1); see samples/README.md
│   ├── Ishanova.Redis.RedisCache.Samples.WebApi/    # ASP.NET Core, .NET 8
│   └── Ishanova.Redis.RedisCache.Samples.Console/   # host-less, .NET 8 and .NET Framework 4.8.1
└── benchmarks/
    ├── Ishanova.Redis.RedisCache.Benchmarks/    # BenchmarkDotNet micro-benchmarks (no Redis)
    ├── Ishanova.Redis.RedisCache.LoadTests/     # open-loop end-to-end load generator (HdrHistogram)
    ├── run-load-matrix.sh
    └── results/                                 # raw outputs, committed as produced
```

### 3.1 Packaging and deployment model

- **The entire caching engine is one multi-targeted class library (`netstandard2.0; net462; net8.0`, §1.7), published
  as the single NuGet package `Ishanova.Redis.RedisCache`.** Every caching strategy, protection mechanism,
  isolation/sharing mode, coordination mechanism, resilience policy and background service is in this library.
- **No additional deployable is required.** There is no separate service, worker, sidecar or companion package.
  Background work (reclaimer, capability check, pub/sub subscriber, failover replay) runs as hosted services inside
  the consumer's process, registered automatically by `AddIshanovaRedisCache`. The only external component is the
  Redis server.
- **Hosts without the Generic Host** (classic ASP.NET, WCF, Windows services, WinForms/WPF, console) use
  `IshanovaRedisCache.Create(...)` (§4.9). It runs the same background services inside the process and stops them on
  dispose.
- A consumer that registers through DI but never runs a host or the runtime gets no background services. Correctness
  is unaffected: cleanup falls back to TTL, and the capability check runs on first use.
- **Only the library is packable.** `Directory.Build.props` sets `IsPackable=false`; only the library overrides it.
  Tests, benchmarks, load tests and samples are never packed or shipped.
- **Samples** reference the library project so they build from a clone. Their READMEs show the package reference a
  real application uses instead.

---

## 4. Public API contracts

The API is asynchronous, plus synchronous `Get`, `Set` and `Remove` for code that cannot be asynchronous (implemented with synchronous Redis commands, never by blocking on asynchronous work). Every asynchronous method takes a `CancellationToken`, and all public services are thread-safe singletons. Public types live in namespace `Ishanova.Redis.RedisCache` (semantic types in `Ishanova.Redis.RedisCache.Semantic`). The signatures below are normative. XML docs MUST describe behaviour, thread safety, exceptions, consistency and cancellation semantics.

### 4.1 `IRedisCache`

```csharp
public interface IRedisCache
{
    /// Reads an entry. Never calls a factory.
    ValueTask<CacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default);

    /// Reads an entry, or loads it once per key across callers and processes and stores it.
    ValueTask<CacheResult<T>> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// Overload whose factory can report "not found" (negative caching) and adjust entry options.
    ValueTask<CacheResult<T>> GetOrCreateAsync<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// Forces a reload through the factory (coordinated like GetOrCreate) and stores the result.
    ValueTask<CacheResult<T>> RefreshAsync<T>(
        string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);

    /// Unconditionally stores a value (last writer wins). Write failures are reported in the result.
    ValueTask<CacheWriteResult> SetAsync<T>(
        string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default);

    /// Removes an entry and blocks in-flight loads from re-publishing it. Throws on failure.
    ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// Logically invalidates every entry carrying the tag, in O(1). Throws on failure.
    ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken = default);

    /// Invalidates several tags. Throws CacheInvalidationException listing tags that failed;
    /// tags that succeeded stay invalidated (each tag is independently atomic, the batch is not).
    ValueTask InvalidateTagsAsync(IReadOnlyCollection<string> tags, CancellationToken cancellationToken = default);

    /// Captures current tag versions so a value loaded outside GetOrCreate can be stored with
    /// SetAsync without surviving an invalidation that happened during the load (see §11.2).
    ValueTask<CacheTagSnapshot> CaptureTagVersionsAsync(
        IReadOnlyCollection<string> tags, CancellationToken cancellationToken = default);

    /// Invalidates every entry of a group context in O(1), hard or soft (§9.5a). A fixed-lifetime
    /// context keeps its remaining lifetime.
    ValueTask InvalidateGroupAsync(string group, CancellationToken cancellationToken = default);
    ValueTask InvalidateGroupAsync(string group, CacheInvalidationMode mode, CancellationToken cancellationToken = default);

    /// Registers active refresh: the factory reloads the key now and every interval through the
    /// RefreshAsync path (single-flight, lease, version-checked write, fail-safe) (§9.9a).
    /// Dispose the registration to stop. interval must be shorter than the entry's Expiration.
    IDisposable ScheduleRefresh<T>(string key, Func<CancellationToken, ValueTask<T>> factory,
        TimeSpan interval, CacheEntryOptions? options = null);
    IDisposable ScheduleRefresh<T>(string key,
        Func<CacheFactoryContext, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        TimeSpan interval, CacheEntryOptions? options = null);

    /// Logically invalidates every entry in this cache's scope, in O(1) per epoch shard (§9.14).
    /// On a tenant view, invalidates only that tenant's entries. Never affects other scopes.
    /// Throws CacheInvalidationException if not every epoch shard could be advanced.
    ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default);

    /// Returns a view whose keys, tags, epochs, leases and semantic scope are isolated to the tenant.
    /// Cheap; may be cached by callers.
    IRedisCache ForTenant(string tenantId);

    /// The resolved scope of this cache (read-only; useful for diagnostics and logging).
    CacheScopeInfo Scope { get; }
}

/// Explicit, heavy maintenance operations, registered alongside each named cache (keyed the same way).
public interface IRedisCacheMaintenance
{
    /// Physically deletes keys of this cache's scope (optionally one tenant) using cursor-based SCAN
    /// limited to the scope prefix plus UNLINK, rate-limited and cancellable. Never FLUSHDB/FLUSHALL.
    /// Cost grows with the size of the whole Redis keyspace (SCAN walks it); intended for operators, not request paths.
    ValueTask<CachePurgeResult> PurgeScopeAsync(string? tenantId = null, CancellationToken cancellationToken = default);
}
```

### 4.2 Results

```csharp
public enum CacheResultStatus { Miss, Hit, StaleHit, NotFound }
public enum CacheValueSource { None, RedisCache, LocalCache, Factory }

public readonly record struct CacheResult<T>
{
    public CacheResultStatus Status { get; }
    public CacheValueSource Source { get; }
    public T? Value { get; }                       // default unless Status is Hit or StaleHit
    public bool HasValue { get; }                  // Status is Hit or StaleHit
    public bool IsFailSafe { get; }                // stale value returned because the factory failed
    public CacheWriteResult? WriteResult { get; }  // set when this call ran a factory and attempted a write
}
```

- `NotFound` covers both a cached negative entry (`Source = RedisCache`/`LocalCache`) and a factory that returned `NotFound` (`Source = Factory`).
- When a `GetOrCreateAsync` factory runs and the cache write fails, the loaded value is still returned and the failure is reported in `WriteResult`. The exception policy in §4.6 applies.

```csharp
public enum CacheWriteStatus { Written, SupersededByNewerVersion, Failed, OutcomeUnknown }
public enum CacheWriteFailureReason { None, RedisUnavailable, CircuitOpen, Timeout, PayloadTooLarge, SerializationFailed }

public sealed class CacheWriteResult
{
    public CacheWriteStatus Status { get; }
    public CacheWriteFailureReason FailureReason { get; }
    public Exception? Exception { get; }
    public bool IsSuccess => Status is CacheWriteStatus.Written or CacheWriteStatus.SupersededByNewerVersion;
}
```

`SupersededByNewerVersion` is not a failure: a newer version already exists (§10.2). `OutcomeUnknown` means a timeout or connection loss happened after the command was sent, so the write may or may not have been applied.

### 4.3 Factory contracts

```csharp
public readonly record struct CacheFactoryResult<T>
{
    public static CacheFactoryResult<T> Found(T value);
    public static CacheFactoryResult<T> NotFound();
    // Optional per-result override, e.g. shorter expiration for partial data.
    public CacheFactoryResult<T> WithOptions(CacheEntryOptions options);
}

public sealed class CacheFactoryContext
{
    public string Key { get; }
    public bool HasStaleValue { get; }
    public bool IsBackgroundRefresh { get; }
}
```

**Exceptions thrown by a factory are never cached.**

### 4.4 `CacheEntryOptions`

```csharp
public sealed record CacheEntryOptions
{
    public TimeSpan? Expiration { get; init; }          // hard TTL; with sliding = maximum lifetime
    public TimeSpan? FreshFor { get; init; }            // enables stale-while-revalidate; < Expiration
    public TimeSpan? SlidingExpiration { get; init; }   // mutually exclusive with FreshFor
    public TimeSpan? NotFoundExpiration { get; init; }  // negative-entry TTL
    public IReadOnlyCollection<string>? Tags { get; init; }
    public CacheTagSnapshot? TagSnapshot { get; init; } // SetAsync only; from CaptureTagVersionsAsync
    public bool? UseDistributedLock { get; init; }
    public bool? EnableEarlyRefresh { get; init; }
    public bool? EnableFailSafe { get; init; }          // serve stale/retained value on factory failure (needs FreshFor or FailSafeRetention)
    public TimeSpan? FactoryTimeout { get; init; }
    public string? Group { get; init; }                 // group context (§9.5a); one per key per scope and tenant
    public TimeSpan? GroupExpiration { get; init; }     // lifetime of a group context created by this write; null = until invalidated
    public TimeSpan? FailSafeRetention { get; init; }   // keep the value this long after expiry for fail-safe only (§9.2a)
    public long? SourceVersion { get; init; }           // SetAsync only; higher wins (G-E6)
    public CacheWriteCondition? WriteCondition { get; init; } // SetAsync only: Always | IfNotExists | IfExists
}
```

`CacheFactoryResult<T>.WithSourceVersion(long)` attaches the source version to a loaded value. `CacheWriteStatus.ConditionNotMet` reports an unmet `WriteCondition`; a write rejected because the stored entry has a higher source version reports `SupersededByNewerVersion`; a key holding a value written by another client reports `Failed` with `ForeignValue` (I-17).

Unset values fall back to `RedisCacheOptions.DefaultEntryOptions`. Validation errors throw `ArgumentException` with a message naming the violated rule (§5.3).

### 4.5 `ISemanticCache`

```csharp
public interface ISemanticCache
{
    // Single answer: exact prompt first; similarity only under double opt-in (configuration permits + AllowSemanticMatch).
    ValueTask<SemanticCacheResult<T>> GetOrCreateAsync<T>(
        SemanticCacheRequest request,
        Func<CancellationToken, ValueTask<T>> factory,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);
    ValueTask<SemanticCacheResult<T>> GetOrCreateAsync<T>(           // factory may return NotFound (negative caching)
        SemanticCacheRequest request,
        Func<CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);
    ValueTask<SemanticCacheResult<T>> GetAsync<T>(
        SemanticCacheRequest request, SemanticCacheEntryOptions? options = null, CancellationToken cancellationToken = default);

    // Zero, one or several current answers (prompt, value, similarity, group), best first; never calls a factory.
    ValueTask<SemanticSearchResult<T>> SearchAsync<T>(
        SemanticCacheRequest request, SemanticSearchOptions? options = null, CancellationToken cancellationToken = default);

    // Warm-up: one loader per name and tenant, batches embedded in one generator call each (§9.16).
    ValueTask<CacheInitializationResult> InitializeAsync<T>(
        IAsyncEnumerable<SemanticInitializationRecord<T>> records, SemanticInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null, CancellationToken cancellationToken = default);
    ValueTask<CacheInitializationResult> InitializeAsync<T>(
        IEnumerable<SemanticInitializationRecord<T>> records, SemanticInitializationOptions? options = null,
        IProgress<CacheInitializationProgress>? progress = null, CancellationToken cancellationToken = default);

    // Batches (exact prompts for reads; one embedding call per SetManyAsync).
    ValueTask<IReadOnlyList<SemanticCacheResult<T>>> GetManyAsync<T>(
        IReadOnlyList<SemanticCacheRequest> requests, SemanticCacheEntryOptions? options = null, CancellationToken cancellationToken = default);
    ValueTask<CacheWriteResult> SetAsync<T>(
        SemanticCacheRequest request, T value, SemanticCacheEntryOptions? options = null, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<CacheWriteResult>> SetManyAsync<T>(
        IReadOnlyList<KeyValuePair<SemanticCacheRequest, T>> items, SemanticCacheEntryOptions? options = null,
        CancellationToken cancellationToken = default);
    ValueTask RemoveManyAsync(IReadOnlyList<SemanticCacheRequest> requests, CancellationToken cancellationToken = default);

    ValueTask<bool> ExistsAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default);
    ValueTask<TimeSpan?> GetTimeToLiveAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default);
    ValueTask<bool> SetTimeToLiveAsync(SemanticCacheRequest request, TimeSpan timeToLive, CancellationToken cancellationToken = default);
    ValueTask RemoveAsync(SemanticCacheRequest request, CancellationToken cancellationToken = default);
    ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken = default);
    ValueTask InvalidateTagAsync(string tag, CacheInvalidationMode mode, CancellationToken cancellationToken = default);
    ValueTask InvalidateGroupAsync(string group, CacheInvalidationMode mode = CacheInvalidationMode.Hard, CancellationToken cancellationToken = default);
    ValueTask InvalidateAllAsync(CacheInvalidationMode mode, CancellationToken cancellationToken = default);
    ValueTask InvalidateAllAsync(CancellationToken cancellationToken = default); // scope- (or tenant-) wide, §9.14
    ISemanticCache ForTenant(string tenantId);
}

public sealed record SemanticCacheRequest(string Prompt, string ModelId)
{
    // Every parameter that can change the response (temperature, system prompt hash, tools, …).
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }
}

public sealed record SemanticCacheEntryOptions
{
    public bool AllowSemanticMatch { get; init; } = false; // the caller's half of the double opt-in (D8)
    public double? MinSimilarity { get; init; }             // overrides group, tenant and cache thresholds
    public TimeSpan? Expiration { get; init; }
    public IReadOnlyCollection<string>? Tags { get; init; }
    public string? Group { get; init; }                     // invalidation group and similarity-search boundary
    public TimeSpan? GroupExpiration { get; init; }
    public TimeSpan? NotFoundExpiration { get; init; }
}

public sealed record SemanticSearchOptions
{
    public bool AllowSemanticMatch { get; init; }
    public double? MinSimilarity { get; init; }
    public int? MaxResults { get; init; }                   // 1–100; overrides group, tenant and cache limits
    public string? Group { get; init; }
}

public enum SemanticSearchMode { ExactOnlyNotRequested, ExactOnlyNotPermitted, ExactOnlyEmbeddingFailed, Similarity }

public sealed class SemanticSearchMatch<T>
{
    public string? Prompt { get; }        // normalized stored prompt; null under HashKeys
    public T Value { get; }
    public double Similarity { get; }     // 1.0 for the exact match
    public SemanticMatchKind MatchKind { get; }
    public string? Group { get; }
}

public sealed class SemanticSearchResult<T>
{
    public IReadOnlyList<SemanticSearchMatch<T>> Matches { get; }
    public SemanticSearchMode Mode { get; }
    public CacheFailureReason Failure { get; }
}

public enum SemanticMatchKind { None, Exact, Semantic }

public readonly record struct SemanticCacheResult<T>
{
    public CacheResultStatus Status { get; }
    public CacheValueSource Source { get; }
    public SemanticMatchKind MatchKind { get; }
    public double? Similarity { get; }                    // set for Semantic matches
    public T? Value { get; }
    public bool HasValue { get; }
    public CacheWriteResult? WriteResult { get; }
}
```

### 4.6 Dependency injection

```csharp
// Default cache, injected as IRedisCache. Application-isolated by default:
// ApplicationId defaults to IHostEnvironment.ApplicationName.
services.AddIshanovaRedisCache(options =>
{
    options.ConnectionString = "localhost:6379";
    options.Namespace = "orders";
});

// Shared namespace: explicit opt-in, identical SharedScopeName in every participating application
services.AddIshanovaRedisCache("catalog", options =>
{
    options.ConnectionString = "shared-redis:6379";       // may also be a dedicated instance
    options.Sharing = CacheSharing.Shared;
    options.SharedScopeName = "product-catalog";
    options.Namespace = "v1";                            // also identical everywhere; ApplicationId stays unset
});

// Tenant isolation enforced: calls without ForTenant(...) throw InvalidOperationException
services.AddIshanovaRedisCache("profiles", options =>
{
    options.ConnectionString = "localhost:6379";
    options.Namespace = "profiles";
    options.RequireTenant = true;
});

// Bound from configuration
services.AddIshanovaRedisCache(configuration.GetSection("Ishanova:RedisCache"));

// Named caches: keyed services, injected with [FromKeyedServices("catalog")] IRedisCache
services.AddIshanovaRedisCache("catalog", options => { /* may use a different server */ });

// Optional features via the returned builder
services.AddIshanovaRedisCache(o => { ... })
        .UseSerializer<MyMessagePackSerializer>()          // ICacheSerializer
        .AddSemanticCache(o => { o.Dimensions = 1536; });  // requires IEmbeddingGenerator<string, Embedding<float>> in DI
```

Rules:

- Options are validated at startup (`ValidateOnStart`).
- The connection is either created by the library (from `ConnectionString` or `ConfigurationOptions`, `AbortOnConnectFail = false`) and **disposed by the library**, or supplied through `options.ConnectionFactory = sp => sp.GetRequiredService<IConnectionMultiplexer>()`, in which case it is **never disposed by the library**.
- Hosted services (startup capability check, reclaimer) are registered only when needed.
- `ThrowOnWriteFailure` (default `false`): when `true`, `SetAsync` and factory-population writes throw `CacheWriteException` (carrying the `CacheWriteResult`) instead of only reporting it.

### 4.7 Exceptions

All derive from `RedisCacheException`:

| Exception | When |
|---|---|
| `CacheUnavailableException` | Remove or invalidation could not be confirmed (Redis down, circuit open, timeout). Message states whether the outcome is unknown. |
| `CacheInvalidationException` | `InvalidateTagsAsync` partial failure. Exposes `FailedTags` and `SucceededTags`. |
| `CacheWriteException` | Write failure when `ThrowOnWriteFailure = true`. Exposes `WriteResult`. |
| `CacheReentrancyException` | A factory requested its own key, directly or through a cycle (§10.4). |
| `CacheFactoryTimeoutException` | Factory exceeded `FactoryTimeout` with no stale value available. |
| `CacheSourceOverloadedException` | Degraded-mode limiter queue timeout (§12.3). |
| `CacheConfigurationException` | Server capability check failed (Lua unavailable, version too old, search module missing for semantic). |

### 4.8 Supporting public types

```csharp
public enum CacheSharing { Isolated, Shared }

public sealed record CacheScopeInfo(
    string CacheName, CacheSharing Sharing, string ScopeSegment, string? TenantId);

public sealed record CachePurgeResult(long KeysScanned, long KeysDeleted, TimeSpan Duration, bool Completed);

public interface ICacheSerializer
{
    /// Stable identifier stored (as a fingerprint) in every entry; changing it makes old entries read as misses.
    string Name { get; }
    void Serialize<T>(T value, IBufferWriter<byte> destination);
    T Deserialize<T>(ReadOnlySequence<byte> source);
}
```

### 4.9 Legacy-host entry points (all targets)

```csharp
/// Resolves named caches without keyed-service support in the container.
public interface IRedisCacheProvider
{
    IRedisCache GetCache(string name);              // "" or "default" for the default cache
    ISemanticCache GetSemanticCache(string name);
    IRedisCacheMaintenance GetMaintenance(string name);
}

/// Host-less factory for applications that do not use the .NET Generic Host
/// (ASP.NET Web Forms / MVC 5 / Web API 2, WCF, Windows Services, WinForms/WPF, console).
public static class IshanovaRedisCache
{
    public static RedisCacheRuntime Create(Action<RedisCacheRuntimeBuilder> configure);
}

/// Owns the caches, their connections and their background services. Create one per application
/// (e.g. in Global.asax Application_Start) and dispose it on shutdown.
public sealed class RedisCacheRuntime : IRedisCacheProvider, IDisposable, IAsyncDisposable
{
    public IRedisCache DefaultCache { get; }
    public IRedisCache GetCache(string name);
    public ISemanticCache GetSemanticCache(string name);
    public IRedisCacheMaintenance GetMaintenance(string name);
    public void Dispose();
    public ValueTask DisposeAsync();
}

// RedisCacheRuntimeBuilder exposes the same AddCache(name, options => ...) / AddSemanticCache(...) / UseSerializer(...)
// / UseLoggerFactory(...) / UseEmbeddingGenerator(...) methods as the DI builder.
```

- `RedisCacheRuntime` builds a private `ServiceCollection` through **the same registration code** as `AddIshanovaRedisCache`, so no wiring is duplicated.
- Its hosted services are started by an internal runner. The runner awaits `StartAsync` with a bounded timeout and never blocks a synchronization context; failures are logged and do not throw.
- Disposal stops the services gracefully, with a bounded wait.

`OperationCanceledException` is thrown unchanged when the caller's token is cancelled. XML docs MUST state that a cancelled write or remove may already have been applied, because commands already sent to Redis cannot be recalled.

---

## 5. Configuration and defaults

### 5.1 `RedisCacheOptions` (per named cache)

Every default is a named constant in `Configuration/RedisCacheDefaults.cs` with an XML comment giving its rationale. These defaults are initial engineering choices, not performance claims. Revisit them after §15.

| Option | Default | Rationale |
|---|---|---|
| `ConnectionString` / `ConfigurationOptions` / `ConnectionFactory` | — (one required) | |
| `Sharing` | `CacheSharing.Isolated` | PP-2: isolation is the safe default; sharing is opt-in |
| `ApplicationId` | `IHostEnvironment.ApplicationName` if available, else required; `[A-Za-z0-9_-]{1,64}` | Separates applications that pick the same `Namespace` on the same server. Must stay stable across deployments of the same application. Must differ between applications. |
| `Namespace` | `"default"`; `[A-Za-z0-9_-]{1,64}` | Separates caches within one application (Isolated mode). The charset excludes `{`, `}` and `:`. The scope segment encoding (§6.1) is unambiguous. |
| `SharedScopeName` | required when `Sharing = Shared`; `[A-Za-z0-9_-]{1,64}`; must be unset when `Isolated` | Names the shared key space; all participants must use identical `SchemaVersion` and serializer (mismatches read as misses, §7.2) |
| `RequireTenant` | `false` | When `true`, root (non-tenant) operations throw `InvalidOperationException`, preventing accidental cross-tenant data |
| `ScopeEpochShards` | 16 | Shards of the scope/tenant epoch counter (§9.14). Spreads the per-read epoch check across slots, so no single key is read by every request. |
| `Maintenance.PurgeScanCount` / `Maintenance.PurgeMaxKeysPerSecond` | 1000 / 5000 | Bounds the load of `PurgeScopeAsync` |
| `KeyPrefix` | `"isc"` | Short to save memory per key; identifies library keys in `SCAN`/monitoring |
| `SchemaVersion` | `1` | Bumped by consumers when cached types change incompatibly; old and new deployments coexist without thrashing (§6) |
| `DefaultEntryOptions.Expiration` | 10 min | Moderate default; consumers should set their own |
| `DefaultEntryOptions.NotFoundExpiration` | 30 s | Short enough that newly created records appear quickly; long enough to absorb repeated lookups of missing keys |
| `DefaultEntryOptions.UseDistributedLock` | `true` | Protects the source on cold keys across instances; costs one extra command on a miss only |
| `DefaultEntryOptions.EnableEarlyRefresh` | `false` | Extra source calls should be opt-in |
| `DefaultEntryOptions.EnableFailSafe` | `true` (when `FreshFor` or `FailSafeRetention` set) | Availability: serve known-stale data rather than fail |
| `DefaultEntryOptions.FailSafeRetention` | 0 (off) | Retained values cost memory on every entry; opt-in. The consistency window (below) is kept regardless |
| `DefaultEntryOptions.Group` / `GroupExpiration` | none / none (contexts live until invalidated, renewed like tags) | §9.5a |
| `DefaultEntryOptions.FactoryTimeout` | 30 s | Bounds lease and tombstone lifetimes (§10) |
| `MaxEntryLifetime` | 24 h | Upper bound for every TTL; sizes tag-key TTLs and membership buckets |
| `JitterRatio` | 0.10 | TTL reduced by up to 10%, never extended, so freshness bounds still hold |
| `TagValidation` | `Strict` | D4 |
| `BoundedStaleness` | 1 s | Only used in `Bounded` mode |
| `MaxPayloadBytes` | 1 MiB | Large values block Redis's single command thread and the multiplexer pipeline |
| `CompressionThresholdBytes` | 4 KiB | Below this, compression CPU rarely pays for itself (verify in §15) |
| `MaxTagsPerEntry` | 16 | Keeps the per-read tag check O(1) by bound |
| `MaxTagLength` | 128 chars | Bounds key size |
| `LockWaitTimeout` | unset = the load window: `FactoryTimeout + SourceConcurrency.QueueTimeout + LeaseSafetyMargin` (37 s) | A slow source is still called once across processes. Waiters stop as soon as the holder publishes or gives up its lease (§10.6). A shorter explicit value bounds waiting at the cost of duplicate source calls (still safe, §10.2) |
| `LeaseSafetyMargin` | 5 s | Lease TTL = `FactoryTimeout + SourceConcurrency.QueueTimeout + LeaseSafetyMargin` (the lease is taken before queueing for a source slot) |
| `MaxConcurrentBackgroundRefreshes` | 32 per process | Stops synchronized soft expiry from flooding the source |
| `RefreshFailureBackoff` | 5 s | After a failed background refresh, keep serving stale data without retrying on every request |
| `EarlyRefreshBeta` | 1.0 | Standard XFetch parameter |
| `ThrowOnWriteFailure` | `false` | D6; failures are still reported in results, logs and metrics |
| `CircuitBreaker.ConsecutiveFailureThreshold` | 10 | |
| `CircuitBreaker.BreakDuration` | 10 s | |
| `SourceConcurrency.MaxConcurrentFactoryCalls` | unlimited | Healthy-mode cap on concurrent factory calls per process (§12.3). Consumer-configurable. |
| `SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded` | 32 per process | Applies while the circuit is open (§12.3) |
| `SourceConcurrency.QueueTimeout` | 2 s | |
| `FailoverRecovery.Enabled` / `ReplayWindow` / `JournalCapacity` | `true` / 60 s / 10 000 | §12.3.1 |
| `Reclaim.Enabled` | `true` | Active cleanup |
| `Reclaim.PollInterval` | 5 s | |
| `Reclaim.BatchSize` | 100 | Bounded work per Redis call |
| `Reclaim.ClaimIdleTimeout` | 2 min | Jobs pending longer than this are taken over from crashed workers |
| `Reclaim.BucketCount` | 64 | Membership bucket width = `MaxEntryLifetime / BucketCount` |
| `Reclaim.StreamMaxLength` | 10 000 | Approximate trim of the job stream |
| `LocalCache.Enabled` | `false` | D5 |
| `LocalCache.MaxAge` | 5 s | |
| `LocalCache.SizeLimitBytes` | 64 MiB | |
| `ExactLru.Enabled` | `false` | D7 |
| `ExactLru.Capacity` | required when enabled | |
| `ExactLru.Partitions` | 16 | Spreads load across slots; LRU is exact *within* a partition (§9.10) |

### 5.2 `SemanticCacheOptions`

| Option | Default | Rationale |
|---|---|---|
| `AllowSemanticSearch` | `true` | Cache-level permission for similarity search (first half of the double opt-in). `false`: exact prompts only; no embedding, no vector, no index, no search module and no generator required. |
| `Dimensions` | required when similarity search is permitted | Must match the embedding generator. Checked on first embedding; a mismatch throws `CacheConfigurationException`. |
| `MinSimilarity` | 0.95 (cosine) | Conservative to limit false positives. **Must be tuned per embedding model** (`docs/SEMANTIC-CACHING.md`). |
| `CandidateCount` | 3 | Extra KNN candidates beyond the requested matches (some fail tag validity or content presence) |
| `MaxResults` | 5 | Matches returned by `SearchAsync`, 1–100 |
| `HnswM` / `HnswEfConstruction` | 16 / 200 | Search-module defaults, made explicit |
| `DefaultExpiration` | 1 h | |
| `TenantPolicies` / `GroupPolicies` | empty | Per tenant ID / group name: `AllowSemanticSearch`, `MinSimilarity`, `MaxResults`. Policies only restrict permission; for threshold and limit the call wins, then the group, then the tenant, then the cache. Copied at startup; changes need a restart. |

### 5.3 Validation rules (startup and per call)

- `0 < FreshFor < Expiration ≤ MaxEntryLifetime`.
- `SlidingExpiration` and `FreshFor` are mutually exclusive. With sliding, `SlidingExpiration ≤ Expiration`.
- `EnableFailSafe` requires `FreshFor` or `FailSafeRetention > 0`.
- `FailSafeRetention ≥ 0`; `Expiration + FailSafeRetention ≤ MaxEntryLifetime`; not combined with `SlidingExpiration`.
- `Group`: non-empty, ≤ `MaxTagLength`. `0 < GroupExpiration ≤ MaxEntryLifetime`. Per-result options cannot change tags or the group (they are captured before the factory runs).
- `SourceVersion` and `WriteCondition` are accepted only by `SetAsync` and cannot be cache-wide defaults.
- `LockWaitTimeout`, when set, is > 0. `ScheduleRefresh` requires `0 < interval < Expiration`.
- Tag count ≤ `MaxTagsPerEntry`. Each tag is non-empty and ≤ `MaxTagLength`.
- **`LocalCache.Enabled = true` requires `TagValidation = Bounded`.** An L1 hit cannot meet the Strict guarantee, so this combination fails validation rather than silently weakening it.
- `TagSnapshot` is accepted only by `SetAsync`, and only for the same tags as `Tags`.
- `MinSimilarity` ∈ (0, 1]. `CandidateCount` ∈ [1, 20].
- `Sharing = Shared` requires `SharedScopeName`. `Sharing = Isolated` requires a resolvable `ApplicationId` and rejects `SharedScopeName`.
- Two named caches in one process that resolve to the **same scope segment on the same connection** fail validation, unless both are `Shared` with the same name. This prevents accidental aliasing of what should be private caches.
- `RequireTenant = true`: root operations throw `InvalidOperationException` naming the cache. `ForTenant` rejects empty or whitespace tenant IDs.

---

## 6. Redis key structures

### 6.1 Encoding

`P` = `KeyPrefix`, `S` = `SchemaVersion`. **`N` in the key table below denotes the scope segment**, which is the only place the scope enters a key:

- **Isolated:** `a<len>-<ApplicationId>-<Namespace>`, where `<len>` is the character length of `ApplicationId`. Example: `a6-ordapi-orders`.
- **Shared:** `s<len>-<SharedScopeName>-<Namespace>`, where `<len>` is the character length of `SharedScopeName`. Example: `s15-product-catalog-default`. `ApplicationId` must be unset in this mode (validation fails otherwise); the namespace separates shared caches of the same name.

`ApplicationId`, `Namespace` and `SharedScopeName` are validated against `[A-Za-z0-9_-]{1,64}`. The length prefix makes both encodings unambiguous even though the names may contain `-`: `("ab","c")`, `("a","bc")` and `("a-b","c")` all encode differently. The leading `a` vs `s` guarantees that an isolated segment never equals a shared one. (Before the final campaign the shared segment was `s-<SharedScopeName>` and ignored `Namespace`; data stored under that layout is not read by this version.)

`P` and the scope segment never contain `{`, `}` or `:`. Every key is `P:<scopeSegment>:…`, so a scope's keys share a literal prefix. That allows scope-limited `SCAN MATCH` (§9.15) and Redis ACL key patterns per scope (`docs/OPERATIONS.md`).

**Identifier encoding**, used for entry IDs, tag IDs and semantic document IDs:

- **Readable form** `r:<tenantLength>:<tenant>:<value>`. Used when the UTF-8 length is ≤ 256 bytes and the string contains no `{`, `}` or control characters. The length prefix makes the encoding unambiguous: `("a:b","c")` and `("a","b:c")` produce different IDs.
- **Hashed form** `h:<tenantTag>:<base64url(SHA-256(tenant ‖ 0x00 ‖ value))>`. Used otherwise.
  - `tenantTag` = the first 12 base64url characters of SHA-256(tenant), or `-` for root entries. It lets `PurgeScopeAsync(tenantId)` select a tenant's hashed keys with `MATCH` (§9.15). It is used only for selection; isolation comes from the full hash.
  - SHA-256 collisions are treated as impossible; the original key is not stored.
- The `r:` and `h:` prefixes keep the two forms from ever colliding.

The identifier is wrapped in `{…}`, so Redis Cluster hashes only the identifier. **An entry and its lease always share a slot.** Tags and entries generally do not.

### 6.2 Keys

| Key | Type | TTL | Purpose |
|---|---|---|---|
| `P:N:vS:e:{ID}` | String | logical TTL (jittered) + retention (consistency window + `FailSafeRetention`), capped by a fixed group context's remaining lifetime; tombstone TTL for tombstones | Entry envelope (§7): value, negative entry or tombstone |
| `P:N:vS:l:{ID}` | String | `FactoryTimeout + QueueTimeout + LeaseSafetyMargin` | Distributed lease; value = owner token (GUID) |
| `P:N:t:{TID}` | String (integer) | `MaxEntryLifetime + 1 h`, only ever extended | Tag version (§9.5) |
| `P:N:t:{gID}` | String | renewing: `MaxEntryLifetime + 1 h`, extended on capture; fixed: `GroupExpiration`, never extended | Group-context version (§9.5a). `gID` = `g` + the identifier encoding of the group name, so it never collides with a tag |
| `P:N:m:{TID}:<bucket>` | Sorted set | bucket end + 5 min skew allowance | Membership hint. Member = `e\|<entryKey>\|<entryToken>\|<tagIncarnation>` or `s\|<docKey>\|<docToken>\|<tagIncarnation>`; score = captured tag counter |
| `P:N:ep:{N:ep:<j>}` | String (integer) | `MaxEntryLifetime + 1 h`, only ever extended | Scope epoch shard `j` ∈ [0, `ScopeEpochShards`) (§9.14). Same scripts as tag versions. |
| `P:N:tep:{TEP}:<j>` | String (integer) | same | Tenant epoch shard `j`; `TEP` = identifier encoding of the tenant (§9.14) |
| `P:N:reclaim` | Stream | 7 d, extended on each `XADD` | Reclamation jobs `{tagKey, invalidatedVersion}`; consumer group `reclaimers` |
| `P:N:lru:{N:lru:<i>}` | Hash | `MaxEntryLifetime`, extended on touch | Exact-LRU partition `i` (optional) |
| `P:N:vS:s:{DID}` | Hash | entry TTL | Semantic document: `scope`, `vec`, `content`, `ver`, `meta` |
| `P:N:vS:sx:{DID}` | String | document TTL + tombstone TTL | Semantic tombstone and version fence: holds the document's current token while it lives and for the consistency window after it expires or is removed |
| `P:N:vS:sl:{DID}` | String | lease TTL | Semantic lease |
| `P:N:vS:c:{CID}` | String | ≥ longest referencing document TTL (`PEXPIRE … GT`) | Deduplicated semantic response content |
| Channel `P:N:events` | Pub/sub | — | `k\|<entryKey>\|<version>`, `t\|<tagKey>\|<version>`, `e\|<epochScope>` invalidation events; one channel per scope |
| Index `P:N:vS:semantic-v2` | Search index | — | `FT.CREATE … ON HASH PREFIX 1 P:N:vS:s: FILTER "exists(@vec)"` |

- `TID` = identifier encoding of `(tenant, tagName)`, so tags are tenant-scoped.
- `DID` = `h:` + base64url(SHA-256(scope fingerprint ‖ normalized prompt)), where scope = (tenant, model, parameters).
- `CID` = `h:` + base64url(SHA-256(tenant ‖ 0x00 ‖ serialized response bytes)). Deduplication is never shared across tenants.
- `<bucket>` = ⌊expected hard-expiry time in ms / bucket width⌋, computed from the client clock. Membership is only a hint, and the 5-minute allowance absorbs clock skew.

### 6.3 Scopes, tenancy and sharing

**Scope resolution.** A named cache's scope is fixed at startup from options. A cache view's effective scope is (scope segment, tenant or none). `CacheKeyBuilder` is the **only** component that produces keys, channels, stream names and index names. Every producer method takes the effective scope as a required parameter, so a key without a scope cannot be built.

**What each operation is limited to:**

| Operation | Limited to |
|---|---|
| Get / Set / GetOrCreate / Refresh / Remove | Entry and lease keys under `P:<segment>:`, with the tenant in `ID` |
| `InvalidateTagAsync` | Tag `(segment, tenant, tag)`. A root view's tags and each tenant's tags are distinct. |
| `InvalidateAllAsync` on root view | Scope epoch shards of `<segment>`: **all entries of this scope, including every tenant's**, and nothing outside the scope |
| `InvalidateAllAsync` on tenant view | That tenant's epoch shards only |
| Locking | Lease keys of the scope |
| Pub/sub | Channel `P:<segment>:events`. Subscribers only act on their own scope. |
| Reclaimer | Stream `P:<segment>:reclaim`; only buckets of the scope |
| Exact LRU | Partitions of the scope; capacity is per scope |
| Semantic search | Index `P:<segment>:vS:semantic-v2` (one index per scope, prefix-limited) plus the scope-hash TAG filter that contains the tenant, model and parameters, and the group TAG filter |
| `PurgeScopeAsync` | `SCAN MATCH P:<segment>:*` (optionally further limited to the tenant's identifier) |

**Sharing (opt-in).** Applications configured with the same `SharedScopeName` on the same server share entries, tags, epochs, leases (cross-application stampede protection), events, reclaim jobs and the semantic index. **Invalidating a shared scope affects every participating application by design.** Participants must agree on `SchemaVersion` and serializer; otherwise the type/serializer fingerprint turns mismatches into misses (§7.2), never into wrong data.

**Hybrid private/shared.** An application registers multiple named caches, each with its own scope (e.g. private `"orders"` + shared `"catalog"`). Within one cache, `ForTenant(id)` is tenant-private, and the root view is shared by that cache's tenants. These compose freely, and no operation crosses from one named cache into another.

**Dedicated instances.** Any named cache may point at its own server. Scope rules apply unchanged. Two applications are isolated either by server or by scope segment.

**Authorization.** Scope and tenant isolation isolate *data*. They are not an authorization boundary against code that holds the Redis credentials. Because every scope has a literal key prefix and channel name, `docs/OPERATIONS.md` MUST document Redis ACL rules per application, e.g. `~isc:a6-ordapi-*` and `&isc:a6-ordapi-*`, for deployments that need enforcement between applications.

---

## 7. Entry envelope format

An entry value is a byte string made of a **control block** that Lua scripts can read and patch, followed by binary metadata and the payload.

### 7.0 Version tokens (all versioned keys)

Every versioned value is identified by a **version token = (incarnation, counter)**. This covers entries, semantic documents, tags, scope epochs and tenant epochs.

- **Incarnation:** a random 64-bit value, 16 lowercase hex characters. It is generated by the client (`RandomNumberGenerator`) and passed to every script that may *create* the key, and is used only when the key does not exist.
- **Counter:** starts at 1 and increments on every change.
- **Tokens are compared for equality only.** Never compare them by order, and never derive them from clocks.

**Why (safe version management):** if a key is lost (eviction, expiry, or a failover that drops unreplicated writes) and later recreated, a plain counter or clock value could repeat a token issued before the loss. An old entry or snapshot would then validate again (stale data), or an old loader's compare-and-set would succeed against unrelated new data (ABA). A fresh incarnation makes every recreated key's tokens distinct from all earlier ones with probability 1 − 2⁻⁶⁴ per recreation, independent of server clocks.

### 7.1 Control block (fixed 85 bytes, ASCII, format `2`)

| Offset | Length | Field | Notes |
|---|---|---|---|
| 0 | 2 | Magic `IC` | A value without it was written by another client ("foreign"): never overwritten or removed (I-17) |
| 2 | 1 | Format version `2` | Another format with a readable token (offsets 4–35 are identical in every format) → treated as a miss and replaceable; unreadable → state `invalid`, replaceable |
| 3 | 1 | Kind: `V` value, `N` not-found, `T` tombstone | |
| 4 | 16 | Incarnation, lowercase hex | Set by Lua from ARGV when the key is created; kept on later writes |
| 20 | 16 | Counter, lowercase hex | Assigned by Lua (§8); the client writes zeros |
| 36 | 16 | Created-at, Redis server time in ms, lowercase hex | Assigned by Lua from `TIME`; used only for the sliding-expiration lifetime cap |
| 52 | 1 | Source-version flag: `0` none, `1` present | |
| 53 | 16 | Source version, lowercase hex, sign bit flipped | String order equals numeric order, so Lua compares versions as strings (G-E6) |
| 69 | 16 | Retention ms, lowercase hex | Time the entry is kept after its logical expiry; logically expired once `PTTL ≤ retention` |

The block is hex ASCII so it stays readable in `redis-cli`. Lua compares the incarnation as a string and parses the counter with `tonumber(s, 16)`; counters stay far below 2^53.

### 7.2 Metadata (binary, little-endian via `BinaryPrimitives`), then payload

| Field | Type |
|---|---|
| Metadata length | int32 |
| Original hard TTL ms | int64 |
| Fresh-for ms (0 = no soft expiry) | int64 |
| Sliding ms (0 = none) | int64 |
| Max lifetime ms (sliding cap) | int64 |
| Last factory duration ms (for early refresh) | int32 |
| Type fingerprint (first 4 bytes of SHA-256 of the type's full name) | uint32 |
| Serializer fingerprint (first 4 bytes of SHA-256 of `ICacheSerializer.Name`) | uint32 |
| Captured scope-epoch token, and tenant-epoch token (all-zero for root entries) | 2 × (uint64 incarnation, int64 counter) |
| Payload flags: bit 0 = Deflate-compressed (raw Deflate; `DeflateStream`, available on every target; Brotli is not used because .NET Framework / netstandard2.0 have no implementation, and shared scopes must interoperate across frameworks) | byte |
| Tag count | byte |
| Repeated: tag ID (length-prefixed UTF-8), captured tag token (uint64 incarnation, int64 counter) | |
| Group flag (0 none, 1 present), then group ID (length-prefixed UTF-8) and captured group-context token | byte (+ fields) |
| Payload length | int32 |
| Payload | bytes |

- A truncated or invalid envelope, an unknown format, or a type- or serializer-fingerprint mismatch → treated as a **miss**. The library records a metric and logs at most once per key per minute. The entry is **not** deleted, because during a rolling deployment it may belong to a different version of the application.
- Freshness never reads application clocks. **age = originalTtl − PTTL** (original TTL is the physical TTL, retention included):
  - Fresh while age < freshFor.
  - Stale while freshFor ≤ age and PTTL > retention.
  - Expired (retained) while 0 < PTTL ≤ retention: never served as a hit; served only by fail-safe when `FailSafeRetention > 0` (§9.2a). Reported TTLs (`GetTimeToLiveAsync`) are logical: PTTL − retention.
  - Sliding entries have no fresh/stale distinction.

---

## 8. Lua scripts

Each script is an embedded resource in `Internal/Scripts/`, one per file. Each file starts with a header comment listing KEYS, ARGV, return values and the invariant it protects. Scripts that only read declare `#!lua flags=no-writes`. Scripts are invoked by SHA. A `NOSCRIPT` error triggers one reload and retry, verified by test I-23. Scripts use `redis.call('TIME')` for server time; Redis ≥ 7 uses effect replication, so this is replication-safe.

| Script | KEYS | Behaviour | Returns | Complexity |
|---|---|---|---|---|
| `entry_read.lua` (no-writes) | entry | `GET` + `PTTL` in one atomic step | `{value or nil, pttl}` | O(1) + payload size |
| `entry_write.lua` | entry | Reads the control block (state: `absent`, `foreign`, `invalid` or the token). A foreign value is never overwritten (`foreign`). If the new and the stored entry both carry a source version and the stored one is higher → rejected (`outdated`). Mode `u` (unconditional): always writes. Mode `v` (if-version): writes only if the state equals the expected state, or if the new source version is higher than the stored one (`superseded` otherwise). Mode `n` (if-not-exists): only if no live entry (absent, tombstone, or PTTL ≤ retention). Mode `x` (if-exists): only if a live entry exists (`condition` otherwise). New token: same incarnation and counter + 1, or (ARGV incarnation, 1) if the key was absent. Then `SET value PX ttl`, followed by `SETRANGE` to patch the token and created-at (`TIME`) into the control block. **Does not concatenate the payload in Lua**, to avoid copying it. | `{1, newToken, previousState}` or `{0, '', state, reason}` | O(1) + payload size |
| `entry_remove.lua` | entry | Writes a tombstone (kind `T`, format `2`) with the next token (same rule as above) and tombstone TTL = the consistency window: `max FactoryTimeout + QueueTimeout + LeaseSafetyMargin + 5 s`. A foreign value is left untouched (returns `''`). | new token or `''` | O(1) |
| `entry_delete_if_version.lua` | entry | `UNLINK` only if the control-block token equals the expected token | 1/0 | O(1) |
| `entry_touch.lua` | entry | If the token matches: new TTL = min(sliding + retention, createdAt + maxLifetime + retention − now) via `PEXPIRE` (the client adds the retention). Never extends beyond the maximum lifetime. | 1/0 | O(1) |
| `lease_release.lua` | lease | `DEL` only if value = token | 1/0 | O(1) |
| `tag_capture.lua` (tags and epochs) | tag | If missing: `SET` `"<ARGV incarnation>:<1 as 16 hex>"` PX tagTtl. Otherwise `PEXPIRE … GT` tagTtl. | token | O(1) |
| `tag_invalidate.lua` (tags and epochs) | tag | If missing: `SET` `(ARGV incarnation, 1)`. Otherwise same incarnation, counter + 1. `SET` with PX = max(current PTTL, tagTtl). Keep-lifetime mode (group contexts): an existing key is updated with `KEEPTTL`, so a fixed-lifetime context is never extended. Either way the result differs from every token issued before. | new token | O(1) |
| `group_capture.lua` | group | If missing: create `(ARGV incarnation, 1)` with PX = the group lifetime (fixed `GroupExpiration`, or `MaxEntryLifetime + 1 h` for renewing contexts). If its PTTL exceeds `MaxEntryLifetime` it is a renewing context and is extended with `PEXPIRE … GT`; a fixed context is never extended. | `{token, pttl}` | O(1) |
| `content_put.lua` | content | `SET NX PX`; if the key already exists, `PEXPIRE … GT` | 1 created / 0 extended | O(1) + size |
| `semantic_write.lua` | doc, tombstone | Observed state = the doc's `ver` token if the doc exists, else the tombstone's token if it exists, else "absent". Writes only if the observed state equals the expected one. Then `HSET` the fields with the next token (same rule as entries) and `PEXPIRE`. Sets the fence (`sx`) to the new token with PX = document TTL + tombstone TTL. Refuses (`foreign`) when either key holds data the library did not write. | `{status, newToken}` | O(1) + size |
| `semantic_remove.lua` | doc, tombstone | `DEL` doc; `SET` tombstone = next token after the observed state, with PX tombstone TTL; foreign data is left untouched | token, or empty for foreign data | O(1) |
| `lru_touch.lua` | partition | Moves a node to the head (unlinks it from prev/next, relinks at the head); inserts it if absent | evicted keys (on insert over capacity) | O(1) per operation; O(e) for e evictions |
| `lru_remove.lua` | partition | Unlinks a node | 1/0 | O(1) |

LRU hash fields: `h` (head), `t` (tail), `c` (count), `p:<entryKey>` (prev), `n:<entryKey>` (next).

---

## 9. Algorithms and operation sequences

Notation: **RTT** = one network round trip. Commands sent together in one pipeline count as one RTT when no command depends on another's result. They are **not** atomic unless they run in a single script.

### 9.1 Get (`GetAsync`)

1. If L1 is enabled and has the entry (§9.11) → validate its tags against `TagVersionCache` → return `Source = LocalCache`.
2. Run `entry_read`. In Strict mode, `GetAsync` can prefetch known versions. In the **same** RTT, pipeline `GET`s for the entry's scope-epoch shard and, on a tenant view, its tenant-epoch shard. Both are derivable from the entry key, so they are always known. If the tags are known from options (GetOrCreate), pipeline the tag `GET`s too. Each is an individual `GET`, because `MGET` across slots fails in Cluster.
3. Missing, tombstone, invalid envelope, or type/serializer mismatch → `Miss`, remembering the observed version (0 if absent).
4. Tag validation (§9.6). If invalid → `Miss`, plus fire-and-forget `entry_delete_if_version` (lazy cleanup).
5. Classify freshness from PTTL: Fresh → `Hit`, Stale → `StaleHit`. Kind `N` → `NotFound`.
6. Sliding entry and remaining TTL < 90% of the sliding window → fire-and-forget `entry_touch`. This keeps reads from writing on every request (named constant `SlidingTouchThresholdRatio = 0.9`).
7. If exact LRU is enabled → fire-and-forget `lru_touch`.

### 9.2 GetOrCreate

1. Re-entrance check (§10.4).
2. Get (§9.1).
3. **Hit:** if early refresh is enabled and XFetch says refresh (§9.8) → enqueue a background refresh. Return.
4. **StaleHit:** enqueue a background refresh (§9.9) and return the stale value. Not done when the per-key refresh-failure backoff is active.
5. **Miss / NotFound-expired / invalid:** foreground load through **SingleFlight** (§10.1), keyed by entry key:
   1. If `UseDistributedLock`: `SET lease token NX PX leaseTtl`.
      - Acquired → re-read the entry (another process may have just filled it). If it is now valid, return it.
      - Not acquired → poll `entry_read` together with an `EXISTS` on the lease, with backoff (10 ms doubling to 200 ms, ± jitter). The holder's published value is returned. If the lease disappears without a value (the holder failed, timed out or crashed), the waiters compete for the lease again, so exactly one calls the source next. Only at `LockWaitTimeout` (default: the load window, §5.1) does a waiter load without the lease; this is still safe (§10.2).
   2. Capture the snapshot: `tag_capture` for each tag, the entry's scope-epoch shard and (tenant views) its tenant-epoch shard, pipelined in 1 RTT. **This happens before the factory runs** (§11.2).
   3. Run the factory under a linked token: library timeout `FactoryTimeout` plus a library-owned source. Callers' tokens only stop their own wait (§10.3).
   4. `Found` → `entry_write` in mode `if-version` with the observed version, pipelined with membership `ZADD`s (§9.7), L1 update + publish (§9.11), and `lru_touch`.
      `NotFound` → same, with kind `N` and `NotFoundExpiration`.
      Exception → if a stale value exists (or an expired value retained by `FailSafeRetention`, §9.2a) and fail-safe is enabled, return `StaleHit` with `IsFailSafe = true`; otherwise rethrow (wrapped as `CacheFactoryTimeoutException` on timeout).
   5. Release the lease (`lease_release`, fire-and-forget).
   6. `SupersededByNewerVersion` → return the **factory's own value** to this caller. Later readers get the newer version.

A factory result that arrives after `FactoryTimeout` is **discarded and never written**. Remove protection also depends on retaining the tombstone through the load window (§11.5).

With `CacheFactoryResult.WithSourceVersion`, the write also carries the source version: a load whose data is newer than a concurrently written entry replaces it, and an older one is rejected (G-E6).

### 9.2a Expiration, retention and the consistency window

Every entry is stored for a **retention period** after its logical expiry: physical TTL = logical TTL (jittered) + retention, and the retention is recorded in the control block (§7.1).

- **Consistency window.** Retention covers the load window plus a margin (`max FactoryTimeout + QueueTimeout + LeaseSafetyMargin + 5 s`, 42 s by default). For fixed-lifetime groups, a separate same-slot fence protects a miss observed before the write even if the group caps retention. Protection depends on Redis retaining the relevant version state (G-F2).
- **Fail-safe retention (opt-in):** `FailSafeRetention` adds time during which the expired value can be served **only** when a reload fails or times out and fail-safe is enabled. It is never returned as a hit: `Get` reports a miss, `GetOrCreate` loads.
- A retained entry counts as absent for `WriteCondition.IfNotExists` and `IfExists`, for TTL operations and for reads.
- A fixed-lifetime group context bounds the physical TTL; if no room is left for the retention it is dropped for that entry, which is safe because the context's expiry invalidates every entry an older load could write.

Memory cost: each entry lives for its retention period longer. With default settings that is 42 s per entry (about 7% for a 10-minute TTL); `FailSafeRetention` adds its value on top.

### 9.3 Set

1. Validate and serialize. Payload > `MaxPayloadBytes` → `Failed(PayloadTooLarge)`.
2. Capture versions that the supplied snapshot does not cover. Async capture pipelines the required tags, group and epochs in one RTT. Synchronous capture uses one RTT per required version.
3. `entry_write` applies the write condition and optional source version in one RTT. Membership, publishing and LRU maintenance run in the background.
4. Map the outcome to `CacheWriteResult`. Apply `ThrowOnWriteFailure`.

### 9.4 Remove

`entry_remove` (tombstone) + publish `k|…` + `lru_remove` + L1 eviction. Failure → `CacheUnavailableException`. **Remove failures are never swallowed.** On success the remove is recorded in the failover recovery journal (§12.3.1). `InvalidateAllAsync` is journaled the same way.

### 9.5 Tag invalidation

1. `tag_invalidate` → new token (I, V). **On failure → throw.** On success, record the invalidation in the failover recovery journal (§12.3.1).
2. Best-effort, in the same pipeline: `PUBLISH t|tagKey|I:V`, and `XADD P:N:reclaim MAXLEN ~ StreamMaxLength * tag tagKey incarnation I counter V` + `PEXPIRE` stream.
3. A failure in step 2 does **not** undo the invalidation, which already succeeded logically. It is logged as a warning and recorded in metrics (`reclaim.enqueue.failures`). Memory is then reclaimed by TTL instead. In Bounded mode a lost publish is covered by the `BoundedStaleness` expiry of the local tag cache.

Tag and epoch tokens **never repeat, even across eviction, expiry or failover loss of the key**: a recreated key gets a fresh incarnation (§7.0). No server or client clock is involved.

### 9.5a Group contexts

A **group context** is a named set of entries that is invalidated as a unit, independently of tags.

- **Membership is stored in the entry itself** (the snapshot's group field, §7.2), so it changes atomically with the entry: one `entry_write` inserts, refreshes or relocates the key (writing it under another group moves it), and one `entry_remove` deletes it. A key therefore belongs to at most one group context per scope and tenant at any instant, with no separate index to keep consistent and no cross-slot transaction.
- **Version key:** `t:{g<ID>}`, captured with `group_capture.lua` before the factory runs (G-T4) and validated on every read exactly like a tag (§9.6). `InvalidateGroupAsync` advances it in O(1) (hard or soft); entries captured earlier become invalid at once.
- **Group TTL:** `GroupExpiration` (per call, or the cache default) fixes the lifetime of a context when it is created. A fixed context is never extended; when it expires, every entry that captured it becomes invalid (the recreated context has a new incarnation, §7.0), and no entry of the context is stored longer than the context's remaining lifetime. Without `GroupExpiration`, contexts behave like tags: they are renewed by use and live until invalidated. Invalidating a fixed context keeps its remaining lifetime (`KEEPTTL`).
- **Cleanup:** the entry is recorded in the group's membership buckets (`m:{g<ID>}:<bucket>`) as a hint, like a tag, and the reclaimer deletes invalidated members with `entry_delete_if_version` (§9.7). Buckets expire on their own. Hints are not atomic with the entry and are never the source of truth: a stale hint (the key was relocated or rewritten) fails the version check and is dropped. Entries of an expired fixed context expire with it.
- **Duplicate prevention:** concurrent writers of the same key compete on the entry key itself (version-conditional write, §10.2); only one version, carrying one group, exists at a time.
- Tags and groups are independent: an entry can carry up to `MaxTagsPerEntry` tags and one group; a tag and a group with the same name are unrelated.

### 9.6 Tag validation

An entry is valid only if, **for every tag in its snapshot and for its scope-epoch shard (and tenant-epoch shard)**, the current token exists **and** equals the captured token. Epoch shards are validated exactly like tags. The rules below apply to both.

- **Missing tag or epoch key → invalid.** `tag_capture` guarantees the key existed when the entry was written, so its absence means eviction, expiry or failover loss. A recreated key has a new incarnation, so old snapshots can never match it again.
- **Strict mode.** Async entry reads pipeline known versions and fetch additional versions in a second RTT. Synchronous reads validate each dependency sequentially.
- **Bounded mode:** current versions come from `TagVersionCache`.
  - Entries live for at most `BoundedStaleness`. A cache miss fetches the version from Redis and stores it.
  - The cache is updated by `t|` events.
  - On a pub/sub disconnect, the whole cache is **cleared**, so validation is effectively Strict until it repopulates.

### 9.7 Membership hints and the reclaimer (active cleanup)

- **On write:** for each tag, `ZADD P:N:m:{TID}:<bucket> <capturedTagCounter> <member>`, then `PEXPIREAT` to bucket end + allowance with `GT`. Pipelined and best-effort; a failure only increments `membership.write.failures`.
- **InvalidationReclaimer** (`BackgroundService`, one per process per named cache). It reads **only its own scope's stream** and touches **only its own scope's bucket and entry keys**. For a shared scope, any participating application's reclaimer may process the jobs; they are idempotent.
  1. `XGROUP CREATE … MKSTREAM`; a `BUSYGROUP` reply is ignored.
  2. Loop every `PollInterval`. `XAUTOCLAIM` jobs idle longer than `ClaimIdleTimeout` (crash recovery). Then `XREADGROUP COUNT 10` (non-blocking, because blocking commands would stall the shared multiplexer).
  3. For each job `(tagKey, I, V)`: every member with score < V was captured either under incarnation I with a lower counter, or under an older incarnation. Either way its snapshot no longer matches, so it is invalid. Members captured under an older incarnation with score ≥ V are left to bucket TTL. Enumerate the bucket keys from (now − 1 bucket) to (now + `MaxEntryLifetime` + 1 bucket), at most `BucketCount + 2` keys.
  4. For each bucket, repeat:
     - `ZRANGEBYSCORE bucket -inf (V LIMIT 0 BatchSize`.
     - For each member, run `entry_delete_if_version` (or the semantic equivalent) with the member's recorded entry token. An entry rewritten since then has a different token and is left alone.
     - `ZREM` the processed members.

     Each batch is bounded; the loop yields and honours cancellation between batches.
  5. `XACK`. Reprocessing is idempotent, so duplicate or concurrent workers are wasteful but safe.
- Expiry-candidate identification for everything else is native Redis TTL. Buckets expire on their own, which prunes membership without a worker.

### 9.8 Early refresh (XFetch)

Refresh when `remainingToSoftOrHardExpiry ≤ −lastFactoryDuration × EarlyRefreshBeta × ln(U)`, with U ~ Uniform(0, 1]. Randomness comes from `Random.Shared`. The refresh is enqueued in the background and never blocks the caller.

### 9.9 Background refresh

`BackgroundRefreshQueue`:

- `SemaphoreSlim(MaxConcurrentBackgroundRefreshes)` with try-acquire semantics. When full, the refresh is **skipped**; the stale value keeps being served and the skip is recorded in metrics.
- Runs the same load path as §9.2 step 5, including SingleFlight (deduplicated with foreground loads) and the lease.
- On failure, a per-key backoff marker is stored in a size-bounded `MemoryCache` for `RefreshFailureBackoff`.

### 9.9a Scheduled (active) refresh

`ScheduleRefresh` registers a factory for one key and an interval (`0 < interval < Expiration`). A per-registration loop (started immediately; the first tick warms the cache) ticks every interval ± 10% jitter:

1. Read the entry. If it was written within the last half interval (age = original TTL − PTTL), skip: another process, or a write, refreshed it.
2. Otherwise run the forced-refresh path (`RefreshAsync`): SingleFlight, the lease (§10.6), the snapshot capture, the factory, and the version-checked write. Readers keep receiving the committed value until the new value is written.
3. A failure is logged (event 1207), counted (`cache.scheduled_refresh{result=failed}`) and retried at the next tick; the committed value is untouched.

Disposing the registration, or the cache, stops the loop. With several processes registered for the same key, the source is normally called about once per interval in total. Delegates cannot be shared across processes, so each process that wants active refresh registers its own factory.

### 9.10 Exact LRU (optional)

- Partition = `hash(entryKey) mod Partitions`. Ordering is **exact within a partition**; with `Partitions = 1` it is exact globally (a single hot key — documented trade-off).
- Write → `lru_touch` (insert). When the partition count exceeds `Capacity / Partitions`, the script pops the tail(s) and returns their entry keys. The library then `UNLINK`s them (fire-and-forget, metric).
- Read hit → `lru_touch` (fire-and-forget). Remove → `lru_remove`.
- An entry that expires by TTL leaves a node behind. Since it is no longer touched it drifts to the tail and is popped first; the `UNLINK` of a missing key is a no-op.
- **Documented cost:** each read hit adds one script execution and replicated write. Replica reads are no longer write-free.

### 9.11 L1 local cache and InvalidationBus (optional)

- L1 = `Microsoft.Extensions.Caching.Memory.MemoryCache` with `SizeLimit`.
- It stores **envelope bytes**, not deserialized objects. Each hit deserializes again; that is the documented cost of never sharing mutable object instances between callers.
- Entry lifetime in L1 = min(`LocalCache.MaxAge`, remaining hard TTL).
- `InvalidationBus` subscribes to `P:N:events`. On `k|key|token`, it evicts the L1 entry if the stored token differs (tokens are not ordered; evicting on any difference is the safe choice). On `t|tag|token`, it **removes** that tag from `TagVersionCache`, so the next validation reads Redis. Events can arrive out of order, so applying them as values could install an older token.
- On disconnect or reconnect (`ConnectionFailed` / `ConnectionRestored` events), it clears L1 and `TagVersionCache`.
- Own writes update L1 directly and publish.

### 9.12 Semantic caching

**Lookup:**

1. Build the scope fingerprint = SHA-256 over the length-prefixed (tenant, modelId, parameters sorted by key with ordinal comparison).
2. Normalize the prompt with Unicode NFC normalization and trim outer whitespace. Internal whitespace and case are **not** changed, because either can change meaning.
3. Compute `DID`.
4. **Exact path:** `HGETALL` doc + `GET` tombstone (same slot, pipelined) → validate tags → `GET` content → `Hit` with `MatchKind = Exact`. That is 2 RTT plus tag reads. No embedding call is made.
5. If there is no exact hit and similarity search is enabled by **double opt-in** (the call sets `AllowSemanticMatch`, and the configuration permits it: `AllowSemanticSearch`, the tenant policy and the group policy; policies only restrict):
   - Embed the prompt with `IEmbeddingGenerator` (an external call; it adds latency).
   - `FT.SEARCH P:N:vS:semantic-v2 "(@scope:{<scopeHex>} @grp:{<groupTag>})=>[KNN <K> @vec $v AS dist]" PARAMS 2 v <float32 LE blob> SORTBY dist LIMIT 0 <K> RETURN 5 content ver meta dist prompt DIALECT 2`. `K` = `CandidateCount` for a single-answer lookup, and the remaining `MaxResults` + `CandidateCount` for `SearchAsync`. (The explicit `LIMIT` matters: `FT.SEARCH` returns at most 10 results by default.)
   - `scope` is a TAG field holding the **hex** scope hash, and `grp` a TAG field holding a 32-hex-digit hash of the group name or `none`, so no TAG escaping is needed. A search therefore never leaves its group; a lookup without a group searches only ungrouped documents.
   - Similarity = 1 − cosine distance. Take the first candidate with similarity ≥ `MinSimilarity` whose tags are valid and whose content exists.
   - Return `MatchKind = Semantic` with `Similarity`.
   - `SearchAsync` instead returns every current candidate at or above the threshold (validated and read concurrently), after the exact match if that belongs to the searched group, up to `MaxResults`, each with its stored prompt (absent under `HashKeys`), value, similarity, match kind and group.
6. Content missing → treated as a miss, and the doc is lazily deleted via the version-checked remove.

**Write (on miss), in this order:**

1. Run the factory through SingleFlight and the lease, keyed by `DID`.
2. Serialize the response and compute `CID`.
3. `content_put`. **Content is written first.**
4. `semantic_write` (CAS against the observed doc version and the tombstone), with fields `scope`, `grp`, `content`, `meta`, `ver`, `prompt` (unless `HashKeys`) and `vec`. `vec` is written only where similarity search is permitted and embedding succeeded; where it is not permitted, the prompt is never embedded. Before writing a `vec`, the writer waits for the index to exist (a cached task), because documents written before `FT.CREATE` are only found by the index's background scan.
5. Write membership hints for the tags.

**Failure and removal rules:**

- If embedding fails, the factory result is still returned and still stored for exact matching, but no `vec` is written (metric `semantic.embedding.failures`). A doc without `vec` is still exact-addressable, and the index skips it. This is verified by test S-09; if the module counts it as an indexing failure, that behaviour is documented.
- **Invalidation:**
  - `RemoveAsync(request)` → `semantic_remove`.
  - Tag invalidation behaves as in §9.5.
  - Content is shared per tenant and never deleted directly. It expires once no document extends its TTL. Content is addressed by hash and immutable, so sharing it cannot return another request's data.
- **Scope:** each scope has its own index (`P:<segment>:vS:semantic-v2`, prefix `P:<segment>:vS:s:`; the scope segment includes the namespace in both sharing modes), so a KNN search can only return documents of the caller's scope. The tenant is part of the scope-hash filter. A document's `meta` field carries the same snapshot as an entry (tags + epoch shards), so `InvalidateAllAsync` and tag invalidation apply to semantic results.
- **Search module commands** are sent via `IDatabase.ExecuteAsync`. NRedisStack is not a dependency.
- **Index creation:** idempotent `FT.CREATE` at startup, only when `AllowSemanticSearch` is `true` (an "Index already exists" reply is accepted), with `FILTER "exists(@vec)"` (documents without a vector are not indexed at all) and schema `scope TAG`, `grp TAG`, `vec VECTOR HNSW 10 TYPE FLOAT32 DIM <d> DISTANCE_METRIC COSINE M <m> EF_CONSTRUCTION <ef>`. A dimension mismatch with an existing index → `CacheConfigurationException`. The `-v2` suffix marks the schema with the group tag; an index of the earlier schema is not reused. With `AllowSemanticSearch = false`, no index is created and the search module is not required (the capability check skips it).
- **Warm-up:** `ISemanticCache.InitializeAsync` uses the coordination of §9.16 (one loader per name and tenant, marker, batches, progress); each batch embeds its permitted prompts in one generator call.

### 9.13 Security

- TLS and authentication are configured through StackExchange.Redis options, and credentials are never logged.
- Keys are logged only as an 8-byte SHA-256 prefix. Payloads, prompts and tenant IDs are never logged or used as metric tags.
- `SystemTextJsonCacheSerializer` does not enable polymorphic type-name handling.
- The `MaxPayloadBytes`, tag and key limits bound memory abuse. The negative-cache TTL is short by default. Rate limiting high-cardinality lookups is the consumer's responsibility (documented).

### 9.14 Scope-wide and tenant-wide invalidation (`InvalidateAllAsync`)

This is the logical, O(1) replacement for `FLUSHDB`. It is always limited to one scope.

- Every entry snapshot includes the version of **one** scope-epoch shard, `j = hash(entry ID) mod ScopeEpochShards`, and, for tenant entries, one tenant-epoch shard.
- **Why sharded:** an unsharded epoch key would be read by every request in the scope, creating a single hot key on one Cluster shard.
- **Root view `InvalidateAllAsync`:**
  - Pipelines `tag_invalidate` on all `ScopeEpochShards` scope-epoch keys (default 16 commands, 1 RTT).
  - Returns only when **every** shard advanced. Otherwise it throws `CacheInvalidationException`, which reports the shards that did advance. Each shard is independently atomic; the set is not (§11.6).
  - Then publishes one `e|` event (Bounded mode / L1 clear their epoch caches) and enqueues **no** reclaim job.
- **Tenant view:** the same, on that tenant's epoch shards only.
- **Physical memory** of invalidated entries is released by TTL or eviction. Epoch membership is deliberately not tracked, since that would add one ZSET member per entry. Operators who need memory back immediately use `PurgeScopeAsync` (§9.15).
- Costs:
  - Strict async entry reads pipeline the scope epoch and any tenant epoch. Synchronous reads fetch each separately.
  - Async captures can pipeline epochs, while synchronous `Set` requires one RTT per uncached epoch capture.
  - `InvalidateAllAsync` is O(`ScopeEpochShards`), a configured constant, and independent of N.

### 9.15 Scope purge (`IRedisCacheMaintenance.PurgeScopeAsync`)

An explicit operator action for reclaiming memory immediately. It is never invoked automatically.

1. Performs `InvalidateAllAsync` first, so readers stop seeing entries before deletion begins (correctness does not depend on the purge finishing).
2. `SCAN cursor MATCH P:<segment>:* COUNT PurgeScanCount`, executed **on every primary** in Cluster, then `UNLINK` in batches. Rate-limited to `PurgeMaxKeysPerSecond`, cancellable, and the cursor is reported in progress logs.
3. With `tenantId`, first runs the tenant-view `InvalidateAllAsync`. It then deletes only keys whose identifier encodes that tenant: entries, leases and semantic docs. It matches the readable prefix `{r:<len>:<tenant>:` and the hashed prefix `{h:<tenantTag>:`, and confirms the tenant for readable keys by parsing. Tenant-tag collisions on hashed keys are possible in principle but harmless: the other tenant's entries become misses, never wrong data. Tenant content keys (`c:`) expire by TTL.
4. Leaves epoch and tag keys in place, so monotonic versions are preserved (§9.5). A deleted entry would read as a miss anyway, but keeping the version keys avoids depending on server-time monotonicity. Never uses `FLUSHDB`, `FLUSHALL` or `KEYS`.
5. **Complexity:** O(total keys in the database), because `SCAN` walks the whole keyspace and `MATCH` filters afterwards. This is documented as a maintenance-only cost.

---

### 9.16 Initial load (`InitializeAsync`)

`CacheInitializer` loads a `CacheInitializationSource<T>` (a lazily enumerated stream of `(key, value, options)`
records; §17.3) into the cache.

1. **Skip check.** The completion marker of the load (key `ForInitialization(tenant, name)`, identifier prefix `i:`,
   in the entry key space) is read with the normal entry read, so tags, group, tenant and scope epochs apply. A current
   marker → `Skipped`, without reading the source.
2. **Election.** A lease (`SET NX PX`, `Initialization.LeaseDuration`, renewed every third of it) elects one loader
   per (cache, tenant, name). Other instances poll every 500 ms until the marker appears (→ `Skipped`), the lease
   disappears (→ they try to take over), or `Initialization.WaitTimeout` passes (→ `Failed`). The lease only prevents
   duplicate work: all writes are version-checked (§10.2), so two loaders cannot corrupt data.
3. **Streaming in batches.** Records are buffered up to `Bulk.MaxBatchSize`; up to `Bulk.MaxConcurrency` batches are
   in flight. Each batch captures the version keys once per distinct option set and writes its records in one
   pipeline with the same scripts as `SetManyAsync`. Memory: at most `MaxBatchSize × MaxConcurrency` records, plus one
   string per key when duplicate detection is on.
4. **Logical groups are kept.** Batches are a transport detail. Each record is written with its own `Group` and
   `Tags`, so business groups are independent of how the load was partitioned; nothing groups a whole load together.
5. **Failures.** A record that cannot be stored (no key, invalid options, too large, not serializable, foreign value)
   is reported in `Failures` and the load continues (`CompletedWithErrors`), unless `StopOnRecordFailure`. An
   infrastructure failure (Redis unavailable, circuit open) stops the load with `Failed`: the marker is not written,
   so the next call loads again. Cancellation → `Cancelled`; written records stay (they are valid entries).
6. **Completion.** The marker is written as a not-found entry under the load's default options: it expires with the
   data and is invalidated with its tags, group, tenant or scope.

Measured: 1 000 000 records in 14.2 s on .NET 10 (§15, `tests/results/2026-12-15-final-campaign/20-initial-load-scale.md`).

### 9.17 Lifecycle events (`RedisCacheEvents`)

- **Zero cost when unused.** Each raise site first tests one bit of the subscription mask (`Volatile.Read`); with no
  matching subscription nothing is allocated. Per-key raise sites are guarded the same way (`RaiseKeyEvent`). Work done
  only for an event is also conditional: the write script tells a new value from a replaced one (`Added` vs
  `Updated`, one `PTTL`) only when such a handler is subscribed.
- **Delivery.** Each subscription owns a bounded queue (`Events.QueueCapacity`) and one delivery loop that runs
  without the raiser's `ExecutionContext`. Full queue → the new event is dropped and counted (`DroppedEventCount`,
  log 1801). Handler exceptions are logged (1800) and never reach the cache operation.
- **No recursion.** An `AsyncLocal` flag marks handler execution; events raised by cache calls made from a handler are
  suppressed, so a handler cannot cause an event loop.
- **Sources.** Read, write, remove, refresh and initialization paths raise per-key or cache-wide events; the circuit
  breaker raises `CircuitStateChanged` outside its lock; StackExchange.Redis connection events become
  `ConnectionLost`, `ConnectionRestored` and `Failover`. With `Events.EnableRemoteNotifications`, the existing
  invalidation pub/sub channel (§9.11) also carries removes and invalidations, raised as `Origin = Remote`. With
  `Events.EnableWriteNotifications` (off by default), every successful value write publishes the same `k|<entryKey>|<token>`
  message the L1 eviction uses, with the trailer kind `a` (added) or `u` (updated) instead of `w`; listeners raise
  `Added`/`Updated` with `Origin = Remote` and `Version` = the token. Receivers without the option, and L1, treat `a`
  and `u` like `w`. The write script reports added versus updated only while a local handler or this option needs it.
- **No guarantee beyond at-most-once.** `Expired` is observed by reads only; Redis keyspace notifications are not
  used (they are off by default, server-wide, and also at-most-once). Documented in `docs/EVENTS.md`.

## 10. Concurrency protocols

### 10.1 SingleFlight (in-process)

- `ConcurrentDictionary<string, Lazy<Task<LoadOutcome>>>`. The flight is removed in a `finally` once its task completes, so memory does not grow with key cardinality.
- Waiters use `task.WaitAsync(callerToken)`. Cancellation abandons only that caller's wait.
- An exception propagates to all waiters of that flight. The next call starts a new flight.
- **Late joiners re-read (G-T1).** A flight records when it made its observations. A caller that joins a flight
  started before it arrived does not take a value the flight read earlier: it re-reads (at most twice, then loads by
  itself). Without this rule a read that began after an invalidation completed could return the invalidated value
  (found by the multi-process checker M-02). A completed flight not yet removed is replaced, never joined.

### 10.2 Version-conditional writes

The following comparisons assume the relevant version state survives until the write. See G-F2 for early eviction.

- **Load-then-write** (`GetOrCreate`, `Refresh`, background refresh) writes only if the stored version still equals the version the loader observed **before** loading. A concurrent `Set`, `Remove` (tombstone) or newer load increments the version, so the late writer is rejected with `SupersededByNewerVersion`.
- **Remove (G-E4).** The tombstone carries a different version from the one the loader observed. Its TTL is the load window (`FactoryTimeout + QueueTimeout + LeaseSafetyMargin`) plus 5 seconds.
- **Expiry (G-E5).** A retained entry or group fence prevents an older load that observed absence from storing its result after logical expiry.
- **Source versions (G-E6).** When both versions are available, the higher one wins. Tombstones and absent entries have no source version.
- **Foreign values (I-17):** a value at an entry key that does not start with the `IC` magic, or a key of another Redis type, is never overwritten or removed. Writes report `Failed(ForeignValue)`; removes leave it and log event 1206.
- **Conditional writes:** `WriteCondition.IfNotExists` / `IfExists` are checked and applied in one script; a retained (logically expired) entry counts as absent.
- **Partial reads are impossible:** an entry is one Redis string written by one `SET` (plus a `SETRANGE` of the token in the same script); readers see either the previous complete value or the new one.
- **Lease expiry or loss** (failover, slow process) can only cause duplicate factory calls, never an overwrite of newer data.

### 10.3 Cancellation

| Token | Effect |
|---|---|
| Caller token | Stops the caller's wait. Never cancels a shared factory. |
| Library token (per flight) | `FactoryTimeout` and application shutdown (`IHostApplicationLifetime.ApplicationStopping`) |
| Commands already sent | Cannot be recalled. The XML docs say so explicitly. |

### 10.4 Re-entrance

`AsyncLocal<ImmutableHashSet<string>>` holds the entry keys being loaded in the current async flow. A `GetOrCreate` for a key already in the set throws `CacheReentrancyException`, which would otherwise be a silent deadlock. Sibling keys and parallel flows are unaffected.

### 10.5 Deadlock avoidance rules (implementation MUST)

- Never hold a lease while acquiring another lease.
- No blocking Redis commands (`BLPOP`, `XREAD BLOCK`, `WAIT`) on the shared multiplexer.
- No sync-over-async (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`) anywhere in `src`. Enforced by analyzer rule and review.
- `ConfigureAwait(false)` on every await in library code.
- Every wait has a timeout.

### 10.6 Distributed lease protocol

`SET l:{ID} <guid> NX PX (FactoryTimeout + QueueTimeout + LeaseSafetyMargin)`, taken before the load queues for a source slot. Release with the token-compare script only, always after the write (or after a failure). No extension watchdog is needed, because the queue wait and the factory are bounded, and both are shorter than the lease. The lease is explicitly **not** a correctness mechanism (§10.2): a holder whose lease expired can still only write through the version check.

**Waiting.** A caller that does not get the lease polls the entry and the lease together (§9.2 step 5.1). It returns the published value, or competes for the lease again when the lease disappears without a value, so a failed holder is replaced by exactly one new loader instead of every waiter. `LockWaitTimeout` defaults to the load window, so a holder that is still within its timeouts is never duplicated; only an explicitly shorter `LockWaitTimeout` trades duplicate source calls for bounded waiting.

**Batches.** `GetOrCreateManyAsync` takes the leases of all missing keys, with a re-read of each, in one pipelined round trip. Keys whose lease it holds are loaded with one factory call; keys leased by another load (single-key or batch, in any process) are waited for as above and retried if released. So a key is loaded by one caller at a time across processes, whether requested alone or in a batch.

---

## 11. Consistency guarantees

These statements MUST be reproduced, in consumer-facing wording, in `docs/CONSISTENCY.md` and summarized in `README.md`. "Primary" means the Redis primary that owns the key's slot at the time of the operation.

### 11.1 Single entry

- **G-E1:** Each entry mutation (write, remove, compare-and-delete, touch) is atomic on its primary.
- **G-E2:** A read served by the primary after a write or remove has been acknowledged observes that write or remove, or a later one.
- **G-E3:** A load-then-write never overwrites a version it did not observe, unless it carries a higher source version (G-E6). `SetAsync` without `SourceVersion` or `WriteCondition` is last-writer-wins in Redis arrival order.
- **G-E4:** After `RemoveAsync` returns, no load that started before the call can publish its result (§10.2).
- **G-E5:** An entry's expiry never lets a load that observed an earlier state publish over it: entries are kept for the consistency window after their logical expiry (§9.2a).
- **G-E6:** Among writes that carry source versions, a lower version never replaces a higher one, whatever order they complete in.
- **G-E7:** Readers never see partial data: a value is published by one atomic write after the factory succeeded, and until then readers get the previously committed value (stale or retained values only through fail-safe).
- **G-G1:** A key belongs to at most one group context per scope and tenant at any instant; group membership changes atomically with the entry (§9.5a).

**Application responsibility (committed data).** The cache can only be as correct as what the factory reads and when invalidations are issued. Factories must read **committed** data (not uncommitted rows of an open transaction), and the application must remove or invalidate the affected keys, tags or groups **after** its database transaction commits, not before; invalidating before the commit lets a concurrent load cache the old row again. Supplying a source version (a row version or modification counter) additionally makes concurrent writes order-independent (G-E6). The library cannot observe the database, so these remain the application's contract.

### 11.2 Tag invalidation

**Strict mode:**

- **G-T1:** After `InvalidateTagAsync(tag)` returns successfully, any read **that starts after the return** and is served by the primaries will not return an entry whose snapshot predates the invalidation.
- **G-T2:** The read is **not atomic**. It consists of an entry read and tag reads, which may execute on different shards at different instants, in 1–2 RTTs for async reads or one RTT plus one per version for synchronous reads. It is still safe because a tag's token never returns to an earlier value (§7.0). Any tag read executed after the invalidation sees a token different from every pre-invalidation snapshot. Both reads happen after the read started, so G-T1 holds regardless of their order.
- **G-T3:** A read **concurrent** with an invalidation may return either the old or the new state.
- **G-T4:** `GetOrCreate` captures tag versions **before** calling the factory. A load whose data may predate an invalidation is therefore stored with an older snapshot and is not served to later readers. The loading caller itself still receives its own value.
- **G-T5:** `SetAsync` without a `TagSnapshot` captures versions at the moment of `Set`. A value the application loaded *before* an invalidation and stored *after* it can survive. To prevent this, call `CaptureTagVersionsAsync` before loading and pass the snapshot.

**Bounded mode:**

- **G-T6:** G-T1 holds for reads starting at least `BoundedStaleness` after the invalidation returned, or after this process received the invalidation event, whichever is earlier.
- **G-T7:** L1 hits obey the same bound, additionally capped by `LocalCache.MaxAge`.

### 11.3 Semantic

- **G-S1:** A semantic match is returned only for an identical scope (tenant, model, parameters) and similarity ≥ the threshold. **Semantic correctness (whether the response actually fits the new prompt) depends on the embedding model and threshold, and the library cannot guarantee it.** It is documented as the consumer's tuning responsibility.
- **G-S2:** Content is never shared across tenants.

### 11.4 Multi-key sequences that are not atomic, and why they are safe

| Sequence | Possible interleaving / partial failure | Why safe |
|---|---|---|
| Tag capture → factory → entry write | Invalidation in between | The snapshot is older, so the entry is invalid to readers (G-T4) |
| Entry write → membership `ZADD` | `ZADD` fails | Membership is only a hint; TTL reclaims the entry |
| Tag invalidate → publish / `XADD` | Publish or `XADD` lost | Strict mode is unaffected; Bounded mode is limited by `BoundedStaleness`; reclamation falls back to TTL |
| Entry read → tag reads (Strict) | Tags change in between | G-T2 |
| Content put → doc write | Doc write fails | The content becomes an orphan and expires by TTL |
| Doc read → content read | Content expired or evicted | Miss, plus lazy doc delete |
| Reclaimer `ZRANGEBYSCORE` → delete → `ZREM` | Entry rewritten in between | The delete is version-checked |
| LRU pop → `UNLINK` entry | Entry rewritten in between | The newest write is evicted. That is acceptable LRU behaviour at capacity, and documented. |

### 11.5 Failover, eviction and persistence

- **G-F1:** Replication is asynchronous. A write, remove (tombstone) or invalidation acknowledged by a primary that fails before replicating **can be lost**. `WAIT` is deliberately not used, because it blocks the shared multiplexer connection (§10.5).
  - **Automatic recovery (§12.3.1):** each process replays its own removes and invalidations from the recent window after a failover. Replays can only cause extra misses, never stale data.
  - **Residual risk that no client library can close:** a remove or invalidation issued by a process that itself stops (crash, scale-in) during the failover window, or one older than `FailoverRecovery.ReplayWindow`, may stay lost. Stale data is then possible until TTL. Short TTLs for critical data are documented as the remaining mitigation.
- **G-F2.** Eviction of a tag or epoch invalidates dependent entries upon validation (§9.6). A load that observed absence can restore stale data if Redis evicts an intervening entry, tombstone or version fence before the write. See [eviction policy](docs/OPERATIONS.md#redis-server).
- **G-F3:** Reads go to primaries (`CommandFlags.PreferMaster`, the default). Replica reads are not offered in 1.0.0.

### 11.6 Scope isolation and sharing

- **G-I1:** No operation of an isolated cache reads, writes, locks, publishes to, invalidates, reclaims, evicts (LRU), searches or purges any key, channel, stream or index outside its scope segment.
- **G-I2:** `InvalidateAllAsync`, `InvalidateTagAsync`, `RemoveAsync`, refreshes and purges of one application's isolated cache never change what another application's cache returns. Two applications are isolated whenever their scope segments differ (distinct `ApplicationId`, or distinct `Namespace` within an application) or their servers differ.
- **G-I3:** A tenant view never returns another tenant's data or the root view's data, and tenant invalidation never affects other tenants. Root `InvalidateAllAsync` intentionally covers every tenant of that scope.
- **G-I4:** Shared scopes share all state among participants by explicit opt-in. Participants with incompatible schema or serializer read each other's entries as misses, never as wrong data.
- **G-I5:** `InvalidateAllAsync` is not atomic across epoch shards. After it **returns successfully**, G-T1 applies to every entry of the scope. If it throws, some shards may have advanced: their entries are invalid, and the rest remain valid until a retry succeeds. The call is idempotent to retry.
- **G-I6:** The library never issues `FLUSHALL`, `FLUSHDB` or `KEYS`.

---

## 12. Failure handling

### 12.1 Classification (`RedisErrorClassifier`)

| Error | Breaker counts it | Write result |
|---|---|---|
| `RedisConnectionException`, socket errors | yes | `Failed(RedisUnavailable)`, or `OutcomeUnknown` if already sent |
| `RedisTimeoutException` | yes | `OutcomeUnknown(Timeout)` |
| `OOM command not allowed` | no (server healthy) | `Failed(ServerError)` with OOM noted in the log |
| `NOSCRIPT` | no | Reload and retry once |
| `READONLY` / `LOADING` / `MOVED`-storm during failover | yes | `OutcomeUnknown` |
| `NOAUTH`, `WRONGPASS`, refused `AUTH`/`HELLO` | yes, opens at once | `Failed(AuthenticationFailed)` |
| `NOPERM` (ACL) | no (configuration problem) | `Failed(PermissionDenied)` |
| Other `RedisServerException` | no | `Failed`; logged as Error (likely a bug) |

### 12.2 Behaviour per operation

| Operation | Redis healthy | Redis failing / circuit open |
|---|---|---|
| `GetAsync` | normal | `Miss` (Source `None`), metric; never throws for unavailability |
| `GetOrCreateAsync` | normal | Factory runs under the SourceConcurrencyLimiter; value returned; `WriteResult = Failed(CircuitOpen)` |
| `SetAsync` | `Written` / `Superseded` | `Failed` / `OutcomeUnknown`; throws if `ThrowOnWriteFailure` |
| `RemoveAsync`, `InvalidateTag(s)Async`, `InvalidateGroupAsync`, `InvalidateAllAsync`, `ExistsAsync`, TTL, group listing, `PurgeScopeAsync` | succeed | **Throw** `CacheUnavailableException` / `CacheInvalidationException` |
| `UpdateAsync`, `SetManyAsync` | `Written` / `ConditionNotMet` / `Superseded` | As `SetAsync` |
| `InitializeAsync` | `Completed` / `Skipped` | `Failed` with `Exception`; no completion marker, so the next call loads again |
| `IDistributedCache.Set` | — | Throws `CacheWriteException` (failed or unknown outcome) |
| Background refresh / reclaim / LRU / touch / publish | normal | Skipped; logged + metric |

### 12.3 Circuit breaker and degraded mode

- **Closed → Open** when either rule trips: `ConsecutiveFailureThreshold` classified failures in a row, or a failure
  ratio of at least `FailureRatioThreshold` over the last `SamplingDuration` (divided into buckets) with at least
  `MinimumThroughput` calls. The ratio rule catches servers that fail intermittently, where the consecutive count
  keeps resetting. An authentication failure opens the circuit at once.
- The closed state is read without a lock; a success costs a timestamp read and one interlocked increment.
- Thresholds can change at runtime (options reload); the current state and its timing are kept.
- **Open:** Redis calls are skipped for `BreakDuration`.
- **Half-open:** one probe operation. Success → closed; failure → open.
- Time comes from the injected `TimeProvider` for testability.
- **Source concurrency limits:** factory calls pass through `SourceConcurrencyLimiter`, which applies one of two consumer-configurable limits:
  - `SourceConcurrency.MaxConcurrentFactoryCalls` while Redis is healthy. Default: unlimited, because single-flight already collapses duplicate loads per key, and a default cap could throttle healthy applications unexpectedly.
  - `SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded` while the circuit is open. Default: 32 per process.

  Both are a `SemaphoreSlim` with wait ≤ `SourceConcurrency.QueueTimeout`, otherwise `CacheSourceOverloadedException`. Background refreshes count against the same limiter (in addition to `MaxConcurrentBackgroundRefreshes`). This stops synchronized expiry or a Redis outage from turning into a source outage.

### 12.3.1 Failover recovery journal

Safe, automatic recovery of lost removes and invalidations, wherever technically possible.

- **Journal:** each named cache keeps an in-memory, bounded ring of the removes, tag invalidations and `InvalidateAllAsync` calls **acknowledged in this process** within the last `FailoverRecovery.ReplayWindow`.
  - Defaults: window 60 s (covers typical replication lag plus failover detection); capacity 10 000 entries.
  - Each entry holds the operation and its key/tag/scope, never values.
- **Trigger:** StackExchange.Redis `ConnectionRestored`, `ConfigurationChanged` / `ConfigurationChangedBroadcast` and server-maintenance events for an endpoint owning journaled keys. A reconnect may simply be a network blip, so replay happens on every such event; replay is cheap and harmless.
- **Replay:** re-issue the journaled operations, in order, using the normal scripts:
  - Remove → `entry_remove` (a new tombstone).
  - Tag invalidation → `tag_invalidate`.
  - Epoch invalidation → `tag_invalidate` on its shards.
  - Each replay produces a *new* token, so it can only invalidate or delete. **A replay can never resurrect data or make stale data valid.** At worst it deletes or invalidates a value written after the original operation, which costs one extra miss.
- **Overflow:** if the ring overflowed within the window, entries were dropped, so replay additionally runs `InvalidateAllAsync` for the affected scope or tenants. That is conservative and correct, at the cost of misses across the whole scope.
- Replay failures are logged, counted in metrics (`cache.failover.replays` {result}) and retried on the next trigger while still inside the window.
- Configuration: `FailoverRecovery.Enabled` (default `true`), `FailoverRecovery.ReplayWindow`, `FailoverRecovery.JournalCapacity`.

### 12.4 Startup

`ServerCapabilityCheck` runs as a hosted service, on first use without a host, and on every reconnect:

- `HELLO` (fallback `INFO server`) → version ≥ 7.2, Redis or Valkey. `HELLO` needs no admin rights on any
  StackExchange.Redis version.
- `SCRIPT LOAD` of every script → Lua is available.
- For semantic caching: the search module is present, and the index is created or verified.

Failure → Error log, and the named cache enters the **unsupported** state: every operation behaves as "Redis failing"
(§12.2), and Remove/Invalidate throw `CacheConfigurationException`. A semantic cache configured against a server
without the search module therefore makes the whole named cache unsupported. If Redis is unreachable at startup, the
application still starts (`IshanovaRedisCache.Create` returned in 136 ms with Redis down) and the check runs on first
connect.

### 12.5 Failure scenario matrix (required tests in §16)

| Scenario | Expected behaviour |
|---|---|
| Redis down at startup | App starts; reads fail open; check runs later |
| Timeout during write | `OutcomeUnknown`; no automatic retry (retries amplify outages and confuse version checks) |
| Failover mid-operation | Errors classified; breaker may open; operations recover after the multiplexer reconnects; journaled removes and invalidations are replayed (§12.3.1) |
| Key lost and recreated (eviction / failover) | Fresh incarnation; no old snapshot or loader token can match (§7.0) |
| Lease holder crashes | Lease expires; waiters time out and load themselves |
| Lease expires during factory | Duplicate load possible; version check prevents an older overwrite |
| Reclaimer crashes mid-job | Job re-claimed after `ClaimIdleTimeout`; idempotent |
| Duplicate reclaimers | Consumer group distributes jobs; idempotent |
| Pub/sub disconnect | L1 and tag cache cleared |
| Eviction of entry / tag / membership / LRU / content / doc | Miss / invalid / hint lost / stale node / miss / miss on read. Loss of version state can allow stale repopulation (G-F2). |
| OOM (noeviction) | Writes `Failed`; reads continue; invalidation: `tag_invalidate` on an existing key is allowed (it does not grow memory), a new key may fail → throws |
| Corrupt or incompatible payload | Miss + metric; not deleted |
| Schema change | New `SchemaVersion` → new key space; old entries expire |
| Application restart | No in-process state required for correctness; pending reclaim jobs survive in the stream |


### 12.6 Verified behaviour under failure (2026-12-15)

A probe program exercised every public operation against Redis 8.12.2 while the server was stopped, unreachable
(unresolvable host and a non-routable address), disconnected mid-operation (Toxiproxy), refusing authentication and
slower than the timeout. Results, recorded in `tests/results/2026-12-15-wsl2/62-error-behaviour-findings.md`:

- The contract in §12.2 holds. Reads return a miss with `Failure` set. Read-through returns the factory's value with
  `Source = Factory`. Writes return `Failed`, or `OutcomeUnknown` when the command was sent. Removes, invalidations
  and TTL operations throw `CacheUnavailableException`, with `IsOutcomeUnknown = true` after a mid-operation
  disconnect. The health check never throws.
- No Redis failure was reported as a success, except `IDistributedCache.Set`, which by design reports write failures
  only through logs and metrics unless `ThrowOnWriteFailure` is on.
- Circuit breaker (threshold 3, break 2 s): it opened after 3 failures. Calls then failed in under 1 ms with
  `CircuitOpen`. After the break, exactly 1 of 5 concurrent calls probed Redis. A failed probe reopened the circuit.
  The first successful call came 2 975 ms after Redis returned. While the circuit was open, 40 concurrent read-through
  calls ran 32 factories and 8 got `CacheSourceOverloadedException`.
- With the defaults and Redis down, each of the first 10 calls waited for the StackExchange.Redis timeout (about 5 s
  each). From the 11th call, `CircuitOpen` was returned immediately.

Deviations found by this verification, all **fixed in the final implementation campaign** (2026-12-15) and covered
by regression tests (CHANGELOG.md, docs/KNOWN-LIMITATIONS.md "Resolved in the final campaign"):

- `PurgeScopeAsync` could leak a raw `RedisTimeoutException` (its `SCAN` bypassed `RedisExecutor`).
- Authentication failures looked like outages; now `AuthenticationFailed`, logged, and the circuit opens at once (X-20).
- `NOPERM` was reported inconsistently and the health check said `Healthy`; now `PermissionDenied` everywhere and
  `Unhealthy` (X-21).
- Calls could exceed their timeout by about 1 s; now a 200 ms heartbeat on owned connections (X-23).
- Semantic cache: the first reload after `InvalidateAllAsync` was discarded (S-21).

---

## 13. Complexity and round-trip reference

N = cached records. T = tags per entry (≤ `MaxTagsPerEntry`, a constant). k = members of one tag. P = payload bytes. B = `BucketCount`. All Redis commands used on request paths are O(1) or O(P) in Redis's own documentation, except where noted.

These estimates describe warm asynchronous paths. For synchronous operations, validation and capture run sequentially as described in [PERFORMANCE.md](docs/PERFORMANCE.md).

| Operation | Complexity w.r.t. N | RTT (Strict) | RTT (Bounded) | Notes |
|---|---|---|---|---|
| Get, no tags or group | O(1) | 1 | 1–2 | + O(P) transfer/deserialization |
| Get, dependencies known | O(T) | 1 | 1–2 | Bounded misses require a version batch |
| Get, additional dependencies | O(T) | 2 | 1–2 | |
| Get, L1 hit | O(T) | unavailable | 0–1 | One batch if versions are missing |
| GetOrCreate hit | O(T) | as Get | as Get | |
| GetOrCreate miss | O(T) | read 1 + lease/re-read/capture 1 (pipelined) + write 1 = **3** (+ waits) | same | Without the lease: read + capture + write = 3 (capture skipped when there is nothing to capture) |
| GetOrCreateMany miss (m keys) | O(m·T) | read 1 + leases/re-reads 1 + capture 1 + write 1 (each pipelined over the batch) | same | Contended keys add polling round trips |
| Invalidate group | **O(1), independent of N and group size** | 1 | 1 | Same as a tag; plus 1 key read per entry read when the entry has a group |
| Scheduled refresh tick | O(T) | read 1, then as a forced refresh | same | Per registration, per interval |
| Set | O(T) | 1–2 | 1–2 | One write plus any required capture batch |
| Remove | O(1) | 1 | 1 | |
| Invalidate tag | **O(1), independent of N and k** | 1 | 1 | |
| `InvalidateAllAsync` (scope or tenant) | **O(E)**, E = `ScopeEpochShards` (configured constant); independent of N | 1 (pipelined, not atomic) | 1 | Replaces `FLUSHDB` |
| Epoch validation per read | O(1) | +0 (prefetched) | +0–1 | Included in the Get rows |
| `PurgeScopeAsync` | O(total keys in DB): `SCAN` walks the keyspace | many, rate-limited | | Maintenance only; never on request paths |
| Physical reclamation of a tag | **Θ(k)**, unavoidable; amortized O(1) per entry; background | — | — | Every key must be touched once. Lower bound. |
| Expiry-candidate identification | amortized O(1) per key (native Redis expiry) | — | — | No sorted set |
| Membership pruning | O(1) per bucket (bucket TTL) | — | — | |
| Exact LRU touch / insert / remove | O(1) | +0 (fire-and-forget) | +0 | Extra server work + replication per read |
| Semantic exact match | O(1) + O(T) | 2–3 | 2–3 | Document and fence, optional validation, then content |
| Semantic similarity match | HNSW plus candidate processing | exact lookup + search + candidate reads | same | Embedding is separate. Each candidate may add validation and content reads. |
| Orphan repair scan | none in normal operation | — | — | All keys have TTLs; no `SCAN` path exists in 1.0.0 |

**Big-O is not runtime.** At this scale, sequential round trips, bytes transferred, script execution time and hot keys dominate. The §15 benchmarks measure those; this table makes no latency claims.

---

## 14. Observability

- **Meter** `Ishanova.Redis.RedisCache`:
  - Counters: `cache.failover.replays` {result}, `cache.source.rejected` {mode}, `cache.requests` {operation, result}, `cache.factory.calls` {trigger: foreground|background|early}, `cache.stampede.coalesced`, `cache.writes` {status, reason}, `cache.invalidations` {result}, `cache.tag.validation.rejections`, `cache.payload.invalid` {reason}, `cache.reclaim.entries`, `cache.reclaim.enqueue.failures`, `cache.membership.write.failures`, `cache.background_refresh.skipped`, `cache.lru.evictions`, `cache.semantic.lookups` {match}, `cache.semantic.embedding.failures`, `cache.scheduled_refresh` {result: refreshed|skipped_recent|failed}. `cache.invalidations` adds result `foreign_value`; `cache.writes` adds status `ConditionNotMet`.
  - Histograms: `cache.operation.duration` {operation}, `cache.factory.duration`.
  - Observable gauges: `cache.circuit.state`, `cache.l1.size_bytes`, `cache.reclaim.pending`.
  - Every metric carries the tags `cache.name` (the DI name of the cache) and `cache.sharing` (isolated/shared). Both are bounded by configuration.
  - **No keys, tenants, tags or prompts as metric tags.**
- **ActivitySource** `Ishanova.Redis.RedisCache`: spans for GetOrCreate, the factory, invalidation and semantic search.
- **Logging** through source-generated `[LoggerMessage]` methods in `Internal/Diagnostics/Log.cs`, with event IDs grouped by area.

---

## 15. Benchmarks

Only results produced by the harness are published. There are no estimated numbers. Raw outputs are in
`benchmarks/results/<date>-<env>/`, and [docs/BENCHMARKS.md](docs/BENCHMARKS.md) indexes them with their environment.

**Harness.**

- **Micro** (`benchmarks/Ishanova.Redis.RedisCache.Benchmarks`, BenchmarkDotNet, no Redis): key building, payload
  encoding and decoding, envelope encoding and decoding, SingleFlight. Allocations are reported.
- **End-to-end** (`benchmarks/Ishanova.Redis.RedisCache.LoadTests`): open-loop constant arrival rate, to avoid
  coordinated omission. Latency is measured from the intended start time and recorded with HdrHistogram. Redis CPU,
  commands per operation (including commands inside Lua scripts) and bytes per record are recorded from `INFO`.

| ID | Scenario | Status (2026-12-15) |
|---|---|---|
| B0 | Raw StackExchange.Redis `GET` / `SET PX` (baseline) | Run |
| B1 | Library Get / GetOrCreate, no tags | Run |
| B2 | Tags, Strict | Run |
| B3 | Tags, Bounded | Run |
| B4 | L1 enabled | Run |
| B5 | Exact LRU enabled | Not run |
| B6 / B7 | Semantic exact path / similarity path | Not run |
| B8 | Tag invalidation + reclaimer under load | Not run |
| R1 | HybridCache and FusionCache baselines | Not run |

**Results.** Measured on one machine, with Redis in WSL2 on the same host (not a real network), 100 000 records,
256 B payloads, Zipf 0.99, 95 % reads, 5 000 operations/s:

| Scenario | p50 µs | p99 µs | Redis commands/op | Redis bytes/record |
|---|---|---|---|---|
| B0 raw StackExchange.Redis | 146 | 314 | 1 | 406 |
| B1 library, no tags | 164 | 422 | 4.25 | 564 |
| B2 three tags, Strict | 334 | 758 | 8 | 1 165 |
| B3 three tags, Bounded | 171 | 432 | 3.88 | 1 165 |
| B4 three tags, Bounded, L1 | 18 | 440 | 2.02 | 1 166 |

What these show about the design:

- The cost of the versioned envelope and scope epoch on an untagged read is about 18 µs at the median, plus
  about 160 bytes per record.
- Strict tag validation doubles the median, because it reads the tag versions in a second round trip (§9.6). Bounded
  mode removes that round trip, which costs a bounded staleness window.
- The L1 cache serves most reads from process memory.

The full matrix (17 runs; every run had 0 failed and 0 dropped operations) and the caveats are in
[docs/BENCHMARKS.md](docs/BENCHMARKS.md). The runs were made before three later fixes. Those fixes change only startup
work and semantic lookups, which the measured scenarios do not use. No pass/fail performance thresholds are set for
1.0.0.

---

## 16. Test plan and status

### 16.0 How tests run, and their status

All tests are in one project, `tests/Ishanova.Redis.RedisCache.Tests` (xUnit v3), which targets `net10.0`, `net8.0`
and `net481`. Unit tests need nothing. All other tests find their servers through `TestEnvironment`, from environment
variables or from the git-ignored `tests/infrastructure/test-endpoints.json`:

| Variable | Needed by |
|---|---|
| `ISHANOVA_TEST_REDIS` | integration, scope, fault-injection and ACL tests (standalone server) |
| `ISHANOVA_TEST_REDIS_SECOND` | dedicated-instance tests (Z-07) |
| `ISHANOVA_TEST_REDIS_SEARCH` | semantic tests (server with the search module) |
| `ISHANOVA_TEST_REDIS_CLUSTER` | Cluster tests |
| `ISHANOVA_TEST_REDIS_SENTINEL` | Sentinel tests |
| `ISHANOVA_TEST_TOXIPROXY` | fault-injection tests |

**Pending is not passing.** When a test's server is not configured, the test calls `Assert.Skip` with the reason
`Pending infrastructure: <category> (<variable>)`. It shows as skipped, never as passed. A test that runs and fails is
always a failure. Tests are never weakened or replaced with placeholders to make a run green.

**Status (final verification after the semantic and scope changes, 2026-12-15).** On the final code, with
StackExchange.Redis 2.13.23: 254 of 255 tests passed on .NET 10 and on .NET 8, and 248 of 249 on .NET Framework 4.8.1
(six tests do not target .NET Framework); 0 failed. The one skip in each run is X-20 (wrong password), which needs a
server that rejects unauthenticated connections: it ran separately against one and passed on all three runtimes. With
StackExchange.Redis 3.5.0 the same counts passed on all three runtimes (U-06 no longer races; it was made
deterministic). New: S-30 to S-37 (every Shared/Isolated × semantic ON/OFF combination, double opt-in, multi-result
search with prompts, scores and groups, group and tenant boundaries, policies, semantic warm-up, `HashKeys`), U-20 and
U-21 (semantic option validation and binding), a shared-namespace test in Z-05, and the planned U-04, U-11 to U-15,
S-05, S-07, I-22, I-28 and F-05. Logs: `tests/results/2026-12-15-final-campaign/7*-*.log` and `8*-*.log`.

**Status (first run of the final implementation campaign, superseded by the paragraph above).** On the final code: 203 tests passed on .NET 10 and on .NET 8, and
197 on .NET Framework 4.8.1, with StackExchange.Redis 2.13.23. X-20 (wrong password) is skipped in normal runs because it
needs a server that rejects unauthenticated connections; it ran separately against one and passed on all three
runtimes. With StackExchange.Redis 3.5.0 the same counts passed, except one failure of the timing-sensitive unit test
U06 on .NET Framework, which passed on repetition (docs/KNOWN-LIMITATIONS.md). New in this campaign: unit tests C-01 to
C-24 and U-05, U-07, U-09; initial load N-01 to N-14 and N-20; events E-01 to E-11; API completion A-01 to A-06, D-01,
D-02, T-01 and the limitation tests L-2 to L-6; semantic S-20 to S-26; failure classification X-20 to X-22; timeout bound
X-23; multi-process M-01 to M-03 and X-04. Logs: `tests/results/2026-12-15-final-campaign/`.

**Status (verification campaign of 2026-12-15).** The campaign ran on Redis 8.12.2 (standalone, Cluster with 3
primaries and 3 replicas, Sentinel, search module, Toxiproxy) in WSL2. Its logs are in
`tests/results/2026-12-15-wsl2/`.

- **110 of 110 tests passed** on .NET 10, .NET 8 and .NET Framework 4.8.1. They passed with StackExchange.Redis
  2.13.23 (RESP2, and RESP3 on .NET 10) and with StackExchange.Redis 3.5.0. No skips.
- Defects found during the campaign were fixed and every affected test was rerun (see `CHANGELOG.md`, "Fixed before release").
- The error behaviour of every public operation was verified separately with a probe program against stopped,
  unreachable, disconnecting, authentication-failing and slow servers. Results and open findings:
  [docs/ERROR-HANDLING.md](docs/ERROR-HANDLING.md), [docs/KNOWN-LIMITATIONS.md](docs/KNOWN-LIMITATIONS.md).

**Not yet covered.** Some planned tests have no dedicated test yet, or could not run in the test environment:

| Tests | Status |
|---|---|
| U-04, U-11 to U-15, S-05, S-07, I-28, F-05 | Implemented and passing. F-05 ran 12 000 random operations under `maxmemory` with `allkeys-lru` (about 600 checked hits, 1 243 invalidations, about 2 400 evicted keys): 0 reads returned data invalidated before they started. U-03 (jitter bounds) is covered by N-13. |
| I-22 | Implemented for the missing search module (health reports `ServerUnsupported`; exact-only semantic caching works). Lua disabled through `rename-command` and old server versions were not tested: no such server in the environment. |
| I-27 (failover journal replay), Z-08 (partial `InvalidateAllAsync` failure in Cluster) | Not implemented. I-27 needs a controlled failover that loses an acknowledged write; Z-08 needs one Cluster shard unreachable through a proxy, but Cluster clients follow the nodes' announced addresses and bypass Toxiproxy. Neither could be built in this environment without changing the library. |
| X-01, X-08 | Covered by running the whole suite, semantic tests included, on `net481`, `net8.0` and `net10.0` |
| X-02, X-03 (classic host under a `SynchronizationContext`; container without keyed services) | Not run as specified. Host-less use was verified with the console sample on .NET Framework 4.8.1. |
| P-01 to P-05, X-07 (packing, package contents, `packages.config`) | Run 2026-12-16 from a local feed; passed after one packaging fix (docs/COMPATIBILITY.md, "Package installation"). SourceLink not configured: no source repository yet. |
| Z-10 (command audit) | Run as a script (`tests/infrastructure/wsl/10-command-audit.sh`): no `FLUSHALL`, `FLUSHDB` or `KEYS`, and no key outside the cache's prefix |
| Redis 7.2, Valkey, Redis Stack; .NET 5–7, .NET 9, .NET Core 3.1, .NET Framework 4.6.2–4.8 | Not installed in the test environment |

The tables below are the test plan. Test method names in the test project start with these IDs (for example
`U08_CircuitBreaker_FailedProbeReopens`).

### 16.1 Unit (U)

| ID | Covers |
|---|---|
| U-01 | Key encoding: readable/hashed boundary, length-prefix collision cases, brace and control-character handling, hash-tag placement, namespace validation |
| U-02 | Envelope round trip for V/N/T, flags, tags, compression; truncated / garbage / unknown format → invalid |
| U-03 | Jitter: never above the configured TTL; bounds respected |
| U-04 | Freshness from PTTL, including −1, −2, 0 and boundary values |
| U-05 | XFetch: never refreshes when disabled; probability increases toward expiry |
| U-06 | SingleFlight: 1 factory call for N concurrent callers; exception fan-out; removal after completion; caller cancellation isolation; timeout discards late results |
| U-07 | Re-entrance: direct and indirect cycles throw; parallel siblings succeed |
| U-08 | Circuit breaker transitions with `FakeTimeProvider` |
| U-09 | SourceConcurrencyLimiter limits and queue timeout |
| U-10 | Every validation rule in §5.3, including L1 + Strict rejection |
| U-11 | Serializer round trip; type-fingerprint mismatch → miss |
| U-12 | Prompt normalization and scope fingerprint determinism (parameter order independence) |
| U-13 | Cosine distance → similarity, threshold edges |
| U-14 | Write-result mapping and `ThrowOnWriteFailure` |
| U-15 | Metrics emitted with bounded tags only (`MeterListener`) |
| U-16 | Error classification table (§12.1) |

### 16.2 Integration (I), each across the matrix

| ID | Covers |
|---|---|
| I-01 | Get/Set/Remove round trip; TTL within jitter bounds |
| I-02 | Version-conditional write rejects a stale writer (`SupersededByNewerVersion`) |
| I-03 | Remove during an in-flight GetOrCreate → no resurrection |
| I-04 | Strict tag invalidation is visible to reads starting after return; post-invalidation writes are valid |
| I-05 | Invalidation during factory execution → result not served to later readers (G-T4) |
| I-06 | Deleted or expired tag key → entries invalid |
| I-07 | Bounded mode: visibility within `BoundedStaleness`; pub/sub disconnect clears the cache |
| I-08 | Negative caching TTL; exceptions never cached |
| I-09 | Stale-while-revalidate: stale returned, exactly one background refresh, then fresh |
| I-10 | Fail-safe on factory failure; refresh-failure backoff |
| I-11 | Sliding: touch threshold, maximum-lifetime cap, no touch of a replaced version |
| I-12 | Distributed lease across two multiplexers; token-only release; expired lease → duplicate load but version-safe |
| I-13 | Compression threshold; `PayloadTooLarge` |
| I-14 | Two `SchemaVersion`s coexist without thrashing |
| I-15 | Reclaimer deletes only pre-invalidation versions; crash recovery via `XAUTOCLAIM`; duplicate workers |
| I-16 | Lazy compare-and-delete never deletes a newer version |
| I-17 | Exact LRU: capacity, exact order per partition, link-integrity checker after concurrent load |
| I-18 | L1: local hit, cross-instance eviction via events, `MaxAge` bound |
| I-19 | Tenant isolation of keys and tags |
| I-20 | Cluster: every operation, no CROSSSLOT, tag reads across shards |
| I-21 | Sentinel failover: recovery; errors classified; no wrong data beyond G-F1 |
| I-22 | Capability check: Lua disabled (rename-command), old version (if obtainable), missing search module |
| I-23 | `SCRIPT FLUSH` → `NOSCRIPT` recovery |
| I-24 | `RefreshAsync` forces reload and respects coordination |
| I-25 | DI: default, configuration-bound and keyed registrations; owned vs supplied multiplexer disposal |
| I-26 | Token safety: delete a tag/epoch/entry/semantic-doc key and let it be recreated. Old snapshots never validate; an old loader's compare-and-set never succeeds (§7.0). |
| I-27 | Failover journal: simulate the loss of a remove/invalidation (restore the pre-operation state directly), raise a reconnect event, and verify replay; verify overflow falls back to scope invalidation; verify a replay never makes stale data valid |
| I-28 | Source concurrency limits: the healthy-mode cap is enforced when configured, the degraded cap applies while the circuit is open, and both time out with `CacheSourceOverloadedException` |

### 16.3 Semantic (S)

| ID | Covers |
|---|---|
| S-01 | Idempotent index creation; dimension mismatch → configuration error |
| S-02 | Exact match never calls the embedding generator |
| S-03 | Deterministic vectors: match above threshold, miss below |
| S-04 | Tenant, model or parameter mismatch never matches, even with identical vectors |
| S-05 | Deduplication within a tenant, never across tenants |
| S-06 | Remove + tombstone prevents resurrection; tag invalidation applies |
| S-07 | Missing content → miss + lazy doc delete |
| S-08 | `AllowSemanticMatch = false` → exact only |
| S-09 | Embedding failure → value returned, stored for exact match, metric |

### 16.4 Fault injection (F), Toxiproxy

| ID | Covers |
|---|---|
| F-01 | Latency above timeout: fail-open reads, `OutcomeUnknown` writes, breaker opens, half-open recovery |
| F-02 | Connection reset mid-write: no corrupted envelopes |
| F-03 | Redis down at application start |
| F-04 | `maxmemory` + `noeviction`: observable write failures; reads continue |
| F-05 | `maxmemory` + `allkeys-lru` under a randomized workload: **no read ever returns data invalidated before the read started** (checker) |
| F-06 | Corrupt payload written directly → miss, no exception to the caller |

### 16.5 Multi-process (M) (implemented: worker project `tests/Ishanova.Redis.RedisCache.Worker`)

| ID | Covers |
|---|---|
| M-01 | Stampede: P processes × C concurrent callers on a cold key → factory calls ≤ P, and = 1 with the lease under normal latency |
| M-02 | Randomized history checker: concurrent Set / Remove / Invalidate / GetOrCreate across processes, verifying G-E3, G-E4, G-T1 and G-T4 on the recorded history |
| M-03 | Reclaimers in several processes; one killed mid-batch; all jobs complete |

### 16.6 Scope isolation (Z), across the matrix including Cluster

| ID | Covers |
|---|---|
| Z-01 | Two applications (distinct `ApplicationId`, same `Namespace`, same server) using identical keys and tags: data, tag invalidation, `InvalidateAllAsync`, Remove, Refresh, leases and reclaim of one never affect the other (G-I1, G-I2) |
| Z-02 | Two named caches in one application: isolated from each other; aliasing to the same segment rejected at validation |
| Z-03 | Tenant isolation: data, tags, tenant `InvalidateAllAsync`, leases, semantic search; root `InvalidateAllAsync` covers all tenants of the scope only (G-I3) |
| Z-04 | `RequireTenant = true` rejects root operations |
| Z-05 | Shared scope across two applications: sharing works; cross-application stampede protection; invalidation visible to both; schema/serializer mismatch reads as miss (G-I4) |
| Z-06 | Hybrid: private + shared named caches in one application behave independently |
| Z-07 | Dedicated instances: two named caches on two servers; no cross-server commands |
| Z-08 | `InvalidateAllAsync` partial failure (one epoch shard unreachable via Toxiproxy in Cluster) → throws, the reported shards match, retry succeeds (G-I5) |
| Z-09 | `PurgeScopeAsync` deletes only the scope's (or tenant's) keys: a database seeded with other scopes' and unrelated keys keeps them byte-for-byte; rate limit honoured; Cluster scans every primary |
| Z-10 | Command audit: run the full suite with `MONITOR` (or ACL log) and assert no `FLUSHALL`, `FLUSHDB` or `KEYS`, and that every key touched starts with the cache's own `P:<segment>:` (G-I1, G-I6) |
| Z-11 | ACL enforcement example from `docs/OPERATIONS.md`: an application restricted to its prefix runs the full API successfully |

### 16.7 Package and developer experience (P)

| ID | Covers |
|---|---|
| P-01 | `dotnet pack` output validated (package validation, SourceLink, readme, license, symbols) |
| P-02 | A clean sample app references **only** `Ishanova.Redis.RedisCache` (plus a test embedding generator for semantic) from a local feed. Using only the README steps (install, configure, `AddIshanovaRedisCache`, inject), it exercises key-value, object, API-response, tagged, tenant, shared-scope, GetOrCreate with stampede protection, negative caching, stale-while-revalidate, L1, exact LRU and semantic caching. It implements **no** caching mechanism itself (PP-1). |
| P-03 | Defaults smoke test: the same sample with only `ConnectionString` configured passes P-02's non-optional scenarios |
| P-04 | Package contents: the `.nupkg` contains only `lib/netstandard2.0/`, `lib/net462/` and `lib/net8.0/` (each with `Ishanova.Redis.RedisCache.dll` + `.xml`), README, license, and nuspec dependency groups matching §1.7.3 per target. No test, benchmark, sample or harness assemblies. Package validation confirms an identical public API across targets. |
| P-05 | Hosting: in a Generic Host app the hosted services start and stop with the host (graceful cancellation). In a non-host app every API works, and cleanup is TTL-only as documented (§3.1). |

### 16.8 Framework compatibility (X)

**How the X-suite runs today.** The test project targets `net10.0`, `net8.0` and `net481`. The `net481` runs use the package's `net462` asset, and the `net8.0` and `net10.0` runs use the `net8.0` asset. **The `netstandard2.0` asset is built but not exercised by any test run yet**; it is what .NET Core 3.1 and .NET 5–7 consumers would use. Rows for runtimes that are not installed are reported as not run (§16.0).

| ID | Covers |
|---|---|
| X-01 | Full unit suite on every target runtime row |
| X-02 | Classic ASP.NET-style host (net48 console simulating `Application_Start` / `Application_End`) using `IshanovaRedisCache.Create`: background services start/stop; no deadlock under a `SynchronizationContext` (single-threaded context test harness) |
| X-03 | `IRedisCacheProvider` resolution with a container lacking keyed-service support |
| X-04 | **Cross-framework interop:** a net48 process and a .NET 10 process share one shared scope. Each reads the other's entries (plain, compressed, negative, tagged), honours the other's invalidations, and coordinates stampede leases. |
| X-05 | Consumer overrides StackExchange.Redis to the latest 3.x: full integration suite passes, or the incompatibility is documented and the version range capped (OD-11) |
| X-06 | Consumers on .NET Core 3.1 / .NET 5: restore/build warnings recorded exactly (L-3); the API works |
| X-07 | Legacy `packages.config` net472 project: install from local feed; binding redirects as documented; the API works |
| X-08 | Semantic suite on net48 with a test `IEmbeddingGenerator` implementation (L-6) |
| X-09 | Dependency-floor test: restore the sample at exact floor versions, and at the latest versions of every dependency; both pass |
| X-10 | NuGet Audit clean on every target at floor versions |

---

## 17. Extensibility and Dynamic Data Support

This section explains how one stable public API serves any data type and several caching strategies, and how the
library can grow without changes to consumer code. §17.1–§17.6 describe what is **implemented in 1.0.0**. §17.7 lists
**possible future extensions**. None of those exists today, and none is promised.

### 17.1 Abstraction layers

Consumers depend only on the public contracts in the top row. Everything below them is `internal` and can change
between versions without breaking consumers. The `PublicAPI.*.txt` baselines and the public API analyzer enforce
that boundary in the build.

| Layer | Types | Who depends on it |
|---|---|---|
| **Public contracts** | `IRedisCache`, `ISemanticCache`, `IRedisCacheMaintenance`, `IRedisCacheProvider`, `ICacheSerializer`, `IRedisCacheBuilder`; result, option and exception types | Consumer code |
| **Composition** | `AddIshanovaRedisCache`, `IRedisCacheBuilder`, `IshanovaRedisCache.Create` / `RedisCacheRuntimeBuilder`, `AddHealthChecks().AddIshanovaRedisCache` | Consumer startup code only |
| **Views** | `RedisCacheView` (root and tenant), `SemanticCacheView`, `RedisDistributedCache`, `RedisCacheMaintenance` | Internal |
| **Engines** | `EntryReader`, `EntryWriter`, `EntryLoader`, `BulkOperations`, `Invalidator`, `SemanticEngine` | Internal |
| **Policies and stores** | `TagValidator`, `EntryLifetime`, `SingleFlight`, `RedisCircuitBreaker`, `EntryStore`, `TagVersionStore`, `SemanticStore`, `PayloadCodec`, Lua scripts | Internal |
| **Command path** | `RedisExecutor` → StackExchange.Redis | Internal |

All public interfaces are designed for consumption, not for implementation by consumers. The exception is
`ICacheSerializer`, which is the supported extension point for payload formats. Consumers can still implement
`IRedisCache` in their own test doubles, because the result types have public constructors.

### 17.2 Supported data types (implemented)

The cache is generic: every value operation is `Method<T>`, and `T` is chosen per call. No type needs to be
registered in advance.

| Data | How it is stored | Example |
|---|---|---|
| `byte[]` | Raw bytes, no serializer | images, protobuf messages you serialize yourself, `IDistributedCache` values |
| `string` | Raw UTF-8, no serializer | HTML fragments, API responses, tokens |
| Any other type: classes, records, structs, collections, dictionaries, nullable types | `ICacheSerializer` (System.Text.Json by default) | `Product`, `IReadOnlyList<Product>`, `Dictionary<string, decimal>` |
| "No record exists" | A negative entry (`CacheFactoryResult<T>.NotFound()`, or a `null` factory result) | a product ID that does not exist |
| LLM responses of any type `T` | Semantic documents plus deduplicated content (§9.12), scoped by tenant, model and parameters | `string` answers, structured tool results |

Every payload goes through the same pipeline, whatever its type:

1. **Encode.** `PayloadCodec` writes `byte[]` and `string` raw, and gives everything else to the configured
   `ICacheSerializer`.
2. **Compress.** Payloads of at least `CompressionThresholdBytes` (4 KiB) are compressed with Deflate, but only
   if that makes them smaller.
3. **Limit.** Payloads larger than `MaxPayloadBytes` (1 MiB) are not cached: `CacheWriteFailureReason.PayloadTooLarge`.
4. **Fingerprint.** The envelope (§7) records a fingerprint of the value's **type** and of the **serializer**. The
   type fingerprint uses a framework-neutral type name, so .NET Framework and .NET 10 agree on `List<Product>`.

On read, both fingerprints are checked first. A value written as another type, or by another serializer, reads as a
**miss**, never as a wrongly decoded value. It is logged and counted as `type_mismatch` or `serializer_mismatch`. A
serializer exception on read is also a miss. On write it is `SerializationFailed`. Serializer exceptions never
escape a cache call. So the cached types of an application can change from one deployment to the next: old entries
are ignored and replaced. For incompatible changes of the *same* type, increase `SchemaVersion`. Old and new
deployments then use separate key spaces (§6.2).

```csharp
// Strings and bytes are stored raw; other types are serialized. The type is chosen per call.
await cache.SetAsync("banner", "Free shipping this week");
await cache.SetAsync("logo", pngBytes);
await cache.SetAsync("product:1", new Product(1, "Trail shoe", "northwind", 89.00m, 1));
await cache.SetAsync("prices", new Dictionary<string, decimal> { ["basic"] = 9.99m });

// Reading with a different type than was written is a miss, not an exception or a wrong value.
var wrongType = await cache.GetAsync<int>("banner"); // Status == Miss
```

### 17.3 Generic caching patterns (implemented)

The same generic operations cover the usual caching patterns. The pattern is chosen by the call and its
`CacheEntryOptions`, not by separate APIs or packages:

| Pattern | API |
|---|---|
| Cache-aside | `GetAsync<T>`, `SetAsync<T>`, `RemoveAsync` |
| Read-through with stampede protection | `GetOrCreateAsync<T>` (two factory shapes: a plain value, or `CacheFactoryResult<T>` with `NotFound()`, `WithSourceVersion()` and per-result `WithOptions()`) |
| Batches | `GetManyAsync<T>`, `SetManyAsync<T>`, `RemoveManyAsync`, `GetOrCreateManyAsync<T>` |
| Refresh-ahead | `FreshFor` (stale-while-revalidate), `EnableEarlyRefresh` (XFetch), `ScheduleRefresh<T>` (fixed interval), `RefreshAsync<T>` (forced) |
| Write-through from your own code | `SetAsync<T>` with `SourceVersion`, `WriteCondition` or `TagSnapshot` |
| Group invalidation | `Tags` + `InvalidateTagAsync`, `Group` + `InvalidateGroupAsync`, `InvalidateAllAsync` |
| `IDistributedCache` consumers (session state, other libraries) | `.AddDistributedCache()` |
| Semantic caching of LLM responses | `ISemanticCache.GetOrCreateAsync<T>` |

The factory receives a `CacheFactoryContext` (`Key`, `HasStaleValue`, `IsBackgroundRefresh`). With
`CacheFactoryResult<T>.WithOptions(...)`, the factory can decide entry options from the data it loaded, for example a
shorter expiration for volatile records:

```csharp
var result = await cache.GetOrCreateAsync(
    "product:" + id,
    async (context, token) =>
    {
        var product = await repository.FindAsync(id, token);
        if (product is null)
        {
            return CacheFactoryResult<Product>.NotFound();
        }

        var options = product.Brand == "clearance" // volatile data: shorter lifetime
            ? new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(1) }
            : new CacheEntryOptions { Expiration = TimeSpan.FromHours(1) };
        return CacheFactoryResult<Product>.Found(product).WithSourceVersion(product.Version).WithOptions(options);
    });
```

### 17.4 Configurable strategies (implemented)

Behaviour that has more than one valid answer is a configuration choice, not a code change. Each choice is an enum
or an options object with a production default (§5), validated at startup:

| Concern | Choices | Default |
|---|---|---|
| Tag validation | `TagValidationMode.Strict` (exact after return) / `Bounded` (staleness ≤ `BoundedStaleness`) | Strict |
| Invalidation | `CacheInvalidationMode.Hard` (miss) / `Soft` (serve stale while refreshing) | Hard |
| Scope | `CacheSharing.Isolated` / `Shared`; tenants with `ForTenant`; `RequireTenant` | Isolated |
| Write condition | `CacheWriteCondition.Always` / `IfNotExists` / `IfExists`; `SourceVersion`; `TagSnapshot` | Always |
| Expiration | absolute, `SlidingExpiration`, `FreshFor`, `FailSafeRetention`, `NotFoundExpiration`, jitter | 10 min, 10 % jitter |
| Eviction | native Redis eviction / `ExactLru` (opt-in) | native |
| Local tier | none / `LocalCache` (L1, requires Bounded) | none |
| Coordination | `UseDistributedLock`, `EnableEarlyRefresh`, `MaxConcurrentBackgroundRefreshes` | lock on, early refresh off |
| Resilience | `CircuitBreaker`, `SourceConcurrency`, `InvalidationRetry`, `ThrowOnReadFailure`, `ThrowOnWriteFailure`, `FailoverRecovery` | §12.3 |
| Cleanup | `Reclaim` (active), TTL only (`Reclaim.Enabled = false`) | active |
| Cost profile | `EnableScopeInvalidation = false` for a one-round-trip key-value path | scope invalidation on |
| Semantic matching | exact only / `AllowSemanticMatch` with `MinSimilarity` per call | exact only |

Each named cache has its own options. One application can therefore combine strategies: for example a strict,
isolated `"orders"` cache and a bounded, shared `"catalog"` cache with L1 (§1.5).

### 17.5 Extension points (implemented)

| Extension point | What it replaces or adds | How |
|---|---|---|
| `ICacheSerializer` | The payload format for non-raw types (MessagePack, protobuf, a source-generated JSON context, encryption) | `.UseSerializer<TSerializer>()` or `.UseSerializer(instance)`. `Name` is stored as a fingerprint, so a changed serializer reads old entries as misses. |
| `SystemTextJsonCacheSerializer(JsonSerializerOptions)` | JSON settings, including source-generated `JsonSerializerContext` metadata | `.UseSerializer(new SystemTextJsonCacheSerializer(options))`. Polymorphic type names are never enabled. |
| `IEmbeddingGenerator<string, Embedding<float>>` (Microsoft.Extensions.AI) | The embedding model for semantic caching: any provider (hosted or local) | Register in DI, or `RedisCacheRuntimeBuilder.UseEmbeddingGenerator(...)` |
| `RedisCacheOptions.ConnectionFactory` / `ConfigurationOptions` | Connection creation: an existing multiplexer, custom TLS, authentication, Sentinel or Cluster settings | `options.ConnectionFactory = sp => sp.GetRequiredService<IConnectionMultiplexer>()`. A supplied connection is never disposed by the library. |
| `ILoggerFactory`, `Meter` and `ActivitySource` | Logs, metrics and traces into any backend (OpenTelemetry, Application Insights, Prometheus) | Standard Microsoft.Extensions.Logging and System.Diagnostics APIs (§14) |
| `TimeProvider` | Time source for tests | Resolved from DI when registered |
| Named caches (keyed services), `IRedisCacheProvider` | More caches with their own options, scopes and servers | `AddIshanovaRedisCache("name", ...)`, `[FromKeyedServices("name")]` |
| Health checks | Readiness probes | `AddHealthChecks().AddIshanovaRedisCache(...)` |

A custom serializer, for example over a binary format:

```csharp
public sealed class MyMessagePackSerializer : ICacheSerializer
{
    public string Name => "messagepack-v1"; // stored as a fingerprint in every entry

    public void Serialize<T>(T value, IBufferWriter<byte> destination)
        => MessagePackSerializer.Serialize(destination, value);

    public T Deserialize<T>(ReadOnlySequence<byte> source)
        => MessagePackSerializer.Deserialize<T>(source); // throw on bad input: the entry is read as a miss
}

builder.Services.AddIshanovaRedisCache(builder.Configuration.GetSection("RedisCache"))
                .UseSerializer<MyMessagePackSerializer>();
```

(MessagePack is not a dependency of this library. The example shows the shape of an implementation.)

### 17.6 Design patterns that keep consumer code stable (implemented)

- **Facade.** `IRedisCache` hides the internal components of §2.1 behind one interface. New internal mechanisms
  (for example the failover journal, or the RESP3 parsing added during testing) arrived without any public API change.
- **Strategy through options.** Behaviour varies by configuration (§17.4) and is validated once at startup. Code
  that calls `GetOrCreateAsync` stays the same when an operator switches to Bounded validation, adds the L1 cache or
  tunes the circuit breaker.
- **Builder.** `IRedisCacheBuilder` and `RedisCacheRuntimeBuilder` add optional features (`AddDistributedCache`,
  `AddSemanticCache`, `UseSerializer`) to a registration without new overloads of `AddIshanovaRedisCache`.
- **Adapter.** `RedisDistributedCache` adapts the engine to `IDistributedCache`, so existing libraries use it
  without knowing about it.
- **View (decorator over scope).** `ForTenant` returns a view of the same engine with a different scope. Tenant
  support needs no separate API.
- **Single command path.** Every Redis command goes through `RedisExecutor`. Error classification, the circuit
  breaker and the capability check apply to new operations automatically. (The exception is the `SCAN` in
  `PurgeScopeAsync`; see [docs/KNOWN-LIMITATIONS.md](docs/KNOWN-LIMITATIONS.md).)
- **Versioned, self-describing storage.** Every entry carries a format version, type and serializer fingerprints, and
  a schema version in its key (§6, §7). Readers ignore what they do not understand, so a newer library version can
  change the storage format without misreading entries written by an older one.
- **Additive public API.** Results and options are classes and records with `init` properties, so new members can be
  added without breaking existing code. The PublicAPI baselines make every change to the public surface explicit in
  review.

### 17.7 Possible future extensions (not implemented)

None of the following exists in 1.0.0, and none is a commitment. Each is listed with the existing seam it would use,
to show that it would not require consumer code changes.

| Possibility | Seam it would use | Consumer impact |
|---|---|---|
| More serializer packages (MessagePack, protobuf) | `ICacheSerializer` | Opt-in through `UseSerializer` |
| Other compression algorithms (for example Brotli on modern .NET only) | `PayloadCodec` and the envelope's compression flag | None for readers. Writers would opt in. Mixed .NET Framework / .NET deployments would need the common algorithm (§1.7.4). |
| Encryption at rest for payloads | A wrapping `ICacheSerializer` today; a dedicated option later | Opt-in |
| Pluggable invalidation transports (other than Redis pub/sub) for the L1 cache | `InvalidationBus` | None |
| Additional vector index types or similarity metrics for semantic caching | `SemanticIndex`, `SemanticCacheOptions` | New options with defaults |
| Semantic caching on Redis Cluster as a supported configuration | Already built to be slot-safe; needs verification (OD-5) | None |
| A randomized eviction checker | Test plan F-05 | None (tests only) |
| Additional framework assets (for example `net10.0`) | Multi-targeting (§1.7.1) | None: NuGet picks the best asset |
| Native AOT and trimming support | Source-generated serializer contexts through `SystemTextJsonCacheSerializer(JsonSerializerOptions)` | Opt-in (OD-3) |

Things that the design deliberately excludes, so they are **not** future extensions: backends other than Redis and
Valkey (Lua scripts and Redis data types are fundamental, §2.3), using the library as a general Redis client (queues,
counters, streams), and splitting one named cache across several servers (OD-1).

---

## 18. Design decision record

Decisions approved on 2026-12-14 before implementation, with later changes noted. They are recorded so that future
changes can be judged against the reasons.

### 18.1 Product decisions

| # | Decision | Reason / status |
|---|---|---|
| D1 | Stable 1.0.0, published only after every release gate passes (CONTRIBUTING.md). Blockers are reported, never bypassed. | Not yet published. Packed and package-tested 2026-12-16. Open gates: repository URL and SourceLink, owner approval. |
| D2 | Redis ≥ 7.2 and Valkey ≥ 7.2 (core); Redis 8 / Redis Stack (semantic); standalone, Sentinel, Cluster. Only configurations that pass the tests are claimed in `docs/COMPATIBILITY.md`. | Verified so far: Redis 8.12.2 standalone, Sentinel and Cluster. |
| D3 | Lua scripting required, verified at startup | Atomic version-conditional writes are the basis of correctness (§10.2). |
| D4 | Tag validation **Strict** by default, **Bounded** opt-in. A two-round-trip read is never called atomic. | Measured cost of Strict: §15. |
| D5 | In-process L1 included, disabled by default | It trades bounded staleness for latency; that must be a conscious choice. |
| D6 | Reads fail open to the data source under a concurrency limit. Write failures are reported in `CacheWriteResult` (exception opt-in), logs and metrics. Remove and invalidation failures always throw. | A cache outage should slow an application down, never make it serve stale data silently. Verified 2026-12-15 (§12.6). |
| D7 | Exact LRU optional, disabled by default; native Redis eviction is the default | Exact LRU costs extra writes on every read. |
| D8 | Semantic caching depends only on the Microsoft.Extensions.AI embedding abstraction. Opt-in, exact tenant/model/parameter scope, configurable threshold, per-tenant content deduplication. | Keeps the provider choice with the consumer. |
| D9 | One multi-targeted package (§1.7). MIT, solution `Ishanova.Redis`, package `Ishanova.Redis.RedisCache`, author Sushil Kumar Singh, version 1.0.0. | |
| D10 | Infrastructure-dependent tests are written with the code and reported as pending until servers exist (§16.0). | Originally planned with Docker. The 2026-12-15 verification used Redis 8 installed natively in WSL2 instead (`tests/infrastructure/wsl/`). |

### 18.2 Technical decisions

| # | Decision | Reason / status |
|---|---|---|
| OD-1 | One named cache is never split across two Redis instances | Separate named caches or dedicated instances give physical separation (§1.5) without cross-instance atomicity problems (§2.3). |
| OD-2 | Classic `Ishanova.Redis.sln` format | Opens in every Visual Studio version used for .NET Framework work; `.slnx` needs recent tooling. |
| OD-3 | Native AOT and trimming not claimed | Not applicable to .NET Framework. Consumers may pass a source-generated System.Text.Json context. |
| OD-4 | Configurable source concurrency limits in both healthy and degraded modes; healthy unlimited, degraded 32 | Single-flight already collapses duplicate loads per key; a default healthy cap could throttle applications unexpectedly. |
| OD-5 | Semantic caching on Redis Cluster claimed only if the semantic suite passes there | Not yet run on Cluster. |
| OD-6 | The exact-LRU tail race is accepted and documented | §11.4 |
| OD-7 | Automatic failover recovery through a per-process journal of removes and invalidations | §12.3.1. Residual risk: G-F1. |
| OD-8 | Scope and tenant epochs on by default | Enables O(1) `InvalidateAllAsync` (§9.14). **Changed before release:** `EnableScopeInvalidation = false` turns them off for a one-round-trip key-value path; `InvalidateAllAsync` is then unavailable. |
| OD-9 | `ApplicationId` defaults to `IHostEnvironment.ApplicationName`; required without a host; the resolved scope segment is logged at startup | An explicit `ApplicationId` is recommended in production. |
| OD-10 | Package assets `netstandard2.0; net462; net8.0` | §1.7.1 |
| OD-11 | Build against StackExchange.Redis 2.13.23; test 3.x; cap the version range only if incompatible | 3.5.0 passed the full suite after two fixes (HELLO-based version detection, RESP3 search replies). No cap. |
| OD-12 | .NET Framework asset `net462` | §1.7.1 |
| OD-13 | Host-less runtime `IshanovaRedisCache.Create` included | §4.9 |

### 18.3 Decisions made during implementation and testing

| Decision | Reason |
|---|---|
| Synchronous `Get`, `Set` and `Remove` with real synchronous implementations | Legacy call sites cannot always be made asynchronous, and sync-over-async can deadlock under a `SynchronizationContext`. |
| `IDistributedCache` adapter (`AddDistributedCache`) | Session state and many libraries only know `IDistributedCache`. Its `Set` cannot return a result, so since the final campaign it throws `CacheWriteException` on a failed write (see below). |
| `byte[]` and `string` are stored raw | No serializer cost for the most common payloads, and `IDistributedCache` values stay byte-exact. |
| Bulk operations, TTL operations, conditional and source-versioned writes, group contexts, scheduled refresh, health checks | Requested in the pre-release review so that consumers never need a second caching library alongside this one. |
| The server version is read from `HELLO`, with `INFO server` as fallback | StackExchange.Redis 3.x refuses `INFO` without `allowAdmin`. |
| The reclaim stream and its TTL are created in one transaction | Found in testing: a process stopping between the two commands left a stream without a lifetime. |

| Initial load is asynchronous only, streams its source once, and records completion in a marker entry that expires and is invalidated with the loaded data | A synchronous multi-minute load would block a thread; a permanent marker would skip reloads after the data was invalidated. |
| Business groups are kept per record during initial load; batches are transport only | One group context for a whole load would make one invalidation drop everything and concentrate load on one key. |
| Lifecycle events are in-process, per-subscription bounded queues, at most once; `Expired` only observed by reads | Durable or exactly-once delivery would need persistence and would slow every operation; keyspace notifications are server-wide and also at most once. |
| Synchronous methods fail fast before the first connection instead of waiting | Waiting for an asynchronous connect from synchronous code is sync-over-async. Applications connect at startup with `CheckHealthAsync`. |
| `IDistributedCache.Set` throws on a failed write | Matches Microsoft's Redis implementation; a silently lost session write is worse than an exception. |
| The circuit breaker has a failure-ratio rule in addition to the consecutive rule | Found in the error-behaviour review: an intermittently failing server never tripped the consecutive rule. |
| Authentication failures open the circuit at once; `NOPERM` does not count | A refused password will not fix itself between calls; a permission problem is a configuration error that the breaker cannot help with. |
| Late joiners of an in-process flight re-read (§10.1) | Found by the multi-process checker M-02: without it, a read started after an invalidation could return the invalidated value. |
