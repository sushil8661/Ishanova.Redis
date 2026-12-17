# 03 Hybrid L1/L2 caching

An in-process L1 cache in front of Redis (L2). Reads served from memory avoid the network round trip; a write on any
instance evicts the key from every instance's L1 through the cache's Redis pub/sub channel, and invalidations are seen
within `BoundedStaleness`. Also: exact LRU in Redis (`ExactLru`), for caches that need a hard entry limit.

## Configuration

```csharp
options.TagValidation = TagValidationMode.Bounded;   // required by L1
options.BoundedStaleness = TimeSpan.FromSeconds(1);   // how long tag and group versions are trusted locally
options.LocalCache.Enabled = true;
options.LocalCache.MaxAge = TimeSpan.FromSeconds(30); // an L1 copy is used at most this long
options.LocalCache.SizeLimitBytes = 16 * 1024 * 1024;

// Optional, separate feature: exact LRU eviction in Redis (one extra script per read hit).
options.ExactLru.Enabled = true;
options.ExactLru.Capacity = 100;
```

## Run

```shell
dotnet run --project samples/features/03-hybrid-l1-l2 -- localhost:6379
```

## Expected output (abridged; latencies vary by machine)

```text
-- Where a value comes from
   A: Factory, then LocalCache; B: RedisCache, then LocalCache
-- Read latency: L1 versus Redis
   average read: L1 13.1 us, Redis 278.1 us
-- Consistency across instances
   A read the new price after 1 ms
   [ok]   a write on B evicts the key from A's L1 (pub/sub), so A reads the new value
-- Bounded memory in Redis: exact LRU (optional)
   Evicted events: product:2
All 6 checks passed.
```

L1 trades a bounded staleness window for latency: an invalidation published while an instance is disconnected is
seen after `BoundedStaleness` (versions are re-read), and every L1 copy expires after `LocalCache.MaxAge`.
