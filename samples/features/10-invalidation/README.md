# 10 Advanced invalidation

- **Tags** (`InvalidateTagAsync`, `InvalidateTagsAsync`): every entry with the tag, in one O(1) call.
- **Groups** (`Group`, `GetGroupMembersAsync`, `InvalidateGroupAsync`): a business group of keys, listable.
- **Group lifetime** (`GroupExpiration`, `GetGroupTimeToLiveAsync`): all entries of a group end together.
- **Soft invalidation** (`CacheInvalidationMode.Soft`): old values are served as stale while each refreshes.
- **Tenant and scope** (`ForTenant(id).InvalidateAllAsync()`, `InvalidateAllAsync()`): never other applications, never `FLUSHDB`.
- **Remote events** (`Events.EnableRemoteNotifications`): other instances are told about invalidations.

## Run

```shell
dotnet run --project samples/features/10-invalidation -- localhost:6379
```

## Expected output (abridged)

```text
   [ok]   the 8 sale items are invalid, the other 32 untouched
   group category:shoes: 10 keys (product:4, product:8, product:12, product:16, product:20, ...), complete: True
   group TTL: 3.0 s; entry TTL capped to 3.0 s
   right after a soft invalidation: StaleHit 10
   hard:tag sale (Remote)
   hard:group category:shoes (Remote)
   soft:tag prices (Remote)
All 10 checks passed.
```

Invalidations are logical and O(1): affected keys are never served again and are removed by their TTL or the
background cleanup. Removes and invalidations **throw** when Redis cannot confirm them (see sample 11). Tags and the
group must be known before a load starts (sample 15 shows why and how).
