using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Regression tests for remediation phase 2: P1-05, P1-06, P1-07, P2-16.</summary>
public sealed class RemediationPhase2Tests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task R201_SynchronousFactoryThatOverrunsItsTimeout_IsReportedAsTimeout_AndNotStored()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.DefaultEntryOptions = new CacheEntryOptions { FactoryTimeout = TimeSpan.FromMilliseconds(100), EnableFailSafe = false };
        });
        await test.ConnectAsync();

        // The synchronous part of the factory blocks until its token is cancelled at the timeout, then returns a value.
        ValueTask<string> LateFactory(CancellationToken token)
        {
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            return new ValueTask<string>("late");
        }

        await Assert.ThrowsAsync<CacheFactoryTimeoutException>(async () => await test.Cache.GetOrCreateAsync("late", LateFactory, cancellationToken: Token));
        var afterTimeout = await test.Cache.GetAsync<string>("late", Token);
        var normal = await test.Cache.GetOrCreateAsync("normal", _ => new ValueTask<string>("on time"), cancellationToken: Token);

        Assert.False(afterTimeout.HasValue);
        Assert.DoesNotContain(await test.ScopeKeysAsync(), key => key.Contains(":e:{") && key.EndsWith(":late}", StringComparison.Ordinal));
        Assert.Equal("on time", normal.Value);
        Assert.Equal(CacheValueSource.Factory, normal.Source);
    }

    [Fact]
    public async Task R202_TimedOutFactory_KeepsItsConcurrencySlotUntilItReallyFinishes()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.DefaultEntryOptions = new CacheEntryOptions { FactoryTimeout = TimeSpan.FromMilliseconds(100), EnableFailSafe = false };
            options.SourceConcurrency.MaxConcurrentFactoryCalls = 1;
            options.SourceConcurrency.QueueTimeout = TimeSpan.FromMilliseconds(200);
        });
        await test.ConnectAsync();
        var releaseA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bCalls = 0;

        // A ignores its cancellation and keeps running after the caller's timeout.
        async ValueTask<string> FactoryA(CancellationToken _)
        {
            try
            {
                await releaseA.Task.ConfigureAwait(false);
                return "a";
            }
            finally
            {
                aFinished.TrySetResult(true);
            }
        }

        await Assert.ThrowsAsync<CacheFactoryTimeoutException>(async () => await test.Cache.GetOrCreateAsync("a", FactoryA, cancellationToken: Token));
        await Assert.ThrowsAsync<CacheSourceOverloadedException>(async () =>
            await test.Cache.GetOrCreateAsync("b", _ => { Interlocked.Increment(ref bCalls); return new ValueTask<string>("b"); }, cancellationToken: Token));

        releaseA.SetResult(true);
        await aFinished.Task;
        var c = await WaitForSlotAsync(() => test.Cache.GetOrCreateAsync("c", _ => new ValueTask<string>("c"), cancellationToken: Token));

        Assert.Equal(0, bCalls);
        Assert.Equal("c", c.Value);

        // Exactly one release: with a limit of 1, two factories must still never overlap.
        var running = 0;
        var maxRunning = 0;
        async ValueTask<string> Tracked(CancellationToken _)
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxRunning, now);
            await Task.Delay(30, CancellationToken.None).ConfigureAwait(false);
            Interlocked.Decrement(ref running);
            return "x";
        }

        var concurrent = Enumerable.Range(0, 4).Select(async i =>
        {
            try
            {
                await test.Cache.GetOrCreateAsync("t" + i, Tracked, cancellationToken: Token);
            }
            catch (CacheSourceOverloadedException)
            {
                // Queue timeout under contention is acceptable; overlap is not.
            }
        });
        await Task.WhenAll(concurrent);
        Assert.Equal(1, maxRunning);
    }

    public static TheoryData<string, TimeSpan, TimeSpan, TimeSpan> GroupCappedLifetimes() => new()
    {
        // name, expiration, group lifetime, expected logical TTL (upper bound; the lower bound allows 3 s of test time)
        { "shorter than group, retention partly fits", TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(70), TimeSpan.FromSeconds(60) },
        { "much shorter than group", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5) },
        { "longer than group", TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10) },
    };

    [Theory]
    [MemberData(nameof(GroupCappedLifetimes))]
    public async Task R203_FixedGroupLifetime_KeepsTheRequestedLogicalExpiration(string name, TimeSpan expiration, TimeSpan group, TimeSpan expected)
    {
        Assert.NotNull(name);
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.JitterRatio = 0);
        var options = new CacheEntryOptions { Expiration = expiration, Group = "g", GroupExpiration = group };

        await test.Cache.SetAsync("k", "v", options, Token);
        var ttl = await test.Cache.GetTimeToLiveAsync("k", Token);

        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value, expected - TimeSpan.FromSeconds(3), expected);
    }

    [Fact]
    public async Task R204_TimeToLiveChangesAndTouches_KeepTheLogicalLifetimeUnderAGroupCap()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.JitterRatio = 0);
        await test.ConnectAsync();
        var grouped = new CacheEntryOptions { Expiration = TimeSpan.FromSeconds(10), Group = "g70", GroupExpiration = TimeSpan.FromSeconds(70) };
        var sliding = new CacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(20), Expiration = TimeSpan.FromMinutes(5), Group = "g25", GroupExpiration = TimeSpan.FromSeconds(25) };

        await test.Cache.SetAsync("fixed", "v", grouped, Token);
        Assert.True(await test.Cache.SetTimeToLiveAsync("fixed", TimeSpan.FromSeconds(65), Token));
        var changed = await test.Cache.GetTimeToLiveAsync("fixed", Token);
        Assert.True(test.Cache.SetTimeToLive("fixed", TimeSpan.FromSeconds(64)));
        var changedSync = test.Cache.GetTimeToLive("fixed");

        await test.Cache.SetAsync("sliding", "v", sliding, Token);
        var written = await test.Cache.GetTimeToLiveAsync("sliding", Token);
        Assert.True(await test.Cache.TouchAsync("sliding", Token));
        var touched = await test.Cache.GetTimeToLiveAsync("sliding", Token);

        Assert.InRange(changed!.Value, TimeSpan.FromSeconds(62), TimeSpan.FromSeconds(65));
        Assert.InRange(changedSync!.Value, TimeSpan.FromSeconds(61), TimeSpan.FromSeconds(64));
        Assert.InRange(written!.Value, TimeSpan.FromSeconds(17), TimeSpan.FromSeconds(20));
        Assert.InRange(touched!.Value, TimeSpan.FromSeconds(17), TimeSpan.FromSeconds(20));
        Assert.True(await test.Database.KeyTimeToLiveAsync(await test.EntryKeyAsync("sliding")) <= TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task R205_ExtendedEntry_StaysInItsGroupListing_AfterItsOriginalBucketIsBehind()
    {
        var connection = TestEnvironment.RequireRedis();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddIshanovaRedisCache(options => { options.ConnectionString = connection; options.ApplicationId = TestCache.NewApplicationId(); });
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<IRedisCache>();
        var grouped = new CacheEntryOptions { Expiration = TimeSpan.FromSeconds(3), Group = "members" };

        await cache.SetAsync("long-lived", "v", grouped, Token);
        await cache.SetAsync("short", "v", grouped, Token);
        await WaitUntilAsync(async () => (await cache.GetGroupMembersAsync("members", cancellationToken: Token)).Keys.Count == 2);
        Assert.True(await cache.SetTimeToLiveAsync("long-lived", TimeSpan.FromHours(4), Token));
        await WaitUntilAsync(async () => await CountMembershipRecordsAsync(connection, cache, "long-lived") == 2);
        time.Advance(TimeSpan.FromHours(1));

        var listing = await cache.GetGroupMembersAsync("members", cancellationToken: Token);
        await cache.InvalidateGroupAsync("members", cancellationToken: Token);
        var afterInvalidation = await cache.GetAsync<string>("long-lived", Token);
        await provider.GetRequiredService<IRedisCacheMaintenance>().PurgeScopeAsync(cancellationToken: Token);

        Assert.Equal(new[] { "long-lived" }, listing.Keys);
        Assert.True(listing.IsComplete);
        Assert.False(afterInvalidation.HasValue);
    }

    [Fact]
    public async Task R206_SlidingTouchIntoALaterBucket_RecordsTheMembershipAgain()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.MaxEntryLifetime = TimeSpan.FromHours(1);
            options.Reclaim.BucketCount = 3600; // 1-second buckets
            options.DefaultEntryOptions = new CacheEntryOptions { FactoryTimeout = TimeSpan.FromSeconds(5) };
        });
        await test.ConnectAsync();
        var sliding = new CacheEntryOptions { SlidingExpiration = TimeSpan.FromSeconds(30), Expiration = TimeSpan.FromMinutes(5), Group = "slide" };

        await test.Cache.SetAsync("s", "v", sliding, Token);
        await WaitUntilAsync(async () => await CountMembershipRecordsAsync(test, "s") == 1);
        await Task.Delay(TimeSpan.FromSeconds(2), Token);
        Assert.True(await test.Cache.TouchAsync("s", Token));
        await WaitUntilAsync(async () => await CountMembershipRecordsAsync(test, "s") == 2);
        var listing = await test.Cache.GetGroupMembersAsync("slide", cancellationToken: Token);

        Assert.Equal(new[] { "s" }, listing.Keys);
    }

    private static Task<int> CountMembershipRecordsAsync(TestCache test, string cacheKey) =>
        CountMembershipRecordsAsync(test.Inspector, test.KeyPrefix, cacheKey);

    private static async Task<int> CountMembershipRecordsAsync(string connection, IRedisCache cache, string cacheKey)
    {
        await using var inspector = await ConnectionMultiplexer.ConnectAsync(connection);
        return await CountMembershipRecordsAsync(inspector, "isc:" + cache.Scope.ScopeSegment + ":", cacheKey);
    }

    /// <summary>How many membership buckets record the entry.</summary>
    private static async Task<int> CountMembershipRecordsAsync(ConnectionMultiplexer inspector, string prefix, string cacheKey)
    {
        var count = 0;
        var server = inspector.GetServer(inspector.GetEndPoints()[0]);
        await foreach (var key in server.KeysAsync(pattern: prefix + "m:{*", pageSize: 500))
        {
            var members = await inspector.GetDatabase().SortedSetRangeByRankAsync(key);
            count += members.Count(member => ((string)member!).Contains(":" + cacheKey + "}|"));
        }

        return count;
    }

    private static async Task<T> WaitForSlotAsync<T>(Func<ValueTask<T>> call)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (CacheSourceOverloadedException) when (attempt < 20)
            {
                await Task.Delay(50, Token);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met within 10 s.");
            await Task.Delay(50, Token);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
