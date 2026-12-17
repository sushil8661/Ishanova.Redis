# 13 Distributed write notifications

With `Events.EnableWriteNotifications = true`, a successful write on one instance raises `Added` or `Updated`
(`Origin = Remote`) on the other instances, with the key, tenant and `Version`. The event carries no value: the
listener reads the key and validates what it reads. Refused and superseded writes are not announced; instances
without the option ignore the messages.

## Configuration

```csharp
options.Events.EnableWriteNotifications = true;   // on every instance that writes or listens; off by default

using var subscription = cache.Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, async (e, token) =>
{
    if (e.Origin != CacheEventOrigin.Remote || e.Key is null) return;
    var view = e.Tenant is null ? cache : cache.ForTenant(e.Tenant);
    var current = await view.GetAsync<Product>(e.Key, token);   // read the current value, then validate it
});
```

## Run

```shell
dotnet run --project samples/features/13-write-notifications -- localhost:6379
```

## Expected output (abridged; versions differ)

```text
   storefront: Added product:1 version 5b8ef8c416b41701:0000000000000001 -> read price 19.99
   storefront: Updated product:1 version 5b8ef8c416b41701:0000000000000002 -> read price 19.99
   IfNotExists on an existing key -> ConditionNotMet; older SourceVersion -> SupersededByNewerVersion
   [ok]   refused and superseded writes send no notification
   40 writes to 4 keys: 40 notifications, 40 distinct versions
All 6 checks passed.
```

## Guarantees

Best effort: at most once, possibly out of order, lost while a listener is disconnected or its queue is full, never
replayed. A notification is a hint to read the key, not a message queue: there is no acknowledgement, redelivery or
exactly-once processing. Consumers that must not miss a change also catch up at startup, after `ConnectionRestored`
and periodically (sample 14). Details: [EVENTS.md](../../../docs/EVENTS.md#distributed-write-notifications).
