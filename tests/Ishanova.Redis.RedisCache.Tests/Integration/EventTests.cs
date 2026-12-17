namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Lifecycle events raised by real cache operations.</summary>
public sealed class EventTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task E01_ReadsAndWrites_RaiseHitMissAddedUpdatedRemoved()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var log = new EventLog(test.Cache.Events, CacheEventTypes.KeyEvents);

        await test.Cache.GetAsync<string>("k", Token);
        await test.Cache.SetAsync("k", "v1", new CacheEntryOptions { Group = "g" }, Token);
        await test.Cache.SetAsync("k", "v2", cancellationToken: Token);
        await test.Cache.GetAsync<string>("k", Token);
        await test.Cache.RemoveAsync("k", Token);
        await log.WaitForAsync(5);

        Assert.Equal(
            new[] { CacheEventTypes.CacheMiss, CacheEventTypes.Added, CacheEventTypes.Updated, CacheEventTypes.CacheHit, CacheEventTypes.Removed },
            log.Types);
        Assert.All(log.Events, e => Assert.Equal("k", e.Key));
        Assert.Equal("g", log.Events[1].Group);
        Assert.Equal("hit", log.Events[3].Status);
        Assert.All(log.Events, e => Assert.Equal(CacheEventOrigin.Local, e.Origin));
    }

    [Fact]
    public async Task E02_Invalidations_RaiseInvalidated_WithTargetAndMode()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var log = new EventLog(test.Cache.Events, CacheEventTypes.Invalidated);

        await test.Cache.InvalidateTagAsync("t1", Token);
        await test.Cache.InvalidateGroupAsync("g1", CacheInvalidationMode.Soft, Token);
        await test.Cache.ForTenant("acme").InvalidateAllAsync(Token);
        await log.WaitForAsync(3);

        Assert.Equal("t1", log.Events[0].Tag);
        Assert.Equal("hard:tag", log.Events[0].Status);
        Assert.Equal("g1", log.Events[1].Group);
        Assert.Equal("soft:group", log.Events[1].Status);
        Assert.Equal("acme", log.Events[2].Tenant);
        Assert.Equal("hard:tenant", log.Events[2].Status);
    }

    [Fact]
    public async Task E03_Refreshes_RaiseRefreshingAndRefreshed_OrRefreshFailed()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var log = new EventLog(test.Cache.Events, CacheEventTypes.Refreshing | CacheEventTypes.Refreshed | CacheEventTypes.RefreshFailed);
        await test.Cache.SetAsync("r", 1, cancellationToken: Token);

        await test.Cache.RefreshAsync<int>("r", (_, _) => new ValueTask<CacheFactoryResult<int>>(CacheFactoryResult<int>.Found(2)), cancellationToken: Token);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await test.Cache.RefreshAsync<int>("r", (_, _) => throw new InvalidOperationException("source down"), cancellationToken: Token));
        await log.WaitForAsync(4);

        Assert.Equal(new[] { CacheEventTypes.Refreshing, CacheEventTypes.Refreshed, CacheEventTypes.Refreshing, CacheEventTypes.RefreshFailed }, log.Types);
        Assert.StartsWith("manual", log.Events[1].Status);
        Assert.IsType<InvalidOperationException>(log.Events[3].Exception);
    }

    [Fact]
    public async Task E04_ScheduledRefresh_IsReportedAsScheduled()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var log = new EventLog(test.Cache.Events, CacheEventTypes.Refreshed);

        using var schedule = test.Cache.ScheduleRefresh("s", _ => new ValueTask<int>(1), TimeSpan.FromSeconds(1), new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(1) });
        await log.WaitForAsync(1);

        Assert.StartsWith("scheduled", log.Events[0].Status);
    }

    [Fact]
    public async Task E05_ExpiredEntryFoundByARead_RaisesExpired()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var log = new EventLog(test.Cache.Events, CacheEventTypes.Expired | CacheEventTypes.CacheMiss);
        await test.Cache.SetAsync("e", "v", new CacheEntryOptions { Expiration = TimeSpan.FromMilliseconds(300) }, Token);

        await Task.Delay(700, Token);
        await test.Cache.GetAsync<string>("e", Token);
        await log.WaitForAsync(2);

        Assert.Equal(new[] { CacheEventTypes.Expired, CacheEventTypes.CacheMiss }, log.Types);
    }

    [Fact]
    public async Task E06_ExactLruCapacity_RaisesEvicted()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.ExactLru = new ExactLruOptions { Enabled = true, Capacity = 3, Partitions = 1 });
        var log = new EventLog(test.Cache.Events, CacheEventTypes.Evicted);

        for (var i = 0; i < 6; i++)
        {
            await test.Cache.SetAsync("lru" + i, i, cancellationToken: Token);
            await Task.Delay(20, Token);
        }

        await log.WaitForAsync(3);
        Assert.All(log.Events, e => Assert.Equal("lru", e.Status));
        Assert.Contains(log.Events, e => e.Key == "lru0");
    }

    [Fact]
    public async Task E07_AThrowingHandler_NeverAffectsTheCacheOperation()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        using var subscription = test.Cache.Events.Subscribe(CacheEventTypes.All, _ => throw new InvalidOperationException("handler bug"));

        var write = await test.Cache.SetAsync("k", "v", cancellationToken: Token);
        var read = await test.Cache.GetAsync<string>("k", Token);

        Assert.Equal(CacheWriteStatus.Written, write.Status);
        Assert.Equal("v", read.Value);
    }

    [Fact]
    public async Task E08_CacheCallsInsideAHandler_RaiseNoFurtherEvents()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var handled = 0;
        using var subscription = test.Cache.Events.Subscribe(CacheEventTypes.Added | CacheEventTypes.Updated, async (e, ct) =>
        {
            Interlocked.Increment(ref handled);
            await test.Cache.SetAsync(e.Key! + "-copy", "x", cancellationToken: ct);
        });

        await test.Cache.SetAsync("origin", "v", cancellationToken: Token);
        await Task.Delay(500, Token);

        Assert.Equal(1, Volatile.Read(ref handled));
        Assert.Equal("x", (await test.Cache.GetAsync<string>("origin-copy", Token)).Value);
    }

    [Fact]
    public async Task E09_RemoteNotifications_DeliverOtherInstancesRemovesAndInvalidations()
    {
        var id = TestCache.NewApplicationId();
        void Remote(RedisCacheOptions o) => o.Events = new EventOptions { EnableRemoteNotifications = true };
        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Remote, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Remote, id);
        var log = new EventLog(listener.Cache.Events, CacheEventTypes.Removed | CacheEventTypes.Invalidated);
        await Task.Delay(500, Token);

        await writer.Cache.SetAsync("shared", "v", cancellationToken: Token);
        await writer.Cache.RemoveAsync("shared", Token);
        await writer.Cache.InvalidateTagAsync("prices", Token);
        await log.WaitForAsync(2);

        Assert.Contains(log.Events, e => e.Type == CacheEventTypes.Removed && e.Key == "shared" && e.Origin == CacheEventOrigin.Remote);
        Assert.Contains(log.Events, e => e.Type == CacheEventTypes.Invalidated && e.Tag == "prices" && e.Origin == CacheEventOrigin.Remote);
    }

    [Fact]
    public async Task E10_OwnMessages_AreNotReportedAsRemote()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Events = new EventOptions { EnableRemoteNotifications = true });
        var log = new EventLog(test.Cache.Events, CacheEventTypes.Removed);
        await Task.Delay(300, Token);

        await test.Cache.SetAsync("own", "v", cancellationToken: Token);
        await test.Cache.RemoveAsync("own", Token);
        await log.WaitForAsync(1);
        await Task.Delay(500, Token);

        Assert.Single(log.Events);
        Assert.Equal(CacheEventOrigin.Local, log.Events[0].Origin);
    }

    [Fact]
    public async Task E11_CircuitTransitions_RaiseCircuitStateChanged()
    {
        await using var test = await TestCache.CreateAsync(
            "127.0.0.1:1,abortConnect=false,connectTimeout=200,syncTimeout=200,asyncTimeout=200",
            o => o.CircuitBreaker = new CircuitBreakerOptions { ConsecutiveFailureThreshold = 2, BreakDuration = TimeSpan.FromMinutes(1) });
        var log = new EventLog(test.Cache.Events, CacheEventTypes.CircuitStateChanged);

        for (var i = 0; i < 4; i++)
        {
            await test.Cache.GetAsync<string>("k", Token);
        }

        await log.WaitForAsync(1);
        Assert.Equal(CacheCircuitState.Closed, log.Events[0].PreviousCircuitState);
        Assert.Equal(CacheCircuitState.Open, log.Events[0].CircuitState);
        Assert.NotNull(log.Events[0].Status);
    }

    /// <summary>Collects events in delivery order.</summary>
    private sealed class EventLog
    {
        private readonly List<CacheEvent> _events = new();

        public EventLog(RedisCacheEvents events, CacheEventTypes types) =>
            Subscription = events.Subscribe(types, e => { lock (_events) { _events.Add(e); } });

        public IDisposable Subscription { get; }

        public List<CacheEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return _events.ToList();
                }
            }
        }

        public CacheEventTypes[] Types => Events.Select(e => e.Type).ToArray();

        public Task WaitForAsync(int count) => FeatureTests.WaitUntilAsync(() => Task.FromResult(Events.Count >= count), timeoutMs: 10_000);
    }
}
