# Consistency guarantees

These guarantees describe what the library promises when Redis behaves as documented. "Primary" means the Redis
primary that owns the key's slot at the time of the operation. Reads always go to primaries; replica reads are not
offered in 1.0.0.

## Single entry

G-E3 through G-E6 assume Redis retains the relevant version state through the comparison.
[Eviction or failover](#failover-eviction-and-persistence) can break that assumption.

- **G-E1.** Each entry mutation (write, remove, compare-and-delete, touch) is atomic on its primary.
- **G-E2.** A read served by the primary after a write or remove was acknowledged sees that write or remove, or a later
  one.
- **G-E3.** A read-through load never overwrites a version it did not observe, unless it carries a higher source version
  (G-E6). `SetAsync` without `SourceVersion` or `WriteCondition` is last-writer-wins, in the order commands reach Redis.
- **G-E4.** A successful remove writes a tombstone. While it remains, a load that observed the previous state cannot
  store its result. The default factory timeout sizes the protection window and bounds per-call factory timeouts.
- **G-E5.** After logical expiry, the retained entry or a separate fence for a fixed-lifetime group prevents an
  older load that observed absence from storing stale data. The default consistency window is 42 seconds.
- **G-E6.** A write carrying a source version cannot replace a stored value with a higher source version.
  A missing entry or a tombstone has no source version to compare.
- **G-E7.** Readers never see partial or uncommitted data. A new value is published by one atomic write, only after the
  factory succeeded. Until then every reader gets the previously committed value; if the reload fails, fail-safe keeps
  serving it (within `FreshFor`/`Expiration`, or `FailSafeRetention` after expiry).
- **G-E8.** A key that holds a value written by another Redis client is never overwritten or removed by the library.

## Concurrent loads

- With `UseDistributedLock`, one lease holder loads each key, including in `GetOrCreateManyAsync`.
  Waiters compete for released leases. Lease expiry or eviction, or reaching `LockWaitTimeout`, can allow
  overlapping loads. Each write still checks the stored version under G-E3 through G-E6.

## Group contexts

- **G-G1.** A key belongs to at most one group context per scope and tenant. Membership is stored in the entry and
  changes atomically with it: writing the key under another group moves it.
- **G-G2.** After `InvalidateGroupAsync(group)` returns, reads that start afterwards do not return entries of that
  group stored before the call (Strict mode; Bounded mode as G-T6).
- **G-G3.** When a fixed-lifetime group (`GroupExpiration`) expires, all of its entries become invalid at once.

## Your application's responsibilities

The library cannot see your database, so these are part of the contract:

1. **Read committed data in factories.** Do not load rows from an uncommitted transaction.
2. **Invalidate after commit.** Call `RemoveAsync`, `InvalidateTagAsync` or `InvalidateGroupAsync` **after** the
   transaction commits. Invalidating before the commit lets a concurrent load cache the old row again.
3. **Prefer source versions for concurrent writers.** If several writers update the same key with `SetAsync`, pass a
   row version or modification counter as `SourceVersion` so that the newest data wins regardless of timing.
4. **Re-issue critical invalidations after a Redis failover** that may have lost acknowledged writes (see
   [OPERATIONS](OPERATIONS.md)).

## Tag invalidation

### Strict mode (default)

- **G-T1.** After `InvalidateTagAsync(tag)` returns, any read that **starts after the return** does not return an entry
  stored before the invalidation.
- **G-T2.** A read is **not atomic**: the entry and its tag versions may be read on different shards at different
  moments. Async reads can pipeline version checks. Synchronous reads check versions sequentially. It is still safe, because a tag's version never returns to an earlier value. Any
  tag read after the invalidation differs from every earlier snapshot.
- **G-T3.** A read concurrent with an invalidation may return either the old or the new state.
- **G-T4.** `GetOrCreateAsync` captures tag versions **before** calling your factory. If an invalidation happens while
  the factory runs, the stored value is invalid to later readers. The caller that loaded it still receives it.
- **G-T5.** `SetAsync` without a `TagSnapshot` captures versions when `SetAsync` runs. A value your application loaded
  before an invalidation and stores after it can survive. To prevent that, call `CaptureTagVersionsAsync` before loading
  and pass the snapshot in `CacheEntryOptions.TagSnapshot`.

For functional `Update` and `UpdateAsync`, default tags supplement the input tags. Shared tags retain the
input version, so an invalidation during the update still applies. An explicit non-empty tag list replaces
the input list. The merged set must fit `MaxTagsPerEntry`.

### Bounded mode

- **G-T6.** G-T1 holds for reads that start at least `BoundedStaleness` after the invalidation returned, or after this
  process received the invalidation event, whichever comes first.
- **G-T7.** In-process (L1) hits obey the same bound and are also capped by `LocalCache.MaxAge`. L1 requires Bounded
  mode; the combination of L1 with Strict mode fails validation.

### Write-time capture in Bounded mode

- **G-T8.** In Bounded mode, `SetAsync` and loads may capture tag and epoch versions from the local copy instead of
  Redis. A locally cached version can only be older than the current one, so an entry stored with it becomes invalid
  sooner, never later. Correctness is unaffected; at worst an entry is reloaded once more than necessary.

### Soft invalidation

- **G-T9.** After `InvalidateTagAsync(tag, CacheInvalidationMode.Soft)` returns, reads that start afterwards return
  entries stored before the invalidation only as `StaleHit`, never as `Hit`. `GetOrCreateAsync` refreshes each such
  entry once in the background (and serves it under fail-safe if the refresh fails). Cached not-found entries and
  semantic entries are treated as hard-invalidated.
- **G-T10.** Staleness after a soft invalidation is bounded by the entry's own expiration, or by the next invalidation
  of the same tag or scope, whichever comes first: a second invalidation (hard or soft) makes entries stored before the
  first one invalid.
- Softly invalidated entries are not removed by the reclaimer; they are replaced by their refresh or expire by TTL.

## Scope-wide and tenant-wide invalidation

- `InvalidateAllAsync` advances every epoch shard of the scope (or tenant) in one round trip. Each shard is atomic; the
  set is not.
- **G-I5.** After `InvalidateAllAsync` returns, G-T1 applies to every entry of the scope. If it throws
  `CacheInvalidationException`, the shards listed as succeeded have advanced and the rest have not. Retrying is safe.

### Disabling scope invalidation

- **G-I7.** With `EnableScopeInvalidation = false`, entries carry no epoch versions and `InvalidateAllAsync` throws.
  Switching the option in either direction never makes an invalidated entry valid again: entries written under the
  other setting read as misses once and are reloaded.

## Bulk operations

- **G-B1.** `GetManyAsync`, `SetManyAsync`, `GetOrCreateManyAsync` and `RemoveManyAsync` give every key the same
  guarantees as the single-key operation. They are **not atomic across keys**: other clients may observe some keys
  updated and others not, and a partial failure is reported per key (writes) or by exception (removes).
- **G-B2.** `GetOrCreateManyAsync` captures versions for every missing key before calling the factory (G-T4) and writes
  each result version-checked against the state its read observed (G-E3). With `UseDistributedLock`, it takes a lease
  per missing key (one pipelined round trip), loads only the keys it leased, waits up to `LockWaitTimeout` for keys
  leased by others and then loads what is still missing without a lease. Without the lock, in degraded mode, or when the
  leases cannot be taken, it loads without leases, so the same key may be loaded twice concurrently. It is not coalesced
  in-process with single-key loads. The version check keeps the result consistent in every case.

## Time-to-live operations

- **G-L1.** `SetTimeToLiveAsync` and `TouchAsync` change only the exact version they read. If the entry was written,
  removed or invalidated in between, the change is not applied and the method returns `false` (or the newer state wins).
- **G-L2.** A sliding entry never lives past its maximum lifetime, whatever `TouchAsync` or `SetTimeToLiveAsync` do.

## Synchronous APIs

- **G-Y1.** `Get`, `Set` and `Remove` give the same guarantees as their asynchronous counterparts. Removes are not
  retried by `InvalidationRetry`. Before the connection is first established they fail fast instead of waiting.

## Semantic caching

- **G-S1.** A semantic match is returned only for an identical scope (tenant, model ID and every parameter you pass)
  with similarity at or above the threshold. **Whether the cached response actually fits the new prompt depends on the
  embedding model and the threshold. The library cannot guarantee it**; tuning is your responsibility (see
  [SEMANTIC-CACHING.md](SEMANTIC-CACHING.md)).
- **G-S2.** Response content is never shared between tenants.

## Isolation and sharing

- **G-I1.** No operation of an isolated cache reads, writes, locks, publishes to, invalidates, reclaims, evicts,
  searches or purges any key, channel, stream or index outside its scope.
- **G-I2.** Removing, refreshing, invalidating or purging one application's isolated cache never changes what another
  application's cache returns.
- **G-I3.** A tenant view never returns another tenant's data or the root view's data, and a tenant invalidation never
  affects other tenants. Root `InvalidateAllAsync` intentionally covers every tenant of the scope.
- **G-I4.** Shared scopes share all state among participants, by explicit opt-in. Participants with a different
  `SchemaVersion` or serializer read each other's entries as misses, never as wrong data.
- **G-I6.** The library never issues `FLUSHALL`, `FLUSHDB` or `KEYS`.
- **G-I8.** With `HashKeys = true`, user keys, tags and tenant IDs appear in Redis only as SHA-256 hashes. The scope
  segment (`ApplicationId`, `Namespace` or `SharedScopeName`) stays readable, because operators need it.

## Failover, eviction and persistence

- **G-F1.** Redis replication is asynchronous. A write, remove or invalidation acknowledged by a primary that fails
  before replicating can be lost. The library does not use `WAIT`, because it would block the shared connection.
  - **Automatic recovery:** each process journals its own removes and invalidations for `FailoverRecovery.ReplayWindow`
    (default 60 s) and replays them after reconnects and topology changes. A replay can only cause extra misses, never
    stale data.
  - **Residual risk:** a remove or invalidation issued by a process that itself stops during the failover window, or
    one older than the replay window, can stay lost. Stale data is then possible until the entry's TTL expires. Use
    short TTLs for data where this matters.
- **G-F2.** Evicting a tag or epoch key invalidates dependent entries when their versions are checked.
  Evicting an entry, a remove tombstone or a version fence can erase the evidence of a newer mutation.
  For example, a loader observes a miss, another process removes the key, and Redis evicts the tombstone.
  The loader now sees the same absent state and can publish its stale result. This also applies to semantic
  fences. TTL limits how long Redis keeps a key and cannot prevent early eviction. Use `noeviction` with
  adequate capacity for eviction protection. It does not prevent failover loss or out-of-memory errors.

## Multi-key steps that are not atomic, and why they are safe

| Steps | What can happen in between | Why it is safe |
|---|---|---|
| Capture tag versions → factory → write | An invalidation | The stored snapshot is older, so readers reject the entry (G-T4) |
| Write → membership hint | The hint is lost | Hints only speed up cleanup; TTL reclaims the entry |
| Invalidate → event / cleanup job | The event or job is lost | Strict mode is unaffected; Bounded mode is limited by `BoundedStaleness`; cleanup falls back to TTL |
| Entry read → tag reads (Strict) | Tags change | G-T2 |
| Semantic content write → document write | The document write fails | The content expires by TTL |
| Semantic document read → content read | The content expired | Treated as a miss; the document is removed lazily |
| Cleanup lists members → deletes them | The entry was rewritten | Deletes are version-checked and skip newer values |
| Exact-LRU evicts → deletes the entry | The entry was rewritten | The newest value is evicted; acceptable LRU behaviour at capacity |

## Cancellation

Cancelling a call's `CancellationToken` stops only that caller's wait, immediately, including for reads already sent
to Redis. A load shared with other callers keeps running for them. A write, remove or invalidation that was cancelled
may already have been applied, because commands already sent to Redis cannot be recalled; all of them are safe to
retry.
