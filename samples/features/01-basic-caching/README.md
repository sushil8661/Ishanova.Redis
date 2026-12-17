# 01 Basic caching

The everyday calls of `IRedisCache`: `SetAsync`, `GetAsync`, `ExistsAsync`, `UpdateAsync` (value and read-modify-write
forms), `RemoveAsync`, cache-aside versus read-through (`GetOrCreateAsync`), time to live (`GetTimeToLiveAsync`,
`SetTimeToLiveAsync`, sliding expiration with `TouchAsync`), the synchronous methods, and a custom `ICacheSerializer`.

## Configuration

```csharp
await using var runtime = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
{
    options.ConnectionString = "localhost:6379";
    options.ApplicationId = "my-app";   // isolates this application's keys
    options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) };
}));
IRedisCache cache = runtime.DefaultCache;
```

A custom serializer is optional (`.UseSerializer(new MySerializer())` on the cache builder); JSON with
System.Text.Json is the default, and strings and byte arrays are stored as they are.

## Run

```shell
dotnet run --project samples/features/01-basic-caching -- localhost:6379
```

## Expected output (abridged)

```text
-- Update and Remove
   Update existing -> Written; Update absent -> ConditionNotMet; functional Update -> Written
   [ok]   Update only changes keys that exist
-- Cache-aside versus read-through
   [ok]   cache-aside: 3 reads, 1 database query
   [ok]   read-through: 3 reads, 1 database query
-- Time to live
   TTL with the 5 min default (shortened by up to 10 % jitter, see sample 07): 04:30
   sliding entry: 28.5 s left, after Touch 30.0 s
All 13 checks passed.
```

Reads never throw for a missing key: the result's `Status` is `Miss`. `UpdateAsync` changes only keys that exist
(`ConditionNotMet` otherwise). The exit code is 0 when every check passed.
