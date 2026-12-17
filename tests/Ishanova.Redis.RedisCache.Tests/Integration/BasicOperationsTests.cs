namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>I-01, I-08, I-13 and the TTL APIs against a standalone server.</summary>
[Trait("Category", "Redis")]
public sealed class BasicOperationsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task I01_SetGetRemove_RoundTripsAndRemoves()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        var write = await test.Cache.SetAsync("order:1", new Order(1, "first"), cancellationToken: Token);
        var hit = await test.Cache.GetAsync<Order>("order:1", Token);
        await test.Cache.RemoveAsync("order:1", Token);
        var afterRemove = await test.Cache.GetAsync<Order>("order:1", Token);

        Assert.Equal(CacheWriteStatus.Written, write.Status);
        Assert.Equal(CacheResultStatus.Hit, hit.Status);
        Assert.Equal(CacheValueSource.RedisCache, hit.Source);
        Assert.Equal(new Order(1, "first"), hit.Value);
        Assert.False(afterRemove.HasValue);
    }

    [Fact]
    public async Task I01_MissingKey_IsMissWithCacheAvailable()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        var result = await test.Cache.GetAsync<string>("absent", Token);

        Assert.Equal(CacheResultStatus.Miss, result.Status);
        Assert.True(result.IsCacheAvailable);
    }

    [Fact]
    public async Task I01_Ttl_StaysWithinJitterBounds()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.JitterRatio = 0.10);
        var expiration = TimeSpan.FromMinutes(10);

        await test.Cache.SetAsync("ttl", "value", new CacheEntryOptions { Expiration = expiration }, Token);
        var pttl = await test.Database.KeyTimeToLiveAsync(await test.EntryKeyAsync("ttl"));
        var reported = await test.Cache.GetTimeToLiveAsync("ttl", Token);

        // §9.2a: physical TTL = jittered logical TTL + consistency window. With defaults the window is
        // FactoryTimeout (30 s) + QueueTimeout (2 s) + LeaseSafetyMargin (5 s) + 5 s = 42 s.
        var consistencyWindow = TimeSpan.FromSeconds(42);
        Assert.NotNull(pttl);
        Assert.True(pttl <= expiration + consistencyWindow, "Redis TTL " + pttl + " exceeds the expiration plus the consistency window.");
        Assert.True(pttl >= TimeSpan.FromMinutes(9) + consistencyWindow - TimeSpan.FromSeconds(1), "Redis TTL " + pttl + " is below the 10 % jitter bound.");
        Assert.NotNull(reported);
        Assert.True(reported <= expiration, "Reported TTL " + reported + " exceeds the configured expiration.");
    }

    [Fact]
    public async Task SyncApi_SetGetRemove_Works()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.ConnectAsync();

        var write = test.Cache.Set("sync", 42);
        var hit = test.Cache.Get<int>("sync");
        test.Cache.Remove("sync");
        var afterRemove = test.Cache.Get<int>("sync");

        Assert.True(write.IsSuccess);
        Assert.Equal(42, hit.Value);
        Assert.False(afterRemove.HasValue);
    }

    [Fact]
    public async Task GetOrCreate_FirstCallRunsFactory_SecondCallHitsRedis()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var calls = 0;

        var first = await test.Cache.GetOrCreateAsync("product:7", _ => { Interlocked.Increment(ref calls); return new ValueTask<string>("seven"); }, cancellationToken: Token);
        var second = await test.Cache.GetOrCreateAsync("product:7", _ => { Interlocked.Increment(ref calls); return new ValueTask<string>("other"); }, cancellationToken: Token);

        Assert.Equal(CacheValueSource.Factory, first.Source);
        Assert.Equal("seven", first.Value);
        Assert.Equal(CacheValueSource.RedisCache, second.Source);
        Assert.Equal("seven", second.Value);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task I08_NotFound_IsCachedForItsOwnExpiration()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var calls = 0;
        var options = new CacheEntryOptions { NotFoundExpiration = TimeSpan.FromSeconds(1) };
        ValueTask<CacheFactoryResult<string>> Factory(CacheFactoryContext context, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<CacheFactoryResult<string>>(CacheFactoryResult<string>.NotFound());
        }

        var first = await test.Cache.GetOrCreateAsync<string>("missing", Factory, options, Token);
        var second = await test.Cache.GetOrCreateAsync<string>("missing", Factory, options, Token);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Token);
        await test.Cache.GetOrCreateAsync<string>("missing", Factory, options, Token);

        Assert.Equal(CacheResultStatus.NotFound, first.Status);
        Assert.Equal(CacheResultStatus.NotFound, second.Status);
        Assert.Equal(CacheValueSource.RedisCache, second.Source);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task I08_FactoryException_IsNeverCached()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await test.Cache.GetOrCreateAsync<string>("boom", _ => { Interlocked.Increment(ref calls); throw new InvalidOperationException("source down"); }, cancellationToken: Token));
        var recovered = await test.Cache.GetOrCreateAsync("boom", _ => { Interlocked.Increment(ref calls); return new ValueTask<string>("ok"); }, cancellationToken: Token);

        Assert.Equal("ok", recovered.Value);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task I13_LargePayload_IsCompressedAndRoundTrips()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.CompressionThresholdBytes = 1024);
        var value = new string('x', 64 * 1024);

        await test.Cache.SetAsync("big", value, cancellationToken: Token);
        var stored = await test.Database.StringGetAsync(await test.EntryKeyAsync("big"));
        var hit = await test.Cache.GetAsync<string>("big", Token);

        Assert.Equal(value, hit.Value);
        Assert.True(((byte[])stored!).Length < 16 * 1024, "Stored length " + ((byte[])stored!).Length + " shows the payload was not compressed.");
    }

    [Fact]
    public async Task I13_PayloadAboveLimit_IsRejectedAsPayloadTooLarge()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.MaxPayloadBytes = 1024;
            options.CompressionThresholdBytes = 1024 * 1024;
        });

        var write = await test.Cache.SetAsync("too-big", new string('y', 4096), cancellationToken: Token);
        var read = await test.Cache.GetAsync<string>("too-big", Token);

        Assert.Equal(CacheWriteStatus.Failed, write.Status);
        Assert.Equal(CacheWriteFailureReason.PayloadTooLarge, write.FailureReason);
        Assert.False(read.HasValue);
    }

    [Fact]
    public async Task TimeToLive_SetAndTouch_ChangeTheRemainingLifetime()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("ttl-api", "v", new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) }, Token);

        var shortened = await test.Cache.SetTimeToLiveAsync("ttl-api", TimeSpan.FromSeconds(30), Token);
        var remaining = await test.Cache.GetTimeToLiveAsync("ttl-api", Token);
        var touchedMissing = await test.Cache.TouchAsync("no-such-key", Token);
        var missingTtl = await test.Cache.GetTimeToLiveAsync("no-such-key", Token);

        Assert.True(shortened);
        Assert.NotNull(remaining);
        Assert.InRange(remaining!.Value, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
        Assert.False(touchedMissing);
        Assert.Null(missingTtl);
    }

    public sealed record Order(int Id, string Name);
}
