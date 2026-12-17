# API reference

This is the entry page of the API reference. Every public type, member, parameter, return value, exception, default
value and remark is documented in XML comments in the source, shown by IntelliSense in Visual Studio, Rider and VS Code,
and rendered as one page per type by DocFX (see [Building the reference site](#building-the-reference-site)).

All types live in two namespaces:

- `Ishanova.Redis.RedisCache`: caching, configuration, registration, results and exceptions.
- `Ishanova.Redis.RedisCache.Semantic`: semantic (LLM response) caching requests and results.

**Framework compatibility.** Every public type and member is available on every package target (`netstandard2.0`,
`net462`, `net8.0`) with identical behaviour. The only target-specific difference: on .NET Framework, exceptions are
also `[Serializable]`.

**Thread safety.** Caches, views, providers, runtimes and serializers are thread-safe. Results, snapshots, reports and
exceptions are immutable. Options classes are mutable only during configuration and must not be changed afterwards.

## Using the cache

| Type | Kind | Purpose |
|---|---|---|
| `IRedisCache` | interface | The cache. Start here. Read: `Get`/`GetAsync`, `GetManyAsync`, `Exists`/`ExistsAsync`. Load: `GetOrCreateAsync`, `GetOrCreateManyAsync`, `InitializeAsync`. Write: `Set`/`SetAsync`, `SetManyAsync`, `Update`/`UpdateAsync`. Remove: `Remove`/`RemoveAsync`, `RemoveManyAsync`. Refresh: `RefreshAsync`, `ScheduleRefresh`. TTL: `GetTimeToLive`, `SetTimeToLive`, `Touch` (each also async). Groups and tags: `InvalidateGroupAsync`, `GetGroupMembersAsync`, `GetGroupTimeToLiveAsync`, `InvalidateTag(s)Async`, `CaptureTagVersionsAsync`. Scope: `InvalidateAllAsync`, `ForTenant`, `Scope`. Notifications: `Events`. |
| `CacheEntryOptions` | record | Per-call entry options: expiration, freshness, sliding window, not-found expiration, tags, tag snapshot, lock, early refresh, fail-safe, fail-safe retention, factory timeout, group context, group expiration, source version, write condition. |
| `CacheResult<T>` | record struct | A read or load result: `Status`, `Source`, `Value`, `HasValue`, `IsFailSafe`, `WriteResult`, `Failure`, `IsCacheAvailable`. |
| `CacheResultStatus` | enum | `Miss`, `Hit`, `StaleHit`, `NotFound`. |
| `CacheValueSource` | enum | `None`, `RedisCache`, `LocalCache`, `Factory`. |
| `CacheFailureReason` | enum | Why Redis could not be used: `None`, `RedisUnavailable`, `Timeout`, `CircuitOpen`, `AuthenticationFailed`, `PermissionDenied`, `ServerUnsupported`, `ServerError`. |
| `CacheFactoryResult<T>` | record struct | What a factory returns: `Found(value)`, `NotFound()`, optionally `WithOptions(...)` and `WithSourceVersion(version)`. |
| `CacheFactoryContext` | class | Passed to factories: the key, whether a stale value exists, whether this is a background refresh. |
| `CacheWriteResult` | class | A write outcome: `Status`, `FailureReason`, `Exception`. |
| `CacheWriteStatus` | enum | `Written`, `SupersededByNewerVersion`, `Failed`, `OutcomeUnknown`, `ConditionNotMet`. |
| `CacheWriteCondition` | enum | `Always`, `IfNotExists`, `IfExists`: conditional `SetAsync`. |
| `CacheWriteFailureReason` | enum | `None`, `RedisUnavailable`, `CircuitOpen`, `Timeout`, `AuthenticationFailed`, `PermissionDenied`, `PayloadTooLarge`, `SerializationFailed`, `ServerUnsupported`, `ForeignValue`. |
| `CacheInvalidationMode` | enum | `Hard` (default) or `Soft` (serve stale while refreshing). |
| `CacheTagSnapshot` | class | Opaque tag versions from `CaptureTagVersionsAsync`, passed back in `CacheEntryOptions.TagSnapshot`. |
| `CacheScopeInfo` | record | The resolved scope of a cache or view, for diagnostics. |
| `CacheGroupMembers` | class | Result of `GetGroupMembersAsync`: `Keys`, `Count`, `IsComplete`, `HashedKeyCount`. |

## Initial load

Guide and examples: [IMPLEMENTATION-GUIDE.md](../IMPLEMENTATION-GUIDE.md).

| Type | Kind | Purpose |
|---|---|---|
| `CacheInitializationSource` | static class | Creates sources: `FromItems`, `FromDictionary`, `FromRecords`, `FromAsyncEnumerable`, `FromPages`, `FromLoader` (two overloads), `FromJson`, `FromJsonFile`, `FromJsonObject`. |
| `CacheInitializationSource<T>` | class | A source passed to `IRedisCache.InitializeAsync`. Enumerated once, streaming. |
| `CacheInitializationRecord<T>` | record struct | One record: key, value, optional `CacheEntryOptions`. |
| `CacheInitializationOptions` | class | `Name` (default `"default"`; one completed load per name and scope), `Force`, `EntryOptions`, `DuplicateKeys`, `DetectDuplicateKeys`, `StopOnRecordFailure`, `MaxReportedFailures`. |
| `CacheDuplicateKeyHandling` | enum | `Overwrite` (default), `Skip`, `Fail`. |
| `CacheInitializationResult` | class | `Status`, `Succeeded`, `Progress`, `Failures`, `Exception`. |
| `CacheInitializationProgress` | class | `Name`, `Status`, `RecordsRead`, `RecordsWritten`, `RecordsFailed`, `DuplicateKeys`, `Elapsed`. Reported through `IProgress<>` and events. |
| `CacheInitializationStatus` | enum | `Running`, `Completed`, `CompletedWithErrors`, `Skipped`, `Failed`, `Cancelled`. |
| `CacheInitializationFailure` | class | One record that could not be stored: `Key` (null when the record had none), `Reason`, `Exception`. |

## Lifecycle events

Guide, delivery guarantees and examples: [EVENTS.md](../EVENTS.md).

| Type | Kind | Purpose |
|---|---|---|
| `RedisCacheEvents` | class | `IRedisCache.Events`: `Subscribe(types, handler)` (synchronous or asynchronous handler), `SubscribedTypes`, `DroppedEventCount`. |
| `CacheEventTypes` | flags enum | The 18 event types, plus `KeyEvents`, `CacheWideEvents`, `All`. |
| `CacheEvent` | class | One event: type, cache, application, tenant, timestamp, origin, key, group, tag, status, circuit states, failure, exception, initialization progress. |
| `CacheEventOrigin` | enum | `Local`, `Remote`. |
| `CacheCircuitState` | enum | `Closed`, `Open`, `HalfOpen`. |

## Semantic caching (`Ishanova.Redis.RedisCache.Semantic`)

| Type | Kind | Purpose |
|---|---|---|
| `ISemanticCache` | interface | Caches LLM responses by exact prompt and, under double opt-in, by similarity: `GetAsync`, `GetOrCreateAsync`, `SearchAsync` (several matches), `InitializeAsync` (warm-up), `SetAsync`, `GetManyAsync`, `SetManyAsync`, `RemoveAsync`, `RemoveManyAsync`, `ExistsAsync`, `Get/SetTimeToLiveAsync`, `InvalidateTagAsync` (hard or soft), `InvalidateGroupAsync`, `InvalidateAllAsync`, `ForTenant`. |
| `SemanticCacheRequest` | record | The prompt, model ID and parameters; model and parameters must match exactly. |
| `SemanticCacheEntryOptions` | record | Similarity opt-in, threshold, expiration, tags, group, group expiration, not-found expiration. |
| `SemanticCacheResult<T>` | record struct | The result: status, source, match kind, similarity, value, write result, failure. |
| `SemanticMatchKind` | enum | `None`, `Exact`, `Semantic`. |
| `SemanticSearchOptions` | record | Options of `SearchAsync`: similarity opt-in, threshold, maximum results, group. |
| `SemanticSearchResult<T>` | class | `Matches` (exact first, then by descending similarity), `Mode` (why similarity did or did not run), `Failure`. |
| `SemanticSearchMatch<T>` | class | One match: `Prompt` (null under `HashKeys`), `Value`, `Similarity`, `MatchKind`, `Group`. |
| `SemanticSearchMode` | enum | `Similarity`, `ExactOnlyNotRequested`, `ExactOnlyNotPermitted`, `ExactOnlyEmbeddingFailed`. |
| `SemanticSearchPolicy` | class | Per-tenant or per-group restriction: `AllowSemanticSearch`, `MinSimilarity`, `MaxResults`. |
| `SemanticInitializationRecord<T>` | record struct | One warm-up record: request, value, optional entry options. |
| `SemanticInitializationOptions` | record | Warm-up name, entry options, duplicate policy, `Force`, failure handling. |

## Configuration

| Type | Kind | Purpose |
|---|---|---|
| `RedisCacheOptions` | class | All options of one named cache. Every option, default and rule: [CONFIGURATION.md](../CONFIGURATION.md). |
| `CacheSharing` | enum | `Isolated` (default) or `Shared`. |
| `TagValidationMode` | enum | `Strict` (default) or `Bounded`. |
| `CircuitBreakerOptions`, `SourceConcurrencyOptions`, `RetryOptions`, `FailoverRecoveryOptions`, `ReclaimOptions`, `LocalCacheOptions`, `ExactLruOptions`, `MaintenanceOptions`, `BulkOptions`, `InitializationOptions`, `EventOptions` | classes | Nested option groups of `RedisCacheOptions`. |
| `SemanticCacheOptions` | class | Options of `AddSemanticCache`: `AllowSemanticSearch`, `Dimensions`, `MinSimilarity`, `MaxResults`, `CandidateCount`, `TenantPolicies`, `GroupPolicies`, HNSW parameters, `DefaultExpiration`. |
| `ICacheSerializer` | interface | Plug in your own serializer. |
| `SystemTextJsonCacheSerializer` | class | The default serializer. |

## Registration

| Type | Kind | Purpose |
|---|---|---|
| `ServiceCollectionExtensions` | static class | `AddIshanovaRedisCache(...)`: registers default and named caches. |
| `IRedisCacheBuilder` | interface | Optional features: `UseSerializer`, `AddSemanticCache`, `AddDistributedCache`. |
| `IRedisCacheProvider` | interface | Resolves named caches without keyed services. |
| `IshanovaRedisCache` | static class | `Create(...)`: the runtime for applications without the Generic Host. |
| `RedisCacheRuntime`, `RedisCacheRuntimeBuilder` | classes | The host-less runtime and its builder. |
| `HealthChecksBuilderExtensions` | static class | `AddHealthChecks().AddIshanovaRedisCache(...)`. |

## Maintenance and health

| Type | Kind | Purpose |
|---|---|---|
| `IRedisCacheMaintenance` | interface | `CheckHealthAsync` and `PurgeScopeAsync`. Not for request paths. |
| `CacheHealthReport`, `CacheHealthStatus` | record, enum | The health check result. |
| `CachePurgeResult` | record | The outcome of a purge. |

## Exceptions

| Type | Thrown when |
|---|---|
| `RedisCacheException` | Base class of every library exception. |
| `CacheUnavailableException` | A remove, invalidation, TTL operation or capture could not be confirmed, or a read failed with `ThrowOnReadFailure`. |
| `CacheInvalidationException` | A multi-part remove or invalidation partly failed. |
| `CacheWriteException` | A write failed with `ThrowOnWriteFailure`. |
| `CacheFactoryTimeoutException` | A factory exceeded its timeout and no stale value could be served. |
| `CacheSourceOverloadedException` | The source concurrency limit's queue timed out. |
| `CacheReentrancyException` | A factory requested its own key. |
| `CacheConfigurationException` | Unsupported server, wrong embedding dimensions, or accidental key-space sharing. |

What each operation throws and why: [ERROR-HANDLING.md](../ERROR-HANDLING.md).

## Building the reference site

The reference site is generated from the XML documentation with [DocFX](https://dotnet.github.io/docfx/):

```shell
dotnet tool install -g docfx
docfx docs/docfx.json --serve
```

The generated site has one page per type with every member's signature, parameters, return value, exceptions,
remarks and examples, a search box, and the guides in its navigation.
