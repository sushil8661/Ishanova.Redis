using System.Globalization;
using System.IO;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Initial load (InitializeAsync): batching, duplicates, coordination, markers, isolation, failures.</summary>
public sealed class InitializationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IEnumerable<Product> Products(int count, int start = 0) =>
        Enumerable.Range(start, count).Select(i => new Product(i, "p" + i, "cat" + (i % 5)));

    [Fact]
    public async Task N01_Load10000Records_InBatches_EveryRecordIsReadable()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Bulk = new BulkOptions { MaxBatchSize = 500, MaxConcurrency = 4 });
        var reports = new List<CacheInitializationProgress>();
        var progress = new SynchronousProgress<CacheInitializationProgress>(p => { lock (reports) { reports.Add(p); } });

        var result = await test.Cache.InitializeAsync(
            CacheInitializationSource.FromItems(Products(10_000), p => "product:" + p.Id),
            new CacheInitializationOptions { Name = "products" },
            progress,
            Token);

        Assert.Equal(CacheInitializationStatus.Completed, result.Status);
        Assert.True(result.Succeeded);
        Assert.Equal(10_000, result.Progress.RecordsRead);
        Assert.Equal(10_000, result.Progress.RecordsWritten);
        Assert.Equal(0, result.Progress.RecordsFailed);
        Assert.True(reports.Count >= 20, "Expected a progress report per batch, got " + reports.Count);
        var sample = await test.Cache.GetManyAsync<Product>(new[] { "product:0", "product:5000", "product:9999" }, Token);
        Assert.All(sample.Values, r => Assert.True(r.HasValue));
        Assert.Equal("p9999", sample["product:9999"].Value!.Name);
    }

    [Fact]
    public async Task N02_CompletedInitialization_IsSkipped_UntilForcedOrInvalidated()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var calls = 0;
        CacheInitializationSource<Product> Source() => CacheInitializationSource.FromLoader<Product>(_ =>
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<IEnumerable<CacheInitializationRecord<Product>>>(Products(10).Select(p => new CacheInitializationRecord<Product>("p:" + p.Id, p)));
        });
        var options = new CacheInitializationOptions { Name = "warm" };

        var first = await test.Cache.InitializeAsync(Source(), options, cancellationToken: Token);
        var second = await test.Cache.InitializeAsync(Source(), options, cancellationToken: Token);
        var forced = await test.Cache.InitializeAsync(Source(), options with { Force = true }, cancellationToken: Token);
        await test.Cache.InvalidateAllAsync(Token);
        var afterInvalidation = await test.Cache.InitializeAsync(Source(), options, cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Completed, first.Status);
        Assert.Equal(CacheInitializationStatus.Skipped, second.Status);
        Assert.True(second.Succeeded);
        Assert.Equal(CacheInitializationStatus.Completed, forced.Status);
        Assert.Equal(CacheInitializationStatus.Completed, afterInvalidation.Status);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task N03_MarkerFollowsTheLoadsTagsAndGroup()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var options = new CacheInitializationOptions { Name = "tagged", EntryOptions = new CacheEntryOptions { Tags = new[] { "catalog" } } };
        var source = CacheInitializationSource.FromDictionary(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });

        await test.Cache.InitializeAsync(source, options, cancellationToken: Token);
        var skipped = await test.Cache.InitializeAsync(source, options, cancellationToken: Token);
        await test.Cache.InvalidateTagAsync("catalog", Token);
        var reloaded = await test.Cache.InitializeAsync(source, options, cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Skipped, skipped.Status);
        Assert.Equal(CacheInitializationStatus.Completed, reloaded.Status);
        Assert.Equal(1, (await test.Cache.GetAsync<int>("a", Token)).Value);
    }

    [Fact]
    public async Task N04_DuplicateKeys_Overwrite_LastRecordWins()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Bulk = new BulkOptions { MaxBatchSize = 2, MaxConcurrency = 4 });
        var records = new[] { Record("k", 1), Record("x", 0), Record("y", 0), Record("k", 2), Record("z", 0), Record("k", 3) };

        var result = await test.Cache.InitializeAsync(CacheInitializationSource.FromRecords(records), new CacheInitializationOptions { Name = "dups" }, cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Completed, result.Status);
        Assert.Equal(2, result.Progress.DuplicateKeys);
        Assert.Equal(3, (await test.Cache.GetAsync<int>("k", Token)).Value);
    }

    [Fact]
    public async Task N05_DuplicateKeys_Skip_KeepsFirstRecordAndExistingValues()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("existing", 100, cancellationToken: Token);
        var records = new[] { Record("k", 1), Record("k", 2), Record("existing", 5), Record("new", 7) };

        var result = await test.Cache.InitializeAsync(
            CacheInitializationSource.FromRecords(records),
            new CacheInitializationOptions { Name = "skip", DuplicateKeys = CacheDuplicateKeyHandling.Skip },
            cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Completed, result.Status);
        Assert.Equal(2, result.Progress.DuplicateKeys);
        Assert.Equal(2, result.Progress.RecordsWritten);
        Assert.Equal(1, (await test.Cache.GetAsync<int>("k", Token)).Value);
        Assert.Equal(100, (await test.Cache.GetAsync<int>("existing", Token)).Value);
        Assert.Equal(7, (await test.Cache.GetAsync<int>("new", Token)).Value);
    }

    [Fact]
    public async Task N06_DuplicateKeys_Fail_StopsTheLoad()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        var result = await test.Cache.InitializeAsync(
            CacheInitializationSource.FromRecords(new[] { Record("a", 1), Record("a", 2) }),
            new CacheInitializationOptions { Name = "fail", DuplicateKeys = CacheDuplicateKeyHandling.Fail },
            cancellationToken: Token);
        var again = await test.Cache.InitializeAsync(
            CacheInitializationSource.FromRecords(new[] { Record("a", 1) }),
            new CacheInitializationOptions { Name = "fail" },
            cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Failed, result.Status);
        Assert.IsType<InvalidOperationException>(result.Exception);
        Assert.Equal(CacheInitializationStatus.Completed, again.Status);
    }

    [Fact]
    public async Task N07_ConcurrentInstances_LoadOnce_OthersSkip()
    {
        var id = TestCache.NewApplicationId();
        var instances = new List<TestCache>();
        for (var i = 0; i < 4; i++)
        {
            instances.Add(await TestCache.CreateAsync(TestEnvironment.RequireRedis(), applicationId: id));
        }

        try
        {
            var sourceCalls = 0;
            CacheInitializationSource<Product> Source() => CacheInitializationSource.FromLoader<Product>(async ct =>
            {
                Interlocked.Increment(ref sourceCalls);
                await Task.Delay(500, ct);
                return Products(2_000).Select(p => new CacheInitializationRecord<Product>("p:" + p.Id, p));
            });

            var results = await Task.WhenAll(instances.Select(instance =>
                instance.Cache.InitializeAsync(Source(), new CacheInitializationOptions { Name = "shared" }, cancellationToken: Token).AsTask()));

            Assert.Equal(1, sourceCalls);
            Assert.Single(results, r => r.Status == CacheInitializationStatus.Completed);
            Assert.Equal(3, results.Count(r => r.Status == CacheInitializationStatus.Skipped));
            Assert.Equal(2_000, results.Sum(r => r.Progress.RecordsWritten));
        }
        finally
        {
            foreach (var instance in instances)
            {
                await instance.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task N08_PerRecordGroups_ArePreserved_AndNotOneGroupForEverything()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        await test.Cache.InitializeAsync(
            CacheInitializationSource.FromItems(Products(100), p => "p:" + p.Id, p => new CacheEntryOptions { Group = p.Category }),
            new CacheInitializationOptions { Name = "grouped" },
            cancellationToken: Token);
        var cat0 = await test.Cache.GetGroupMembersAsync("cat0", cancellationToken: Token);
        await test.Cache.InvalidateGroupAsync("cat1", Token);

        Assert.Equal(20, cat0.Count);
        Assert.True(cat0.IsComplete);
        Assert.All(cat0.Keys, key => Assert.True(int.Parse(key[2..], CultureInfo.InvariantCulture) % 5 == 0));
        Assert.False((await test.Cache.GetAsync<Product>("p:1", Token)).HasValue);
        Assert.True((await test.Cache.GetAsync<Product>("p:2", Token)).HasValue);
    }

    [Fact]
    public async Task N09_Tenants_InitializeIndependently()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var a = test.Cache.ForTenant("tenant-a");
        var b = test.Cache.ForTenant("tenant-b");

        var loadA = await a.InitializeAsync(CacheInitializationSource.FromDictionary(new Dictionary<string, string> { ["k"] = "A" }), cancellationToken: Token);
        var loadB = await b.InitializeAsync(CacheInitializationSource.FromDictionary(new Dictionary<string, string> { ["k"] = "B" }), cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Completed, loadA.Status);
        Assert.Equal(CacheInitializationStatus.Completed, loadB.Status);
        Assert.Equal("A", (await a.GetAsync<string>("k", Token)).Value);
        Assert.Equal("B", (await b.GetAsync<string>("k", Token)).Value);
        Assert.False((await test.Cache.GetAsync<string>("k", Token)).HasValue);
    }

    [Fact]
    public async Task N10_Cancellation_StopsTheLoad_AndKeepsWhatWasWritten()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.Bulk = new BulkOptions { MaxBatchSize = 100, MaxConcurrency = 1 });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        async IAsyncEnumerable<Product> Slow([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var product in Products(100_000))
            {
                if (product.Id == 1_000)
                {
                    cancellation.Cancel();
                }

                ct.ThrowIfCancellationRequested();
                yield return product;
                await Task.CompletedTask;
            }
        }

        var result = await test.Cache.InitializeAsync(
            CacheInitializationSource.FromAsyncEnumerable(Slow(Token), p => "p:" + p.Id),
            new CacheInitializationOptions { Name = "cancel" },
            cancellationToken: cancellation.Token);

        Assert.Equal(CacheInitializationStatus.Cancelled, result.Status);
        Assert.InRange(result.Progress.RecordsWritten, 900, 1_000);
        Assert.True((await test.Cache.GetAsync<Product>("p:0", Token)).HasValue);
        var retry = await test.Cache.InitializeAsync(CacheInitializationSource.FromItems(Products(10), p => "p:" + p.Id), new CacheInitializationOptions { Name = "cancel" }, cancellationToken: Token);
        Assert.Equal(CacheInitializationStatus.Completed, retry.Status);
    }

    [Fact]
    public async Task N11_RecordFailures_AreReported_AndTheLoadIsNotMarked()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.MaxPayloadBytes = 1_024);
        var records = new[] { Record("ok", "small"), Record("big", new string('x', 10_000)), Record(string.Empty, "no key") };

        var result = await test.Cache.InitializeAsync(CacheInitializationSource.FromRecords(records), new CacheInitializationOptions { Name = "errors" }, cancellationToken: Token);
        var again = await test.Cache.InitializeAsync(CacheInitializationSource.FromRecords(records.Take(1)), new CacheInitializationOptions { Name = "errors" }, cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.CompletedWithErrors, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Progress.RecordsFailed);
        Assert.Equal(1, result.Progress.RecordsWritten);
        Assert.Contains(result.Failures, f => f.Key == "big");
        Assert.Contains(result.Failures, f => f.Key is null);
        Assert.Equal(CacheInitializationStatus.Completed, again.Status);
    }

    [Fact]
    public async Task N12_SourceException_FailsTheLoad_WithTheException()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        IEnumerable<Product> Broken()
        {
            yield return new Product(1, "a", "c");
            throw new InvalidDataException("source broke");
        }

        var result = await test.Cache.InitializeAsync(CacheInitializationSource.FromItems(Broken(), p => "p:" + p.Id), new CacheInitializationOptions { Name = "broken" }, cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Failed, result.Status);
        Assert.IsType<InvalidDataException>(result.Exception);
    }

    [Fact]
    public async Task N13_InitializedEntries_UseTheConfiguredExpiration_WithJitter()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), o => o.JitterRatio = 0.2);

        await test.Cache.InitializeAsync(
            CacheInitializationSource.FromItems(Products(200), p => "p:" + p.Id),
            new CacheInitializationOptions { Name = "ttl", EntryOptions = new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(10) } },
            cancellationToken: Token);
        var ttls = new List<double>();
        for (var i = 0; i < 200; i += 10)
        {
            ttls.Add((await test.Cache.GetTimeToLiveAsync("p:" + i, Token))!.Value.TotalSeconds);
        }

        Assert.All(ttls, ttl => Assert.InRange(ttl, 0.8 * 600 - 5, 600));
        Assert.True(ttls.Distinct().Count() > 5, "TTLs were not jittered: " + string.Join(", ", ttls));
    }

    [Fact]
    public async Task N14_InitializationEvents_AreRaised()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var seen = new List<CacheEvent>();
        using var subscription = test.Cache.Events.Subscribe(CacheEventTypes.Initializing | CacheEventTypes.Initialized | CacheEventTypes.InitializationFailed, e => { lock (seen) { seen.Add(e); } });

        await test.Cache.InitializeAsync(CacheInitializationSource.FromItems(Products(5), p => "p:" + p.Id), new CacheInitializationOptions { Name = "events" }, cancellationToken: Token);
        await test.Cache.InitializeAsync(CacheInitializationSource.FromItems(Products(5), p => "p:" + p.Id), new CacheInitializationOptions { Name = "events" }, cancellationToken: Token);
        await FeatureTests.WaitUntilAsync(() => Task.FromResult(seen.Count >= 3));

        Assert.Equal(CacheEventTypes.Initializing, seen[0].Type);
        Assert.Equal(CacheEventTypes.Initialized, seen[1].Type);
        Assert.Equal(5, seen[1].Initialization!.RecordsWritten);
        Assert.Equal(CacheEventTypes.Initialized, seen[2].Type);
        Assert.Equal("skipped", seen[2].Status);
    }

    private static CacheInitializationRecord<T> Record<T>(string key, T value) => new(key, value);

    public sealed record Product(int Id, string Name, string Category);

    /// <summary>Reports on the calling thread, unlike <see cref="Progress{T}"/>, so the test sees every report.</summary>
    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
