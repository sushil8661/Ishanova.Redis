# 06 Cache stampede protection

200 concurrent requests for one missing key, spread over two application instances, cause **one** database query:
in-process single flight joins callers in the same process, and a distributed lease in Redis makes the other
instance wait for the result instead of loading too. Batches (`GetOrCreateManyAsync`) are protected key by key.

## Configuration

Nothing to configure: `UseDistributedLock` is `true` by default. `LockWaitTimeout` bounds how long a caller waits
for another process's load.

## Run

```shell
dotnet run --project samples/features/06-stampede-protection -- localhost:6379
```

## Expected output (abridged)

```text
-- 200 concurrent requests for one missing key, on two instances
   sources: Factory x10, RedisCache x190
   [ok]   1 database query: one instance loads (in-process single flight plus a distributed lease), the other waits for its result
-- The same stampede without the distributed lock
   [ok]   2 database queries: one per instance (in-process single flight only)
-- Read-through batches are protected too
   20 concurrent GetOrCreateManyAsync calls for the same 20 keys: 1 database queries loading 20 keys in total
All 4 checks passed.
```

`Factory xN` counts callers that shared the single in-process load; the database saw one query.
