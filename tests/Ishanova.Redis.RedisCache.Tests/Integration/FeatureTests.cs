using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>I-09, I-10, I-11, I-17, I-18, I-23, I-24, I-25, bulk operations, IDistributedCache and health.</summary>
[Trait("Category", "Redis")]
public sealed class FeatureTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task I09_StaleWhileRevalidate_ReturnsStaleThenRefreshesOnceInTheBackground()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.JitterRatio = 0);
        var options = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(1), FreshFor = TimeSpan.FromMilliseconds(300) };
        var calls = 0;
        async ValueTask<int> Factory(CancellationToken token)
        {
            var call = Interlocked.Increment(ref calls);
            await Task.Delay(100, token);
            return call;
        }

        await test.Cache.GetOrCreateAsync("swr", Factory, options, Token);
        await Task.Delay(500, Token);
        var stale = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => test.Cache.GetOrCreateAsync("swr", Factory, options, Token).AsTask()));
        await WaitUntilAsync(async () => (await test.Cache.GetAsync<int>("swr", Token)).Value == 2);
        var fresh = await test.Cache.GetOrCreateAsync("swr", Factory, options, Token);

        Assert.All(stale, result => Assert.Equal(CacheResultStatus.StaleHit, result.Status));
        Assert.All(stale, result => Assert.Equal(1, result.Value));
        Assert.Equal(CacheResultStatus.Hit, fresh.Status);
        Assert.Equal(2, fresh.Value);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task I10_FailSafe_ServesTheRetainedValueWhenTheFactoryFails()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.JitterRatio = 0);
        var options = new CacheEntryOptions
        {
            Expiration = TimeSpan.FromMilliseconds(400),
            FailSafeRetention = TimeSpan.FromMinutes(1),
            EnableFailSafe = true,
        };

        await test.Cache.GetOrCreateAsync("fs", _ => new ValueTask<string>("good"), options, Token);
        await Task.Delay(600, Token);
        var plainGet = await test.Cache.GetAsync<string>("fs", Token);
        var failSafe = await test.Cache.GetOrCreateAsync<string>("fs", _ => throw new TimeoutException("source down"), options, Token);

        Assert.False(plainGet.HasValue, "An expired fail-safe value was returned as a plain hit (§9.2a).");
        Assert.True(failSafe.IsFailSafe);
        Assert.Equal("good", failSafe.Value);
    }

    [Fact]
    public async Task I11_Sliding_ExtendsOnAccessButNeverPastTheMaximumLifetime()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var options = new CacheEntryOptions { SlidingExpiration = TimeSpan.FromMilliseconds(800), Expiration = TimeSpan.FromMilliseconds(2000) };

        await test.Cache.SetAsync("slide", "v", options, Token);
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(400, Token);
            Assert.True((await test.Cache.GetAsync<string>("slide", Token)).HasValue, "Sliding entry expired despite access at iteration " + i);
        }

        await Task.Delay(1200, Token);
        Assert.False((await test.Cache.GetAsync<string>("slide", Token)).HasValue, "Sliding entry outlived its maximum lifetime.");
    }

    [Fact]
    public async Task I17_ExactLru_EvictsTheLeastRecentlyUsedEntryBeyondCapacity()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
            options.ExactLru = new ExactLruOptions { Enabled = true, Capacity = 3, Partitions = 1 });

        await test.Cache.SetAsync("a", 1, cancellationToken: Token);
        await test.Cache.SetAsync("b", 2, cancellationToken: Token);
        await test.Cache.SetAsync("c", 3, cancellationToken: Token);
        await test.Cache.GetAsync<int>("a", Token);
        // Read-hit touches and evictions are fire-and-forget (§9.10); let each settle before the next step.
        await Task.Delay(200, Token);
        await test.Cache.SetAsync("d", 4, cancellationToken: Token);
        await Task.Delay(200, Token);

        Assert.True((await test.Cache.GetAsync<int>("a", Token)).HasValue);
        Assert.False((await test.Cache.GetAsync<int>("b", Token)).HasValue, "The least recently used entry survived.");
        Assert.True((await test.Cache.GetAsync<int>("c", Token)).HasValue);
        Assert.True((await test.Cache.GetAsync<int>("d", Token)).HasValue);
    }

    [Fact]
    public async Task I18_LocalCache_ServesLocallyAndIsEvictedByAnotherInstancesWrite()
    {
        var connection = TestEnvironment.RequireRedis();
        var applicationId = TestCache.NewApplicationId();
        void WithL1(RedisCacheOptions options)
        {
            options.TagValidation = TagValidationMode.Bounded;
            options.LocalCache = new LocalCacheOptions { Enabled = true, MaxAge = TimeSpan.FromSeconds(30) };
        }

        await using var first = await TestCache.CreateAsync(connection, WithL1, applicationId);
        await using var second = await TestCache.CreateAsync(connection, WithL1, applicationId);
        await first.Cache.SetAsync("l1", "v1", cancellationToken: Token);
        await first.Cache.GetAsync<string>("l1", Token);
        var local = await first.Cache.GetAsync<string>("l1", Token);

        await second.Cache.SetAsync("l1", "v2", cancellationToken: Token);
        await WaitUntilAsync(async () => (await first.Cache.GetAsync<string>("l1", Token)).Value == "v2");

        Assert.Equal(CacheValueSource.LocalCache, local.Source);
    }

    [Fact]
    public async Task I23_ScriptFlush_IsRecoveredTransparently()
    {
        var connection = TestEnvironment.RequireRedis();
        await using var test = await TestCache.CreateAsync(connection);
        await using var admin = await ConnectionMultiplexer.ConnectAsync(connection + ",allowAdmin=true");
        await test.Cache.SetAsync("before", 1, cancellationToken: Token);

        await admin.GetServer(admin.GetEndPoints()[0]).ScriptFlushAsync();
        var write = await test.Cache.SetAsync("after", 2, cancellationToken: Token);
        var read = await test.Cache.GetAsync<int>("after", Token);

        Assert.Equal(CacheWriteStatus.Written, write.Status);
        Assert.Equal(2, read.Value);
    }

    [Fact]
    public async Task I24_Refresh_ForcesAReloadEvenWhenFresh()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("r", "old", cancellationToken: Token);

        var refreshed = await test.Cache.RefreshAsync<string>("r", (_, _) => new ValueTask<CacheFactoryResult<string>>(CacheFactoryResult<string>.Found("new")), cancellationToken: Token);
        var read = await test.Cache.GetAsync<string>("r", Token);

        Assert.Equal("new", refreshed.Value);
        Assert.Equal("new", read.Value);
    }

    [Fact]
    public async Task Bulk_SetManyGetManyRemoveMany_RoundTrip()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var items = Enumerable.Range(0, 100).Select(i => new KeyValuePair<string, int>("bulk:" + i, i)).ToList();

        var writes = await test.Cache.SetManyAsync(items, cancellationToken: Token);
        var reads = await test.Cache.GetManyAsync<int>(items.Select(item => item.Key).Append("bulk:absent").ToList(), Token);
        await test.Cache.RemoveManyAsync(items.Take(50).Select(item => item.Key).ToList(), Token);
        var afterRemove = await test.Cache.GetManyAsync<int>(items.Select(item => item.Key).ToList(), Token);

        Assert.All(writes.Values, write => Assert.Equal(CacheWriteStatus.Written, write.Status));
        Assert.Equal(101, reads.Count);
        Assert.All(items, item => Assert.Equal(item.Value, reads[item.Key].Value));
        Assert.False(reads["bulk:absent"].HasValue);
        Assert.Equal(50, afterRemove.Values.Count(result => result.HasValue));
    }

    [Fact]
    public async Task Bulk_GetOrCreateMany_CallsTheFactoryOnlyForMissingKeys()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("m:1", "cached", cancellationToken: Token);
        IReadOnlyList<string>? requested = null;

        var results = await test.Cache.GetOrCreateManyAsync<string>(new[] { "m:1", "m:2", "m:3" }, (missing, _) =>
        {
            requested = missing;
            return new ValueTask<IReadOnlyDictionary<string, string>>(missing.ToDictionary(key => key, key => "loaded " + key));
        }, cancellationToken: Token);

        Assert.Equal(new[] { "m:2", "m:3" }, requested!.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal("cached", results["m:1"].Value);
        Assert.Equal("loaded m:3", results["m:3"].Value);
    }

    [Fact]
    public async Task DistributedCache_AdapterRoundTripsBytesWithSlidingExpiration()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var distributed = test.Runtime.GetDistributedCache(string.Empty);
        var bytes = new byte[] { 9, 8, 7 };

        await distributed.SetAsync("dc", bytes, new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(1) }, Token);
        var read = await distributed.GetAsync("dc", Token);
        distributed.Refresh("dc");
        distributed.Remove("dc");

        Assert.Equal(bytes, read);
        Assert.Null(distributed.Get("dc"));
    }

    [Fact]
    public async Task I25_DependencyInjection_HostStartsAndStopsTheCache()
    {
        var connection = TestEnvironment.RequireRedis();
        var applicationId = TestCache.NewApplicationId();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddIshanovaRedisCache(options => { options.ConnectionString = connection; options.ApplicationId = applicationId; }).AddDistributedCache();
        builder.Services.AddIshanovaRedisCache("keyed", options => { options.ConnectionString = connection; options.ApplicationId = applicationId; options.Namespace = "keyed"; });
        using var host = builder.Build();

        await host.StartAsync(Token);
        var cache = host.Services.GetRequiredService<IRedisCache>();
        var keyed = host.Services.GetRequiredKeyedService<IRedisCache>("keyed");
        await cache.SetAsync("di", "default", cancellationToken: Token);
        await keyed.SetAsync("di", "keyed", cancellationToken: Token);
        var defaultValue = await cache.GetAsync<string>("di", Token);
        var keyedValue = await keyed.GetAsync<string>("di", Token);
        var distributed = host.Services.GetRequiredService<IDistributedCache>();
        await host.Services.GetRequiredService<IRedisCacheMaintenance>().PurgeScopeAsync(cancellationToken: Token);
        await host.Services.GetRequiredKeyedService<IRedisCacheMaintenance>("keyed").PurgeScopeAsync(cancellationToken: Token);
        await host.StopAsync(Token);

        Assert.Equal("default", defaultValue.Value);
        Assert.Equal("keyed", keyedValue.Value);
        Assert.NotNull(distributed);
    }

    [Fact]
    public async Task I25_SuppliedMultiplexer_IsNotDisposedWithTheRuntime()
    {
        var connection = TestEnvironment.RequireRedis();
        var multiplexer = await ConnectionMultiplexer.ConnectAsync(connection);
        var runtime = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
        {
            options.ConnectionFactory = _ => multiplexer;
            options.ApplicationId = TestCache.NewApplicationId();
        }));
        await runtime.DefaultCache.SetAsync("k", 1, cancellationToken: Token);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);

        await runtime.DisposeAsync();

        Assert.True(multiplexer.IsConnected);
        await multiplexer.DisposeAsync();
    }

    [Fact]
    public async Task Health_ReportsHealthyWithLatency()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        // Degraded is expected until the background capability check finishes (docs/OPERATIONS.md).
        await WaitUntilAsync(async () => (await test.Maintenance.CheckHealthAsync(Token)).Status == CacheHealthStatus.Healthy);
        var report = await test.Maintenance.CheckHealthAsync(Token);

        Assert.Equal(CacheHealthStatus.Healthy, report.Status);
        Assert.NotNull(report.Latency);
    }

    [Fact]
    public async Task ScheduledRefresh_RewritesTheEntryOnItsInterval()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var calls = 0;

        using (test.Cache.ScheduleRefresh("scheduled", _ => new ValueTask<int>(Interlocked.Increment(ref calls)), TimeSpan.FromMilliseconds(200)))
        {
            await WaitUntilAsync(async () => (await test.Cache.GetAsync<int>("scheduled", Token)).Value >= 3);
        }

        var stoppedAt = Volatile.Read(ref calls);
        await Task.Delay(600, Token);
        Assert.InRange(Volatile.Read(ref calls), stoppedAt, stoppedAt + 1);
    }

    internal static async Task WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(200);
        }

        Assert.Fail("Condition not met within " + timeoutMs + " ms.");
    }
}
