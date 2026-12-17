using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Samples.WebApi;

/// <summary>Reads products through the cache and keeps the cache consistent when products change.</summary>
public sealed partial class ProductService(
    IRedisCache cache,
    [FromKeyedServices("catalog")] IRedisCache catalogCache,
    ProductRepository repository,
    ILogger<ProductService> logger)
{
    /// <summary>The group context of every product entry: listable with GetGroupMembersAsync, invalidated with InvalidateGroupAsync.</summary>
    public const string ProductGroup = "products";

    /// <summary>
    /// The options of every product entry, shared by read-through loads and the startup warm-up. A group must be known before
    /// a value is loaded (its version is captured first), so it cannot depend on the loaded product.
    /// </summary>
    public static CacheEntryOptions ProductOptions { get; } = new()
    {
        Expiration = TimeSpan.FromMinutes(10), // hard limit
        FreshFor = TimeSpan.FromMinutes(1),    // afterwards: serve stale, refresh once in the background
        Tags = new[] { "products" },
        Group = ProductGroup,
    };

    public static string ProductKey(int id) => "product:" + id;

    public static string BrandTag(string brand) => "brand:" + brand;

    /// <summary>Read-through: one data-source call per key, however many requests arrive at once.</summary>
    public async Task<IResult> GetProductAsync(int id, CancellationToken cancellationToken)
    {
        var result = await GetSharedProductAsync(id, cancellationToken);
        ReportIfCacheUnavailable(result.Failure);
        return result.Status == CacheResultStatus.NotFound
            ? Results.NotFound()
            : Results.Ok(new { product = result.Value, source = result.Source.ToString(), cacheFailure = result.Failure.ToString() });
    }

    /// <summary>A list cached under a tag, so it can be invalidated with every other entry of the brand in O(1).</summary>
    public async Task<IResult> GetBrandAsync(string brand, CancellationToken cancellationToken)
    {
        var result = await cache.GetOrCreateAsync(
            "brand-products:" + brand,
            token => new ValueTask<IReadOnlyList<Product>>(repository.FindByBrandAsync(brand, token)),
            new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5), Tags = new[] { BrandTag(brand) } },
            cancellationToken);

        ReportIfCacheUnavailable(result.Failure);
        return Results.Ok(new { products = result.Value, source = result.Source.ToString() });
    }

    /// <summary>Changes the data source first, then invalidates. A failed invalidation is never silent: it throws.</summary>
    public async Task<IResult> UpdatePriceAsync(int id, decimal price, CancellationToken cancellationToken)
    {
        var product = await repository.UpdatePriceAsync(id, price, cancellationToken);
        if (product is null)
        {
            return Results.NotFound();
        }

        try
        {
            await cache.RemoveAsync(ProductKey(id), cancellationToken);
            await cache.InvalidateTagAsync(BrandTag(product.Brand), cancellationToken);
        }
        catch (RedisCacheException exception)
        {
            // The database change is committed; the cache may still serve the old price. Tell the caller to retry.
            LogInvalidationFailed(logger, exception, id);
            return Results.Problem("The product was saved, but the cache could not be updated. Retry the request.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Ok(product);
    }

    /// <summary>
    /// The same product cache, isolated per tenant: entries, tags and invalidations never cross tenants. Product data is
    /// shared by every tenant, so it is read through the root cache, which <see cref="UpdatePriceAsync"/> invalidates; a
    /// tenant's own entry is keyed by the shared product's version, so after an update every tenant gets the new price
    /// (entries of older versions are never read again and simply expire).
    /// </summary>
    public async Task<IResult> GetTenantProductAsync(string tenantId, int id, CancellationToken cancellationToken)
    {
        var shared = await GetSharedProductAsync(id, cancellationToken);
        ReportIfCacheUnavailable(shared.Failure);
        if (shared.Value is not { } product)
        {
            return Results.NotFound();
        }

        var result = await cache.ForTenant(tenantId).GetOrCreateAsync(
            ProductKey(id) + ":v" + product.Version,
            _ => new ValueTask<Product>(product),
            new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10) },
            cancellationToken);

        return Results.Ok(new { tenantId, product = result.Value, source = result.Source.ToString() });
    }

    /// <summary>The product as every tenant shares it: one data-source call per key, an older version never replacing a newer one.</summary>
    private ValueTask<CacheResult<Product>> GetSharedProductAsync(int id, CancellationToken cancellationToken) =>
        cache.GetOrCreateAsync(
            ProductKey(id),
            async (context, token) =>
            {
                var product = await repository.FindAsync(id, token);
                return product is null
                    ? CacheFactoryResult<Product>.NotFound()                                // cached briefly: protects the database
                    : CacheFactoryResult<Product>.Found(product).WithSourceVersion(product.Version); // an older version never replaces a newer one
            },
            ProductOptions,
            cancellationToken);

    /// <summary>A named cache shared with other applications (opt-in through <c>CacheSharing.Shared</c>).</summary>
    public async Task<IResult> GetCatalogBannerAsync(CancellationToken cancellationToken)
    {
        var result = await catalogCache.GetOrCreateAsync(
            "banner",
            _ => new ValueTask<string>("Free shipping this week"),
            new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(30) },
            cancellationToken);

        return Results.Ok(new { banner = result.Value, source = result.Source.ToString() });
    }

    public int RepositoryCalls => repository.Calls;

    private void ReportIfCacheUnavailable(CacheFailureReason failure)
    {
        if (failure != CacheFailureReason.None)
        {
            // The request still succeeded from the data source; the cache could not be used for it.
            LogCacheUnavailable(logger, failure);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache unavailable ({Reason}); the response was served from the data source.")]
    private static partial void LogCacheUnavailable(ILogger logger, CacheFailureReason reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Product {ProductId} was saved but the cache could not be invalidated.")]
    private static partial void LogInvalidationFailed(ILogger logger, Exception exception, int productId);
}
