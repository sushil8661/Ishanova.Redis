using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// Semantic cache additions: groups (limitation 8), negative caching, soft invalidation, batches, TTL, Exists, and the
/// reload-after-invalidation defect.
/// </summary>
[Trait("Category", "RedisSearch")]
public sealed class SemanticCompletionTests
{
    private const int Dimensions = 8;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SemanticCacheRequest Q(string text) => new(text, "model-a");

    private static ValueTask<string> Answer(string text) => new(text);

    [Fact]
    public async Task S20_GroupInvalidation_RemovesOnlyTheGroupsAnswers_ExactAndSimilar()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions, new Dictionary<string, float[]>
        {
            ["refund policy"] = FixedEmbeddingGenerator.Axis(Dimensions, 0),
            ["what is the refund policy"] = FixedEmbeddingGenerator.Axis(Dimensions, 0, tilt: 0.05f),
            ["shipping times"] = FixedEmbeddingGenerator.Axis(Dimensions, 2),
        });
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var policies = new SemanticCacheEntryOptions { Group = "policies", AllowSemanticMatch = true, MinSimilarity = 0.95 };
        var logistics = new SemanticCacheEntryOptions { Group = "logistics", AllowSemanticMatch = true, MinSimilarity = 0.95 };

        await semantic.GetOrCreateAsync(Q("refund policy"), _ => Answer("30 days"), policies, Token);
        await semantic.GetOrCreateAsync(Q("shipping times"), _ => Answer("2 days"), logistics, Token);
        await semantic.InvalidateGroupAsync("policies", cancellationToken: Token);

        Assert.False((await semantic.GetAsync<string>(Q("refund policy"), policies, Token)).HasValue);
        Assert.False((await semantic.GetAsync<string>(Q("what is the refund policy"), policies, Token)).HasValue);
        Assert.Equal("2 days", (await semantic.GetAsync<string>(Q("shipping times"), logistics, Token)).Value);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S21_ReloadAfterInvalidateAll_IsKept_AndTheFactoryRunsOnce()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var calls = 0;
        ValueTask<string> Factory(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return Answer("v" + calls);
        }

        await semantic.GetOrCreateAsync(Q("q"), Factory, cancellationToken: Token);
        await semantic.InvalidateAllAsync(Token);
        var reloaded = await semantic.GetOrCreateAsync(Q("q"), Factory, cancellationToken: Token);
        var cached = await semantic.GetOrCreateAsync(Q("q"), Factory, cancellationToken: Token);

        Assert.Equal("v2", reloaded.Value);
        Assert.Equal("v2", cached.Value);
        Assert.Equal(SemanticMatchKind.Exact, cached.MatchKind);
        Assert.Equal(2, calls);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S22_NotFound_IsCachedForTheNotFoundExpiration_AndNeverMatchedSemantically()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var calls = 0;
        ValueTask<CacheFactoryResult<string>> Nothing(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<CacheFactoryResult<string>>(CacheFactoryResult<string>.NotFound());
        }

        var options = new SemanticCacheEntryOptions { NotFoundExpiration = TimeSpan.FromMilliseconds(600) };
        var first = await semantic.GetOrCreateAsync<string>(Q("unknown"), Nothing, options, Token);
        var second = await semantic.GetOrCreateAsync<string>(Q("unknown"), Nothing, options, Token);
        await Task.Delay(1_000, Token);
        await semantic.GetOrCreateAsync<string>(Q("unknown"), Nothing, options, Token);

        Assert.Equal(CacheResultStatus.NotFound, first.Status);
        Assert.Equal(CacheResultStatus.NotFound, second.Status);
        Assert.False(second.HasValue);
        Assert.Equal(2, calls);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S23_SoftInvalidation_ServesStaleOnFactoryFailure_AndRefreshesOtherwise()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var options = new SemanticCacheEntryOptions { Tags = new[] { "kb" } };
        await semantic.GetOrCreateAsync(Q("q1"), _ => Answer("old"), options, Token);
        await semantic.GetOrCreateAsync(Q("q2"), _ => Answer("old"), options, Token);

        await semantic.InvalidateTagAsync("kb", CacheInvalidationMode.Soft, Token);
        var stale = await semantic.GetAsync<string>(Q("q1"), options, Token);
        var failSafe = await semantic.GetOrCreateAsync(Q("q1"), (Func<CancellationToken, ValueTask<string>>)(_ => throw new InvalidOperationException("llm down")), options, Token);
        var refreshed = await semantic.GetOrCreateAsync(Q("q2"), _ => Answer("new"), options, Token);

        Assert.Equal(CacheResultStatus.StaleHit, stale.Status);
        Assert.Equal("old", stale.Value);
        Assert.Equal(CacheResultStatus.StaleHit, failSafe.Status);
        Assert.Equal("old", failSafe.Value);
        Assert.Equal("new", refreshed.Value);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S24_SetManyAndGetMany_UseOneEmbeddingCall()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var items = Enumerable.Range(0, 10).Select(i => new KeyValuePair<SemanticCacheRequest, string>(Q("question " + i), "answer " + i)).ToList();

        var writes = await semantic.SetManyAsync(items, cancellationToken: Token);
        var callsAfterWrite = embeddings.Calls;
        var reads = await semantic.GetManyAsync<string>(items.Select(i => i.Key).Append(Q("missing")).ToList(), cancellationToken: Token);
        await semantic.RemoveManyAsync(items.Take(3).Select(i => i.Key).ToList(), Token);

        Assert.All(writes, w => Assert.Equal(CacheWriteStatus.Written, w.Status));
        Assert.Equal(1, callsAfterWrite);
        Assert.Equal(10, reads.Count(r => r.HasValue));
        Assert.Equal("answer 7", reads[7].Value);
        Assert.False(reads[10].HasValue);
        Assert.False(await semantic.ExistsAsync(Q("question 0"), Token));
        Assert.True(await semantic.ExistsAsync(Q("question 5"), Token));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S25_SemanticTtl_CanBeReadAndChanged_AndIsCappedByTheGroup()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var grouped = new SemanticCacheEntryOptions { Group = "g", GroupExpiration = TimeSpan.FromMinutes(2), Expiration = TimeSpan.FromMinutes(1) };

        await semantic.SetAsync(Q("plain"), "v", new SemanticCacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) }, Token);
        await semantic.SetAsync(Q("grouped"), "v", grouped, Token);
        var changed = await semantic.SetTimeToLiveAsync(Q("plain"), TimeSpan.FromMinutes(20), Token);
        var plainTtl = await semantic.GetTimeToLiveAsync(Q("plain"), Token);
        await semantic.SetTimeToLiveAsync(Q("grouped"), TimeSpan.FromHours(3), Token);
        var groupedTtl = await semantic.GetTimeToLiveAsync(Q("grouped"), Token);

        Assert.True(changed);
        Assert.InRange(plainTtl!.Value.TotalMinutes, 18, 20.01);
        Assert.True(groupedTtl <= TimeSpan.FromMinutes(2), "Grouped TTL " + groupedTtl);
        Assert.False(await semantic.SetTimeToLiveAsync(Q("absent"), TimeSpan.FromMinutes(1), Token));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S26_SemanticInvalidation_RaisesInvalidatedEvents()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var seen = new List<CacheEvent>();
        using var subscription = runtime.GetCache(string.Empty).Events.Subscribe(CacheEventTypes.Invalidated, e => { lock (seen) { seen.Add(e); } });

        await semantic.InvalidateGroupAsync("g", cancellationToken: Token);
        await FeatureTests.WaitUntilAsync(() => Task.FromResult(seen.Count >= 1));

        Assert.Equal("g", seen[0].Group);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    private static RedisCacheRuntime SemanticRuntime(FixedEmbeddingGenerator embeddings, out ISemanticCache semantic)
    {
        var connection = TestEnvironment.RequireSearch();
        var id = TestCache.NewApplicationId();
        var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.UseEmbeddingGenerator(embeddings);
            builder.AddCache(options => { options.ConnectionString = connection; options.ApplicationId = id; })
                .AddSemanticCache(options => options.Dimensions = Dimensions);
        });
        semantic = runtime.GetSemanticCache(string.Empty);
        return runtime;
    }
}
