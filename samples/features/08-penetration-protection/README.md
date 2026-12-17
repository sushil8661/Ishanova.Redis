# 08 Cache penetration protection

Requests for keys that do not exist must not all reach the database. The factory returns
`CacheFactoryResult<T>.NotFound()`, and the cache stores that answer for `NotFoundExpiration`; repeated requests are
answered from Redis with `Status = NotFound`. A flood of random IDs is capped by `SourceConcurrency`.

## Configuration

```csharp
options.DefaultEntryOptions = new CacheEntryOptions { NotFoundExpiration = TimeSpan.FromSeconds(30) }; // default 30 s
options.SourceConcurrency.MaxConcurrentFactoryCalls = 8;
options.SourceConcurrency.QueueTimeout = TimeSpan.FromSeconds(10); // then CacheSourceOverloadedException
```

## Run

```shell
dotnet run --project samples/features/08-penetration-protection -- localhost:6379
```

## Expected output (abridged)

```text
   100 requests: NotFound (HasValue False), 1 database query, cached answer expires in 29 s
   [ok]   until NotFoundExpiration ends, the cached 'not found' answer is still served
   [ok]   after RemoveAsync the new product is loaded at once
   500 random IDs: 500 queries, at most 8 at once; the same 500 again: 0 more queries
All 5 checks passed.
```

When a missing record is created, remove its key (or set the new value) after the database commit. Each new random
ID still costs one query: reject IDs your application can recognise as invalid before calling the cache. The library
has no Bloom filter.
