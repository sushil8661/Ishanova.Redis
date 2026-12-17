namespace Ishanova.Redis.RedisCache.Tests.Infrastructure;

/// <summary>
/// A cache runtime for one test. Each instance gets its own application ID, so tests never see each other's keys and
/// can run in parallel against one server. <see cref="Inspector"/> is a separate connection for looking at raw keys.
/// </summary>
public sealed class TestCache : IAsyncDisposable
{
    private TestCache(RedisCacheRuntime runtime, ConnectionMultiplexer inspector, string applicationId)
    {
        Runtime = runtime;
        Inspector = inspector;
        ApplicationId = applicationId;
    }

    public RedisCacheRuntime Runtime { get; }

    public IRedisCache Cache => Runtime.DefaultCache;

    public IRedisCacheMaintenance Maintenance => Runtime.GetMaintenance(string.Empty);

    public ConnectionMultiplexer Inspector { get; }

    public IDatabase Database => Inspector.GetDatabase();

    public string ApplicationId { get; }

    /// <summary>The prefix of every key this cache writes: <c>isc:&lt;scope segment&gt;:</c>.</summary>
    public string KeyPrefix => "isc:" + Cache.Scope.ScopeSegment + ":";

    public static string NewApplicationId(string prefix = "t") => prefix + "-" + Guid.NewGuid().ToString("N")[..16];

    public static async Task<TestCache> CreateAsync(
        string connectionString,
        Action<RedisCacheOptions>? configure = null,
        string? applicationId = null,
        Action<RedisCacheRuntimeBuilder>? configureRuntime = null)
    {
        var id = applicationId ?? NewApplicationId();
        var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.AddCache(options =>
            {
                options.ConnectionString = connectionString;
                options.ApplicationId = id;
                configure?.Invoke(options);
            });
            configureRuntime?.Invoke(builder);
        });

        var inspector = await ConnectionMultiplexer.ConnectAsync(connectionString);
        return new TestCache(runtime, inspector, id);
    }

    /// <summary>
    /// Waits until the cache's connection is established. Synchronous calls never wait for it (they fail fast with
    /// RedisUnavailable before it exists), so tests of the synchronous API call this first, as applications should.
    /// </summary>
    public async Task ConnectAsync() => await Maintenance.CheckHealthAsync();

    /// <summary>Every key of this cache's scope, found with SCAN on every primary.</summary>
    public async Task<List<string>> ScopeKeysAsync()
    {
        var keys = new List<string>();
        foreach (var endpoint in Inspector.GetEndPoints())
        {
            var server = Inspector.GetServer(endpoint);
            if (server.IsReplica || !server.IsConnected)
            {
                continue;
            }

            await foreach (var key in server.KeysAsync(pattern: KeyPrefix + "*", pageSize: 500))
            {
                keys.Add(key.ToString());
            }
        }

        return keys;
    }

    /// <summary>The single entry key ("...:e:{...}") whose identifier contains <paramref name="cacheKey"/>.</summary>
    public async Task<string> EntryKeyAsync(string cacheKey)
    {
        var keys = await ScopeKeysAsync();
        return keys.Single(key => key.Contains(":e:{") && key.EndsWith(":" + cacheKey + "}", StringComparison.Ordinal));
    }

    /// <summary>
    /// The entry key of <paramref name="cacheKey"/> without a tenant, built with the library's own encoder (schema
    /// version 1, readable keys). Unlike <see cref="EntryKeyAsync"/> it does not scan the keyspace, so it can be used for
    /// a key that expires within a second: a full scan of a large shared server can take longer than that.
    /// </summary>
    public string EntryKeyOf(string cacheKey) =>
        KeyPrefix + "v1:e:{" + Ishanova.Redis.RedisCache.Internal.Keys.KeySegmentEncoder.EncodeIdentifier(null, cacheKey) + "}";

    /// <summary>
    /// Whether the key no longer holds a value: it is absent, or it is a tombstone. Version-checked deletes (lazy delete,
    /// reclaim) leave a tombstone with the deleted token for the consistency window, so an in-flight load can still store.
    /// </summary>
    public async Task<bool> HoldsNoValueAsync(string entryKey)
    {
        var value = (byte[]?)await Database.StringGetAsync(entryKey);
        return value is null
            || (value.Length > Ishanova.Redis.RedisCache.Internal.Entries.EnvelopeLayout.KindOffset
                && value[Ishanova.Redis.RedisCache.Internal.Entries.EnvelopeLayout.KindOffset] == (byte)'T');
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Maintenance.PurgeScopeAsync();
        }
        catch (Exception)
        {
            // Cleanup is best effort: fault-injection tests may leave the server unreachable on purpose.
        }

        await Runtime.DisposeAsync();
        await Inspector.DisposeAsync();
    }
}
