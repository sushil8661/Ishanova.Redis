# 09 Version-aware consistency and atomic updates

- **Source versions** (`SourceVersion`, `WithSourceVersion`): an older value, from a delayed message or a slow load,
  never replaces a newer one (`SupersededByNewerVersion`).
- **Conditional writes** (`WriteCondition = IfNotExists` / `IfExists`): exactly one of 20 concurrent workers claims a job.
- **Atomic read-modify-write** (`UpdateAsync(key, func)`): no lost update across instances.
- **Tag snapshots** (`CaptureTagVersionsAsync` + `TagSnapshot`): a value loaded before an invalidation is never served
  after it.

## Run

```shell
dotnet run --project samples/features/09-consistency -- localhost:6379
```

## Expected output (abridged; the number of written increments varies)

```text
   write version 2 -> Written; late write of version 1 -> SupersededByNewerVersion (IsSuccess True)
   the slow load returned price 25 to its caller; its write: SupersededByNewerVersion
   20 concurrent claims: 1 Written, 19 ConditionNotMet; owner worker-2
   4 workers x 25 increments: 86 written, counter = 86
   write with an outdated snapshot -> Written: the value is stored with the tag versions of the snapshot, which are
   already outdated, so every read rejects it (docs/CONSISTENCY.md, G-T4).
All 6 checks passed.
```

Things to know:

- `SupersededByNewerVersion` counts as `IsSuccess` (the cache holds data at least as new). Check `Status` when the
  difference matters.
- `UpdateAsync` retries a conflicting update up to 8 times; under heavy contention some updates give up (here 14 of
  100) and return a non-`Written` status. None is lost silently: the counter equals the number of `Written` results.
- A write with an outdated tag snapshot reports `Written`, but the value is never served.
- Commit the database first, then update or remove the cache entry. Redis replication is asynchronous: a failover can
  lose the latest cache write, so the database stays the source of truth.
