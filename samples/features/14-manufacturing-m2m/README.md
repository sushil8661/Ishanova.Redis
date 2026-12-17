# 14 Manufacturing machine-to-machine communication

Two assembly stations exchange job data through the cache with distributed write notifications. Station 2 simulates
a nutrunner: per job, four torque and four angle values, published as **one** value (`WriteCondition = IfNotExists`,
so a resent result is refused). Station 3 receives the `Added` notification, reads the current value, validates it
and records its decision once (`IfNotExists`). Because notifications are best effort, station 3 also catches up from
a group of ready results at startup, after a reconnect and periodically.

## Configuration (Line.cs)

```csharp
options.Sharing = CacheSharing.Shared;              // two applications, one line
options.SharedScopeName = "assembly-line";
options.RequireTenant = true;                      // tenant = plant and line, e.g. "plant-a.line-1"
options.JitterRatio = 0;                           // job data must not expire early at random
options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromHours(8), EnableFailSafe = false };
options.Events.EnableWriteNotifications = true;
```

## Run

```shell
# Scripted run in one process (two separate connections); exit code 0 when every job attempt was processed.
dotnet run --project samples/features/14-manufacturing-m2m -- demo localhost:6379

# Or as two processes, in two terminals:
dotnet run --project samples/features/14-manufacturing-m2m -- station3 localhost:6379
dotnet run --project samples/features/14-manufacturing-m2m -- station2 localhost:6379
```

## Expected output (abridged; measurements are random)

```text
1. Station 2 finishes a job while station 3 is not running yet (its notification is lost):
2. Station 3 starts and catches up from the ready list:
  station-3: processed J091647-0 attempt 1 after catch-up (startup): accepted, all 4 nuts in tolerance
3. Four jobs run at the same time; station 3 reacts to the write notifications:
  station-3: processed J091647-3 attempt 1 after notification Added v8b3a...:0000000000000001: accepted, ...
4. The controller resends job 2's result (duplicate message):
  station 2: J091647-2 attempt 1 was already published; repeat ignored
5. Job 3 is reworked: attempt 2 gets its own key and its own notification:
Summary: processed 6 of 6 job attempts; notifications received 5; repeats or already-done results ignored 6; catch-up added 0.
```

This demonstrates notifications, not a manufacturing system: there is no acknowledgement, redelivery or durable
record, Redis replication is asynchronous, and the physical work of a station must be idempotent. Durable
traceability belongs in a database written by the stations or the MES.
