namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>I-15 and the job-stream lifetime (defect found in the 2026-12-14 WSL run: the stream never expired).</summary>
[Trait("Category", "Redis")]
public sealed class ReclaimTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void FastReclaim(RedisCacheOptions options) => options.Reclaim = new ReclaimOptions { Enabled = true, PollInterval = TimeSpan.FromMilliseconds(100) };

    [Fact]
    public async Task ReclaimStream_CreatedAtStartup_HasALifetimeAndRootPurgeDeletesIt()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), FastReclaim);
        var stream = test.KeyPrefix + "reclaim";

        await FeatureTests.WaitUntilAsync(() => test.Database.KeyExistsAsync(stream));
        var ttl = await test.Database.KeyTimeToLiveAsync(stream);
        var marker = await test.Database.StreamAddAsync(stream, "marker", "before-purge");
        await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);

        // The running reclaimer may recreate its (empty) stream right after the purge deleted it, which is correct; the
        // stream must not be the one that existed before the purge.
        var afterPurge = await test.Database.StreamRangeAsync(stream);

        Assert.NotNull(ttl);
        Assert.True(ttl > TimeSpan.FromHours(24), "Stream TTL " + ttl);
        Assert.DoesNotContain(afterPurge, entry => entry.Id == marker);
    }

    [Fact]
    public async Task ReclaimStream_IsRecreatedAfterAPurgeAndJobsStillRun()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), FastReclaim);
        var stream = test.KeyPrefix + "reclaim";
        await FeatureTests.WaitUntilAsync(() => test.Database.KeyExistsAsync(stream));
        await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);

        await test.Cache.SetAsync("after-purge", "v", new CacheEntryOptions { Tags = new[] { "cleanup" } }, Token);
        var entryKey = await test.EntryKeyAsync("after-purge");
        await test.Cache.InvalidateTagAsync("cleanup", Token);

        await FeatureTests.WaitUntilAsync(() => test.HoldsNoValueAsync(entryKey), timeoutMs: 10_000);
    }

    [Fact]
    public async Task I15_Reclaimer_DeletesInvalidatedEntriesButNeverANewerVersion()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), FastReclaim);
        var options = new CacheEntryOptions { Tags = new[] { "reclaim-me" } };
        for (var i = 0; i < 20; i++)
        {
            await test.Cache.SetAsync("r" + i, i, options, Token);
        }

        var invalidatedKey = await test.EntryKeyAsync("r1");
        await test.Cache.InvalidateTagAsync("reclaim-me", Token);
        await test.Cache.SetAsync("r0", 100, options, Token);

        await FeatureTests.WaitUntilAsync(() => test.HoldsNoValueAsync(invalidatedKey), timeoutMs: 10_000);
        await Task.Delay(500, Token);
        Assert.Equal(100, (await test.Cache.GetAsync<int>("r0", Token)).Value);
    }

    [Fact]
    public async Task L3_ReclaimDisabled_WritesNoMembershipHints()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.Reclaim = new ReclaimOptions { Enabled = false });

        await test.Cache.SetAsync("hinted", "v", new CacheEntryOptions { Tags = new[] { "t1", "t2" } }, Token);
        var keys = await test.ScopeKeysAsync();

        Assert.DoesNotContain(keys, key => key.Contains(":m:{"));
        Assert.DoesNotContain(keys, key => key.EndsWith(":reclaim", StringComparison.Ordinal));
    }
}
