# Ishanova.Redis.RedisCache

One NuGet package for complete Redis cache management in .NET: read-through caching with stampede protection,
negative caching, expiration jitter, stale-while-revalidate, fail-safe, O(1) tag and scope invalidation (hard or
soft), bulk operations, application and tenant isolation, an optional in-process L1 cache, failover recovery, health
checks, an `IDistributedCache` adapter and semantic caching for LLM responses. One package serves .NET Framework
4.6.2+ and modern .NET.

| If you want to… | Read |
|---|---|
| Add the cache to an application, step by step | [Implementation guide](IMPLEMENTATION-GUIDE.md) |
| Look up an option and its default | [Configuration](CONFIGURATION.md) |
| Look up a type or member | [API reference](api/index.md) |
| Decide how to handle failures, or tune the circuit breaker | [Error handling](ERROR-HANDLING.md) |
| Know the exact guarantees under concurrency | [Consistency guarantees](CONSISTENCY.md) |
| Know what each operation costs | [Performance characteristics](PERFORMANCE.md) |
| Run it in production | [Operations and monitoring](OPERATIONS.md) |
| Cache LLM responses | [Semantic caching](SEMANTIC-CACHING.md) |
| Check what has been verified | [Compatibility](COMPATIBILITY.md), [Benchmarks](BENCHMARKS.md) |
| Know what is not done or not verified yet | [Known limitations](KNOWN-LIMITATIONS.md) |
