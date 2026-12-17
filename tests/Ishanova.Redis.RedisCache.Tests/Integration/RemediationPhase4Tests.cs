using System.Runtime.CompilerServices;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Regression tests for remediation phase 4 (initialization and purge): P2-04, P2-02, P2-03, P2-08, P2-17, P3-03.</summary>
public sealed class RemediationPhase4Tests
{
    private const int Dimensions = 8;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SemanticCacheRequest Q(string text) => new(text, "model-a");

    private static CacheInitializationSource<string> One(string key) =>
        CacheInitializationSource.FromDictionary(new[] { new KeyValuePair<string, string>(key, "v") });

    [Fact]
    [Trait("Category", "RedisSearch")]
    public async Task R401_RegularAndSemanticInitializations_WithCollidingNames_AreIndependent()
    {
        await using var runtime = SemanticRuntime(out var semantic);
        var regular = runtime.DefaultCache;
        var answers = new[] { new SemanticInitializationRecord<string>(Q("question"), "answer") };

        var regularFirst = await regular.InitializeAsync(One("k1"), new CacheInitializationOptions { Name = "semantic:faq" }, cancellationToken: Token);
        var semanticSecond = await semantic.InitializeAsync(answers, new SemanticInitializationOptions { Name = "faq" }, cancellationToken: Token);
        var semanticFirst = await semantic.InitializeAsync(answers, new SemanticInitializationOptions { Name = "docs" }, cancellationToken: Token);
        var regularSecond = await regular.InitializeAsync(One("k2"), new CacheInitializationOptions { Name = "semantic:docs" }, cancellationToken: Token);
        var semanticRepeat = await semantic.InitializeAsync(answers, new SemanticInitializationOptions { Name = "faq" }, cancellationToken: Token);
        var regularRepeat = await regular.InitializeAsync(One("k1"), new CacheInitializationOptions { Name = "semantic:faq" }, cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Completed, regularFirst.Status);
        Assert.Equal(CacheInitializationStatus.Completed, semanticSecond.Status);
        Assert.Equal(CacheInitializationStatus.Completed, semanticFirst.Status);
        Assert.Equal(CacheInitializationStatus.Completed, regularSecond.Status);
        Assert.Equal(CacheInitializationStatus.Skipped, semanticRepeat.Status);
        Assert.Equal(CacheInitializationStatus.Skipped, regularRepeat.Status);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task R402_InitializationThatLosesItsLease_StopsDispatching_AndPublishesNoMarker()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.Bulk = new BulkOptions { MaxBatchSize = 1, MaxConcurrency = 1 };
            options.Initialization.LeaseDuration = TimeSpan.FromSeconds(1);
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = test.Cache.InitializeAsync(Gated(gate.Task), new CacheInitializationOptions { Name = "lease" }, cancellationToken: Token).AsTask();

        await FeatureTests.WaitUntilAsync(async () => (await test.Cache.GetAsync<string>("a", Token)).HasValue);
        var leaseKey = (await test.ScopeKeysAsync()).Single(key => key.Contains(":l:{i:"));
        await test.Database.StringSetAsync(leaseKey, "successor", TimeSpan.FromSeconds(30));
        await Task.Delay(1_000, Token);
        gate.SetResult(true);
        var result = await loading;

        Assert.Equal(CacheInitializationStatus.Failed, result.Status);
        Assert.False((await test.Cache.GetAsync<string>("b", Token)).HasValue);
        Assert.False((await test.Cache.GetAsync<string>("c", Token)).HasValue);
        Assert.DoesNotContain(await test.ScopeKeysAsync(), key => key.Contains(":e:{i:"));
        Assert.Equal("successor", (string?)await test.Database.StringGetAsync(leaseKey));
    }

    [Fact]
    public async Task R403_InvalidationBetweenBatches_LeavesNoCurrentMarker_AndTheNextCallReloads()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.Bulk = new BulkOptions { MaxBatchSize = 1, MaxConcurrency = 1 });
        var options = new CacheInitializationOptions { Name = "tagged", EntryOptions = new CacheEntryOptions { Tags = new[] { "t" } } };
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = test.Cache.InitializeAsync(Gated(gate.Task), options, cancellationToken: Token).AsTask();

        await FeatureTests.WaitUntilAsync(async () => (await test.Cache.GetAsync<string>("a", Token)).HasValue);
        await test.Cache.InvalidateTagAsync("t", Token);
        gate.SetResult(true);
        var first = await loading;
        var aAfterInvalidation = await test.Cache.GetAsync<string>("a", Token);
        var second = await test.Cache.InitializeAsync(Gated(Task.FromResult(true)), options, cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Completed, first.Status);
        Assert.False(aAfterInvalidation.HasValue);
        Assert.Equal(CacheInitializationStatus.Completed, second.Status);
        Assert.True((await test.Cache.GetAsync<string>("a", Token)).HasValue);
    }

    [Fact]
    [Trait("Category", "RedisSearch")]
    public async Task R404_CancellingASynchronousSemanticSource_StopsBeforeTheNextRecord()
    {
        await using var runtime = SemanticRuntime(out var semantic, cache => cache.Bulk = new BulkOptions { MaxBatchSize = 1, MaxConcurrency = 1 });
        using var cancellation = new CancellationTokenSource();

        // A plain IEnumerable never sees the token: it cancels after handing out its first record.
        IEnumerable<SemanticInitializationRecord<string>> Records()
        {
            yield return new SemanticInitializationRecord<string>(Q("first"), "1");
            cancellation.Cancel();
            yield return new SemanticInitializationRecord<string>(Q("second"), "2");
            yield return new SemanticInitializationRecord<string>(Q("third"), "3");
        }

        var result = await semantic.InitializeAsync(Records(), new SemanticInitializationOptions { Name = "cancel" }, cancellationToken: cancellation.Token);

        Assert.Equal(CacheInitializationStatus.Cancelled, result.Status);
        Assert.Equal(1, result.Progress.RecordsRead);
        Assert.False((await semantic.GetAsync<string>(Q("second"), cancellationToken: Token)).HasValue);
        Assert.False((await semantic.GetAsync<string>(Q("third"), cancellationToken: Token)).HasValue);
        var again = await semantic.InitializeAsync(new[] { new SemanticInitializationRecord<string>(Q("x"), "x") }, new SemanticInitializationOptions { Name = "cancel" }, cancellationToken: Token);
        Assert.Equal(CacheInitializationStatus.Completed, again.Status);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    [Trait("Category", "RedisSearch")]
    public async Task R405_CancelledSemanticRead_ReturnsToTheCallerAtOnce()
    {
        await using var runtime = SemanticRuntime(out var semantic);
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await semantic.GetAsync<string>(Q("q"), cancellationToken: cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await semantic.SearchAsync<string>(Q("q"), cancellationToken: cancelled));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task R406_TenantPurge_RemovesEveryKeyTypeOfTheTenant_AndNothingOfAnother()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.Reclaim = new ReclaimOptions { Enabled = true, PollInterval = TimeSpan.FromMinutes(10) });
        foreach (var tenant in new[] { "ta", "tb" })
        {
            var cache = test.Cache.ForTenant(tenant);
            await cache.SetAsync("readable", "v", new CacheEntryOptions { Tags = new[] { "tag" } }, Token);
            await cache.SetAsync("hashed{" + new string('x', 300) + "}", "v", new CacheEntryOptions { Tags = new[] { "tag" } }, Token);
            await cache.SetAsync("grouped", "v", new CacheEntryOptions { Group = "grp", Tags = new[] { "tag" } }, Token);
            Assert.Equal(CacheInitializationStatus.Completed, (await cache.InitializeAsync(One("loaded"), new CacheInitializationOptions { Name = "init" }, cancellationToken: Token)).Status);
        }

        await FeatureTests.WaitUntilAsync(async () => OwnedBy("ta", await test.ScopeKeysAsync()).Any(key => key.Contains(":m:{g")));
        var tenantB = OwnedBy("tb", await test.ScopeKeysAsync());
        var tenantA = OwnedBy("ta", await test.ScopeKeysAsync());
        Assert.Contains(tenantA, key => key.Contains(":e:{i:"));
        Assert.Contains(tenantA, key => key.Contains(":m:{g"));

        var purge = await test.Maintenance.PurgeScopeAsync("ta", Token);
        var after = await test.ScopeKeysAsync();

        Assert.True(purge.Completed);
        Assert.Empty(OwnedBy("ta", after));
        Assert.Equal(tenantB.OrderBy(k => k, StringComparer.Ordinal), OwnedBy("tb", after).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("v", (await test.Cache.ForTenant("tb").GetAsync<string>("grouped", Token)).Value);
    }

    [Fact]
    public async Task R407_PurgeCancelledWhileThrottled_ReturnsAnIncompleteResult_WithItsProgress()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options =>
        {
            options.Maintenance.PurgeScanCount = 5;
            options.Maintenance.PurgeMaxKeysPerSecond = 5;
        });
        await test.Cache.SetManyAsync(Enumerable.Range(0, 40).Select(i => new KeyValuePair<string, int>("k" + i, i)).ToList(), cancellationToken: Token);
        var before = (await test.ScopeKeysAsync()).Count(key => key.Contains(":e:{"));
        using var cancellation = new CancellationTokenSource();

        // The purge scans the whole shared keyspace, so the moment it reaches this scope varies: cancel once it has
        // deleted something. At 5 keys per second it is then throttled long before it could finish.
        var purging = test.Maintenance.PurgeScopeAsync(cancellationToken: cancellation.Token).AsTask();
        await FeatureTests.WaitUntilAsync(async () => (await test.ScopeKeysAsync()).Count(key => key.Contains(":e:{")) < before, timeoutMs: 60_000);
        cancellation.Cancel();
        var result = await purging;
        var remaining = (await test.ScopeKeysAsync()).Count(key => key.Contains(":e:{"));

        Assert.False(result.Completed);
        Assert.True(result.KeysDeleted > 0, "The first batches must have been deleted.");
        Assert.True(remaining > 0, "The purge must have stopped before the end.");
        Assert.True(result.KeysDeleted >= before - remaining, "Every deleted key must be counted.");
        await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);
    }

    /// <summary>Keys of the purgeable kinds whose identifier belongs to <paramref name="tenant"/>.</summary>
    private static List<string> OwnedBy(string tenant, IEnumerable<string> keys)
    {
        var prefixes = CacheKeyBuilder.TenantIdentifierPrefixes(tenant);
        return keys.Where(key =>
        {
            var open = key.IndexOf('{');
            var purgeable = key.Contains(":e:{") || key.Contains(":l:{") || key.Contains(":m:{");
            return purgeable && open >= 0 && prefixes.Any(prefix => string.CompareOrdinal(key, open + 1, prefix, 0, prefix.Length) == 0);
        }).ToList();
    }

    /// <summary>Records a, b and c; b and c only once <paramref name="gate"/> completes.</summary>
    private static CacheInitializationSource<string> Gated(Task gate) =>
        CacheInitializationSource.FromLoader<string>(cancellationToken => GatedRecords(gate, cancellationToken));

    private static async IAsyncEnumerable<CacheInitializationRecord<string>> GatedRecords(Task gate, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new CacheInitializationRecord<string>("a", "a");
        await gate.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield return new CacheInitializationRecord<string>("b", "b");
        yield return new CacheInitializationRecord<string>("c", "c");
    }

    private static RedisCacheRuntime SemanticRuntime(out ISemanticCache semantic, Action<RedisCacheOptions>? configure = null)
    {
        var connection = TestEnvironment.RequireSearch();
        var id = TestCache.NewApplicationId();
        var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.UseEmbeddingGenerator(new FixedEmbeddingGenerator(Dimensions));
            builder.AddCache(options =>
            {
                options.ConnectionString = connection;
                options.ApplicationId = id;
                configure?.Invoke(options);
            }).AddSemanticCache(options => options.Dimensions = Dimensions);
        });
        semantic = runtime.GetSemanticCache(string.Empty);
        return runtime;
    }
}
