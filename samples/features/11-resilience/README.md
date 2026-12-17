# 11 Resilience and failure recovery

What each kind of call does when Redis is unreachable, the circuit breaker, fail-safe values when the database fails,
and automatic recovery when the network returns (simulated with a small in-process TCP forwarder, `NetworkSwitch.cs`).

| Call | When Redis fails |
|---|---|
| `GetAsync` | `Miss` with `Failure` set (`IsCacheAvailable = false`); throws only with `ThrowOnReadFailure` |
| `GetOrCreateAsync` | calls the factory and returns its value (`Source = Factory`, `Failure` set) |
| `SetAsync` / `UpdateAsync` | `Status = Failed` (`IsSuccess = false`) |
| `RemoveAsync`, invalidations | throw `CacheUnavailableException` |
| Health check | `Unhealthy` |

## Configuration

```csharp
options.CircuitBreaker.ConsecutiveFailureThreshold = 3;       // default 10
options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(2); // default 10 s; then one probe call decides
var entry = new CacheEntryOptions { Expiration = TimeSpan.FromSeconds(1), FailSafeRetention = TimeSpan.FromMinutes(10) };
```

## Run

```shell
dotnet run --project samples/features/11-resilience -- localhost:6379
```

## Expected output (abridged)

```text
   GetAsync         -> Miss, Failure RedisUnavailable, IsCacheAvailable False
   GetOrCreateAsync -> Hit from Factory, Failure RedisUnavailable
   SetAsync         -> Failed, IsSuccess False, reason CircuitOpen
   RemoveAsync      -> CacheUnavailableException: CircuitOpen
   circuit: Closed -> Open (ConsecutiveFailures); next read failed in 0.0 ms (CircuitOpen)
   health: Unhealthy (Redis is unavailable: CircuitOpen.)
   expired entry, database down: StaleHit, IsFailSafe True, price 12
   disconnected: Miss, Failure CircuitOpen
   recovered after 2.1 s; events: ConnectionLost, Circuit Open, ConnectionRestored, Circuit HalfOpen, Circuit Closed
All 13 checks passed.
```

No failure is reported as a success. The one documented exception is `IDistributedCache.Set`, which throws
`CacheWriteException` (see [ERROR-HANDLING.md](../../../docs/ERROR-HANDLING.md)).
