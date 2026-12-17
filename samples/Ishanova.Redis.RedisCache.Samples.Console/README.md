# Host-less integration (console, .NET 8 and .NET Framework 4.8.1)

The same program on both frameworks, for applications without the Generic Host: classic ASP.NET, WCF, Windows
services, WinForms, WPF and console applications. One runtime is created at startup with `IshanovaRedisCache.Create`
and kept for the process lifetime.

Shows lifecycle events; get, set, update, exists and remove; an initial load of 2 000 records grouped by category with
group listing and group invalidation; read-through with "not found"; a batch load; the synchronous API; a tag
snapshot write; failure handling; a health check; and, with `--semantic`, semantic caching (double opt-in, a group
policy, a warm-up and `SearchAsync` with several matches).

## Run

```shell
dotnet run --project samples/Ishanova.Redis.RedisCache.Samples.Console -f net8.0 -- localhost:6379 --semantic
dotnet run --project samples/Ishanova.Redis.RedisCache.Samples.Console -f net481 -- localhost:6379 --semantic
```

`--semantic` needs Redis 8 (or Redis Stack). Classic `packages.config` projects need the binding redirects described
in [IMPLEMENTATION-GUIDE.md](../../docs/IMPLEMENTATION-GUIDE.md); C# 9 or later is required (`<LangVersion>9.0</LangVersion>`).

## Expected output (abridged; both frameworks print the same)

```text
Get:            Hit, value 'hello'
Update:         Written, exists: True
Initial load:   Completed, 2000 records in ... ms
GetOrCreate #1: NotFound from Factory
GetOrCreate #2: NotFound from RedisCache
Snapshot write: Written
After invalidation: Miss
Health:         Healthy (...)
Semantic search: Similarity, 4 matches
                customer name -> CustomerName (similarity 0.930, group crm, Semantic)
Without opt-in: ExactOnlyNotRequested, 0 matches
```
