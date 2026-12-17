using Microsoft.Extensions.Caching.Distributed;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// Completed consumer API (Exists, Update, synchronous TTL, bulk batching, group listing) and the regression tests for
/// the owner's ten limitations that were resolved in code (L2 fail-safe bound, L3 group listing, L4 tag snapshot with a
/// group, L5 group TTL cap, L6 scheduled refresh rules).
/// </summary>
public sealed class ApiCompletionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A01_Exists_IsTrueOnlyForAStoredValue()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("present", "v", cancellationToken: Token);
        await test.Cache.GetOrCreateAsync<string>("absent-in-source", (_, _) => new ValueTask<CacheFactoryResult<string>>(CacheFactoryResult<string>.NotFound()), cancellationToken: Token);
        await test.Cache.SetAsync("removed", "v", cancellationToken: Token);
        await test.Cache.RemoveAsync("removed", Token);

        Assert.True(await test.Cache.ExistsAsync("present", Token));
        Assert.True(test.Cache.Exists("present"));
        Assert.False(await test.Cache.ExistsAsync("never", Token));
        Assert.False(await test.Cache.ExistsAsync("absent-in-source", Token));
        Assert.False(test.Cache.Exists("removed"));
    }

    [Fact]
    public async Task A02_Exists_IsFalseAfterInvalidation()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("tagged", "v", new CacheEntryOptions { Tags = new[] { "t" } }, Token);

        await test.Cache.InvalidateTagAsync("t", Token);

        Assert.False(await test.Cache.ExistsAsync("tagged", Token));
    }

    [Fact]
    public async Task A03_Update_ReplacesOnlyAnExistingValue()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("k", 1, cancellationToken: Token);

        var updated = await test.Cache.UpdateAsync("k", 2, cancellationToken: Token);
        var missing = await test.Cache.UpdateAsync("nope", 2, cancellationToken: Token);
        var syncUpdated = test.Cache.Update("k", 3);

        Assert.Equal(CacheWriteStatus.Written, updated.Status);
        Assert.Equal(CacheWriteStatus.ConditionNotMet, missing.Status);
        Assert.Equal(CacheWriteStatus.Written, syncUpdated.Status);
        Assert.Equal(3, (await test.Cache.GetAsync<int>("k", Token)).Value);
        Assert.False(await test.Cache.ExistsAsync("nope", Token));
    }

    [Fact]
    public async Task A04_UpdateWithFunction_LosesNoIncrementUnderContention()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("counter", 0, cancellationToken: Token);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            test.Cache.UpdateAsync<int>("counter", value => value + 1, cancellationToken: Token).AsTask()));

        var written = results.Count(r => r.Status == CacheWriteStatus.Written);
        Assert.All(results, r => Assert.Contains(r.Status, new[] { CacheWriteStatus.Written, CacheWriteStatus.SupersededByNewerVersion }));
        Assert.Equal(written, (await test.Cache.GetAsync<int>("counter", Token)).Value);
        Assert.True(written >= 8, "Only " + written + " of 20 updates won within 8 attempts.");
    }

    [Fact]
    public async Task A05_SynchronousTtlMethods_ReadAndChangeTheLifetime()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.JitterRatio = 0);
        await test.ConnectAsync();
        var write = test.Cache.Set("ttl", "v", new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) });
        Assert.True(write.Status == CacheWriteStatus.Written, "Set: " + write.Status + " " + write.FailureReason + " " + write.Exception);

        var before = test.Cache.GetTimeToLive("ttl");
        Assert.True(before.HasValue, "No TTL right after a successful Set: " + test.Cache.Get<string>("ttl").Status);
        var changed = test.Cache.SetTimeToLive("ttl", TimeSpan.FromMinutes(30));
        var after = test.Cache.GetTimeToLive("ttl");
        var missing = test.Cache.SetTimeToLive("none", TimeSpan.FromMinutes(1));

        Assert.InRange(before!.Value.TotalMinutes, 4.9, 5);
        Assert.True(changed);
        Assert.InRange(after!.Value.TotalMinutes, 29.9, 30);
        Assert.False(missing);
        Assert.Null(test.Cache.GetTimeToLive("none"));
    }

    [Fact]
    public async Task A06_BulkOperations_LargerThanTheBatchSize_AreSplitAndComplete()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Bulk = new BulkOptions { MaxBatchSize = 100, MaxConcurrency = 3 });
        var items = Enumerable.Range(0, 1_050).ToDictionary(i => "b" + i, i => i);
        var sourceCalls = 0;

        var writes = await test.Cache.SetManyAsync(items, cancellationToken: Token);
        var reads = await test.Cache.GetManyAsync<int>(items.Keys.ToList(), Token);
        var loaded = await test.Cache.GetOrCreateManyAsync<int>(
            items.Keys.Concat(new[] { "extra1", "extra2" }).ToList(),
            (missing, _) =>
            {
                Interlocked.Increment(ref sourceCalls);
                return new ValueTask<IReadOnlyDictionary<string, int>>(missing.ToDictionary(k => k, _ => -1));
            },
            cancellationToken: Token);

        Assert.Equal(1_050, writes.Count);
        Assert.All(writes.Values, w => Assert.Equal(CacheWriteStatus.Written, w.Status));
        Assert.Equal(1_050, reads.Count(r => r.Value.HasValue));
        Assert.Equal(1_052, loaded.Count);
        Assert.Equal(-1, loaded["extra2"].Value);
        Assert.Equal(1, sourceCalls);
    }

    [Fact]
    public async Task L3_GroupMembers_ListsLiveMembersOnly()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var inGroup = new CacheEntryOptions { Group = "orders" };
        for (var i = 0; i < 25; i++)
        {
            await test.Cache.SetAsync("o" + i, i, inGroup, Token);
        }

        await test.Cache.SetAsync("other", 0, new CacheEntryOptions { Group = "invoices" }, Token);
        await test.Cache.RemoveAsync("o0", Token);
        await test.Cache.SetAsync("o1", 1, cancellationToken: Token);

        var members = await test.Cache.GetGroupMembersAsync("orders", cancellationToken: Token);
        var limited = await test.Cache.GetGroupMembersAsync("orders", maxKeys: 5, cancellationToken: Token);
        await test.Cache.InvalidateGroupAsync("orders", Token);
        var afterInvalidation = await test.Cache.GetGroupMembersAsync("orders", cancellationToken: Token);

        Assert.True(members.IsComplete);
        Assert.Equal(23, members.Count);
        Assert.DoesNotContain("o0", members.Keys);
        Assert.DoesNotContain("o1", members.Keys);
        Assert.DoesNotContain("other", members.Keys);
        Assert.False(limited.IsComplete);
        Assert.Equal(5, limited.Keys.Count);
        Assert.Equal(0, afterInvalidation.Count);
    }

    [Fact]
    public async Task L3_GroupMembers_AreIsolatedPerTenant()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.ForTenant("a").SetAsync("x", 1, new CacheEntryOptions { Group = "g" }, Token);
        await test.Cache.ForTenant("b").SetAsync("y", 1, new CacheEntryOptions { Group = "g" }, Token);

        var a = await test.Cache.ForTenant("a").GetGroupMembersAsync("g", cancellationToken: Token);

        Assert.Equal(new[] { "x" }, a.Keys);
    }

    [Fact]
    public async Task L4_TagSnapshotWithGroup_RejectsALoadAfterAGroupInvalidation()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var options = new CacheEntryOptions { Tags = new[] { "t" }, Group = "g" };

        var snapshot = await test.Cache.CaptureTagVersionsAsync(options, Token);
        await test.Cache.InvalidateGroupAsync("g", Token);
        await test.Cache.SetAsync("late", "stale-data", options with { TagSnapshot = snapshot }, Token);

        Assert.Equal("g", snapshot.GroupName);
        Assert.False((await test.Cache.GetAsync<string>("late", Token)).HasValue);
    }

    [Fact]
    public async Task L4_TagSnapshotForAnotherGroup_IsRejected()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var snapshot = await test.Cache.CaptureTagVersionsAsync(new CacheEntryOptions { Group = "g1" }, Token);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await test.Cache.SetAsync("k", "v", new CacheEntryOptions { Group = "g2", TagSnapshot = snapshot }, Token));
    }

    [Fact]
    public async Task L5_TtlExtension_NeverOutlivesAFixedGroupLifetime()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.JitterRatio = 0);
        var options = new CacheEntryOptions { Group = "session", GroupExpiration = TimeSpan.FromMinutes(2), Expiration = TimeSpan.FromMinutes(1) };
        await test.Cache.SetAsync("member", "v", options, Token);

        await test.Cache.SetTimeToLiveAsync("member", TimeSpan.FromHours(5), Token);
        var entryTtl = await test.Cache.GetTimeToLiveAsync("member", Token);
        var groupTtl = await test.Cache.GetGroupTimeToLiveAsync("session", Token);

        Assert.NotNull(groupTtl);
        Assert.InRange(groupTtl!.Value.TotalMinutes, 1.9, 2);
        Assert.True(entryTtl <= groupTtl + TimeSpan.FromSeconds(1), "Entry TTL " + entryTtl + " outlives group TTL " + groupTtl);
    }

    [Fact]
    public async Task L5_SlidingTouch_NeverOutlivesAFixedGroupLifetime()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.JitterRatio = 0);
        var options = new CacheEntryOptions { Group = "short", GroupExpiration = TimeSpan.FromSeconds(30), SlidingExpiration = TimeSpan.FromMinutes(10) };
        await test.Cache.SetAsync("slider", "v", options, Token);

        await test.Cache.GetAsync<string>("slider", Token);
        await test.Cache.TouchAsync("slider", Token);
        var entryTtl = await test.Cache.GetTimeToLiveAsync("slider", Token);

        Assert.True(entryTtl <= TimeSpan.FromSeconds(31), "Sliding entry TTL " + entryTtl);
    }

    [Fact]
    public async Task L6_ScheduledRefresh_RejectsDuplicatesAndSlidingExpiration()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        using var first = test.Cache.ScheduleRefresh("rates", _ => new ValueTask<int>(1), TimeSpan.FromMinutes(1));

        Assert.Throws<InvalidOperationException>(() => test.Cache.ScheduleRefresh("rates", _ => new ValueTask<int>(2), TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentException>(() => test.Cache.ScheduleRefresh("sliding", _ => new ValueTask<int>(1), TimeSpan.FromMinutes(1), new CacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(5) }));

        first.Dispose();
        using var again = test.Cache.ScheduleRefresh("rates", _ => new ValueTask<int>(3), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task L2_FailSafe_DoesNotServeValuesOlderThanTheRetention()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.JitterRatio = 0);
        var options = new CacheEntryOptions
        {
            Expiration = TimeSpan.FromMilliseconds(300),
            EnableFailSafe = true,
            FailSafeRetention = TimeSpan.FromMilliseconds(700),
        };
        await test.Cache.SetAsync("fs", "old", options, Token);
        ValueTask<string> Failing(CancellationToken _) => throw new InvalidOperationException("source down");

        await Task.Delay(500, Token);
        var withinRetention = await test.Cache.GetOrCreateAsync<string>("fs", Failing, options, Token);
        await Task.Delay(1_200, Token);
        var beyondRetention = await Record.ExceptionAsync(async () => await test.Cache.GetOrCreateAsync<string>("fs", Failing, options, Token));

        Assert.Equal("old", withinRetention.Value);
        Assert.Equal(CacheResultStatus.StaleHit, withinRetention.Status);
        Assert.IsType<InvalidOperationException>(beyondRetention);
    }

    [Fact]
    public async Task D01_DistributedCacheSet_ThrowsWhenTheWriteFails()
    {
        var id = TestCache.NewApplicationId();
        await using var runtime = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
        {
            options.ConnectionString = "127.0.0.1:1,abortConnect=false,connectTimeout=200,syncTimeout=200,asyncTimeout=200";
            options.ApplicationId = id;
        }));
        var distributed = runtime.GetDistributedCache(string.Empty);

        await Assert.ThrowsAsync<CacheWriteException>(() => distributed.SetAsync("k", new byte[] { 1 }, new DistributedCacheEntryOptions(), Token));
        Assert.Throws<CacheWriteException>(() => distributed.Set("k", new byte[] { 1 }, new DistributedCacheEntryOptions()));
        Assert.Null(await distributed.GetAsync("k", Token));
    }

    [Fact]
    public async Task D02_DistributedCache_RoundTripsWhenRedisIsUp()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var distributed = test.Runtime.GetDistributedCache(string.Empty);

        await distributed.SetStringAsync("s", "value", Token);

        Assert.Equal("value", await distributed.GetStringAsync("s", Token));
    }

    [Fact]
    public async Task T01_LazyDelete_LeavesATombstoneThatExpires()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("lazy", "v", new CacheEntryOptions { Tags = new[] { "t" } }, Token);
        var entryKey = await test.EntryKeyAsync("lazy");

        await test.Cache.InvalidateTagAsync("t", Token);
        await test.Cache.GetAsync<string>("lazy", Token);

        // The lazy delete runs in the background after the read.
        await FeatureTests.WaitUntilAsync(() => test.HoldsNoValueAsync(entryKey));
        var ttl = await test.Database.KeyTimeToLiveAsync(entryKey);

        // The tombstone lives for the consistency window: factory timeout 30 s + queue timeout 2 s + lease margin 5 s + 5 s.
        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(42));
    }
}
