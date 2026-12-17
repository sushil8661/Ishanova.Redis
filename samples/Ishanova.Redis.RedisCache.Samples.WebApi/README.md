# ASP.NET Core integration (Web API, .NET 8)

How an ASP.NET Core application registers and uses the cache: configuration from `appsettings.json`, dependency
injection, a second named cache shared with other applications (keyed service), `IDistributedCache`, health checks, a
startup warm-up (`CacheWarmup`, once across instances) with lifecycle-event logging, read-through caching with "not
found" answers and source versions, tag invalidation after a database change, tenants and failure handling.

## Configuration

`appsettings.json`, section `RedisCache` (every option of `RedisCacheOptions` can be set there):

```json
"RedisCache": {
  "ConnectionString": "localhost:6379,abortConnect=false",
  "ApplicationId": "orders-api",
  "Namespace": "v1",
  "DefaultEntryOptions": { "Expiration": "00:10:00" },
  "CircuitBreaker": { "ConsecutiveFailureThreshold": 5, "BreakDuration": "00:00:15" }
}
```

```csharp
builder.Services.AddIshanovaRedisCache(builder.Configuration.GetSection("RedisCache")).AddDistributedCache();
builder.Services.AddIshanovaRedisCache("catalog", options => { /* Shared scope "product-catalog" */ });
builder.Services.AddHealthChecks().AddIshanovaRedisCache(tags: new[] { "ready" });
```

Delegates and factories (`ConnectionFactory`, serializers, embedding generators) are registered in code, never in
configuration.

## Run

```shell
dotnet run --project samples/Ishanova.Redis.RedisCache.Samples.WebApi --urls http://localhost:5199
```

| Request | Expected |
|---|---|
| `GET /health` | `Healthy` (or `Degraded` / `Unhealthy` with the reason) |
| `GET /products/1` | `"source":"RedisCache"`: the warm-up loaded it at startup |
| `PUT /products/1/price/79.50`, then `GET /products/1` twice | first `"source":"Factory"`, then `"RedisCache"`; the product stays in the `products` group |
| `GET /products/1/cached` | `{"cached":true}` (`ExistsAsync`) |
| `GET /products/cached-keys` | `GetGroupMembersAsync` of the `products` group |
| `GET /products/99` | 404; the "not found" answer is cached, the data source is not asked again |
| `GET /brands/northwind` | a list cached under the tag `brand:northwind` |
| `GET /tenants/acme/products/2` | the same cache, isolated per tenant |
| `GET /catalog/banner` | the named, shared cache (scope `s15-product-catalog-v1`) |
| `GET /stats` | data-source calls so far |
