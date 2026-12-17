using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Planned tests that had no implementation yet (ARCHITECTURE.md §16): U-14, U-15, S-05, S-07, I-22, I-28.</summary>
public sealed class RemainingPlannedTests
{
    private const int Dimensions = 8;

    /// <summary>A port nothing listens on: connections are refused at once.</summary>
    private const string Unreachable = "127.0.0.1:1,abortConnect=false,connectTimeout=500,connectRetry=0";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task U14_WriteFailure_IsReportedInTheResult_OrThrownWhenConfigured()
    {
        await using var reporting = IshanovaRedisCache.Create(builder => builder.AddCache(options => { options.ConnectionString = Unreachable; options.ApplicationId = "u14"; }));
        await using var throwing = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
        {
            options.ConnectionString = Unreachable;
            options.ApplicationId = "u14";
            options.ThrowOnWriteFailure = true;
        }));

        var reported = await reporting.GetCache(string.Empty).SetAsync("k", "v", cancellationToken: Token);
        var thrown = await Assert.ThrowsAsync<CacheWriteException>(async () => await throwing.GetCache(string.Empty).SetAsync("k", "v", cancellationToken: Token));

        Assert.False(reported.IsSuccess);
        Assert.NotEqual(CacheWriteFailureReason.None, reported.FailureReason);
        Assert.False(thrown.WriteResult.IsSuccess);
    }

    [Fact]
    public async Task U15_Metrics_CarryOnlyBoundedTags()
    {
        var allowedTagNames = new HashSet<string>(StringComparer.Ordinal) { "cache.name", "cache.sharing", "operation", "result", "trigger", "status", "reason", "match", "mode", "handling" };
        var tags = new ConcurrentBag<KeyValuePair<string, object?>>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == "Ishanova.Redis.RedisCache")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, measured, _) => Collect(measured, tags));
        listener.SetMeasurementEventCallback<double>((_, _, measured, _) => Collect(measured, tags));
        listener.Start();
        var marker = "u15marker" + Guid.NewGuid().ToString("N")[..8];
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        for (var i = 0; i < 200; i++)
        {
            var key = marker + "-key-" + i;
            var options = new CacheEntryOptions { Tags = new[] { marker + "-tag-" + i }, Group = marker + "-group-" + (i % 7) };
            await test.Cache.ForTenant(marker + "-tenant-" + (i % 5)).GetOrCreateAsync(key, _ => new ValueTask<string>("v"), options, Token);
            await test.Cache.GetAsync<string>(key, Token);
        }

        await test.Cache.InvalidateTagAsync(marker + "-tag-1", Token);
        listener.RecordObservableInstruments();
        var all = tags.ToArray();

        Assert.NotEmpty(all);
        Assert.All(all, tag => Assert.Contains(tag.Key, allowedTagNames));
        Assert.DoesNotContain(all, tag => (tag.Value as string)?.Contains(marker, StringComparison.Ordinal) == true);
        foreach (var name in allowedTagNames.Where(name => name != "cache.name"))
        {
            Assert.True(all.Where(tag => tag.Key == name).Select(tag => tag.Value).Distinct().Count() < 40, "Tag '" + name + "' has an unbounded set of values.");
        }

        await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    [Trait("Category", "RedisSearch")]
    public async Task S05_IdenticalResponses_AreStoredOncePerTenant_NeverSharedAcrossTenants()
    {
        var connection = TestEnvironment.RequireSearch();
        await using var runtime = SemanticRuntime(connection, new FixedEmbeddingGenerator(Dimensions));
        var semantic = runtime.GetSemanticCache(string.Empty);
        const string Answer = "The same long answer for several prompts.";

        await semantic.ForTenant("t1").SetAsync(new SemanticCacheRequest("first prompt", "m"), Answer, cancellationToken: Token);
        await semantic.ForTenant("t1").SetAsync(new SemanticCacheRequest("second prompt", "m"), Answer, cancellationToken: Token);
        await semantic.ForTenant("t2").SetAsync(new SemanticCacheRequest("first prompt", "m"), Answer, cancellationToken: Token);
        var contentKeys = await KeysAsync(connection, runtime, ":c:{*");
        var documents = await KeysAsync(connection, runtime, ":s:{*");

        Assert.Equal(3, documents.Count);
        Assert.Equal(2, contentKeys.Count);
        Assert.Equal("t2", (await semantic.ForTenant("t2").GetAsync<string>(new SemanticCacheRequest("first prompt", "m"), cancellationToken: Token)).HasValue ? "t2" : "missing");
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    [Trait("Category", "RedisSearch")]
    public async Task S07_MissingContent_ReadsAsMiss_AndTheDocumentIsDeletedLazily()
    {
        var connection = TestEnvironment.RequireSearch();
        await using var runtime = SemanticRuntime(connection, new FixedEmbeddingGenerator(Dimensions));
        var semantic = runtime.GetSemanticCache(string.Empty);
        var request = new SemanticCacheRequest("prompt", "m");
        await semantic.SetAsync(request, "answer", cancellationToken: Token);
        await using var inspector = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(connection);
        foreach (var contentKey in await KeysAsync(connection, runtime, ":c:{*"))
        {
            await inspector.GetDatabase().KeyDeleteAsync(contentKey);
        }

        var read = await semantic.GetAsync<string>(request, cancellationToken: Token);
        await FeatureTests.WaitUntilAsync(async () => (await KeysAsync(connection, runtime, ":s:{*")).Count == 0);

        Assert.False(read.HasValue);
        Assert.Equal(CacheFailureReason.None, read.Failure);
        Assert.False(await semantic.ExistsAsync(request, Token));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task I22_ServerWithoutTheSearchModule_SimilaritySearchIsUnsupported_ExactOnlyWorks()
    {
        var connection = TestEnvironment.RequireSecondRedis();
        if (await HasSearchModuleAsync(connection))
        {
            Assert.Skip("The second server has the search module; I-22 needs one without it.");
        }

        await using var withSearch = SemanticRuntime(connection, new FixedEmbeddingGenerator(Dimensions));
        await using var exactOnly = IshanovaRedisCache.Create(builder =>
            builder.AddCache(options => { options.ConnectionString = connection; options.ApplicationId = TestCache.NewApplicationId(); })
                .AddSemanticCache(options => options.AllowSemanticSearch = false));

        // The capability check runs in the background after the connection is made.
        CacheHealthReport? unsupported = null;
        await FeatureTests.WaitUntilAsync(async () => (unsupported = await withSearch.GetMaintenance(string.Empty).CheckHealthAsync(Token)).Status == CacheHealthStatus.Unhealthy);
        var healthy = await exactOnly.GetMaintenance(string.Empty).CheckHealthAsync(Token);
        var stored = await exactOnly.GetSemanticCache(string.Empty).SetAsync(new SemanticCacheRequest("q", "m"), "a", cancellationToken: Token);
        var read = await exactOnly.GetSemanticCache(string.Empty).GetAsync<string>(new SemanticCacheRequest("q", "m"), cancellationToken: Token);

        Assert.Equal(CacheHealthStatus.Unhealthy, unsupported!.Status);
        Assert.Equal(CacheFailureReason.ServerUnsupported, unsupported.Failure);
        Assert.Contains("search module", unsupported.Description, StringComparison.Ordinal);
        Assert.Equal(CacheHealthStatus.Healthy, healthy.Status);
        Assert.True(stored.IsSuccess);
        Assert.Equal("a", read.Value);
        await exactOnly.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task I28_SourceCaps_HealthyCapWhenConfigured_DegradedCapWhileTheCircuitIsOpen()
    {
        await using var healthy = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.SourceConcurrency.MaxConcurrentFactoryCalls = 1;
            options.SourceConcurrency.QueueTimeout = TimeSpan.FromMilliseconds(200);
        });
        await using var degraded = IshanovaRedisCache.Create(builder => builder.AddCache(options =>
        {
            options.ConnectionString = Unreachable;
            options.ApplicationId = "i28";
            options.CircuitBreaker.ConsecutiveFailureThreshold = 1;
            options.CircuitBreaker.BreakDuration = TimeSpan.FromMinutes(1);
            options.SourceConcurrency.MaxConcurrentFactoryCallsWhileDegraded = 1;
            options.SourceConcurrency.QueueTimeout = TimeSpan.FromMilliseconds(200);
        }));

        var healthyResult = await RunTwoLoadsAsync(healthy.Cache);
        var degradedCache = degraded.GetCache(string.Empty);
        // The first call waits for the connection attempt (up to the 5 s operation timeout); the circuit then opens.
        await degradedCache.GetAsync<string>("trip", Token);
        await FeatureTests.WaitUntilAsync(async () => (await degradedCache.GetAsync<string>("trip", Token)).Failure == CacheFailureReason.CircuitOpen);
        var degradedResult = await RunTwoLoadsAsync(degradedCache);

        Assert.IsType<CacheSourceOverloadedException>(healthyResult.Second);
        Assert.Equal("first", healthyResult.First);
        Assert.IsType<CacheSourceOverloadedException>(degradedResult.Second);
        Assert.Equal("first", degradedResult.First);
        await healthy.Maintenance.PurgeScopeAsync(cancellationToken: Token);
    }

    /// <summary>Starts a load that holds the only source slot, then a second load of another key.</summary>
    private static async Task<(string? First, Exception? Second)> RunTwoLoadsAsync(IRedisCache cache)
    {
        var holding = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = cache.GetOrCreateAsync("first-" + Guid.NewGuid().ToString("N"), async _ =>
        {
            holding.SetResult(true);
            await release.Task;
            return "first";
        }, cancellationToken: Token).AsTask();
        await holding.Task;
        var second = await Record.ExceptionAsync(async () =>
            await cache.GetOrCreateAsync("second-" + Guid.NewGuid().ToString("N"), _ => new ValueTask<string>("second"), cancellationToken: Token));
        release.SetResult(true);
        return ((await first).Value, second);
    }

    private static void Collect(ReadOnlySpan<KeyValuePair<string, object?>> measured, ConcurrentBag<KeyValuePair<string, object?>> tags)
    {
        foreach (var tag in measured)
        {
            tags.Add(tag);
        }
    }

    private static RedisCacheRuntime SemanticRuntime(string connection, FixedEmbeddingGenerator embeddings) =>
        IshanovaRedisCache.Create(builder =>
        {
            builder.UseEmbeddingGenerator(embeddings);
            builder.AddCache(options => { options.ConnectionString = connection; options.ApplicationId = TestCache.NewApplicationId(); })
                .AddSemanticCache(options => options.Dimensions = Dimensions);
        });

    private static async Task<List<string>> KeysAsync(string connection, RedisCacheRuntime runtime, string suffixPattern)
    {
        await using var inspector = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(connection);
        var server = inspector.GetServer(inspector.GetEndPoints()[0]);
        var keys = new List<string>();
        await foreach (var key in server.KeysAsync(pattern: "isc:" + runtime.GetCache(string.Empty).Scope.ScopeSegment + ":v*" + suffixPattern, pageSize: 1000))
        {
            keys.Add(key!);
        }

        return keys;
    }

    private static async Task<bool> HasSearchModuleAsync(string connection)
    {
        await using var inspector = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(connection);
        try
        {
            await inspector.GetDatabase().ExecuteAsync("FT._LIST");
            return true;
        }
        catch (StackExchange.Redis.RedisServerException)
        {
            return false;
        }
    }
}

/// <summary>
/// F-05: a randomized workload under <c>maxmemory</c> with <c>allkeys-lru</c>, so Redis evicts entries, tag versions and
/// epochs at random. Checker: no read returns a value whose write completed before an invalidation of its tag that
/// completed before the read started.
/// </summary>
[Collection(SecondServerGroup.Name)]
public sealed class EvictionCheckerTests
{
    private const int Keys = 200;
    private const int TagCount = 10;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task F05_RandomizedEvictionWorkload_NeverReturnsInvalidatedData()
    {
        var connection = TestEnvironment.RequireSecondRedis();
        await using var admin = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(connection + ",allowAdmin=true");
        var server = admin.GetServer(admin.GetEndPoints()[0]);
        await using var test = await TestCache.CreateAsync(connection);
        var policy = (await server.ConfigGetAsync("maxmemory-policy"))[0].Value;
        var used = long.Parse((await server.InfoAsync("memory")).SelectMany(s => s).First(p => p.Key == "used_memory").Value, System.Globalization.CultureInfo.InvariantCulture);
        var evictedBefore = await EvictedKeysAsync(server);
        var writeCompleted = new ConcurrentDictionary<long, long>();
        var invalidations = new ConcurrentBag<(int Tag, long Start, long End)>();
        var reads = new ConcurrentBag<(int Tag, long WriteId, long ReadStart)>();
        var nextWriteId = 0L;

        try
        {
            await server.ConfigSetAsync("maxmemory-policy", "allkeys-lru");
            await server.ConfigSetAsync("maxmemory", (used + (3 * 1024 * 1024)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
            {
                var random = new Random(1000 + worker);
                var filler = new byte[16 * 1024];
                for (var op = 0; op < 1500; op++)
                {
                    var key = random.Next(Keys);
                    var tag = key % TagCount;
                    var roll = random.Next(100);
                    if (roll < 45)
                    {
                        var readStart = Stopwatch.GetTimestamp();
                        var read = await test.Cache.GetAsync<long>("k" + key, Token);
                        if (read.Status == CacheResultStatus.Hit)
                        {
                            reads.Add((tag, read.Value, readStart));
                        }
                    }
                    else if (roll < 75)
                    {
                        var id = Interlocked.Increment(ref nextWriteId);
                        var write = await test.Cache.SetAsync("k" + key, id, new CacheEntryOptions { Tags = new[] { "t" + tag } }, Token);
                        if (write.IsSuccess)
                        {
                            writeCompleted[id] = Stopwatch.GetTimestamp();
                        }
                    }
                    else if (roll < 85)
                    {
                        var start = Stopwatch.GetTimestamp();
                        await test.Cache.InvalidateTagAsync("t" + tag, Token);
                        invalidations.Add((tag, start, Stopwatch.GetTimestamp()));
                    }
                    else
                    {
                        random.NextBytes(filler);
                        await test.Cache.SetAsync("fill" + worker + "-" + op, filler, cancellationToken: Token);
                    }
                }
            }, Token)).ToArray();
            await Task.WhenAll(workers);
        }
        finally
        {
            await server.ConfigSetAsync("maxmemory", "0");
            await server.ConfigSetAsync("maxmemory-policy", policy);
        }

        var evicted = await EvictedKeysAsync(server) - evictedBefore;
        var byTag = invalidations.GroupBy(i => i.Tag).ToDictionary(g => g.Key, g => g.ToArray());
        var violations = reads.Count(read =>
            writeCompleted.TryGetValue(read.WriteId, out var writeEnd)
            && byTag.TryGetValue(read.Tag, out var tagInvalidations)
            && tagInvalidations.Any(invalidation => writeEnd < invalidation.Start && invalidation.End < read.ReadStart));
        TestContext.Current.SendDiagnosticMessage("F-05: {0} reads checked, {1} invalidations, {2} keys evicted, {3} violations.", reads.Count, invalidations.Count, evicted, violations);

        Assert.True(evicted > 0, "Redis evicted nothing; the workload did not create memory pressure.");
        Assert.True(reads.Count > 100, "Too few hits to check: " + reads.Count);
        Assert.Equal(0, violations);
        await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);
    }

    private static async Task<long> EvictedKeysAsync(StackExchange.Redis.IServer server) =>
        long.Parse((await server.InfoAsync("stats")).SelectMany(s => s).First(p => p.Key == "evicted_keys").Value, System.Globalization.CultureInfo.InvariantCulture);
}
