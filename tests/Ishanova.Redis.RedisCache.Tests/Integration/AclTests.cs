namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// Z-11: an application whose Redis user may only touch its own key prefix and channels runs the full API. The ACL
/// used here is the one documented in docs/OPERATIONS.md; keep the two in sync.
/// </summary>
[Trait("Category", "Redis")]
public sealed class AclTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>
    /// The documented minimal ACL for an isolated cache with application ID <paramref name="applicationId"/>. Keys and
    /// channels are limited to the cache's scope; no dangerous command is allowed except <c>INFO</c> (version check).
    /// </summary>
    public static string[] AclRules(string applicationId, string password)
    {
        var scope = "isc:a" + applicationId.Length + "-" + applicationId + "-*";
        return new[]
        {
            "on", ">" + password, "resetkeys", "resetchannels",
            "~" + scope, "&" + scope,
            "-@all",
            "+@read", "+@write", "+@keyspace", "+@string", "+@hash", "+@sortedset", "+@stream", "+@scripting", "+@pubsub",
            "+@connection", "+@transaction",
            "-@dangerous", "+info", "+time",
            "-script|flush", "-script|kill", "-function",
        };
    }

    [Fact]
    public async Task Z11_PrefixRestrictedUser_RunsTheFullApi()
    {
        var connection = TestEnvironment.RequireRedis();
        var applicationId = TestCache.NewApplicationId("acl");
        var user = "user-" + applicationId;
        var password = Guid.NewGuid().ToString("N");
        await using var admin = await ConnectionMultiplexer.ConnectAsync(connection + ",allowAdmin=true");
        var setUser = new List<object> { "SETUSER", user };
        setUser.AddRange(AclRules(applicationId, password));
        await admin.GetDatabase().ExecuteAsync("ACL", setUser.ToArray());

        try
        {
            // The tie-breaker key and configuration channel are client features outside the cache's namespace.
            var restricted = connection + ",user=" + user + ",password=" + password + ",tiebreaker=,configChannel=";
            await using var test = await TestCache.CreateAsync(restricted, options =>
                options.Reclaim = new ReclaimOptions { Enabled = true, PollInterval = TimeSpan.FromMilliseconds(100) }, applicationId);
            var cache = test.Cache;
            var tagged = new CacheEntryOptions { Tags = new[] { "t" }, Group = "g" };

            Assert.True((await cache.SetAsync("k", "v", tagged, Token)).IsSuccess);
            Assert.Equal("v", (await cache.GetAsync<string>("k", Token)).Value);
            Assert.Equal(3, (await cache.GetOrCreateAsync("created", _ => new ValueTask<int>(3), tagged, Token)).Value);
            Assert.Equal(2, (await cache.GetManyAsync<string>(new[] { "k", "x" }, Token)).Count);
            Assert.True((await cache.ForTenant("tenant").SetAsync("k", 1, cancellationToken: Token)).IsSuccess);
            Assert.NotNull(await cache.GetTimeToLiveAsync("k", Token));
            await cache.InvalidateTagAsync("t", Token);
            await cache.InvalidateGroupAsync("g", Token);
            await cache.InvalidateAllAsync(Token);
            await cache.RemoveAsync("k", Token);
            await FeatureTests.WaitUntilAsync(async () => (await test.Maintenance.CheckHealthAsync(Token)).Status == CacheHealthStatus.Healthy);
            var purge = await test.Maintenance.PurgeScopeAsync(cancellationToken: Token);
            var denials = await DeniedCommandsAsync(admin, user);

            Assert.True(purge.Completed);
            Assert.Empty(denials);
        }
        finally
        {
            await admin.GetDatabase().ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    [Fact]
    public async Task Z11_PrefixRestrictedUser_RunsTheSemanticCacheWithTheDocumentedSearchCommands()
    {
        var connection = TestEnvironment.RequireSearch();
        var applicationId = TestCache.NewApplicationId("acl");
        var user = "user-" + applicationId;
        var password = Guid.NewGuid().ToString("N");
        await using var admin = await ConnectionMultiplexer.ConnectAsync(connection + ",allowAdmin=true");
        var setUser = new List<object> { "SETUSER", user };
        setUser.AddRange(AclRules(applicationId, password));
        setUser.AddRange(SemanticAclRules);
        await admin.GetDatabase().ExecuteAsync("ACL", setUser.ToArray());

        try
        {
            var restricted = connection + ",user=" + user + ",password=" + password + ",tiebreaker=,configChannel=";
            var embeddings = new FixedEmbeddingGenerator(8);
            await using var runtime = IshanovaRedisCache.Create(builder =>
            {
                builder.UseEmbeddingGenerator(embeddings);
                builder.AddCache(options => { options.ConnectionString = restricted; options.ApplicationId = applicationId; })
                    .AddSemanticCache(options => options.Dimensions = 8);
            });
            var semantic = runtime.GetSemanticCache(string.Empty);
            var allowSemantic = new Semantic.SemanticCacheEntryOptions { AllowSemanticMatch = true, Tags = new[] { "t" } };
            var request = new Semantic.SemanticCacheRequest("prompt", "model");

            var created = await semantic.GetOrCreateAsync(request, _ => new ValueTask<string>("answer"), allowSemantic, Token);
            var exact = await semantic.GetAsync<string>(request, allowSemantic, Token);
            var similar = await semantic.GetAsync<string>(new Semantic.SemanticCacheRequest("other prompt", "model"), allowSemantic, Token);
            await semantic.InvalidateTagAsync("t", Token);
            await semantic.RemoveAsync(request, Token);
            await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
            var denials = await DeniedCommandsAsync(admin, user);

            Assert.Equal("answer", created.Value);
            Assert.Equal("answer", exact.Value);
            Assert.Equal(CacheFailureReason.None, similar.Failure);
            Assert.Empty(denials);
        }
        finally
        {
            await admin.GetDatabase().ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    /// <summary>The extra commands a semantic cache needs, as documented in docs/OPERATIONS.md.</summary>
    public static readonly string[] SemanticAclRules = { "+FT.CREATE", "+FT.INFO", "+FT.SEARCH", "+FT._LIST" };

    /// <summary>
    /// Commands the ACL denied to <paramref name="user"/>, except the two probes StackExchange.Redis sends while connecting
    /// (CLUSTER NODES, CONFIG GET; 3.x also CLUSTER SLOTS); it tolerates their denial.
    /// </summary>
    private static async Task<List<string>> DeniedCommandsAsync(ConnectionMultiplexer admin, string user)
    {
        var denied = new List<string>();
        foreach (var entry in (RedisResult[])(await admin.GetDatabase().ExecuteAsync("ACL", "LOG", "128"))!)
        {
            var fields = entry.ToDictionary();
            var denialObject = fields["object"].ToString();
            if (fields["username"].ToString() == user && denialObject is not ("cluster|nodes" or "cluster|slots" or "config|get"))
            {
                denied.Add(fields["context"] + ": " + denialObject + " (" + fields["reason"] + ")");
            }
        }

        return denied;
    }
}
