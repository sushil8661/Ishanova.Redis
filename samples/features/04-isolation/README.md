# 04 Application, namespace and tenant isolation

The same key (`config:theme`) written by different applications, namespaces, shared scopes and tenants, without any
mixing; intentional sharing between applications; `RequireTenant`; physical removal of one tenant's data
(`PurgeScopeAsync`); and the actual Redis key names.

## Configuration

| Mode | Settings | Key scope |
|---|---|---|
| Isolated (default) | `ApplicationId` (required), `Namespace` | only this application |
| Shared | `Sharing = Shared`, `SharedScopeName`, `Namespace`; `ApplicationId` must be unset | every application with the same name and namespace |
| Tenants | `cache.ForTenant("contoso")`, optionally `RequireTenant = true` | subdivides either mode |

## Run

```shell
dotnet run --project samples/features/04-isolation -- localhost:6379
```

## Expected output (abridged; the run id differs)

```text
   orders          Isolated scope a13-orders-2d9dfc-v1    -> theme of orders
   orders-v2       Isolated scope a13-orders-2d9dfc-v2    -> theme of orders-v2
   billing         Isolated scope a14-billing-2d9dfc-v1   -> theme of billing
   catalog-web     Shared   scope s14-catalog-2d9dfc-v1   -> theme of catalog-web
   [ok]   the mobile app reads what the web shop wrote (same shared scope, Namespace v1)
   contoso -> dark, fabrikam -> light
   [ok]   RequireTenant rejects calls without a tenant
-- How the scopes look in Redis
   isc:a13-orders-2d9dfc-v1:v1:e:{r:0::config:theme}
   isc:a11-saas-2d9dfc-v1:v1:e:{r:7:contoso:config:theme}
All 13 checks passed.
```

## Logical isolation is not security

Scopes and tenants prevent *accidental* mixing by correct code. They are not access control: any client that can
connect to the Redis server can read every key. To enforce boundaries, give each application its own Redis user
restricted to its key prefix and channel (Redis ACL, for example `~isc:a6-orders-* &isc:a6-orders-*` for
ApplicationId `orders`; the tested command set is in [docs/OPERATIONS.md](../../../docs/OPERATIONS.md#restricting-the-redis-user-to-the-caches-keys-acl)),
or its own Redis instance, and use TLS.
`HashKeys = true` keeps keys, tags and tenant IDs out of key names; values remain readable.
