# 12 Bulk initialization and cache warming

`InitializeAsync` streams any number of records into the cache in pipelined batches, keeps each record's business
group, reports progress and events, runs once across all instances (a distributed lease: the second instance skips),
detects duplicate keys, and accepts collections, dictionaries, JSON streams and files, JSON objects, pages and
callbacks. `ScheduleRefresh` and `RefreshAsync` keep hot data warm.

## Configuration

```csharp
options.Bulk.MaxBatchSize = 1_000;   // records per pipelined batch
options.Bulk.MaxConcurrency = 4;     // batches in flight
var result = await cache.InitializeAsync(
    CacheInitializationSource.FromItems(products, p => "product:" + p.Id, p => new CacheEntryOptions { Group = "category:" + p.Category }),
    new CacheInitializationOptions { Name = "catalog" },
    progress);
```

## Run

```shell
dotnet run --project samples/features/12-bulk-initialization -- localhost:6379
dotnet run --project samples/features/12-bulk-initialization -- localhost:6379 --records=200000
```

## Expected output (abridged; 10 000 records, rates vary by machine)

```text
   progress: 5,473 of 10,000 written (50 %), 0.3 s
   [event] Initialized 'catalog' Completed (10,000 written)
   Completed: 10,000 written in 0.5 s (21,876 records/s); managed memory +1.9 MB
   group category:shoes, first 5 of 2,500: product:10000, product:1000, product:1004, product:1008, product:100 (complete: False)
   instance A: Completed (read 5,000), instance B: Skipped (read 0)
   Completed: 2 written, 1 duplicate skipped; sku:1 = 'first'
   ScheduleRefresh: 3 loads in 2.6 s at a 1 s interval; value 7,3,42
All 15 checks passed.
```

The source is streamed: memory does not grow with the record count. A large load publishes one write notification per
record when `Events.EnableWriteNotifications` is on.
