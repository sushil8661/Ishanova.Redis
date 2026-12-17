namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Z-01 to Z-07 and Z-09 (Z-10 is the MONITOR audit in tests/infrastructure) (scope isolation, sharing, tenants, dedicated instances, purge), and I-19.</summary>
[Trait("Category", "Redis")]
public sealed class ScopeIsolationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Z01_TwoApplications_WithIdenticalKeysAndTags_NeverAffectEachOther()
    {
        var connection = TestEnvironment.RequireRedis();
        await using var billing = await TestCache.CreateAsync(connection);
        await using var orders = await TestCache.CreateAsync(connection);
        var options = new CacheEntryOptions { Tags = new[] { "customer:1" } };

        await billing.Cache.SetAsync("customer:1", "billing", options, Token);
        await orders.Cache.SetAsync("customer:1", "orders", options, Token);
        await billing.Cache.InvalidateTagAsync("customer:1", Token);
        await billing.Cache.InvalidateAllAsync(Token);
        await billing.Cache.RemoveAsync("customer:1", Token);

        Assert.False((await billing.Cache.GetAsync<string>("customer:1", Token)).HasValue);
        Assert.Equal("orders", (await orders.Cache.GetAsync<string>("customer:1", Token)).Value);
    }

    [Fact]
    public async Task Z02_TwoNamedCachesInOneApplication_AreIsolated()
    {
        var connection = TestEnvironment.RequireRedis();
        var applicationId = TestCache.NewApplicationId();
        await using var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.AddCache("products", options => { options.ConnectionString = connection; options.ApplicationId = applicationId; options.Namespace = "products"; });
            builder.AddCache("prices", options => { options.ConnectionString = connection; options.ApplicationId = applicationId; options.Namespace = "prices"; });
        });
        var products = runtime.GetCache("products");
        var prices = runtime.GetCache("prices");

        await products.SetAsync("item:1", "product", cancellationToken: Token);
        await prices.SetAsync("item:1", "price", cancellationToken: Token);
        await products.InvalidateAllAsync(Token);

        Assert.False((await products.GetAsync<string>("item:1", Token)).HasValue);
        Assert.Equal("price", (await prices.GetAsync<string>("item:1", Token)).Value);
        await runtime.GetMaintenance("prices").PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task Z02_TwoNamedCachesAliasingOneSegment_AreRejected()
    {
        var connection = TestEnvironment.RequireRedis();

        var exception = Record.Exception(() => IshanovaRedisCache.Create(builder =>
        {
            builder.AddCache("one", options => { options.ConnectionString = connection; options.ApplicationId = "same-app"; });
            builder.AddCache("two", options => { options.ConnectionString = connection; options.ApplicationId = "same-app"; });
        }).Dispose());

        Assert.NotNull(exception);
    }

    [Fact]
    public async Task Z03_I19_Tenants_AreIsolatedAndRootInvalidateAllCoversEveryTenant()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        var tenantA = test.Cache.ForTenant("tenant-a");
        var tenantB = test.Cache.ForTenant("tenant-b");
        var options = new CacheEntryOptions { Tags = new[] { "settings" } };

        await tenantA.SetAsync("settings", "A", options, Token);
        await tenantB.SetAsync("settings", "B", options, Token);
        await tenantA.InvalidateTagAsync("settings", Token);
        var aAfterTag = await tenantA.GetAsync<string>("settings", Token);
        var bAfterTag = await tenantB.GetAsync<string>("settings", Token);
        await tenantA.SetAsync("settings", "A2", options, Token);
        await tenantA.InvalidateAllAsync(Token);
        var bAfterTenantInvalidateAll = await tenantB.GetAsync<string>("settings", Token);
        await test.Cache.InvalidateAllAsync(Token);
        var bAfterRootInvalidateAll = await tenantB.GetAsync<string>("settings", Token);

        Assert.False(aAfterTag.HasValue);
        Assert.Equal("B", bAfterTag.Value);
        Assert.Equal("B", bAfterTenantInvalidateAll.Value);
        Assert.False(bAfterRootInvalidateAll.HasValue);
        Assert.Equal("tenant-a", tenantA.Scope.TenantId);
    }

    [Fact]
    public async Task Z04_RequireTenant_RejectsRootOperations()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.RequireTenant = true);

        await Assert.ThrowsAnyAsync<Exception>(async () => await test.Cache.SetAsync("root", "value", cancellationToken: Token));
        var tenantWrite = await test.Cache.ForTenant("t1").SetAsync("scoped", "value", cancellationToken: Token);

        Assert.True(tenantWrite.IsSuccess);
    }

    [Fact]
    public async Task Z05_SharedScope_IsVisibleToBothApplicationsIncludingInvalidation()
    {
        var connection = TestEnvironment.RequireRedis();
        var sharedName = TestCache.NewApplicationId("shared");
        void Shared(RedisCacheOptions options)
        {
            options.Sharing = CacheSharing.Shared;
            options.SharedScopeName = sharedName;
            options.ApplicationId = null;
        }

        await using var first = await TestCache.CreateAsync(connection, Shared);
        await using var second = await TestCache.CreateAsync(connection, Shared);
        var options = new CacheEntryOptions { Tags = new[] { "rates" } };

        await first.Cache.SetAsync("fx:usd", 1.25m, options, Token);
        var seenBySecond = await second.Cache.GetAsync<decimal>("fx:usd", Token);
        await second.Cache.InvalidateTagAsync("rates", Token);
        var seenByFirst = await first.Cache.GetAsync<decimal>("fx:usd", Token);

        Assert.Equal(1.25m, seenBySecond.Value);
        Assert.False(seenByFirst.HasValue);
        Assert.Equal(first.Cache.Scope.ScopeSegment, second.Cache.Scope.ScopeSegment);
    }

    [Fact]
    public async Task Z05_SharedScope_NamespaceSeparatesSharedCaches()
    {
        var connection = TestEnvironment.RequireRedis();
        var sharedName = TestCache.NewApplicationId("shared");
        Action<RedisCacheOptions> Shared(string scopeNamespace) => options =>
        {
            options.Sharing = CacheSharing.Shared;
            options.SharedScopeName = sharedName;
            options.ApplicationId = null;
            options.Namespace = scopeNamespace;
        };

        await using var ordersA = await TestCache.CreateAsync(connection, Shared("orders"));
        await using var ordersB = await TestCache.CreateAsync(connection, Shared("orders"));
        await using var billing = await TestCache.CreateAsync(connection, Shared("billing"));

        await ordersA.Cache.SetAsync("k", "orders value", cancellationToken: Token);
        var seenBySameNamespace = await ordersB.Cache.GetAsync<string>("k", Token);
        var seenByOtherNamespace = await billing.Cache.GetAsync<string>("k", Token);
        await billing.Cache.InvalidateAllAsync(Token);
        var afterOtherNamespaceInvalidated = await ordersB.Cache.GetAsync<string>("k", Token);

        Assert.Equal("orders value", seenBySameNamespace.Value);
        Assert.False(seenByOtherNamespace.HasValue);
        Assert.Equal("orders value", afterOtherNamespaceInvalidated.Value);
        Assert.NotEqual(ordersA.Cache.Scope.ScopeSegment, billing.Cache.Scope.ScopeSegment);
        await ordersA.Maintenance.PurgeScopeAsync(cancellationToken: Token);
        await billing.Maintenance.PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task Z05_SharedScope_SchemaMismatchReadsAsMiss()
    {
        var connection = TestEnvironment.RequireRedis();
        var sharedName = TestCache.NewApplicationId("shared");
        Action<RedisCacheOptions> Shared(int schema) => options =>
        {
            options.Sharing = CacheSharing.Shared;
            options.SharedScopeName = sharedName;
            options.ApplicationId = null;
            options.SchemaVersion = schema;
        };

        await using var v1 = await TestCache.CreateAsync(connection, Shared(1));
        await using var v2 = await TestCache.CreateAsync(connection, Shared(2));

        await v1.Cache.SetAsync("shape", "version-1 shape", cancellationToken: Token);
        var readByV2 = await v2.Cache.GetAsync<string>("shape", Token);
        await v2.Cache.SetAsync("shape", "version-2 shape", cancellationToken: Token);
        var readByV1 = await v1.Cache.GetAsync<string>("shape", Token);

        Assert.False(readByV2.HasValue);
        Assert.Equal("version-1 shape", readByV1.Value);
    }

    [Fact]
    public async Task I14_TypeMismatch_ReadsAsMissInsteadOfThrowing()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        await test.Cache.SetAsync("typed", "a string", cancellationToken: Token);
        var asNumber = await test.Cache.GetAsync<int>("typed", Token);

        Assert.False(asNumber.HasValue);
    }

    [Fact]
    public async Task Z06_PrivateAndSharedCachesInOneApplication_BehaveIndependently()
    {
        var connection = TestEnvironment.RequireRedis();
        var applicationId = TestCache.NewApplicationId();
        var sharedName = TestCache.NewApplicationId("shared");
        await using var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.AddCache("private", options => { options.ConnectionString = connection; options.ApplicationId = applicationId; });
            builder.AddCache("shared", options => { options.ConnectionString = connection; options.Sharing = CacheSharing.Shared; options.SharedScopeName = sharedName; });
        });

        await runtime.GetCache("private").SetAsync("k", "private", cancellationToken: Token);
        await runtime.GetCache("shared").SetAsync("k", "shared", cancellationToken: Token);
        await runtime.GetCache("shared").InvalidateAllAsync(Token);

        Assert.Equal("private", (await runtime.GetCache("private").GetAsync<string>("k", Token)).Value);
        Assert.False((await runtime.GetCache("shared").GetAsync<string>("k", Token)).HasValue);
        await runtime.GetMaintenance("private").PurgeScopeAsync(cancellationToken: Token);
        await runtime.GetMaintenance("shared").PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task Z09_PurgeScope_DeletesOnlyItsOwnKeys()
    {
        var connection = TestEnvironment.RequireRedis();
        await using var target = await TestCache.CreateAsync(connection);
        await using var neighbour = await TestCache.CreateAsync(connection);
        var unrelatedKey = "unrelated:" + Guid.NewGuid().ToString("N");
        await target.Database.StringSetAsync(unrelatedKey, "keep me");
        for (var i = 0; i < 50; i++)
        {
            await target.Cache.SetAsync("k" + i, i, new CacheEntryOptions { Tags = new[] { "t" + (i % 3) } }, Token);
        }

        await neighbour.Cache.SetAsync("k0", "neighbour", cancellationToken: Token);

        var purge = await target.Maintenance.PurgeScopeAsync(cancellationToken: Token);
        var remaining = await target.ScopeKeysAsync();

        // §9.15 step 4: tag and epoch version keys are kept on purpose (they expire on their own); nothing else may remain.
        Assert.True(purge.Completed);
        Assert.True(purge.KeysDeleted >= 50, "Deleted " + purge.KeysDeleted);
        Assert.All(remaining, key => Assert.Matches(":(t|ep|tep):\\{", key));
        Assert.Equal("keep me", (string?)await target.Database.StringGetAsync(unrelatedKey));
        Assert.Equal("neighbour", (await neighbour.Cache.GetAsync<string>("k0", Token)).Value);
        await target.Database.KeyDeleteAsync(unrelatedKey);
    }

    [Fact]
    public async Task Z09_TenantPurge_LeavesOtherTenantsAndRootEntries()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.ForTenant("gone").SetAsync("k", "gone", cancellationToken: Token);
        await test.Cache.ForTenant("stays").SetAsync("k", "stays", cancellationToken: Token);
        await test.Cache.SetAsync("root", "root", cancellationToken: Token);

        await test.Maintenance.PurgeScopeAsync("gone", Token);

        Assert.False((await test.Cache.ForTenant("gone").GetAsync<string>("k", Token)).HasValue);
        Assert.Equal("stays", (await test.Cache.ForTenant("stays").GetAsync<string>("k", Token)).Value);
        Assert.Equal("root", (await test.Cache.GetAsync<string>("root", Token)).Value);
    }
}

/// <summary>Z-07 counts keys on the second server, so it never runs in parallel with the maxmemory tests.</summary>
[Trait("Category", "Redis")]
[Collection(SecondServerGroup.Name)]
public sealed class DedicatedInstanceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Z07_DedicatedInstances_SendNoCommandsToTheOtherServer()
    {
        var first = TestEnvironment.RequireRedis();
        var second = TestEnvironment.RequireSecondRedis();
        var applicationId = TestCache.NewApplicationId();
        await using var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.AddCache("primary", options => { options.ConnectionString = first; options.ApplicationId = applicationId; options.Namespace = "primary"; });
            builder.AddCache("sessions", options => { options.ConnectionString = second; options.ApplicationId = applicationId; options.Namespace = "sessions"; });
        });
        await using var secondInspector = await ConnectionMultiplexer.ConnectAsync(second + ",allowAdmin=true");
        var server = secondInspector.GetServer(secondInspector.GetEndPoints()[0]);
        var keysBefore = await server.DatabaseSizeAsync();

        await runtime.GetCache("primary").SetAsync("k", "v", cancellationToken: Token);
        await runtime.GetCache("primary").InvalidateAllAsync(Token);
        var keysAfterPrimaryOnly = await server.DatabaseSizeAsync();
        await runtime.GetCache("sessions").SetAsync("k", "v", cancellationToken: Token);

        Assert.Equal(keysBefore, keysAfterPrimaryOnly);
        Assert.True(await server.DatabaseSizeAsync() > keysBefore);
        await runtime.GetMaintenance("primary").PurgeScopeAsync(cancellationToken: Token);
        await runtime.GetMaintenance("sessions").PurgeScopeAsync(cancellationToken: Token);
    }
}
