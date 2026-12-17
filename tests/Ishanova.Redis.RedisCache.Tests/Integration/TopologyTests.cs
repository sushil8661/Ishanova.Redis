namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>I-20: every operation family on a 3-primary / 3-replica Cluster, with no CROSSSLOT errors.</summary>
[Trait("Category", "RedisCluster")]
public sealed class ClusterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task I20_EveryOperationFamily_WorksAcrossShards()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireCluster(), options =>
            options.ExactLru = new ExactLruOptions { Enabled = true, Capacity = 1000 });
        var tagged = new CacheEntryOptions { Tags = new[] { "a", "b", "c" }, Group = "g" };
        var keys = Enumerable.Range(0, 64).Select(i => "key:" + i).ToList();

        var writes = await test.Cache.SetManyAsync(keys.Select(key => new KeyValuePair<string, string>(key, key)).ToList(), tagged, Token);
        var reads = await test.Cache.GetManyAsync<string>(keys, Token);
        var created = await test.Cache.GetOrCreateAsync("created", _ => new ValueTask<int>(5), tagged, Token);
        var tenant = await test.Cache.ForTenant("t1").SetAsync("tenant-key", 1, tagged, Token);
        var ttl = await test.Cache.GetTimeToLiveAsync("key:1", Token);
        await test.Cache.TouchAsync("key:1", Token);
        await test.Cache.RemoveAsync("key:0", Token);
        await test.Cache.InvalidateTagsAsync(new[] { "a", "b" }, Token);
        var afterTag = await test.Cache.GetManyAsync<string>(keys, Token);
        await test.Cache.SetAsync("after", "v", tagged, Token);
        await test.Cache.InvalidateGroupAsync("g", Token);
        await test.Cache.SetAsync("survivor", "v", cancellationToken: Token);
        await test.Cache.InvalidateAllAsync(Token);
        var afterAll = await test.Cache.GetAsync<string>("survivor", Token);
        var purge = await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);
        var health = await test.Maintenance.CheckHealthAsync(Token);

        Assert.All(writes.Values, write => Assert.Equal(CacheWriteStatus.Written, write.Status));
        Assert.All(keys, key => Assert.Equal(key, reads[key].Value));
        Assert.Equal(5, created.Value);
        Assert.True(tenant.IsSuccess);
        Assert.NotNull(ttl);
        Assert.All(afterTag.Values, result => Assert.False(result.HasValue));
        Assert.False(afterAll.HasValue);
        Assert.True(purge.Completed);
        Assert.NotEqual(CacheHealthStatus.Unhealthy, health.Status);
    }

    [Fact]
    public async Task I20_KeysSpreadOverAllPrimaries()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireCluster());

        for (var i = 0; i < 64; i++)
        {
            await test.Cache.SetAsync("spread:" + i, i, cancellationToken: Token);
        }

        var primariesWithKeys = 0;
        foreach (var endpoint in test.Inspector.GetEndPoints())
        {
            var server = test.Inspector.GetServer(endpoint);
            if (server.IsReplica)
            {
                continue;
            }

            var count = 0;
            await foreach (var _ in server.KeysAsync(pattern: test.KeyPrefix + "*:e:*"))
            {
                count++;
            }

            primariesWithKeys += count > 0 ? 1 : 0;
        }

        Assert.Equal(3, primariesWithKeys);
    }

    [Fact]
    public async Task Z09_PurgeOnCluster_ScansEveryPrimary()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireCluster());
        for (var i = 0; i < 64; i++)
        {
            await test.Cache.SetAsync("p:" + i, i, cancellationToken: Token);
        }

        var purge = await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);
        var remaining = (await test.ScopeKeysAsync()).Where(key => key.Contains(":e:{")).ToList();

        Assert.True(purge.KeysDeleted >= 64, "Deleted " + purge.KeysDeleted);
        Assert.Empty(remaining);
    }
}

/// <summary>I-21: a Sentinel-managed primary fails over while the cache is in use.</summary>
[Trait("Category", "RedisSentinel")]
public sealed class SentinelTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task I21_Failover_IsRecoveredAndNeverServesWrongData()
    {
        var sentinel = TestEnvironment.RequireSentinel();
        await using var test = await TestCache.CreateAsync(sentinel);
        await test.Cache.SetAsync("before", "v1", cancellationToken: Token);
        var sentinelOptions = new ConfigurationOptions { CommandMap = CommandMap.Sentinel, AllowAdmin = true, TieBreaker = string.Empty, AbortOnConnectFail = false };
        sentinelOptions.EndPoints.Add(sentinel.Split(',')[0]);
        await using var sentinelAdmin = await ConnectionMultiplexer.ConnectAsync(sentinelOptions);
        var sentinelServer = sentinelAdmin.GetServer(sentinelAdmin.GetEndPoints()[0]);
        var primaryBefore = await sentinelServer.SentinelGetMasterAddressByNameAsync("ishanova");

        // After a previous failover Sentinel needs a few seconds to accept the demoted primary as a good replica again.
        await FeatureTests.WaitUntilAsync(async () =>
        {
            try
            {
                await sentinelServer.ExecuteAsync("SENTINEL", "FAILOVER", "ishanova");
                return true;
            }
            catch (RedisServerException exception) when (exception.Message.StartsWith("NOGOODSLAVE", StringComparison.Ordinal) || exception.Message.StartsWith("INPROG", StringComparison.Ordinal))
            {
                return false;
            }
        }, timeoutMs: 60_000);
        await FeatureTests.WaitUntilAsync(async () => !Equals(await sentinelServer.SentinelGetMasterAddressByNameAsync("ishanova"), primaryBefore), timeoutMs: 30_000);
        await FeatureTests.WaitUntilAsync(async () => (await test.Cache.SetAsync("after", "v2", cancellationToken: Token)).Status == CacheWriteStatus.Written, timeoutMs: 30_000);
        var before = await test.Cache.GetAsync<string>("before", Token);
        var after = await test.Cache.GetAsync<string>("after", Token);

        Assert.True(!before.HasValue || before.Value == "v1", "Wrong data after failover: " + before.Value);
        Assert.Equal("v2", after.Value);
    }
}
