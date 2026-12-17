namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>F-01 to F-04 and F-06 (Toxiproxy, maxmemory, corrupt payloads).</summary>
[Trait("Category", "FaultInjection")]
public sealed class FaultInjectionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void FastBreaker(RedisCacheOptions options) =>
        options.CircuitBreaker = new CircuitBreakerOptions { ConsecutiveFailureThreshold = 3, BreakDuration = TimeSpan.FromSeconds(1) };

    [Fact]
    public async Task F01_LatencyAboveTimeout_FailsOpenOpensTheBreakerAndRecovers()
    {
        await using var proxy = await Toxiproxy.CreateAsync();
        await using var test = await TestCache.CreateAsync(proxy.ConnectionString, FastBreaker);
        await test.Cache.SetAsync("k", "before", cancellationToken: Token);

        await proxy.AddLatencyAsync(2000);
        var read = await test.Cache.GetAsync<string>("k", Token);
        var loaded = await test.Cache.GetOrCreateAsync("other", _ => new ValueTask<string>("from source"), cancellationToken: Token);
        var write = await test.Cache.SetAsync("k", "during", cancellationToken: Token);
        for (var i = 0; i < 5; i++)
        {
            await test.Cache.GetAsync<string>("k", Token);
        }

        var whileOpen = await test.Cache.GetAsync<string>("k", Token);
        await proxy.RemoveToxicAsync("latency");
        await Task.Delay(1500, Token);
        await FeatureTests.WaitUntilAsync(async () => (await test.Cache.GetAsync<string>("k", Token)).IsCacheAvailable, timeoutMs: 10_000);

        Assert.False(read.HasValue);
        Assert.False(read.IsCacheAvailable);
        Assert.Equal("from source", loaded.Value);
        Assert.Contains(write.Status, new[] { CacheWriteStatus.OutcomeUnknown, CacheWriteStatus.Failed });
        Assert.Equal(CacheFailureReason.CircuitOpen, whileOpen.Failure);
    }

    [Fact]
    public async Task F02_ConnectionResetMidWrite_NeverLeavesACorruptEntry()
    {
        await using var proxy = await Toxiproxy.CreateAsync();
        await using var test = await TestCache.CreateAsync(proxy.ConnectionString);
        var value = new string('v', 200_000);

        await proxy.AddResetPeerAsync(afterMilliseconds: 1);
        for (var i = 0; i < 10; i++)
        {
            await test.Cache.SetAsync("big" + i, value, cancellationToken: Token);
        }

        await proxy.RemoveToxicAsync("reset");
        await using var direct = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), applicationId: test.ApplicationId);
        for (var i = 0; i < 10; i++)
        {
            var read = await direct.Cache.GetAsync<string>("big" + i, Token);
            Assert.True(!read.HasValue || read.Value == value, "Entry big" + i + " came back corrupted.");
            Assert.True(read.IsCacheAvailable);
        }
    }

    [Fact]
    public async Task F03_RedisDownAtStartup_ServesFromTheSourceAndRecovers()
    {
        await using var proxy = await Toxiproxy.CreateAsync();
        await proxy.SetEnabledAsync(false);
        await using var test = await TestCache.CreateAsync(proxy.ConnectionString, FastBreaker);

        var whileDown = await test.Cache.GetOrCreateAsync("k", _ => new ValueTask<string>("source"), cancellationToken: Token);
        await proxy.SetEnabledAsync(true);
        await FeatureTests.WaitUntilAsync(async () => (await test.Cache.SetAsync("k", "cached", cancellationToken: Token)).Status == CacheWriteStatus.Written, timeoutMs: 15_000);
        var afterRecovery = await test.Cache.GetAsync<string>("k", Token);

        Assert.Equal("source", whileDown.Value);
        Assert.Equal(CacheValueSource.Factory, whileDown.Source);
        Assert.Equal("cached", afterRecovery.Value);
    }

    [Fact]
    public async Task F03_RemoveWhileDown_ThrowsInsteadOfPretendingSuccess()
    {
        await using var proxy = await Toxiproxy.CreateAsync();
        await using var test = await TestCache.CreateAsync(proxy.ConnectionString, FastBreaker);
        await test.Cache.SetAsync("k", "v", cancellationToken: Token);

        await proxy.SetEnabledAsync(false);

        await Assert.ThrowsAsync<CacheUnavailableException>(async () => await test.Cache.RemoveAsync("k", Token));
        await Assert.ThrowsAsync<CacheUnavailableException>(async () => await test.Cache.InvalidateTagAsync("t", Token));
        await proxy.SetEnabledAsync(true);
    }

    [Fact]
    public async Task F06_CorruptPayload_ReadsAsMissWithoutAnException()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("corrupt", "good", cancellationToken: Token);
        var entryKey = await test.EntryKeyAsync("corrupt");
        var stored = (byte[])(await test.Database.StringGetAsync(entryKey))!;

        stored[stored.Length - 1] ^= 0xFF;
        stored[stored.Length / 2] ^= 0xFF;
        await test.Database.StringSetAsync(entryKey, stored);
        var corrupted = await test.Cache.GetAsync<string>("corrupt", Token);
        await test.Database.StringSetAsync(entryKey, stored.Take(stored.Length / 3).ToArray());
        var truncated = await test.Cache.GetAsync<string>("corrupt", Token);
        var reload = await test.Cache.GetOrCreateAsync("corrupt", _ => new ValueTask<string>("reloaded"), cancellationToken: Token);

        // The flipped last byte breaks the serialized payload, so the value can never come back altered.
        Assert.True(!corrupted.HasValue || corrupted.Value == "good", "A corrupted entry returned " + corrupted.Value);
        Assert.False(truncated.HasValue);
        Assert.Equal("reloaded", reload.Value);
    }

    [Fact]
    public async Task F06_ForeignValue_IsNeverOverwritten()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("foreign", "mine", cancellationToken: Token);
        var entryKey = await test.EntryKeyAsync("foreign");
        await test.Database.StringSetAsync(entryKey, "written by another client");

        var read = await test.Cache.GetAsync<string>("foreign", Token);
        var write = await test.Cache.SetAsync("foreign", "mine again", cancellationToken: Token);

        Assert.False(read.HasValue);
        Assert.Equal(CacheWriteFailureReason.ForeignValue, write.FailureReason);
        Assert.Equal("written by another client", (string?)await test.Database.StringGetAsync(entryKey));
    }
}

/// <summary>F-04 and F-05 change server-wide settings, so they use the second server and never run in parallel with Z-07.</summary>
[Trait("Category", "FaultInjection")]
[Collection(SecondServerGroup.Name)]
public sealed class MaxMemoryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task F04_NoEvictionAtMaxMemory_ReportsWriteFailuresAndReadsContinue()
    {
        var connection = TestEnvironment.RequireSecondRedis();
        await using var admin = await ConnectionMultiplexer.ConnectAsync(connection + ",allowAdmin=true");
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        await using var test = await TestCache.CreateAsync(connection);
        await test.Cache.SetAsync("before", "kept", cancellationToken: Token);
        var memory = (await server.InfoAsync("memory")).SelectMany(section => section).First(pair => pair.Key == "used_memory");
        var used = long.Parse(memory.Value, System.Globalization.CultureInfo.InvariantCulture);

        try
        {
            await server.ConfigSetAsync("maxmemory-policy", "noeviction");
            await server.ConfigSetAsync("maxmemory", (used + (512 * 1024)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var failures = 0;
            var random = new Random(42);
            for (var i = 0; i < 200 && failures == 0; i++)
            {
                // Random bytes do not compress, so each write really adds about 32 KiB.
                var filler = new byte[32 * 1024];
                random.NextBytes(filler);
                var write = await test.Cache.SetAsync("fill" + i, filler, cancellationToken: Token);
                failures += write.IsSuccess ? 0 : 1;
            }

            var read = await test.Cache.GetAsync<string>("before", Token);

            Assert.True(failures > 0, "No write failed although the server was full.");
            Assert.Equal("kept", read.Value);
        }
        finally
        {
            await server.ConfigSetAsync("maxmemory", "0");
            await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SecondServerGroup
{
    public const string Name = "Second server";
}
