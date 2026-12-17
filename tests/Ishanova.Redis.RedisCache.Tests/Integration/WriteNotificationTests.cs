using System.Collections.Concurrent;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// Distributed write notifications (<c>Events.EnableWriteNotifications</c>): successful writes of one instance become
/// remote Added/Updated events in the others, over the scope's existing pub/sub channel. Best effort by design.
/// </summary>
[Trait("Category", "Redis")]
public sealed class WriteNotificationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static void Notify(RedisCacheOptions options) => options.Events = new EventOptions { EnableWriteNotifications = true };

    [Fact]
    public async Task W01_Disabled_ByDefault_PublishesNothingAndRaisesNoRemoteWrites()
    {
        Assert.False(new RedisCacheOptions().Events.EnableWriteNotifications);
        var id = TestCache.NewApplicationId();
        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Events = new EventOptions { EnableRemoteNotifications = true }, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), applicationId: id);
        var channel = await ChannelProbe.StartAsync(writer);
        var log = new EventLog(listener.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated);
        await Task.Delay(500, Token);

        await writer.Cache.SetAsync("k", "v1", cancellationToken: Token);
        await writer.Cache.SetAsync("k", "v2", cancellationToken: Token);
        await writer.Cache.UpdateAsync<string>("k", v => v + "!", cancellationToken: Token);
        await Task.Delay(1000, Token);

        Assert.Empty(channel.Messages);
        Assert.Empty(log.Events);
    }

    [Fact]
    public async Task W02_Enabled_EveryKindOfSuccessfulWrite_IsDeliveredWithKeyVersionAndOperation()
    {
        var id = TestCache.NewApplicationId();
        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        var remote = new EventLog(listener.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated);
        var local = new EventLog(writer.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated);
        await Task.Delay(500, Token);

        await writer.Cache.SetAsync("set", "v1", cancellationToken: Token);
        await writer.Cache.SetAsync("set", "v2", cancellationToken: Token);
        await writer.Cache.UpdateAsync<string>("set", v => v + "!", cancellationToken: Token);
        await writer.Cache.GetOrCreateAsync("loaded", _ => new ValueTask<string>("from source"), cancellationToken: Token);
        await writer.Cache.SetManyAsync(new[] { new KeyValuePair<string, string>("bulk1", "b1"), new KeyValuePair<string, string>("bulk2", "b2") }, cancellationToken: Token);
        await remote.WaitForAsync(6);
        await local.WaitForAsync(6);

        Assert.All(remote.Events, e => Assert.Equal(CacheEventOrigin.Remote, e.Origin));
        Assert.All(remote.Events, e => Assert.NotNull(e.Version));
        Assert.Equal(writer.Cache.Scope.CacheName, remote.Events[0].CacheName);
        Assert.Null(remote.Events[0].Tenant);
        Assert.Equal(new[] { CacheEventTypes.Added, CacheEventTypes.Updated, CacheEventTypes.Updated }, remote.Events.Where(e => e.Key == "set").Select(e => e.Type));
        Assert.Contains(remote.Events, e => e.Key == "loaded" && e.Type == CacheEventTypes.Added);
        Assert.Contains(remote.Events, e => e.Key == "bulk1" && e.Type == CacheEventTypes.Added);
        Assert.Contains(remote.Events, e => e.Key == "bulk2" && e.Type == CacheEventTypes.Added);

        // The writer's own events carry the same versions, so both sides can recognise one write.
        Assert.Equal(local.Events.Select(e => e.Key + "@" + e.Version).OrderBy(x => x, StringComparer.Ordinal),
            remote.Events.Select(e => e.Key + "@" + e.Version).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(3, remote.Events.Where(e => e.Key == "set").Select(e => e.Version).Distinct().Count());

        // A notification only says that a value was written: the consumer reads the current value itself.
        Assert.Equal("v2!", (await listener.Cache.GetAsync<string>("set", Token)).Value);
    }

    [Fact]
    public async Task W03_TenantWrites_CarryTheTenant_AndTheConsumerReadsThroughThatTenant()
    {
        var id = TestCache.NewApplicationId();
        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        var log = new EventLog(listener.Cache.Events, CacheEventTypes.Added);
        await Task.Delay(500, Token);

        await writer.Cache.ForTenant("line1").SetAsync("job:7", "line1 data", cancellationToken: Token);
        await writer.Cache.ForTenant("line2").SetAsync("job:7", "line2 data", cancellationToken: Token);
        await log.WaitForAsync(2);

        var line1 = Assert.Single(log.Events, e => e.Tenant == "line1");
        Assert.Equal("job:7", line1.Key);
        Assert.Equal("line1 data", (await listener.Cache.ForTenant(line1.Tenant!).GetAsync<string>(line1.Key!, Token)).Value);
        Assert.Single(log.Events, e => e.Tenant == "line2");
    }

    [Fact]
    public async Task W04_UnsuccessfulWritesAndNotFoundAnswers_AreNotAnnounced_AndOwnWritesStayLocal()
    {
        var id = TestCache.NewApplicationId();
        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        var remote = new EventLog(listener.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated);
        var own = new EventLog(writer.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated);
        await Task.Delay(500, Token);

        Assert.Equal(CacheWriteStatus.Written, (await writer.Cache.SetAsync("k", "v", new CacheEntryOptions { SourceVersion = 5 }, Token)).Status);
        Assert.Equal(CacheWriteStatus.SupersededByNewerVersion, (await writer.Cache.SetAsync("k", "old", new CacheEntryOptions { SourceVersion = 4 }, Token)).Status);
        Assert.Equal(CacheWriteStatus.ConditionNotMet, (await writer.Cache.SetAsync("k", "again", new CacheEntryOptions { WriteCondition = CacheWriteCondition.IfNotExists }, Token)).Status);
        Assert.Equal(CacheWriteStatus.ConditionNotMet, (await writer.Cache.UpdateAsync<string>("missing", v => v, cancellationToken: Token)).Status);
        await writer.Cache.GetOrCreateAsync("absent", (_, _) => new ValueTask<CacheFactoryResult<string>>(CacheFactoryResult<string>.NotFound()), cancellationToken: Token);
        await remote.WaitForAsync(1);
        await Task.Delay(1000, Token);

        var only = Assert.Single(remote.Events);
        Assert.Equal(("k", CacheEventTypes.Added), (only.Key, only.Type));
        Assert.All(own.Events, e => Assert.Equal(CacheEventOrigin.Local, e.Origin));
    }

    [Fact]
    public async Task W05_ListenerWithoutTheOption_IgnoresAnnouncedWrites_AndRemovesStillWork()
    {
        var id = TestCache.NewApplicationId();
        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Events = new EventOptions { EnableRemoteNotifications = true }, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Events = new EventOptions { EnableWriteNotifications = true, EnableRemoteNotifications = true }, id);
        var log = new EventLog(listener.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated | CacheEventTypes.Removed);
        await Task.Delay(500, Token);

        await writer.Cache.SetAsync("k", "v", cancellationToken: Token);
        await writer.Cache.RemoveAsync("k", Token);
        await log.WaitForAsync(1);
        await Task.Delay(500, Token);

        var removed = Assert.Single(log.Events);
        Assert.Equal(CacheEventTypes.Removed, removed.Type);
        Assert.Equal(CacheEventOrigin.Remote, removed.Origin);
    }

    [Fact]
    public async Task W06_ConcurrentJobsAndSeveralSubscribers_EachSubscriberSeesEveryWrite()
    {
        var id = TestCache.NewApplicationId();
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        await using var first = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        await using var second = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        var logs = new[]
        {
            new EventLog(first.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated),
            new EventLog(first.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated),
            new EventLog(second.Cache.Events, CacheEventTypes.Added | CacheEventTypes.Updated),
        };
        await Task.Delay(500, Token);

        const int Jobs = 4;
        const int Steps = 25;
        await Task.WhenAll(Enumerable.Range(1, Jobs).Select(job => Task.Run(async () =>
        {
            for (var step = 1; step <= Steps; step++)
            {
                await writer.Cache.SetAsync("job:" + job, step, cancellationToken: Token);
            }
        }, Token)));
        foreach (var log in logs)
        {
            await log.WaitForAsync(Jobs * Steps);
        }

        foreach (var log in logs)
        {
            Assert.Equal(Jobs * Steps, log.Events.Select(e => e.Key + "@" + e.Version).Distinct(StringComparer.Ordinal).Count());
            for (var job = 1; job <= Jobs; job++)
            {
                Assert.Equal(Steps, log.Events.Count(e => e.Key == "job:" + job));
            }
        }

        Assert.Equal(Steps, (await first.Cache.GetAsync<int>("job:1", Token)).Value);
    }

    [Fact]
    public async Task W07_WithL1Enabled_OneMessagePerWrite_ServesEvictionAndNotification()
    {
        var id = TestCache.NewApplicationId();
        void Both(RedisCacheOptions o)
        {
            Notify(o);
            o.TagValidation = TagValidationMode.Bounded;
            o.LocalCache.Enabled = true;
        }

        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Both, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Both, id);
        var channel = await ChannelProbe.StartAsync(writer);
        var log = new EventLog(listener.Cache.Events, CacheEventTypes.Updated);
        await Task.Delay(500, Token);

        await writer.Cache.SetAsync("k", "v1", cancellationToken: Token);
        Assert.Equal("v1", (await listener.Cache.GetAsync<string>("k", Token)).Value);
        await writer.Cache.SetAsync("k", "v2", cancellationToken: Token);
        await log.WaitForAsync(1);
        await Task.Delay(300, Token);

        Assert.Equal(2, channel.Messages.Count);
        Assert.Equal("v2", (await listener.Cache.GetAsync<string>("k", Token)).Value);
    }

    [Fact]
    public async Task W08_DisposedHandlerSubscription_ReceivesNothingMore_OthersContinue()
    {
        var id = TestCache.NewApplicationId();
        await using var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        var stays = new EventLog(listener.Cache.Events, CacheEventTypes.Added);
        var leaves = new EventLog(listener.Cache.Events, CacheEventTypes.Added);
        await Task.Delay(500, Token);

        await writer.Cache.SetAsync("before", 1, cancellationToken: Token);
        await leaves.WaitForAsync(1);
        leaves.Subscription.Dispose();
        await writer.Cache.SetAsync("after", 2, cancellationToken: Token);
        await stays.WaitForAsync(2);
        await Task.Delay(300, Token);

        Assert.Equal(new[] { "before" }, leaves.Events.Select(e => e.Key));
        Assert.Equal(new[] { "before", "after" }, stays.Events.Select(e => e.Key));
    }

    [Fact]
    public async Task W09_DisposedCache_EndsItsChannelSubscription()
    {
        var id = TestCache.NewApplicationId();
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        var channel = RedisChannel.Literal(writer.KeyPrefix + "events");
        async Task<long> SubscribersAsync() => (long)(await writer.Database.ExecuteAsync("PUBSUB", "NUMSUB", channel.ToString()))[1];
        await FeatureTests.WaitUntilAsync(async () => await SubscribersAsync() == 1);

        var listener = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        await FeatureTests.WaitUntilAsync(async () => await SubscribersAsync() == 2);
        await listener.DisposeAsync();

        await FeatureTests.WaitUntilAsync(async () => await SubscribersAsync() == 1);
        Assert.True((await writer.Cache.SetAsync("k", "v", cancellationToken: Token)).IsSuccess);
    }

    [Fact]
    public async Task W10_ListenerReconnects_LosesNotificationsWhileDown_AndReceivesThemAgainAfterwards()
    {
        await using var proxy = await Toxiproxy.CreateAsync();
        var id = TestCache.NewApplicationId();
        await using var listener = await TestCache.CreateAsync(proxy.ConnectionString, Notify, id);
        await using var writer = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), Notify, id);
        var log = new EventLog(listener.Cache.Events, CacheEventTypes.Added | CacheEventTypes.ConnectionRestored);
        await listener.ConnectAsync();
        await Task.Delay(500, Token);
        await writer.Cache.SetAsync("up", 1, cancellationToken: Token);
        await log.WaitForAsync(1);

        await proxy.SetEnabledAsync(false);
        await writer.Cache.SetAsync("while-down", 2, cancellationToken: Token);
        await Task.Delay(1000, Token);
        await proxy.SetEnabledAsync(true);
        await FeatureTests.WaitUntilAsync(() => Task.FromResult(log.Events.Any(e => e.Type == CacheEventTypes.ConnectionRestored)), timeoutMs: 30_000);

        // The subscription is restored with the connection; a write after that is delivered again.
        await FeatureTests.WaitUntilAsync(async () =>
        {
            await writer.Cache.SetAsync("after", 3, cancellationToken: Token);
            await Task.Delay(200, Token);
            return log.Events.Any(e => e.Key == "after");
        }, timeoutMs: 30_000);

        Assert.DoesNotContain(log.Events, e => e.Key == "while-down");
        Assert.Equal(2, (await listener.Cache.GetAsync<int>("while-down", Token)).Value);
    }

    /// <summary>Records the raw messages on a cache's pub/sub channel.</summary>
    private sealed class ChannelProbe
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public static async Task<ChannelProbe> StartAsync(TestCache cache)
        {
            var probe = new ChannelProbe();
            var queue = await cache.Inspector.GetSubscriber().SubscribeAsync(RedisChannel.Literal(cache.KeyPrefix + "events"));
            queue.OnMessage(message => probe.Messages.Enqueue(message.Message.ToString()));
            return probe;
        }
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

        public Task WaitForAsync(int count) => FeatureTests.WaitUntilAsync(() => Task.FromResult(Events.Count >= count), timeoutMs: 10_000);
    }
}
