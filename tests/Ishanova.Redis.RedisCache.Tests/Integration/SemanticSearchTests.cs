using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// Semantic permission and search: every sharing and semantic ON/OFF combination, double opt-in, multi-result search
/// with prompts, scores and groups, tenant/group/namespace boundaries, configured policies, and semantic initial load.
/// </summary>
[Trait("Category", "RedisSearch")]
public sealed class SemanticSearchTests
{
    private const int Dimensions = 8;
    private const string Model = "model-a";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SemanticCacheRequest Q(string text) => new(text, Model);

    /// <summary>"customer" on axis 0 and four prompts tilted away from it: similarities 0.995, 0.981, 0.958, 0.928.</summary>
    private static Dictionary<string, float[]> CustomerVectors() => new(StringComparer.Ordinal)
    {
        ["customer"] = FixedEmbeddingGenerator.Axis(Dimensions, 0),
        ["customers"] = FixedEmbeddingGenerator.Axis(Dimensions, 0, tilt: 0.05f),
        ["customer id"] = FixedEmbeddingGenerator.Axis(Dimensions, 0, tilt: 0.1f),
        ["customer name"] = FixedEmbeddingGenerator.Axis(Dimensions, 0, tilt: 0.2f),
        ["customer email"] = FixedEmbeddingGenerator.Axis(Dimensions, 0, tilt: 0.3f),
        ["customer phone"] = FixedEmbeddingGenerator.Axis(Dimensions, 0, tilt: 0.4f),
        ["invoice total"] = FixedEmbeddingGenerator.Axis(Dimensions, 3),
    };

    public static TheoryData<CacheSharing, bool> SharingAndSemantic() => new()
    {
        { CacheSharing.Isolated, true },
        { CacheSharing.Isolated, false },
        { CacheSharing.Shared, true },
        { CacheSharing.Shared, false },
    };

    [Theory]
    [MemberData(nameof(SharingAndSemantic))]
    public async Task S30_EverySharingAndSemanticCombination_BehavesAsConfigured(CacheSharing sharing, bool semanticOn)
    {
        var connection = TestEnvironment.RequireSearch();
        var shared = TestCache.NewApplicationId("shared");
        var embeddings = new FixedEmbeddingGenerator(Dimensions, CustomerVectors());
        await using var first = Runtime(connection, embeddings, sharing, shared, semanticOn: semanticOn);
        await using var second = Runtime(connection, embeddings, sharing, shared, semanticOn: semanticOn);
        var semantic = first.GetSemanticCache(string.Empty);

        var write = await semantic.SetAsync(Q("customer"), "C-1", cancellationToken: Token);
        var exactFromOtherApplication = await second.GetSemanticCache(string.Empty).GetAsync<string>(Q("customer"), cancellationToken: Token);
        var similar = await semantic.GetAsync<string>(Q("customer id"), new SemanticCacheEntryOptions { AllowSemanticMatch = true, MinSimilarity = 0.9 }, Token);
        var search = await semantic.SearchAsync<string>(Q("customers"), new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.9 }, Token);
        var segment = first.GetCache(string.Empty).Scope.ScopeSegment;
        var indexExists = await IndexExistsAsync(connection, segment);
        var storedVectors = await CountDocumentsWithVectorAsync(connection, segment);

        Assert.True(write.IsSuccess);
        Assert.Equal(sharing == CacheSharing.Shared, exactFromOtherApplication.HasValue);
        if (semanticOn)
        {
            Assert.Equal(SemanticMatchKind.Semantic, similar.MatchKind);
            Assert.Equal("C-1", similar.Value);
            Assert.Equal(SemanticSearchMode.Similarity, search.Mode);
            Assert.Equal("customer", Assert.Single(search.Matches).Prompt);
            Assert.True(indexExists);
            Assert.Equal(1, storedVectors);
        }
        else
        {
            Assert.False(similar.HasValue);
            Assert.Equal(SemanticSearchMode.ExactOnlyNotPermitted, search.Mode);
            Assert.Empty(search.Matches);
            Assert.Equal(0, embeddings.Calls);
            Assert.False(indexExists);
            Assert.Equal(0, storedVectors);
        }

        await first.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S31_SemanticOff_NeedsNoEmbeddingGenerator()
    {
        var connection = TestEnvironment.RequireSearch();
        await using var runtime = IshanovaRedisCache.Create(builder =>
            builder.AddCache(options => { options.ConnectionString = connection; options.ApplicationId = TestCache.NewApplicationId(); })
                .AddSemanticCache(options => options.AllowSemanticSearch = false));
        var semantic = runtime.GetSemanticCache(string.Empty);
        var calls = 0;

        var created = await semantic.GetOrCreateAsync(Q("q"), _ => { calls++; return new ValueTask<string>("a"); }, new SemanticCacheEntryOptions { AllowSemanticMatch = true }, Token);
        var cached = await semantic.GetOrCreateAsync(Q("q"), _ => { calls++; return new ValueTask<string>("b"); }, new SemanticCacheEntryOptions { AllowSemanticMatch = true }, Token);

        Assert.Equal("a", created.Value);
        Assert.Equal("a", cached.Value);
        Assert.Equal(SemanticMatchKind.Exact, cached.MatchKind);
        Assert.Equal(1, calls);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S32_DoubleOptIn_LookupsWithoutTheCallersRequestNeverEmbed()
    {
        var connection = TestEnvironment.RequireSearch();
        var embeddings = new FixedEmbeddingGenerator(Dimensions, CustomerVectors());
        await using var runtime = Runtime(connection, embeddings, CacheSharing.Isolated, null, semanticOn: true);
        var semantic = runtime.GetSemanticCache(string.Empty);

        await semantic.SetAsync(Q("customer"), "C-1", cancellationToken: Token);
        var callsAfterWrite = embeddings.Calls;
        var get = await semantic.GetAsync<string>(Q("customer id"), cancellationToken: Token);
        var search = await semantic.SearchAsync<string>(Q("customer id"), cancellationToken: Token);
        var exact = await semantic.SearchAsync<string>(Q("customer"), cancellationToken: Token);

        Assert.Equal(1, callsAfterWrite);
        Assert.False(get.HasValue);
        Assert.Equal(SemanticSearchMode.ExactOnlyNotRequested, search.Mode);
        Assert.Empty(search.Matches);
        Assert.Equal(SemanticMatchKind.Exact, Assert.Single(exact.Matches).MatchKind);
        Assert.Equal(1, embeddings.Calls);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S33_Search_ReturnsSeveralMatchesWithPromptsScoresAndGroup_BestFirst()
    {
        var connection = TestEnvironment.RequireSearch();
        var embeddings = new FixedEmbeddingGenerator(Dimensions, CustomerVectors());
        await using var runtime = Runtime(connection, embeddings, CacheSharing.Isolated, null, semanticOn: true);
        var semantic = runtime.GetSemanticCache(string.Empty);
        var crm = new SemanticCacheEntryOptions { Group = "crm" };
        foreach (var (prompt, value) in new[] { ("customer", "Customer"), ("customer id", "CustomerId"), ("customer name", "CustomerName"), ("customer email", "CustomerEmailId"), ("customer phone", "CustomerPhoneNumber"), ("invoice total", "InvoiceTotal") })
        {
            await semantic.SetAsync(Q(prompt), value, crm, Token);
        }

        var all = await semantic.SearchAsync<string>(Q("customer"), new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.9, MaxResults = 10, Group = "crm" }, Token);
        var top3 = await semantic.SearchAsync<string>(Q("customer"), new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.9, MaxResults = 3, Group = "crm" }, Token);
        var strict = await semantic.SearchAsync<string>(Q("customer"), new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.95, MaxResults = 10, Group = "crm" }, Token);
        var noExact = await semantic.SearchAsync<string>(Q("customers"), new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.9, MaxResults = 10, Group = "crm" }, Token);

        Assert.Equal(new[] { "Customer", "CustomerId", "CustomerName", "CustomerEmailId", "CustomerPhoneNumber" }, all.Matches.Select(m => m.Value));
        Assert.Equal(new[] { "customer", "customer id", "customer name", "customer email", "customer phone" }, all.Matches.Select(m => m.Prompt));
        Assert.Equal(SemanticMatchKind.Exact, all.Matches[0].MatchKind);
        Assert.Equal(1.0, all.Matches[0].Similarity);
        Assert.All(all.Matches.Skip(1), m => Assert.Equal(SemanticMatchKind.Semantic, m.MatchKind));
        Assert.All(all.Matches, m => Assert.Equal("crm", m.Group));
        Assert.True(all.Matches.Select(m => m.Similarity).SequenceEqual(all.Matches.Select(m => m.Similarity).OrderByDescending(s => s)));
        Assert.InRange(all.Matches[1].Similarity, 0.99, 0.999);
        Assert.Equal(new[] { "Customer", "CustomerId", "CustomerName" }, top3.Matches.Select(m => m.Value));
        Assert.Equal(new[] { "Customer", "CustomerId", "CustomerName", "CustomerEmailId" }, strict.Matches.Select(m => m.Value));
        Assert.Equal(5, noExact.Matches.Count);
        Assert.All(noExact.Matches, m => Assert.Equal(SemanticMatchKind.Semantic, m.MatchKind));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S34_Search_NeverCrossesGroupsOrTenants()
    {
        var connection = TestEnvironment.RequireSearch();
        var embeddings = new FixedEmbeddingGenerator(Dimensions, CustomerVectors());
        await using var runtime = Runtime(connection, embeddings, CacheSharing.Isolated, null, semanticOn: true);
        var semantic = runtime.GetSemanticCache(string.Empty);
        await semantic.SetAsync(Q("customer id"), "in-a", new SemanticCacheEntryOptions { Group = "a" }, Token);
        await semantic.SetAsync(Q("customer name"), "in-b", new SemanticCacheEntryOptions { Group = "b" }, Token);
        await semantic.SetAsync(Q("customer email"), "ungrouped", cancellationToken: Token);
        await semantic.ForTenant("t1").SetAsync(Q("customer phone"), "tenant-t1", new SemanticCacheEntryOptions { Group = "a" }, Token);
        var options = new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.5, MaxResults = 10 };

        var inA = await semantic.SearchAsync<string>(Q("customer"), options with { Group = "a" }, Token);
        var inB = await semantic.SearchAsync<string>(Q("customer"), options with { Group = "b" }, Token);
        var ungrouped = await semantic.SearchAsync<string>(Q("customer"), options, Token);
        var exactOtherGroup = await semantic.SearchAsync<string>(Q("customer id"), options with { Group = "b" }, Token);
        var tenantA = await semantic.ForTenant("t1").SearchAsync<string>(Q("customer"), options with { Group = "a" }, Token);
        var single = await semantic.GetAsync<string>(Q("customer"), new SemanticCacheEntryOptions { AllowSemanticMatch = true, MinSimilarity = 0.5, Group = "b" }, Token);

        Assert.Equal(new[] { "in-a" }, inA.Matches.Select(m => m.Value));
        Assert.Equal(new[] { "in-b" }, inB.Matches.Select(m => m.Value));
        Assert.Equal(new[] { "ungrouped" }, ungrouped.Matches.Select(m => m.Value));
        Assert.DoesNotContain(exactOtherGroup.Matches, m => m.MatchKind == SemanticMatchKind.Exact);
        Assert.Equal(new[] { "tenant-t1" }, tenantA.Matches.Select(m => m.Value));
        Assert.Equal("in-b", single.Value);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S35_TenantAndGroupPolicies_RestrictEmbeddingSearchThresholdAndLimit()
    {
        var connection = TestEnvironment.RequireSearch();
        var embeddings = new FixedEmbeddingGenerator(Dimensions, CustomerVectors());
        await using var runtime = Runtime(connection, embeddings, CacheSharing.Isolated, null, semanticOn: true, configure: options =>
        {
            options.TenantPolicies["blocked"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
            options.GroupPolicies["private"] = new SemanticSearchPolicy { AllowSemanticSearch = false };
            options.GroupPolicies["strict"] = new SemanticSearchPolicy { MinSimilarity = 0.999, MaxResults = 1 };
        });
        var semantic = runtime.GetSemanticCache(string.Empty);
        var request = new SemanticSearchOptions { AllowSemanticMatch = true };

        await semantic.ForTenant("blocked").SetAsync(Q("customer"), "blocked", cancellationToken: Token);
        await semantic.SetAsync(Q("customer"), "private", new SemanticCacheEntryOptions { Group = "private" }, Token);
        var callsWhileForbidden = embeddings.Calls;
        await semantic.ForTenant("open").SetAsync(Q("customer"), "open", cancellationToken: Token);
        await semantic.SetAsync(Q("customer"), "strict", new SemanticCacheEntryOptions { Group = "strict" }, Token);
        await semantic.SetAsync(Q("customer id"), "strict-similar", new SemanticCacheEntryOptions { Group = "strict" }, Token);

        var blocked = await semantic.ForTenant("blocked").SearchAsync<string>(Q("customers"), request, Token);
        var privateGroup = await semantic.SearchAsync<string>(Q("customers"), request with { Group = "private" }, Token);
        var open = await semantic.ForTenant("open").SearchAsync<string>(Q("customers"), request with { MinSimilarity = 0.9 }, Token);
        var strict = await semantic.SearchAsync<string>(Q("customer"), request with { Group = "strict" }, Token);
        var strictOverridden = await semantic.SearchAsync<string>(Q("customer"), request with { Group = "strict", MinSimilarity = 0.9, MaxResults = 5 }, Token);
        var blockedExact = await semantic.ForTenant("blocked").GetAsync<string>(Q("customer"), cancellationToken: Token);

        Assert.Equal(0, callsWhileForbidden);
        Assert.Equal(SemanticSearchMode.ExactOnlyNotPermitted, blocked.Mode);
        Assert.Empty(blocked.Matches);
        Assert.Equal(SemanticSearchMode.ExactOnlyNotPermitted, privateGroup.Mode);
        Assert.Equal("blocked", blockedExact.Value);
        Assert.Equal(SemanticSearchMode.Similarity, open.Mode);
        Assert.Equal("open", Assert.Single(open.Matches).Value);
        Assert.Equal("strict", Assert.Single(strict.Matches).Value);
        Assert.Equal(new[] { "strict", "strict-similar" }, strictOverridden.Matches.Select(m => m.Value));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S36_SemanticInitialLoad_EmbedsPerBatchOnlyWherePermitted_AndRunsOnce()
    {
        var connection = TestEnvironment.RequireSearch();
        var embeddings = new FixedEmbeddingGenerator(Dimensions);
        await using var runtime = Runtime(
            connection,
            embeddings,
            CacheSharing.Isolated,
            null,
            semanticOn: true,
            configure: options => options.GroupPolicies["internal"] = new SemanticSearchPolicy { AllowSemanticSearch = false },
            configureCache: options => options.Bulk.MaxBatchSize = 100);
        var semantic = runtime.GetSemanticCache(string.Empty);
        var records = Enumerable.Range(0, 500).Select(i => new SemanticInitializationRecord<string>(Q("public question " + i), "answer " + i))
            .Concat(Enumerable.Range(0, 500).Select(i => new SemanticInitializationRecord<string>(Q("internal question " + i), "internal " + i, new SemanticCacheEntryOptions { Group = "internal" })))
            .Append(new SemanticInitializationRecord<string>(Q("public question 7"), "answer 7 (last wins)"))
            .ToList();
        var reports = new List<CacheInitializationProgress>();

        var loaded = await semantic.InitializeAsync(records, new SemanticInitializationOptions { Name = "faq" }, new SyncProgress(reports), Token);
        var callsAfterLoad = embeddings.Calls;
        var again = await semantic.InitializeAsync(records, new SemanticInitializationOptions { Name = "faq" }, cancellationToken: Token);
        var publicAnswer = await semantic.GetAsync<string>(Q("public question 7"), cancellationToken: Token);
        var internalAnswer = await semantic.GetAsync<string>(Q("internal question 3"), new SemanticCacheEntryOptions { Group = "internal" }, Token);
        var internalSearch = await semantic.SearchAsync<string>(Q("internal question 3"), new SemanticSearchOptions { AllowSemanticMatch = true, Group = "internal" }, Token);
        var vectors = await CountDocumentsWithVectorAsync(connection, runtime.GetCache(string.Empty).Scope.ScopeSegment);

        Assert.Equal(CacheInitializationStatus.Completed, loaded.Status);
        Assert.Equal(1001, loaded.Progress.RecordsRead);
        Assert.Equal(1001, loaded.Progress.RecordsWritten); // the repeated request is written again (Overwrite: last wins)
        Assert.Equal(1, loaded.Progress.DuplicateKeys);
        Assert.Equal(6, callsAfterLoad); // batches 1-5 hold public prompts (one call each); the duplicate flushes a sixth
        Assert.NotEmpty(reports);
        Assert.Equal(CacheInitializationStatus.Skipped, again.Status);
        Assert.Equal(callsAfterLoad, embeddings.Calls);
        Assert.Equal("answer 7 (last wins)", publicAnswer.Value);
        Assert.Equal("internal 3", internalAnswer.Value);
        Assert.Equal(SemanticSearchMode.ExactOnlyNotPermitted, internalSearch.Mode);
        Assert.Equal(500, vectors);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S37_HashKeys_MatchesCarryNoPrompt()
    {
        var connection = TestEnvironment.RequireSearch();
        var embeddings = new FixedEmbeddingGenerator(Dimensions, CustomerVectors());
        await using var runtime = Runtime(connection, embeddings, CacheSharing.Isolated, null, semanticOn: true, configureCache: options => options.HashKeys = true);
        var semantic = runtime.GetSemanticCache(string.Empty);
        await semantic.SetAsync(Q("customer"), "C", cancellationToken: Token);
        await semantic.SetAsync(Q("customer id"), "CID", cancellationToken: Token);

        var found = await semantic.SearchAsync<string>(Q("customer"), new SemanticSearchOptions { AllowSemanticMatch = true, MinSimilarity = 0.9 }, Token);

        Assert.Equal(new[] { "C", "CID" }, found.Matches.Select(m => m.Value));
        Assert.All(found.Matches, m => Assert.Null(m.Prompt));
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    private static RedisCacheRuntime Runtime(
        string connection,
        FixedEmbeddingGenerator embeddings,
        CacheSharing sharing,
        string? sharedName,
        bool semanticOn,
        Action<SemanticCacheOptions>? configure = null,
        Action<RedisCacheOptions>? configureCache = null)
    {
        var applicationId = TestCache.NewApplicationId();
        return IshanovaRedisCache.Create(builder =>
        {
            builder.UseEmbeddingGenerator(embeddings);
            builder.AddCache(options =>
            {
                options.ConnectionString = connection;
                if (sharing == CacheSharing.Shared)
                {
                    options.Sharing = CacheSharing.Shared;
                    options.SharedScopeName = sharedName;
                }
                else
                {
                    options.ApplicationId = applicationId;
                }

                configureCache?.Invoke(options);
            })
            .AddSemanticCache(options =>
            {
                options.AllowSemanticSearch = semanticOn;
                options.Dimensions = Dimensions;
                configure?.Invoke(options);
            });
        });
    }

    private static async Task<bool> IndexExistsAsync(string connection, string scopeSegment)
    {
        await using var inspector = await ConnectionMultiplexer.ConnectAsync(connection);
        var indexes = (RedisResult[])(await inspector.GetDatabase().ExecuteAsync("FT._LIST"))!;
        return indexes.Any(index => ((string?)index)?.Contains(":" + scopeSegment + ":", StringComparison.Ordinal) == true);
    }

    private static async Task<int> CountDocumentsWithVectorAsync(string connection, string scopeSegment)
    {
        await using var inspector = await ConnectionMultiplexer.ConnectAsync(connection);
        var server = inspector.GetServer(inspector.GetEndPoints()[0]);
        var database = inspector.GetDatabase();
        var count = 0;
        await foreach (var key in server.KeysAsync(pattern: "isc:" + scopeSegment + ":v*:s:{*", pageSize: 1000))
        {
            if (await database.HashExistsAsync(key, "vec"))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Records progress synchronously (Progress&lt;T&gt; posts to the thread pool, so reports could arrive late).</summary>
    private sealed class SyncProgress : IProgress<CacheInitializationProgress>
    {
        private readonly List<CacheInitializationProgress> _reports;

        public SyncProgress(List<CacheInitializationProgress> reports) => _reports = reports;

        public void Report(CacheInitializationProgress value)
        {
            lock (_reports)
            {
                _reports.Add(value);
            }
        }
    }
}
