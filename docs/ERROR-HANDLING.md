# Error handling

This page describes every way a cache call can fail, what the library does about it, and what your code sees. The
rule behind all of it: **a cache failure should not take your application down, but it must never be invisible.**
Every failure is either returned to you, thrown to you, or both, and it is always logged and counted in metrics.

## Three kinds of "nothing came back"

Your code can tell these apart:

| Situation | What you see | Meaning |
|---|---|---|
| Cache miss | `Status == Miss`, `Failure == None` | Redis answered; there is no valid entry. |
| Cache failure | `Status == Miss`, `Failure != None` (`IsCacheAvailable == false`) | Redis could not be consulted. The entry may exist. |
| Cached "not found" | `Status == NotFound` | Your data source said the record does not exist, and that answer is cached (`NotFoundExpiration`). |
| Data-source failure | Your factory's exception, rethrown with its original stack trace | Unless fail-safe served a stale value (`IsFailSafe == true`). |

## Behaviour per operation

| Operation | Redis unavailable, timeout, circuit open | Server unsupported | Your factory throws or times out | Cancellation |
|---|---|---|---|---|
| `GetAsync`, `Get`, `GetManyAsync` | Miss with `Failure` set. Throws `CacheUnavailableException` when `ThrowOnReadFailure` is on. | Miss with `Failure = ServerUnsupported` | — | Stops waiting, throws `OperationCanceledException` |
| `GetOrCreateAsync`, `RefreshAsync` | Calls the factory (rate-limited by `SourceConcurrency`); the write result reports the failure. Throws `CacheUnavailableException` when `ThrowOnReadFailure` is on. | Same, with `ServerUnsupported` | Stale value with `IsFailSafe` when fail-safe applies; otherwise the factory's exception, or `CacheFactoryTimeoutException` | Stops this caller's wait; a shared load continues for others |
| `GetOrCreateManyAsync` | As `GetOrCreateAsync`, per key | Same | The batch factory's exception (no fail-safe for batches loaded in the foreground; background batch refresh failures keep serving stale values and are logged) | As above |
| `SetAsync`, `Set`, `SetManyAsync` | `CacheWriteResult` with `Status = Failed` or `OutcomeUnknown` and a `FailureReason`. Throws `CacheWriteException` when `ThrowOnWriteFailure` is on. | `FailureReason = ServerUnsupported` | — | Checked before sending; a sent write may already be applied |
| `UpdateAsync`, `Update` | As `SetAsync`. `ConditionNotMet` when there is no value (not a failure); the function overload returns `SupersededByNewerVersion` after 8 lost races. | As `SetAsync` | Your update function's exception | As `SetAsync` |
| `InitializeAsync` | **Never reports success for a failed load.** Stops at the first infrastructure failure and returns `Status = Failed` with `Exception`; the completion marker is not written, so the next call loads again. Per-record problems (no key, payload too large) give `CompletedWithErrors` with `Failures`. | `Failed` | Your source's exception: `Failed` with `Exception` | `Cancelled`; records already written stay |
| `RemoveAsync`, `Remove`, `RemoveManyAsync` | **Always throws** `CacheUnavailableException` (single) or `CacheInvalidationException` (several, partial) | Throws `CacheConfigurationException` | — | A sent remove may already be applied; retrying is safe |
| `InvalidateTag(s)Async`, `InvalidateAllAsync` | **Always throws**, as for removes | Throws `CacheConfigurationException` | — | As for removes |
| `ExistsAsync`, `Exists`, `GetTimeToLive(Async)`, `SetTimeToLive(Async)`, `Touch(Async)` | **Always throws** `CacheUnavailableException`, so an outage is never mistaken for "no entry" | Throws `CacheConfigurationException` | — | Throws `OperationCanceledException` |
| `GetGroupMembersAsync`, `GetGroupTimeToLiveAsync` | Throws `CacheUnavailableException` | Throws `CacheConfigurationException` | — | Throws `OperationCanceledException` |
| `CaptureTagVersionsAsync` | Throws `CacheUnavailableException` | Throws `CacheConfigurationException` | — | Throws `OperationCanceledException` |
| `IRedisCacheMaintenance.CheckHealthAsync` | Returns `Unhealthy` with the reason; never throws for Redis failures | Returns `Unhealthy`, `ServerUnsupported` | — | Throws `OperationCanceledException` |
| `IRedisCacheMaintenance.PurgeScopeAsync` | Throws `CacheUnavailableException` or `CacheInvalidationException` (also for a timeout during its `SCAN`). | Throws `CacheConfigurationException` | — | Stops between batches; result has `Completed = false` |
| `IDistributedCache` adapter | `Get` returns `null` (throws with `ThrowOnReadFailure`). `Set` **throws `CacheWriteException`** when the write failed or its outcome is unknown, as Microsoft's Redis implementation does. `Refresh` and `Remove` throw. |
| `ISemanticCache` | Reads: miss with `Failure` set; `GetOrCreateAsync` calls the factory. `SetAsync`/`SetManyAsync` return the write result. `RemoveAsync`, `RemoveManyAsync`, `ExistsAsync`, TTL methods and invalidations **always throw**. | Throws `CacheConfigurationException` | Stale value when soft-invalidated or within fail-safe; otherwise the exception | As above | As the underlying operations | — | As the underlying operations |

Why removes and invalidations always throw: if a remove were silently lost, your application would keep serving data
it believes it deleted. Throwing lets you retry, compensate, or fail the request deliberately.

## Verified behaviour by failure scenario

On 2026-12-15 a probe program called every public operation against Redis 8.12.2 in each scenario below (evidence:
`tests/results/2026-12-15-wsl2/60-error-behaviour-probe.log`, `61-error-behaviour-probe-auth.log` and
`62-error-behaviour-findings.md`). The table shows what the probe observed.

| Scenario | Reads (`GetAsync`) | Read-through (`GetOrCreateAsync`) | Writes (`SetAsync`) | Removes, invalidations, TTL | Health |
|---|---|---|---|---|---|
| Redis not installed or not running | Miss, `Failure = RedisUnavailable` | Factory value, `Source = Factory`, write `Failed` | `Failed (RedisUnavailable)` | Throw `CacheUnavailableException` | `Unhealthy` |
| Endpoint unreachable (unknown host, or an address that never answers) | As above, after the connect timeout | As above | As above | As above | `Unhealthy` |
| Redis disconnects during an operation | Miss, `RedisUnavailable` | Factory value; write `Failed (RedisUnavailable)` | `OutcomeUnknown` (the command may have been applied) | Throw, `IsOutcomeUnknown = true` | Not probed in this scenario |
| Authentication fails (wrong password, missing credentials)² | Miss, `AuthenticationFailed`; the circuit opens at once, so later calls return `CircuitOpen` immediately | Factory value | `Failed (AuthenticationFailed)` | Throw, `Reason = AuthenticationFailed` | `Unhealthy`, `AuthenticationFailed` |
| ACL denies a command (`NOPERM`) | Miss, `PermissionDenied` | Factory value | `Failed (PermissionDenied)` | Throw, `Reason = PermissionDenied` | `Unhealthy`, `PermissionDenied` |
| Operation times out | Miss, `Timeout`¹ | Factory value; write `OutcomeUnknown (Timeout)` | `OutcomeUnknown (Timeout)` | Throw, `IsOutcomeUnknown = true` | `Unhealthy`, `Failure = Timeout` |
| Circuit open (after repeated failures) | Miss, `CircuitOpen`, immediately | Factory value (concurrency-limited) | `Failed (CircuitOpen)`, immediately | Throw, `Reason = CircuitOpen`, immediately | `Unhealthy` while open; `Degraded` after a successful probe until the circuit closes |

¹ Calls return within the configured timeout plus a small margin: with a 500 ms timeout and a stalled connection,
every call returned in under 900 ms (test X23), because the library sets a 200 ms heartbeat on the connections it
creates. A starved thread pool delays timeouts further (see [KNOWN-LIMITATIONS.md](KNOWN-LIMITATIONS.md)).

² Only when the server rejects unauthenticated connections. If the Redis `default` user is enabled without a
password, Redis refuses the wrong `AUTH` but the connection works as `default`, so nothing fails (test X20 notes).
Disable or protect the `default` user in production.

In every scenario, no operation reported a Redis failure as a success. Since the final campaign this includes
`IDistributedCache.Set`, which now throws. The rows above were re-verified by the tests in
`FailureClassificationTests` and `TimeoutBoundTests` (evidence: `tests/results/2026-12-15-final-campaign/`). `IshanovaRedisCache.Create` and application startup do not wait for
Redis: with Redis down, the runtime was created in 136 ms.

**How long a failing call takes.** Until the circuit opens, each call waits for the StackExchange.Redis timeout
(`connectTimeout`, `asyncTimeout`, `syncTimeout`; 5 s by default), plus a small margin. With the defaults and Redis
down, the first 10 calls took about 5 s each; from the 11th call the circuit was open and calls returned in under
1 ms. A refused password opens the circuit on the first failure.

## The circuit breaker

| Option | Default | Meaning |
|---|---|---|
| `CircuitBreaker.ConsecutiveFailureThreshold` | 10 (at least 1) | Consecutive counted failures that open the circuit. A success resets the count. |
| `CircuitBreaker.FailureRatioThreshold` | 0.5 (0–1; 0 disables) | Opens the circuit when at least this share of the calls in the sampling window failed, so a server that fails intermittently (for example 1 call in 2) is still detected. |
| `CircuitBreaker.MinimumThroughput` | 20 (at least 1) | Calls the sampling window must contain before the ratio rule applies. |
| `CircuitBreaker.SamplingDuration` | 30 s (greater than zero) | The sliding window of the ratio rule. |
| `CircuitBreaker.BreakDuration` | 10 s | How long the circuit stays open before one probe is allowed. |
| `SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded` | 32 | Concurrent factory calls per process while the circuit is open. |
| `SourceConcurrency.QueueTimeout` | 2 s | How long a factory call waits for a slot before `CacheSourceOverloadedException`. |

States:

- **Closed.** Every call goes to Redis. Failures that mean "Redis is not available" are counted: connection failures,
  timeouts, and the transitional errors seen during failover and resharding (`READONLY`, `LOADING`, `MOVED`, `ASK`,
  `CLUSTERDOWN`, `TRYAGAIN`, `MASTERDOWN`). The circuit opens when either rule is met: the consecutive count, or the
  failure ratio. A refused password (`AuthenticationFailed`) opens it at once. Errors from a working server (`OOM`,
  `WRONGTYPE`, `NOPERM`, script errors) are not counted.
- **Open.** No call reaches Redis for `BreakDuration`. Every operation fails immediately with `CircuitOpen`, as in
  the last row of the table above.
- **Half-open.** After the break, exactly one call is let through as a probe. Concurrent calls stay on the open path.
  If the probe succeeds, the circuit closes. If it fails, the circuit opens for another `BreakDuration`.

Recovery is automatic. In the verification run (threshold 3, break 2 s), the first successful call came 2 975 ms after
Redis returned, and the health check went back to `Healthy`. The state is published as the `cache.circuit.state` gauge
(0 closed, 1 open, 2 half-open) and logged as `CircuitOpened` (1103, warning, with the reason: `ConsecutiveFailures`, `FailureRatio`,
`AuthenticationFailed` or `ProbeFailed`) and `CircuitClosed` (1104, information). Every transition also raises the
`CircuitStateChanged` event (see [EVENTS.md](EVENTS.md)). All breaker settings can be changed at runtime through
`IConfiguration` reload.

```csharp
builder.Services.AddIshanovaRedisCache(options =>
{
    options.ConnectionString = "redis:6379,connectTimeout=2000,asyncTimeout=2000,syncTimeout=2000";
    options.ApplicationId = "orders-api";
    options.CircuitBreaker.ConsecutiveFailureThreshold = 5;
    options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
    options.CircuitBreaker.FailureRatioThreshold = 0.5;   // open when half the calls in 30 s fail (at least 20 calls)
    options.SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded = 16;
});
```

The same settings bind from configuration (`"CircuitBreaker": { "ConsecutiveFailureThreshold": 5, "BreakDuration":
"00:00:15" }`), as in the Web API sample.

## Exception hierarchy

All library exceptions derive from `RedisCacheException`, so one `catch` clause can handle every cache failure.
Argument and state errors use the standard .NET exceptions.

| Exception | Thrown when | What to do |
|---|---|---|
| `CacheUnavailableException` | A remove, invalidation, TTL operation or capture could not be confirmed; or a read failed with `ThrowOnReadFailure` on. `Reason` says why; `IsOutcomeUnknown` is `true` when the command may have been applied. | Retry later (all such operations are safe to repeat), or degrade deliberately. |
| `CacheInvalidationException` | A multi-part operation (several tags, epoch shards or keys) partly failed. `FailedTags` and `SucceededTags` list both sides (keys by hash, never in plain text). | Retry the whole operation; repeating succeeded parts is harmless. |
| `CacheWriteException` | A write failed and `ThrowOnWriteFailure` is on. `WriteResult` carries the details. | Usually nothing: the next read misses and reloads. |
| `CacheFactoryTimeoutException` | Your factory exceeded `FactoryTimeout` and no stale value could be served. A late result is discarded (also one returned synchronously after the timeout); a late failure is logged. The factory keeps its `SourceConcurrency` slot until it really ends, so a source that ignores cancellation cannot exceed the limit. | Investigate the data source; consider `FreshFor` with fail-safe. |
| `CacheSourceOverloadedException` | The source concurrency limit's queue timed out (`SourceConcurrency`). | Shed load; this protects your data source. |
| `CacheReentrancyException` | A factory requested its own key, directly or through a cycle. This would otherwise deadlock. | Fix the factory. The message contains only a hash of the key. |
| `CacheConfigurationException` | The Redis server failed the capability check, the embedding dimensions are wrong, or two caches would share a key space by accident. | Fix the configuration or the server. |
| `ArgumentNullException`, `ArgumentException`, `ArgumentOutOfRangeException` | Invalid keys, tags or options. Option messages name the violated rule. | Fix the call. |
| `InvalidOperationException` | A root-view call on a cache with `RequireTenant`, `ForTenant` on a tenant view, or `InvalidateAllAsync` with `EnableScopeInvalidation = false`. | Fix the call or the configuration. |
| `ObjectDisposedException` | The cache or runtime was disposed. | Do not use caches after shutdown. |
| `OptionsValidationException` | Startup found invalid options; every violation is listed at once. | Fix the options. |

On .NET Framework, all library exceptions are `[Serializable]`, so they cross AppDomain and remoting boundaries with
their extra properties.

## Failures the library handles for you

These never reach your code as exceptions. Each is logged and counted:

| Failure | Handling | Observable through |
|---|---|---|
| A stored payload cannot be decoded (corrupt data, changed type, serializer exception) | Read as a miss; the entry is deleted lazily | `cache.payload.invalid`, rate-limited warning with the exception |
| A key holds a value written by another client | Read as a miss, write fails with `ForeignValue`; never deleted | Rate-limited warning, `cache.redis.failures` |
| A remove finds a value written by another client | Left untouched | `cache.invalidations{result=foreign_value}`, `ForeignValueLeftUntouched` (1206) warning |
| A scheduled refresh fails | The committed value stays; retried at the next interval | `cache.scheduled_refresh{result=failed}`, `ScheduledRefreshFailed` (1207) warning |
| A background refresh fails | Stale value keeps being served; the key backs off for `RefreshFailureBackoff` | `cache.factory.failures{handling=fail_safe}`, warning |
| Fail-safe serves a stale value | The stale value is returned with `IsFailSafe = true` | `cache.factory.failures{handling=fail_safe}`, warning with the exception |
| A late factory result after a timeout | Discarded; a late failure is logged | Warning |
| Background work fails (event publishing, reclaim, lease release, capability check) | Logged, counted; correctness never depends on it | `cache.background.failures`, `BackgroundOperationFailed` log |
| Membership hint or reclaim job lost | Cleanup falls back to TTL | `cache.membership.write.failures`, `cache.reclaim.enqueue.failures` |
| Embedding generator fails | Semantic lookup falls back to exact matching | `cache.semantic.embedding.failures` |
| A failover loses recent removes or invalidations | Replayed automatically after reconnect | `cache.failover.replays` |

## Policies you can configure

| Option | Default | Effect |
|---|---|---|
| `ThrowOnReadFailure` | `false` | Reads throw `CacheUnavailableException` instead of reporting a failed miss. Use when serving uncached data is worse than failing. |
| `ThrowOnWriteFailure` | `false` | Writes throw `CacheWriteException` in addition to reporting the result. |
| `InvalidationRetry.MaxRetries` / `BaseDelay` | 0 / 100 ms | Retries removes and invalidations after transient failures (connection loss, timeouts), with exponential backoff and jitter. Never retries reads or writes. |
| `IncludeCommandDetailsInExceptions` | `false` | StackExchange.Redis adds command and key details to its exception messages. Off by default so keys do not appear in logs; applies only to connections the library creates. |
| `CircuitBreaker` | 10 consecutive, or 50 % of at least 20 calls in 30 s; open 10 s | Stops calling Redis after repeated or frequent failures, so an outage costs fast misses instead of timeouts. |
| `SourceConcurrency` | unlimited / 32 while degraded | Caps concurrent factory calls, protecting your data source when the cache cannot. |
| `EnableFailSafe` (per entry) | `true` | Serves the last value when a refresh fails. |

## What never appears in exceptions or logs

Cache keys appear only as an 8-byte SHA-256 prefix. Values, prompts, tenant IDs, connection strings and credentials
never appear. With `HashKeys = true`, keys and tenant IDs do not appear in Redis key names either.

## Recipes

Treat cache failures as misses (the default):

```csharp
var result = await cache.GetOrCreateAsync(key, LoadAsync);
// result.Value is always from the cache or the source; result.Failure tells you whether Redis was used.
```

Fail when the cache cannot confirm an invalidation:

```csharp
try
{
    await cache.InvalidateTagAsync("prices");
}
catch (RedisCacheException exception)
{
    logger.LogError(exception, "Price cache invalidation failed; retrying");
    await retryQueue.EnqueueAsync(() => cache.InvalidateTagAsync("prices"));
}
```

Retry a partial multi-tag invalidation:

```csharp
catch (CacheInvalidationException exception)
{
    // FailedTags never advanced; SucceededTags did. Repeating the whole call is safe.
    await cache.InvalidateTagsAsync(exception.FailedTags);
}
```
