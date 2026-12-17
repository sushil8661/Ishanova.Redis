# 07 Cache avalanche protection

Keeps many entries from expiring, reloading and hitting the database at the same moment:

- **TTL jitter** (`JitterRatio`, default 0.10): entries written together expire over the last 10 % of their lifetime,
  never later than configured.
- **Stale-while-revalidate** (`FreshFor`): after `FreshFor`, the old value is served at once while one background
  refresh runs.
- **Early refresh** (`EnableEarlyRefresh`, XFetch): hot keys usually refresh before anyone sees them stale.
- **Source limits** (`SourceConcurrency.MaxConcurrentFactoryCalls`): caps concurrent database queries per process.

## Configuration

```csharp
options.JitterRatio = 0.10;                                  // default
options.SourceConcurrency.MaxConcurrentFactoryCalls = 4;     // default: unlimited
var entry = new CacheEntryOptions { FreshFor = TimeSpan.FromSeconds(30), Expiration = TimeSpan.FromMinutes(10), EnableEarlyRefresh = true };
```

## Run

```shell
dotnet run --project samples/features/07-avalanche-protection -- localhost:6379
```

## Expected output (abridged; timings vary)

```text
   1 000 entries with Expiration = 10 min: JitterRatio 0.10 -> TTLs 08:59 to 09:59; JitterRatio 0 -> 09:59 to 09:59
   after FreshFor: StaleHit, price 11, answered in 7 ms (database latency 50 ms)
   [ok]   one background refresh stored the new price
   early refresh: 100 reads over ~2.5 s, 2 database queries, 1 stale reads
   40 different missing keys at once: 40 queries, at most 4 at the same time
All 6 checks passed.
```

Early refresh is probabilistic, so the number of stale reads varies between runs.
