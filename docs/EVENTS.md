# Lifecycle events

Every cache exposes `IRedisCache.Events` (type `RedisCacheEvents`). Subscribe to the event types you need and receive
a `CacheEvent` for each occurrence. Events are optional: with no subscription, raising an event is one flag check and
allocates nothing.

```csharp
using var subscription = cache.Events.Subscribe(
    CacheEventTypes.CacheMiss | CacheEventTypes.RefreshFailed | CacheEventTypes.CircuitStateChanged,
    e => logger.LogInformation("{Type} key={Key} status={Status}", e.Type, e.Key, e.Status));

// Asynchronous handlers are supported; the token is cancelled when the subscription or the cache is disposed.
using var warmer = cache.Events.Subscribe(CacheEventTypes.Invalidated, async (e, cancellationToken) =>
{
    if (e.Tag == "prices")
    {
        await priceCatalog.WarmAsync(cancellationToken);
    }
});
```

Dispose the returned `IDisposable` to unsubscribe. Subscriptions belong to the cache (all tenant views of it share
them); Use `CacheEvent.Tenant` to filter readable identifiers. Remote writes with hashed identifiers have no tenant metadata.

## Event types (`CacheEventTypes`, a flags enum)

| Type | Raised when | Main properties |
|---|---|---|
| `Initializing` | `InitializeAsync` starts loading in this process. | `Initialization` (progress), `Group` |
| `Initialized` | A load completed (`Status` `Completed` or `CompletedWithErrors`), or was skipped because it had already completed (`Status` `skipped`). | `Initialization` |
| `InitializationFailed` | A load failed, was cancelled, or timed out waiting for another process. | `Initialization`, `Exception` |
| `CacheHit` | A read returned a cached answer. `Status`: `hit`, `stale_hit` or `not_found` (a cached "not found"). | `Key`, `Status` |
| `CacheMiss` | A read found no servable answer. `Failure` is set when Redis could not be read. | `Key`, `Failure` |
| `Expired` | A read found an entry whose lifetime had ended. Raised before the `CacheMiss`. | `Key` |
| `Refreshing` | A refresh started. `Status`: `manual`, `scheduled`, `background` or `early`. | `Key`, `Status`, `Group` |
| `Refreshed` | A refresh stored its result. `Status`: `<kind>:<write status>`, for example `scheduled:Written`. | `Key`, `Status` |
| `RefreshFailed` | The factory threw or timed out, or the write failed (`Status` `<kind>:write_<reason>`). | `Key`, `Exception` |
| `Added` | A write stored a value for a key without a live value (and, with write notifications, such a write by another process). | `Key`, `Group` (local only), `Version`, `Origin` |
| `Updated` | A write replaced a live value (and, with write notifications, such a write by another process). | `Key`, `Group` (local only), `Version`, `Origin` |
| `Removed` | `Remove`/`RemoveAsync`/`RemoveManyAsync` (and, with remote notifications, removes by other processes). | `Key`, `Origin` |
| `Invalidated` | A tag, group, tenant or the scope was invalidated. `Status`: `hard:tag`, `soft:tag`, `hard:group`, `soft:group`, `hard:tenant`, `hard:scope` (and `soft:` variants). | `Tag`, `Group`, `Tenant`, `Status`, `Origin` |
| `Evicted` | The cache itself dropped an entry: `Status` `lru` (exact LRU capacity) or `l1` (in-process cache capacity). | `Key`, `Status` |
| `CircuitStateChanged` | The circuit breaker opened, moved to half-open or closed. `Status` is the reason it opened: `ConsecutiveFailures`, `FailureRatio`, `AuthenticationFailed` or `ProbeFailed`. | `CircuitState`, `PreviousCircuitState` |
| `ConnectionLost` | StackExchange.Redis reported a failed connection. `Status` is the endpoint. | `Exception`, `Failure` |
| `ConnectionRestored` | A connection was restored. `Status` is the endpoint. | |
| `Failover` | The topology changed: `configuration_changed:<endpoint>` or `server_maintenance`. | `Status` |

Combinations: `KeyEvents` (all per-key types), `CacheWideEvents` (initialization, invalidation, circuit, connection,
failover), `All`.

## `CacheEvent` properties

| Property | Type | Meaning |
|---|---|---|
| `Type` | `CacheEventTypes` | Exactly one flag. |
| `CacheName` | `string` | The named cache (`""` for the default). |
| `Application` | `string` | The key prefix (`KeyPrefix`) the cache writes under. |
| `Tenant` | `string?` | The tenant when known. `null` for root, cache-wide events and remote writes with hashed identifiers. |
| `Timestamp` | `DateTimeOffset` | When the event was raised, from the cache's `TimeProvider`. |
| `Origin` | `CacheEventOrigin` | `Local` (this process) or `Remote` (another process, via remote notifications). |
| `Key` | `string?` | The cache key, for per-key events (not available for remote events of hashed keys). |
| `Group`, `Tag` | `string?` | The group or tag concerned. |
| `Version` | `string?` | For `Added` and `Updated`: an opaque value that changes with every write of the key. The same version in two events means the same write (use it to ignore repeats). It does not order writes and is not the `SourceVersion`. |
| `Status` | `string?` | A short machine-readable detail, as listed above. |
| `CircuitState`, `PreviousCircuitState` | `CacheCircuitState?` | For `CircuitStateChanged`. |
| `Failure` | `CacheFailureReason` | Why Redis could not be used, when relevant. |
| `Exception` | `Exception?` | The failure, for failed refreshes, initializations and connection events. |
| `Initialization` | `CacheInitializationProgress?` | Counts for initialization events. |

## Delivery guarantees

Read this before relying on events.

- **In process, asynchronous, ordered.** Each subscription has its own bounded queue and its own delivery task.
  Events of one subscription are delivered one at a time, in the order they were raised. A slow handler delays only
  its own subscription; cache operations never wait for handlers.
- **Bounded, may drop.** When a subscription's queue is full (`Events.QueueCapacity`, default 1 024), the newest
  event is dropped and counted in `Events.DroppedEventCount` (log event 1801, throttled). Nothing grows without bound.
- **Handler failures are isolated.** An exception from a handler is logged (event 1800) and delivery continues. It
  never affects the cache operation or other subscriptions.
- **No recursion.** Cache calls made from inside a handler raise no further events, so a handler cannot start an
  event loop (it still performs the operation).
- **Subscribing takes effect for the next operation.** A write already in flight when an `Added`/`Updated` handler
  subscribes raises no event.
- **At most once, not durable.** Events are not persisted or replayed. A process that stops loses its queued events.
- **Remote events** come from the library's Redis pub/sub channel: removes and invalidations with
  `Events.EnableRemoteNotifications = true`, successful writes with `Events.EnableWriteNotifications = true` (see
  [Distributed write notifications](#distributed-write-notifications)). They are at most once: messages published while
  a process is disconnected are lost. A process never receives its own changes as remote events. Without these options,
  events describe this process only.
- **`Expired` is observed, not pushed.** It is raised when a read finds an expired entry. Redis expiring a key that
  is never read again raises nothing; the library does not use keyspace notifications.
- **No exactly-once promise.** The library does not deduplicate events, and the same change can be seen by
  several processes (each raises its own local event; with remote notifications, others raise a remote one).
  Handlers that act on events should tolerate repeats.

Use events for observability, metrics, cache warming and diagnostics. Do not use them as a source of truth or as a
reliable message bus.

## Distributed write notifications

With `Events.EnableWriteNotifications = true`, a successful write in one process is announced to the other processes
of the same cache (same scope: `ApplicationId` or `SharedScopeName`, `Namespace` and `KeyPrefix`). They raise `Added`
or `Updated` with `Origin = Remote` and the `Version` of the write. Readable identifiers also supply `Key` and `Tenant`. It is off by default and
read at startup; set it on every process that writes or listens.

- **What is announced:** writes that return `Written`, from `Set`/`SetAsync`, `Update`/`UpdateAsync`, `SetManyAsync`,
  read-through loads and refreshes, and `InitializeAsync`. Not announced: cached "not found" answers, and writes that
  return `ConditionNotMet`, `SupersededByNewerVersion`, `Failed` or `OutcomeUnknown`.
- **How:** one `PUBLISH` per successful write on the scope's existing channel, sent after the write, in the
  background. With L1 enabled, the same message also evicts the key from other processes' L1, so no extra message is
  sent. Turning notifications off leaves normal L1 eviction messages in place. Bulk and initial loads can publish
  one message per successful value write. The write script checks the previous value's TTL when needed to classify
  the change. In the [mixed workloads](BENCHMARKS.md#write-notifications-off-vs-on-2026-12-17), median operation
  latency rose about 8% to 13% without L1. The benchmark combined reads and writes in one histogram.
- **The event carries no value.** Read the key (through `ForTenant(e.Tenant)` for tenant keys) to get the current
  value. By the time you read it, the value may have changed again, expired or been removed: validate what you read.
- **Best effort.** Delivery is at most once. A notification is lost if the listener is disconnected or its event
  queue is full, and it is never replayed. Notifications of different keys can arrive in any order, and a notification
  can arrive after a later change of the same key. A listener that must not miss a change also catches up: list a
  group (`GetGroupMembersAsync`) or read the keys it expects at startup, after `ConnectionRestored` and periodically.
- **Hashed identifiers.** Both `Key` and `Tenant` are `null` on remote writes when `HashKeys = true`.
  Even with `HashKeys = false`, the library hashes identifiers if the tenant and key together exceed 256 UTF-8
  bytes or either contains braces or control characters. The version remains available. A null tenant alone
  cannot identify a root write. If the key is missing, use your own known tenant and key list for catch-up.

This is a notification, not messaging. There is no acknowledgement, redelivery, durable queue or exactly-once
processing; a consumer that acts on a notification must make its action idempotent, for example by recording
completion with `WriteCondition = IfNotExists`.

```csharp
// Station 3: react to station 2's results, then read and validate the current value
// (samples/features/14-manufacturing-m2m).
_notifications = cache.Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, OnWriteAsync);

private async ValueTask OnWriteAsync(CacheEvent notification, CancellationToken cancellationToken)
{
    if (notification.Origin != CacheEventOrigin.Remote || notification.Tenant != Line.Tenant
        || !Line.TryParseResultKey(notification.Key, out var jobId, out var attempt))
    {
        return;
    }

    await ProcessAsync(notification.Key!, jobId, attempt, "notification", cancellationToken);  // reads GetAsync, validates
}
```
