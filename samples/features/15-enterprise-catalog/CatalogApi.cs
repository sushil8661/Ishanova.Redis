using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Samples.EnterpriseCatalog;

/// <summary>One API process. All three processes run this same code with a different port.</summary>
public static class CatalogApi
{
    public static async Task<int> RunAsync(int port, string redis, string applicationId, string databasePath)
    {
        if (!System.IO.File.Exists(databasePath))
        {
            CatalogDatabase.Create(databasePath); // the first process started by hand creates the shared database
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddSingleton(new CatalogDatabase(databasePath));
        builder.Services.AddSingleton(new InstanceInfo("api-" + port));
        builder.Services.AddSingleton<CatalogService>();
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new DemoEmbeddingGenerator());

        // The cache: same ApplicationId in every process, so they share one scope in Redis.
        builder.Services.AddIshanovaRedisCache(options =>
        {
            options.ConnectionString = redis;
            options.ApplicationId = applicationId;
            options.TagValidation = TagValidationMode.Bounded;      // required by L1; invalidations seen within 1 s
            options.BoundedStaleness = TimeSpan.FromSeconds(1);
            options.LocalCache.Enabled = true;                      // L1 in each process, L2 in Redis
            options.LocalCache.MaxAge = TimeSpan.FromSeconds(30);
            options.Events.EnableWriteNotifications = true;          // cross-instance write notifications
            options.DefaultEntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10), NotFoundExpiration = TimeSpan.FromMinutes(1) };
            options.SourceConcurrency.MaxConcurrentFactoryCalls = 16; // protects the database during mass expiry
        })
        .AddSemanticCache(semantic =>
        {
            semantic.AllowSemanticSearch = true;
            semantic.Dimensions = DemoEmbeddingGenerator.Dimensions;
            semantic.MinSimilarity = 0.80;
        });
        builder.Services.AddHealthChecks().AddIshanovaRedisCache();

        var app = builder.Build();
        var catalog = app.Services.GetRequiredService<CatalogService>();
        await catalog.LoadIndexAsync(CancellationToken.None);
        using var notifications = app.Services.GetRequiredService<IRedisCache>().Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, catalog.OnRemoteWrite);

        app.MapHealthChecks("/health");
        app.MapGet("/products/{id:int}", async (int id, string? tenant, CatalogService service, CancellationToken token) =>
        {
            try
            {
                var response = await service.GetProductAsync(id, tenant ?? "contoso", token);
                return response.Product is null ? Results.NotFound(response) : Results.Ok(response);
            }
            catch (InvalidOperationException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable); // nothing cached, database down
            }
        });
        app.MapGet("/products/{id:int}/cache-aside", async (int id, string? tenant, CatalogService service, CancellationToken token) =>
            Results.Ok(await service.GetProductCacheAsideAsync(id, tenant ?? "contoso", token)));
        app.MapPut("/products/{id:int}/price/{price:decimal}", async (int id, decimal price, CatalogService service, CancellationToken token) =>
            Results.Ok(await service.UpdatePriceAsync(id, price, token)));
        app.MapPost("/products/{id:int}/change-message", async (int id, string tenant, decimal price, long version, CatalogService service, CancellationToken token) =>
            Results.Ok(new { status = await service.ApplyChangeMessageAsync(id, tenant, price, version, token) }));
        app.MapPost("/brands/{brand}/invalidate", async (string brand, CatalogService service, CancellationToken token) =>
        {
            await service.InvalidateBrandAsync(brand, token);
            return Results.NoContent();
        });
        app.MapPost("/categories/{category}/invalidate", async (string category, CatalogService service, CancellationToken token) =>
        {
            await service.InvalidateCategoryAsync(category, token);
            return Results.NoContent();
        });
        app.MapGet("/categories/{category}/cached", async (string category, string? tenant, CatalogService service, CancellationToken token) =>
            Results.Ok(await service.CachedKeysAsync(category, tenant ?? "contoso", token)));
        app.MapGet("/ask", async (string q, string? tenant, CatalogService service, CancellationToken token) =>
            Results.Ok(await service.AskAsync(q, tenant ?? "contoso", token)));
        app.MapPost("/admin/database/{state}", async (string state, CatalogDatabase database, CancellationToken token) =>
        {
            await database.SetAvailableAsync(state == "up", token);
            return Results.NoContent();
        });
        app.MapGet("/stats", (CatalogService service) => Results.Ok(service.Stats()));
        app.MapGet("/notifications", (CatalogService service) => Results.Ok(service.Notifications()));

        await app.RunAsync();
        return 0;
    }
}
