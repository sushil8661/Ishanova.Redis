using Ishanova.Redis.RedisCache.Internal.Connection;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Ishanova.Redis.RedisCache.Internal.Tags;
using Ishanova.Redis.RedisCache.Semantic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Regression tests for remediation phase 5 (lifecycle and coordination): P2-11, P2-10, P2-13, P2-14, P2-05, P2-01, P2-12.</summary>
public sealed class RemediationPhase5Tests
{
    private const int Dimensions = 8;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task R501_OwnedConnectionThatCompletesAfterDisposal_IsClosed()
    {
        var connection = TestEnvironment.RequireRedis();
        var gate = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RedisConnectionProvider(() => gate.Task, "test");
        var connecting = provider.GetAsync();

        provider.Dispose();
        provider.Dispose();
        var multiplexer = await ConnectionMultiplexer.ConnectAsync(connection);
        gate.SetResult(multiplexer);
        await connecting;

        await FeatureTests.WaitUntilAsync(() => Task.FromResult(!multiplexer.IsConnected));
    }

    [Fact]
    public async Task R502_ProviderDisposedBeforeConnecting_ClosesTheLaterConnection_AndNeverASuppliedOne()
    {
        var connection = TestEnvironment.RequireRedis();
        var owned = new RedisConnectionProvider(async () => await ConnectionMultiplexer.ConnectAsync(connection), "test");
        owned.Dispose();
        var late = await owned.GetAsync();

        await using var supplied = await ConnectionMultiplexer.ConnectAsync(connection);
        var external = new RedisConnectionProvider(new RedisCacheOptions { ConnectionFactory = _ => supplied }, new ServiceCollection().BuildServiceProvider());
        await external.GetAsync();
        external.Dispose();

        Assert.False(late.IsConnected);
        Assert.True(supplied.IsConnected);
        await supplied.GetDatabase().PingAsync();
    }

    [Fact]
    public async Task R503_DisposedCache_EndsOnlyItsOwnSubscription_OnASharedConnection()
    {
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId();
        await using var shared = await ConnectionMultiplexer.ConnectAsync(connection);
        void Shared(RedisCacheOptions options)
        {
            options.ConnectionFactory = _ => shared;
            options.Events.EnableRemoteNotifications = true;
        }

        var first = await TestCache.CreateAsync(connection, Shared, id);
        await using var second = await TestCache.CreateAsync(connection, Shared, id);
        await using var writer = await TestCache.CreateAsync(connection, applicationId: id);
        await first.ConnectAsync();
        await second.ConnectAsync();
        var server = shared.GetServer(shared.GetEndPoints()[0]);
        var channelName = await FindEventsChannelAsync(server, first.KeyPrefix);
        await FeatureTests.WaitUntilAsync(async () => await server.SubscriptionSubscriberCountAsync(channelName) == 1);

        var removals = 0;
        using var subscription = second.Cache.Events.Subscribe(CacheEventTypes.Removed, e =>
        {
            if (e.Origin == CacheEventOrigin.Remote)
            {
                Interlocked.Increment(ref removals);
            }
        });
        await first.DisposeAsync();
        await writer.Cache.SetAsync("k", "v", cancellationToken: Token);
        await writer.Cache.RemoveAsync("k", Token);

        await FeatureTests.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref removals) >= 1));
        Assert.Equal(1, await server.SubscriptionSubscriberCountAsync(channelName));
        await second.DisposeAsync();
        await FeatureTests.WaitUntilAsync(async () => await server.SubscriptionSubscriberCountAsync(channelName) == 0);
        Assert.True(shared.IsConnected);
    }

    [Fact]
    public async Task R504_VersionReadThatStartedBeforeAnInvalidation_DoesNotRepopulateTheCache()
    {
        var cache = new TagVersionCache(TimeSpan.FromMinutes(1));
        var keys = new[] { "version-key" };
        var oldReply = new TaskCompletionSource<RedisValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;

        var inFlight = cache.GetManyAsync(keys, oldReply.Task, (reply, _) => { Interlocked.Increment(ref reads); return reply; });
        cache.Remove("version-key");
        oldReply.SetResult("old-token");
        Assert.Equal("old-token", (await inFlight)[0]);

        var next = await cache.GetManyAsync(keys, 0, (_, _) => { Interlocked.Increment(ref reads); return Task.FromResult((RedisValue)"new-token"); });

        Assert.Equal("new-token", next[0]);
        Assert.Equal(2, reads);

        // Clear() advances the generation the same way.
        var clearedReply = new TaskCompletionSource<RedisValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        cache.Remove("version-key");
        var beforeClear = cache.GetManyAsync(keys, clearedReply.Task, (reply, _) => reply);
        cache.Clear();
        clearedReply.SetResult("stale");
        await beforeClear;
        Assert.Equal("fresh", (await cache.GetManyAsync(keys, 0, (_, _) => Task.FromResult((RedisValue)"fresh")))[0]);
        cache.Dispose();
    }

    [Fact]
    public void R505_LateSuccessOfACommandAdmittedBeforeTheCircuitOpened_DoesNotCloseIt()
    {
        var time = new FakeTimeProvider();
        var breaker = new RedisCircuitBreaker(new CircuitBreakerOptions { ConsecutiveFailureThreshold = 1, BreakDuration = TimeSpan.FromSeconds(10), FailureRatioThreshold = 0 }, time, NullLogger.Instance, "test");

        Assert.True(breaker.TryAcquirePermission(out var failing));
        Assert.True(breaker.TryAcquirePermission(out var late));
        breaker.RecordFailure(failing);
        Assert.Equal(CircuitState.Open, breaker.State);

        breaker.RecordSuccess(late);
        Assert.Equal(CircuitState.Open, breaker.State);
        Assert.False(breaker.TryAcquirePermission(out _));

        time.Advance(TimeSpan.FromSeconds(11));
        Assert.True(breaker.TryAcquirePermission(out var probe));
        Assert.False(breaker.TryAcquirePermission(out _));

        // Obsolete completions cannot decide the probe's outcome, in either direction.
        breaker.RecordFailure(late);
        breaker.RecordSuccess(late);
        breaker.RecordNeutral(late);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        Assert.False(breaker.TryAcquirePermission(out _));

        breaker.RecordSuccess(probe);
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void R506_LateFailureOfACommandAdmittedBeforeTheCircuitOpened_DoesNotReopenAfterRecovery()
    {
        var time = new FakeTimeProvider();
        var breaker = new RedisCircuitBreaker(new CircuitBreakerOptions { ConsecutiveFailureThreshold = 1, BreakDuration = TimeSpan.FromSeconds(10), FailureRatioThreshold = 0 }, time, NullLogger.Instance, "test");
        Assert.True(breaker.TryAcquirePermission(out var first));
        Assert.True(breaker.TryAcquirePermission(out var straggler));
        breaker.RecordFailure(first);
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.True(breaker.TryAcquirePermission(out var probe));
        breaker.RecordSuccess(probe);

        breaker.RecordFailure(straggler);

        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    [Trait("Category", "RedisSearch")]
    public async Task R507_FailedSimilaritySearch_IsReportedAsAFailure_NotAMiss()
    {
        var connection = TestEnvironment.RequireSearch();
        await using var inspector = await ConnectionMultiplexer.ConnectAsync(connection);
        var dropIndex = 0;
        string? indexPrefix = null;
        var embeddings = new HookedEmbeddingGenerator(Dimensions, async () =>
        {
            // After the exact miss and inside the embedding call: remove the index, so the similarity search fails.
            if (Interlocked.Exchange(ref dropIndex, 0) == 1)
            {
                var indexes = (RedisResult[])(await inspector.GetDatabase().ExecuteAsync("FT._LIST"))!;
                foreach (var index in indexes.Select(i => (string)i!).Where(i => i.StartsWith(indexPrefix!, StringComparison.Ordinal)))
                {
                    await inspector.GetDatabase().ExecuteAsync("FT.DROPINDEX", index);
                }
            }
        });

        foreach (var throwOnReadFailure in new[] { false, true })
        {
            var id = TestCache.NewApplicationId();
            await using var runtime = IshanovaRedisCache.Create(builder =>
            {
                builder.UseEmbeddingGenerator(embeddings);
                builder.AddCache(options =>
                {
                    options.ConnectionString = connection;
                    options.ApplicationId = id;
                    options.ThrowOnReadFailure = throwOnReadFailure;
                }).AddSemanticCache(options => options.Dimensions = Dimensions);
            });
            var semantic = runtime.GetSemanticCache(string.Empty);
            indexPrefix = "isc:" + runtime.DefaultCache.Scope.ScopeSegment + ":";
            var similar = new SemanticCacheEntryOptions { AllowSemanticMatch = true, MinSimilarity = 0.5 };
            await semantic.SetAsync(new SemanticCacheRequest("stored", "model-a"), "answer", similar, Token);

            Interlocked.Exchange(ref dropIndex, 1);
            if (throwOnReadFailure)
            {
                await Assert.ThrowsAsync<CacheUnavailableException>(async () => await semantic.GetAsync<string>(new SemanticCacheRequest("other", "model-a"), similar, Token));
            }
            else
            {
                var result = await semantic.GetAsync<string>(new SemanticCacheRequest("other", "model-a"), similar, Token);
                Assert.False(result.HasValue);
                Assert.NotEqual(CacheFailureReason.None, result.Failure);
            }

            await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
        }
    }

    [Fact]
    public async Task R508_EarlyRefreshUnderTheDistributedLock_RunsTheFactory()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.EarlyRefreshBeta = 1e9;
            options.DefaultEntryOptions = new CacheEntryOptions { UseDistributedLock = true, EnableEarlyRefresh = true, Expiration = TimeSpan.FromMinutes(5) };
        });
        var calls = 0;
        async ValueTask<string> Factory(CancellationToken _)
        {
            var call = Interlocked.Increment(ref calls);
            await Task.Delay(20, CancellationToken.None);
            return "v" + call;
        }

        await test.Cache.GetOrCreateAsync("early", Factory, cancellationToken: Token);
        var served = await test.Cache.GetOrCreateAsync("early", Factory, cancellationToken: Token);
        await FeatureTests.WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref calls) >= 2));
        await FeatureTests.WaitUntilAsync(async () => (await test.Cache.GetAsync<string>("early", Token)).Value != "v1");

        Assert.Equal("v1", served.Value);
    }

    [Fact]
    public async Task R509_DisposedScheduledRefresh_CannotUnregisterItsReplacement()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        static ValueTask<string> Factory(CancellationToken _) => new("v");

        var first = test.Cache.ScheduleRefresh("scheduled", Factory, TimeSpan.FromSeconds(30));
        first.Dispose();
        using var second = test.Cache.ScheduleRefresh("scheduled", Factory, TimeSpan.FromSeconds(30));

        // The first loop's own cleanup runs after it observes its cancellation.
        await Task.Delay(500, Token);

        Assert.Throws<InvalidOperationException>(() => test.Cache.ScheduleRefresh("scheduled", Factory, TimeSpan.FromSeconds(30)));
        second.Dispose();
        using var third = test.Cache.ScheduleRefresh("scheduled", Factory, TimeSpan.FromSeconds(30));
    }

    private static async Task<RedisChannel> FindEventsChannelAsync(IServer server, string keyPrefix)
    {
        RedisChannel[] channels = Array.Empty<RedisChannel>();
        await FeatureTests.WaitUntilAsync(async () =>
        {
            channels = await server.SubscriptionChannelsAsync(RedisChannel.Pattern(keyPrefix + "*"));
            return channels.Length == 1;
        });
        return channels[0];
    }

    /// <summary>A fixed embedding generator that runs a hook inside each call.</summary>
    internal sealed class HookedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly FixedEmbeddingGenerator _inner;
        private readonly Func<Task> _hook;

        public HookedEmbeddingGenerator(int dimensions, Func<Task> hook)
        {
            _inner = new FixedEmbeddingGenerator(dimensions);
            _hook = hook;
        }

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            await _hook();
            return await _inner.GenerateAsync(values, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => _inner.GetService(serviceType, serviceKey);

        public void Dispose() => _inner.Dispose();
    }
}
