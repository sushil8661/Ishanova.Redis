using Ishanova.Redis.RedisCache.Internal.Scripts;
using Ishanova.Redis.RedisCache.Semantic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis.Profiling;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

[Trait("Category", "Redis")]
public sealed class ReleaseAuditTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SemanticCacheRequest Question => new("question", "model");

    [Fact]
    public async Task TenantIdentifiers_RejectLossyEncoding()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.HashKeys = true);
        var valid = test.Cache.ForTenant("\uFFFD");
        await valid.SetAsync("k", "private", cancellationToken: Token);
        Assert.ThrowsAny<ArgumentException>(() => test.Cache.ForTenant("\uD800"));
        Assert.ThrowsAny<ArgumentException>(() => test.Cache.ForTenant("\uDC00"));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await test.Maintenance.PurgeScopeAsync("\uD800", Token));
        Assert.Equal("private", (await valid.GetAsync<string>("k", Token)).Value);
        Assert.NotNull(test.Cache.ForTenant("\U0001F4A1"));
    }

    [Fact]
    public async Task CancelAtEndOfSource_DoesNotMarkUnwrittenTail()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        using var stop = new CancellationTokenSource();
        IEnumerable<string> Source()
        {
            yield return "tail";
            stop.Cancel();
        }

        var result = await test.Cache.InitializeAsync(CacheInitializationSource.FromItems(Source(), x => x), cancellationToken: stop.Token);
        Assert.Equal(CacheInitializationStatus.Cancelled, result.Status);
        Assert.False((await test.Cache.GetAsync<string>("tail", Token)).HasValue);
        var retry = await test.Cache.InitializeAsync(CacheInitializationSource.FromItems(new[] { "tail" }, x => x), cancellationToken: Token);
        Assert.Equal(CacheInitializationStatus.Completed, retry.Status);
    }

    [Fact]
    public async Task MarkerScript_RejectsPreviousOwnerAtCommit()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var marker = test.KeyPrefix + "v1:e:{i:record}";
        var lease = test.KeyPrefix + "v1:l:{i:record}";
        await test.Database.StringSetAsync(lease, "successor", TimeSpan.FromMinutes(1));
        var reply = (RedisResult[])(await LuaScripts.EvaluateAsync(test.Database, LuaScripts.EntryWrite,
            new RedisKey[] { marker, marker + ":f", lease },
            new RedisValue[] { "u", "absent", "1111111111111111", 60000, new byte[85], "", "", "former", 0 }))!;
        Assert.Equal("lease", (string?)reply[3]);
        Assert.False(await test.Database.KeyExistsAsync(marker));
        Assert.Equal("successor", (string?)await test.Database.StringGetAsync(lease));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_DoesNotReviveInvalidatedInput(bool synchronous)
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("k", 1, cancellationToken: Token);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int Transform(int value)
        {
            entered.Set();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(10), Token));
            return value + 1;
        }

        var updating = Task.Run(async () => synchronous
            ? test.Cache.Update<int>("k", Transform)
            : await test.Cache.UpdateAsync<int>("k", Transform, cancellationToken: Token), Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), Token));
            await test.Cache.InvalidateAllAsync(Token);
        }
        finally
        {
            resume.Set();
        }

        await updating;
        Assert.False((await test.Cache.GetAsync<int>("k", Token)).HasValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_DefaultTagsKeepInputDependencies(bool synchronous)
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o =>
        {
            o.DefaultEntryOptions = o.DefaultEntryOptions with { Tags = new[] { "shared", "default" } };
            o.MaxTagsPerEntry = 3;
        });
        var view = test.Cache.ForTenant("shop");
        var original = new CacheEntryOptions { Tags = new[] { "item", "shared" } };
        foreach (var tag in new[] { "item", "default" })
        {
            Assert.True((await view.SetAsync("k", 1, original, Token)).IsSuccess);
            var result = synchronous
                ? view.Update<int>("k", n => n + 1)
                : await view.UpdateAsync<int>("k", n => n + 1, new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(2) }, Token);
            Assert.True(result.IsSuccess);
            Assert.Equal(2, (await view.GetAsync<int>("k", Token)).Value);

            await view.InvalidateTagAsync(tag, Token);
            Assert.False((await view.GetAsync<int>("k", Token)).HasValue);
        }
    }

    [Fact]
    public async Task Update_DefaultTagsRespectCombinedTagLimit()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o =>
        {
            o.DefaultEntryOptions = o.DefaultEntryOptions with { Tags = new[] { "default" } };
            o.MaxTagsPerEntry = 1;
        });
        var original = new CacheEntryOptions { Tags = new[] { "item" } };
        Assert.True((await test.Cache.SetAsync("k", 1, original, Token)).IsSuccess);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await test.Cache.UpdateAsync<int>("k", n => n + 1, cancellationToken: Token));
        Assert.Equal(1, (await test.Cache.GetAsync<int>("k", Token)).Value);
    }

    [Fact]
    public async Task FixedGroupExpiry_FencesEarlierUngroupedMiss()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.JitterRatio = 0);
        var options = new CacheEntryOptions { Group = "short", GroupExpiration = TimeSpan.FromSeconds(1) };
        await test.Cache.GetOrCreateAsync("k", async _ =>
        {
            Assert.True((await test.Cache.SetAsync("k", "new", options, Token)).IsSuccess);
            // Built, not scanned: the group expires after one second (see TestCache.EntryKeyOf). The key must exist
            // now, so the wait below really observes the group expiry and not a wrongly built key name.
            var entry = test.EntryKeyOf("k");
            Assert.True(await test.Database.KeyExistsAsync(entry));
            await FeatureTests.WaitUntilAsync(async () => !await test.Database.KeyExistsAsync(entry));
            return "old";
        }, cancellationToken: Token);
        Assert.False((await test.Cache.GetAsync<string>("k", Token)).HasValue);
        await test.Cache.GetOrCreateAsync("k", _ => new ValueTask<string>("current"), cancellationToken: Token);
        Assert.Equal("current", (await test.Cache.GetAsync<string>("k", Token)).Value);
    }

    [Fact]
    public async Task ElapsedTime_RejectsOverrunBeforeTimerCallback()
    {
        var time = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddIshanovaRedisCache(o =>
        {
            o.ConnectionString = TestEnvironment.RequireRedis();
            o.ApplicationId = TestCache.NewApplicationId();
        });
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<IRedisCache>();
        await Assert.ThrowsAsync<CacheFactoryTimeoutException>(async () => await cache.GetOrCreateAsync("k", _ =>
        {
            time.Advance(TimeSpan.FromMinutes(1));
            return new ValueTask<string>("late");
        }, cancellationToken: Token));
        Assert.False((await cache.GetAsync<string>("k", Token)).HasValue);
        await provider.GetRequiredService<IRedisCacheMaintenance>().PurgeScopeAsync(cancellationToken: Token);
    }

    [Theory]
    [InlineData("set")]
    [InlineData("remove")]
    [InlineData("expire")]
    [InlineData("cleanup")]
    public async Task Semantic_LiveDocumentDoesNotPermitForeignFenceOverwrite(string operation)
    {
        await using var mux = await ConnectionMultiplexer.ConnectAsync(TestEnvironment.RequireSearch());
        await using var runtime = Runtime(mux, TestCache.NewApplicationId());
        var cache = runtime.GetSemanticCache(string.Empty);
        var db = mux.GetDatabase();
        await cache.SetAsync(Question, "v", cancellationToken: Token);
        var document = await FindDocumentAsync(runtime, mux);
        var fence = document.Replace(":s:{", ":sx:{");
        await db.StringSetAsync(fence, "foreign", TimeSpan.FromMinutes(1));
        switch (operation)
        {
            case "set":
                Assert.Equal(CacheWriteFailureReason.ForeignValue, (await cache.SetAsync(Question, "next", cancellationToken: Token)).FailureReason);
                break;
            case "remove":
                await cache.RemoveAsync(Question, Token);
                break;
            case "expire":
                Assert.False(await cache.SetTimeToLiveAsync(Question, TimeSpan.FromMinutes(2), Token));
                break;
            default:
                var version = await db.HashGetAsync(document, "ver");
                await LuaScripts.EvaluateAsync(db, LuaScripts.SemanticDeleteIfVersion, new RedisKey[] { document, fence }, new RedisValue[] { version, 60000 });
                break;
        }

        Assert.Equal("foreign", (string?)await db.StringGetAsync(fence));
        Assert.True(await db.KeyExistsAsync(document));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task Semantic_CannotCommitAfterEmbeddingExhaustsLoadWindow()
    {
        var time = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new RemediationPhase5Tests.HookedEmbeddingGenerator(8, () =>
        {
            time.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        }));
        services.AddIshanovaRedisCache(o =>
        {
            o.ConnectionString = TestEnvironment.RequireSearch();
            o.ApplicationId = TestCache.NewApplicationId();
        }).AddSemanticCache(o => o.Dimensions = 8);
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<ISemanticCache>();
        var loaded = await cache.GetOrCreateAsync(Question, _ => new ValueTask<string>("late"), cancellationToken: Token);
        Assert.Equal(CacheWriteFailureReason.Timeout, loaded.WriteResult?.FailureReason);
        Assert.False((await cache.GetAsync<string>(Question, cancellationToken: Token)).HasValue);
        await provider.GetRequiredService<IRedisCacheMaintenance>().PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task Semantic_ReleasedLeaseIsReacquiredByExactlyOneWaiter()
    {
        await using var mux = await ConnectionMultiplexer.ConnectAsync(TestEnvironment.RequireSearch());
        var id = TestCache.NewApplicationId();
        await using var first = Runtime(mux, id);
        await using var second = Runtime(mux, id);
        var a = first.GetSemanticCache(string.Empty);
        var b = second.GetSemanticCache(string.Empty);
        await a.SetAsync(Question, "seed", cancellationToken: Token);
        var lease = (await FindDocumentAsync(first, mux)).Replace(":s:{", ":sl:{");
        await a.RemoveAsync(Question, Token);
        var db = mux.GetDatabase();
        await db.StringSetAsync(lease, "failed-loader", TimeSpan.FromMinutes(1));
        var profile = new ProfilingSession();
        mux.RegisterProfiler(() => profile);
        var calls = 0;
        async ValueTask<string> Factory(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            Assert.True(await db.KeyExistsAsync(lease), "The replacement factory must own a lease.");
            return "answer";
        }

        var one = a.GetOrCreateAsync(Question, Factory, cancellationToken: Token).AsTask();
        var two = b.GetOrCreateAsync(Question, Factory, cancellationToken: Token).AsTask();
        var polls = 0;
        await FeatureTests.WaitUntilAsync(() =>
        {
            polls += profile.FinishProfiling().Count(c => c.Command == "EXISTS");
            return Task.FromResult(polls >= 2);
        });
        await db.KeyDeleteAsync(lease);
        var results = await Task.WhenAll(one, two);
        Assert.Equal(1, calls);
        Assert.All(results, result => Assert.Equal("answer", result.Value));
        await first.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    private static RedisCacheRuntime Runtime(ConnectionMultiplexer connection, string id) =>
        IshanovaRedisCache.Create(builder =>
        {
            builder.AddCache(o =>
            {
                o.ConnectionFactory = _ => connection;
                o.ApplicationId = id;
            }).AddSemanticCache(o => o.AllowSemanticSearch = false);
        });

    private static async Task<string> FindDocumentAsync(RedisCacheRuntime runtime, ConnectionMultiplexer connection)
    {
        var prefix = "isc:" + runtime.DefaultCache.Scope.ScopeSegment + ":*:s:*";
        await foreach (var key in connection.GetServer(connection.GetEndPoints()[0]).KeysAsync(pattern: prefix))
        {
            return key.ToString();
        }

        throw new InvalidOperationException("Expected a semantic document.");
    }
}
