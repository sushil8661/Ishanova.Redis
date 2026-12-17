using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Regression tests for remediation phase 3 (semantic correctness): P1-08, P2-06, P2-07, P1-03, P1-02, P2-09.</summary>
[Trait("Category", "RedisSearch")]
public sealed class RemediationPhase3Tests
{
    private const int Dimensions = 8;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SemanticCacheRequest Q(string text) => new(text, "model-a");

    [Fact]
    public async Task R310_ForeignDataAtASemanticDocumentKey_IsNeverOverwrittenOrRemoved()
    {
        await using var test = await SemanticTest.CreateAsync();
        await test.Semantic.SetAsync(Q("q"), "ours", cancellationToken: Token);
        var documentKey = await test.SingleKeyAsync(":s:{");

        // Another client replaces the document with each foreign shape in turn.
        var shapes = new Func<Task>[]
        {
            () => test.Database.StringSetAsync(documentKey, "foreign string"),
            () => test.Database.HashSetAsync(documentKey, "owner", "someone else"),
            () => test.Database.ListRightPushAsync(documentKey, "foreign list"),
        };
        foreach (var write in shapes)
        {
            await test.Database.KeyDeleteAsync(documentKey);
            await write();
            var typeBefore = await test.Database.KeyTypeAsync(documentKey);

            var set = await test.Semantic.SetAsync(Q("q"), "replacement", cancellationToken: Token);
            var read = await test.Semantic.GetAsync<string>(Q("q"), cancellationToken: Token);
            await test.Semantic.RemoveAsync(Q("q"), Token);

            Assert.Equal(CacheWriteFailureReason.ForeignValue, set.FailureReason);
            Assert.False(read.HasValue);
            Assert.Equal(typeBefore, await test.Database.KeyTypeAsync(documentKey));
        }
    }

    [Fact]
    public async Task R311_ForeignDataAtTheTombstoneKey_IsNeverOverwritten()
    {
        await using var test = await SemanticTest.CreateAsync();
        await test.Semantic.SetAsync(Q("q"), "ours", cancellationToken: Token);
        var documentKey = await test.SingleKeyAsync(":s:{");
        var tombstoneKey = await test.SingleKeyAsync(":sx:{");
        await test.Database.KeyDeleteAsync(new RedisKey[] { documentKey, tombstoneKey });
        await test.Database.SetAddAsync(tombstoneKey, "foreign member");

        var set = await test.Semantic.SetAsync(Q("q"), "replacement", cancellationToken: Token);
        await test.Semantic.RemoveAsync(Q("q"), Token);

        Assert.Equal(CacheWriteFailureReason.ForeignValue, set.FailureReason);
        Assert.False(await test.Database.KeyExistsAsync(documentKey));
        Assert.Equal(RedisType.Set, await test.Database.KeyTypeAsync(tombstoneKey));
    }

    [Theory]
    [InlineData(0.4)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1e12)]
    public async Task R312_InvalidFactoryExpiration_IsRejectedBeforeAnythingIsWritten(double expirationMs)
    {
        await using var test = await SemanticTest.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () => await test.Semantic.GetOrCreateAsync(
            Q("q"),
            _ => new ValueTask<CacheFactoryResult<string>>(CacheFactoryResult<string>.Found("v")
                .WithOptions(new CacheEntryOptions { Expiration = TimeSpan.FromMilliseconds(expirationMs) })),
            cancellationToken: Token));

        Assert.DoesNotContain(await test.ScopeKeysAsync(), key => key.Contains(":s:{") || key.Contains(":c:{"));
    }

    [Fact]
    public async Task R313_InvalidatedDocument_HasNoTimeToLive_AndIsNeverExtended()
    {
        await using var test = await SemanticTest.CreateAsync();
        await test.Semantic.SetAsync(Q("q"), "v", new SemanticCacheEntryOptions { Expiration = TimeSpan.FromMinutes(5) }, Token);
        var documentKey = await test.SingleKeyAsync(":s:{");
        Assert.NotNull(await test.Semantic.GetTimeToLiveAsync(Q("q"), Token));

        await test.Semantic.InvalidateAllAsync(Token);
        var pttlBefore = await test.Database.KeyTimeToLiveAsync(documentKey);
        var ttl = await test.Semantic.GetTimeToLiveAsync(Q("q"), Token);
        var extended = await test.Semantic.SetTimeToLiveAsync(Q("q"), TimeSpan.FromHours(1), Token);
        var pttlAfter = await test.Database.KeyTimeToLiveAsync(documentKey);

        Assert.Null(ttl);
        Assert.False(extended);
        Assert.True(pttlAfter is null || pttlAfter <= pttlBefore, "An invalidated document must not be extended.");
    }

    [Fact]
    public async Task R314_DocumentWhoseContentIsGone_HasNoTimeToLive_AndIsNeverExtended()
    {
        await using var test = await SemanticTest.CreateAsync();
        await test.Semantic.SetAsync(Q("q"), "v", cancellationToken: Token);
        await test.Database.KeyDeleteAsync(await test.SingleKeyAsync(":c:{"));

        Assert.Null(await test.Semantic.GetTimeToLiveAsync(Q("q"), Token));
        Assert.False(await test.Semantic.SetTimeToLiveAsync(Q("q"), TimeSpan.FromHours(1), Token));
    }

    [Fact]
    public async Task R315_LoadThatObservedAnEarlierState_CannotWriteAfterTheNewerDocumentExpired()
    {
        await using var test = await SemanticTest.CreateAsync();
        var short_ = new SemanticCacheEntryOptions { Expiration = TimeSpan.FromMilliseconds(150) };

        // The load observes 'absent'; meanwhile another writer stores a newer answer that expires naturally before the
        // load's write. Without the version fence the key reads 'absent' again and the older answer would be stored.
        var result = await test.Semantic.GetOrCreateAsync(Q("q"), async _ =>
        {
            await test.Semantic.SetAsync(Q("q"), "newer", short_, CancellationToken.None);
            await Task.Delay(600, CancellationToken.None);
            return "older";
        }, cancellationToken: Token);

        Assert.Equal("older", result.Value);
        Assert.False(await test.Database.KeyExistsAsync(await test.DocumentKeyPatternAsync()), "The older answer must not be stored.");
        Assert.False((await test.Semantic.GetAsync<string>(Q("q"), cancellationToken: Token)).HasValue);
    }

    [Fact]
    public async Task R316_CallerThatJoinsAFlightAfterAnInvalidation_DoesNotReceiveItsResult()
    {
        await using var test = await SemanticTest.CreateAsync();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async ValueTask<string> Factory(CancellationToken _)
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                started.SetResult(true);
                await release.Task.ConfigureAwait(false);
            }

            return "v" + call;
        }

        var first = test.Semantic.GetOrCreateAsync(Q("q"), Factory, cancellationToken: Token).AsTask();
        await started.Task;
        await test.Semantic.InvalidateAllAsync(Token);
        var late = test.Semantic.GetOrCreateAsync(Q("q"), Factory, cancellationToken: Token).AsTask();
        await Task.Delay(300, Token);
        release.SetResult(true);

        Assert.Equal("v1", (await first).Value);
        Assert.Equal("v2", (await late).Value);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task R317_SemanticDocuments_AreReclaimedByAnInstanceWithoutSemanticCaching()
    {
        var connection = TestEnvironment.RequireSearch();
        var id = TestCache.NewApplicationId();
        var options = new SemanticCacheEntryOptions { Tags = new[] { "kb" } };
        await using (var writer = await SemanticTest.CreateAsync(id, purgeOnDispose: false))
        {
            await writer.Semantic.SetAsync(Q("q"), "v", options, Token);
            await FeatureTests.WaitUntilAsync(async () => (await writer.ScopeKeysAsync()).Exists(key => key.Contains(":m:{")));
        }

        // This instance has no semantic engine; its reclaimer must still delete the invalidated semantic document.
        await using var plain = await TestCache.CreateAsync(connection, cacheOptions =>
            cacheOptions.Reclaim = new ReclaimOptions { Enabled = true, PollInterval = TimeSpan.FromMilliseconds(100) }, id);
        var documentKey = (await plain.ScopeKeysAsync()).Single(key => key.Contains(":s:{"));
        await plain.Cache.InvalidateTagAsync("kb", Token);

        await FeatureTests.WaitUntilAsync(async () => !await plain.Database.KeyExistsAsync(documentKey), timeoutMs: 10_000);
        await plain.Maintenance.PurgeScopeAsync(cancellationToken: Token);
    }

    /// <summary>A semantic cache with an inspection connection, purged on disposal.</summary>
    private sealed class SemanticTest : IAsyncDisposable
    {
        private readonly RedisCacheRuntime _runtime;
        private readonly ConnectionMultiplexer _inspector;
        private readonly string _keyPrefix;
        private readonly bool _purgeOnDispose;

        private SemanticTest(RedisCacheRuntime runtime, ConnectionMultiplexer inspector, bool purgeOnDispose)
        {
            _purgeOnDispose = purgeOnDispose;
            _runtime = runtime;
            _inspector = inspector;
            Semantic = runtime.GetSemanticCache(string.Empty);
            _keyPrefix = "isc:" + runtime.DefaultCache.Scope.ScopeSegment + ":";
        }

        public ISemanticCache Semantic { get; }

        public IDatabase Database => _inspector.GetDatabase();

        public static async Task<SemanticTest> CreateAsync(string? applicationId = null, bool purgeOnDispose = true)
        {
            var connection = TestEnvironment.RequireSearch();
            var id = applicationId ?? TestCache.NewApplicationId();
            var runtime = IshanovaRedisCache.Create(builder =>
            {
                builder.UseEmbeddingGenerator(new FixedEmbeddingGenerator(Dimensions));
                builder.AddCache(options =>
                {
                    options.ConnectionString = connection;
                    options.ApplicationId = id;
                    options.Reclaim = new ReclaimOptions { Enabled = true, PollInterval = TimeSpan.FromMinutes(10) };
                }).AddSemanticCache(options => options.Dimensions = Dimensions);
            });
            return new SemanticTest(runtime, await ConnectionMultiplexer.ConnectAsync(connection), purgeOnDispose);
        }

        public async Task<List<string>> ScopeKeysAsync()
        {
            var keys = new List<string>();
            var server = _inspector.GetServer(_inspector.GetEndPoints()[0]);
            await foreach (var key in server.KeysAsync(pattern: _keyPrefix + "*", pageSize: 500))
            {
                keys.Add(key.ToString());
            }

            return keys;
        }

        public async Task<string> SingleKeyAsync(string marker) => (await ScopeKeysAsync()).Single(key => key.Contains(marker));

        /// <summary>The document key of the only request used, derived from its tombstone / fence key.</summary>
        public async Task<string> DocumentKeyPatternAsync() => (await SingleKeyAsync(":sx:{")).Replace(":sx:{", ":s:{");

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_purgeOnDispose)
                {
                    await _runtime.GetMaintenance(string.Empty).PurgeScopeAsync();
                }
            }
            finally
            {
                await _runtime.DisposeAsync();
                await _inspector.DisposeAsync();
            }
        }
    }
}
