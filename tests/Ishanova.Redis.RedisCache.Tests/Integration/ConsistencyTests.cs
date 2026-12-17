namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>I-02, I-03, I-04, I-05, I-06, I-07, I-12, I-16, I-26 and conditional/source-versioned writes.</summary>
[Trait("Category", "Redis")]
public sealed class ConsistencyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task I02_OlderSourceVersion_IsRejectedAsSuperseded()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        var newer = await test.Cache.SetAsync("doc", "v2", new CacheEntryOptions { SourceVersion = 2 }, Token);
        var older = await test.Cache.SetAsync("doc", "v1", new CacheEntryOptions { SourceVersion = 1 }, Token);
        var read = await test.Cache.GetAsync<string>("doc", Token);

        Assert.Equal(CacheWriteStatus.Written, newer.Status);
        Assert.Equal(CacheWriteStatus.SupersededByNewerVersion, older.Status);
        Assert.Equal("v2", read.Value);
    }

    [Fact]
    public async Task ConditionalWrites_IfNotExistsAndIfExists_FollowTheStoredState()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        var updateMissing = await test.Cache.SetAsync("cond", "a", new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfExists }, Token);
        var addMissing = await test.Cache.SetAsync("cond", "b", new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfNotExists }, Token);
        var addExisting = await test.Cache.SetAsync("cond", "c", new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfNotExists }, Token);
        var updateExisting = await test.Cache.SetAsync("cond", "d", new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfExists }, Token);
        var read = await test.Cache.GetAsync<string>("cond", Token);

        Assert.Equal(CacheWriteStatus.ConditionNotMet, updateMissing.Status);
        Assert.Equal(CacheWriteStatus.Written, addMissing.Status);
        Assert.Equal(CacheWriteStatus.ConditionNotMet, addExisting.Status);
        Assert.Equal(CacheWriteStatus.Written, updateExisting.Status);
        Assert.Equal("d", read.Value);
    }

    [Fact]
    public async Task I03_RemoveDuringInFlightLoad_DoesNotResurrectTheOldValue()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var factoryStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var load = test.Cache.GetOrCreateAsync("res", async _ =>
        {
            factoryStarted.SetResult(true);
            await releaseFactory.Task;
            return "loaded-before-remove";
        }, cancellationToken: Token).AsTask();
        await factoryStarted.Task;
        await test.Cache.RemoveAsync("res", Token);
        releaseFactory.SetResult(true);
        var loaded = await load;
        var afterwards = await test.Cache.GetAsync<string>("res", Token);

        Assert.Equal("loaded-before-remove", loaded.Value);
        Assert.Equal(CacheWriteStatus.SupersededByNewerVersion, loaded.WriteResult?.Status);
        Assert.False(afterwards.HasValue, "A load that started before Remove wrote its value back after Remove returned.");
    }

    [Fact]
    public async Task I04_StrictTagInvalidation_IsVisibleToTheNextReadAndLaterWritesAreValid()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var tagged = new CacheEntryOptions { Tags = new[] { "product:9" } };

        await test.Cache.SetAsync("p9:detail", "old", tagged, Token);
        await test.Cache.SetAsync("p9:price", 10, tagged, Token);
        await test.Cache.InvalidateTagAsync("product:9", Token);
        var detail = await test.Cache.GetAsync<string>("p9:detail", Token);
        var price = await test.Cache.GetAsync<int>("p9:price", Token);
        await test.Cache.SetAsync("p9:detail", "new", tagged, Token);
        var rewritten = await test.Cache.GetAsync<string>("p9:detail", Token);

        Assert.False(detail.HasValue);
        Assert.False(price.HasValue);
        Assert.Equal("new", rewritten.Value);
    }

    [Fact]
    public async Task I04_InvalidatingOneTag_LeavesOtherTagsAlone()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        await test.Cache.SetAsync("a", "a", new CacheEntryOptions { Tags = new[] { "tag-a" } }, Token);
        await test.Cache.SetAsync("b", "b", new CacheEntryOptions { Tags = new[] { "tag-b" } }, Token);
        await test.Cache.InvalidateTagsAsync(new[] { "tag-a" }, Token);

        Assert.False((await test.Cache.GetAsync<string>("a", Token)).HasValue);
        Assert.Equal("b", (await test.Cache.GetAsync<string>("b", Token)).Value);
    }

    [Fact]
    public async Task I05_InvalidationDuringFactory_IsNotServedToLaterReaders()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var options = new CacheEntryOptions { Tags = new[] { "catalog" } };
        var factoryStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var load = test.Cache.GetOrCreateAsync("list", async _ =>
        {
            factoryStarted.SetResult(true);
            await releaseFactory.Task;
            return "pre-invalidation data";
        }, options, Token).AsTask();
        await factoryStarted.Task;
        await test.Cache.InvalidateTagAsync("catalog", Token);
        releaseFactory.SetResult(true);
        await load;
        var later = await test.Cache.GetAsync<string>("list", Token);

        Assert.False(later.HasValue, "Data produced before the invalidation was served after it (G-T4).");
    }

    [Fact]
    public async Task I06_DeletedTagKey_InvalidatesItsEntries()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("e", "v", new CacheEntryOptions { Tags = new[] { "volatile" } }, Token);
        var tagKey = (await test.ScopeKeysAsync()).Single(key => key.Contains(":t:{"));

        await test.Database.KeyDeleteAsync(tagKey);
        var read = await test.Cache.GetAsync<string>("e", Token);

        Assert.False(read.HasValue, "An entry validated against a deleted (possibly evicted) tag key.");
    }

    [Fact]
    public async Task I07_BoundedMode_SeesInvalidationWithinTheStalenessBound()
    {
        var connection = TestEnvironment.RequireRedis();
        var applicationId = TestCache.NewApplicationId();
        void Bounded(RedisCacheOptions options)
        {
            options.TagValidation = TagValidationMode.Bounded;
            options.BoundedStaleness = TimeSpan.FromMilliseconds(500);
        }

        await using var writer = await TestCache.CreateAsync(connection, Bounded, applicationId);
        await using var reader = await TestCache.CreateAsync(connection, Bounded, applicationId);
        var options = new CacheEntryOptions { Tags = new[] { "bounded" } };
        await writer.Cache.SetAsync("k", "v", options, Token);
        Assert.True((await reader.Cache.GetAsync<string>("k", Token)).HasValue);

        await writer.Cache.InvalidateTagAsync("bounded", Token);
        await Task.Delay(TimeSpan.FromMilliseconds(700), Token);
        var afterBound = await reader.Cache.GetAsync<string>("k", Token);

        Assert.False(afterBound.HasValue, "Bounded mode served an invalidated entry after BoundedStaleness elapsed.");
    }

    [Fact]
    public async Task I12_DistributedLease_LetsOneOfTwoInstancesRunTheFactory()
    {
        var connection = TestEnvironment.RequireRedis();
        var applicationId = TestCache.NewApplicationId();
        await using var first = await TestCache.CreateAsync(connection, applicationId: applicationId);
        await using var second = await TestCache.CreateAsync(connection, applicationId: applicationId);
        var calls = 0;
        async ValueTask<string> SlowFactory(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(300, token);
            return "computed";
        }

        var results = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? first : second).Cache.GetOrCreateAsync("hot", SlowFactory, cancellationToken: Token).AsTask()));

        Assert.Equal(1, calls);
        Assert.All(results, result => Assert.Equal("computed", result.Value));
    }

    [Fact]
    public async Task I12_Stampede_InOneProcess_RunsTheFactoryOnce()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var calls = 0;

        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => test.Cache.GetOrCreateAsync("cold", async token =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(100, token);
            return 7;
        }, cancellationToken: Token).AsTask()));

        Assert.Equal(1, calls);
        Assert.All(results, result => Assert.Equal(7, result.Value));
    }

    [Fact]
    public async Task I26_RecreatedTagKey_NeverValidatesOldEntries()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var options = new CacheEntryOptions { Tags = new[] { "recreated" } };
        await test.Cache.SetAsync("old", "old", options, Token);
        var tagKey = (await test.ScopeKeysAsync()).Single(key => key.Contains(":t:{"));

        await test.Database.KeyDeleteAsync(tagKey);
        await test.Cache.SetAsync("new", "new", options, Token);
        var old = await test.Cache.GetAsync<string>("old", Token);
        var fresh = await test.Cache.GetAsync<string>("new", Token);

        Assert.False(old.HasValue, "An entry written against a deleted tag key validated against the recreated key.");
        Assert.Equal("new", fresh.Value);
    }

    [Fact]
    public async Task InvalidateAll_RemovesEveryEntryOfTheScope()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        for (var i = 0; i < 20; i++)
        {
            await test.Cache.SetAsync("k" + i, i, cancellationToken: Token);
        }

        await test.Cache.InvalidateAllAsync(Token);
        var hits = 0;
        for (var i = 0; i < 20; i++)
        {
            hits += (await test.Cache.GetAsync<int>("k" + i, Token)).HasValue ? 1 : 0;
        }

        Assert.Equal(0, hits);
    }

    [Fact]
    public async Task Group_InvalidateGroup_RemovesOnlyItsEntries()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        await test.Cache.SetAsync("g1", "a", new CacheEntryOptions { Group = "report-2026" }, Token);
        await test.Cache.SetAsync("g2", "b", new CacheEntryOptions { Group = "report-2025" }, Token);
        await test.Cache.InvalidateGroupAsync("report-2026", Token);

        Assert.False((await test.Cache.GetAsync<string>("g1", Token)).HasValue);
        Assert.Equal("b", (await test.Cache.GetAsync<string>("g2", Token)).Value);
    }

    [Fact]
    public async Task TagSnapshot_CapturedBeforeInvalidation_MakesTheWriteInvisible()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var snapshot = await test.Cache.CaptureTagVersionsAsync(new[] { "snap" }, Token);

        await test.Cache.InvalidateTagAsync("snap", Token);
        await test.Cache.SetAsync("from-snapshot", "stale", new CacheEntryOptions { Tags = new[] { "snap" }, TagSnapshot = snapshot }, Token);
        var read = await test.Cache.GetAsync<string>("from-snapshot", Token);

        Assert.False(read.HasValue, "A value read from the source before an invalidation became visible after it.");
    }
}
