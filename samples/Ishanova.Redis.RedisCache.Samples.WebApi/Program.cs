using System.Threading;
using Ishanova.Redis.RedisCache;
using Ishanova.Redis.RedisCache.Samples.WebApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

// 1. The default cache, configured from appsettings.json (section "RedisCache"). Isolated to this application.
//    AddDistributedCache() also exposes it as IDistributedCache (session state, output caching, other libraries).
builder.Services.AddIshanovaRedisCache(builder.Configuration.GetSection("RedisCache"))
                .AddDistributedCache();

// 2. A second, named cache that other applications can share. Sharing is always an explicit opt-in.
builder.Services.AddIshanovaRedisCache("catalog", options =>
{
    options.ConnectionString = builder.Configuration["RedisCache:ConnectionString"];
    options.Sharing = CacheSharing.Shared;
    options.SharedScopeName = "product-catalog"; // every participating application uses the same name and Namespace
    options.Namespace = "v1";
});

// 3. Health checks report Healthy, Degraded or Unhealthy with the reason.
builder.Services.AddHealthChecks().AddIshanovaRedisCache(tags: new[] { "ready" });

builder.Services.AddSingleton<ProductRepository>();
builder.Services.AddSingleton<ProductService>();
builder.Services.AddHostedService<CacheWarmup>();

var app = builder.Build();

app.MapHealthChecks("/health");
app.MapGet("/products/{id:int}", (int id, ProductService products, CancellationToken token) => products.GetProductAsync(id, token));
app.MapPut("/products/{id:int}/price/{price:decimal}", (int id, decimal price, ProductService products, CancellationToken token) => products.UpdatePriceAsync(id, price, token));
app.MapGet("/brands/{brand}", (string brand, ProductService products, CancellationToken token) => products.GetBrandAsync(brand, token));
app.MapGet("/tenants/{tenantId}/products/{id:int}", (string tenantId, int id, ProductService products, CancellationToken token) => products.GetTenantProductAsync(tenantId, id, token));
app.MapGet("/catalog/banner", (ProductService products, CancellationToken token) => products.GetCatalogBannerAsync(token));
app.MapGet("/products/{id:int}/cached", async (int id, IRedisCache cache, CancellationToken token) => Results.Ok(new { cached = await cache.ExistsAsync(ProductService.ProductKey(id), token) }));
app.MapGet("/products/cached-keys", async (IRedisCache cache, CancellationToken token) => Results.Ok(await cache.GetGroupMembersAsync(ProductService.ProductGroup, 100, token)));
app.MapGet("/stats", (ProductService products) => Results.Ok(new { repositoryCalls = products.RepositoryCalls }));

app.Run();
