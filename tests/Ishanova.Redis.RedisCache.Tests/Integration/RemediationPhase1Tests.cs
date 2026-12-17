using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>Regression tests for remediation phase 1: P1-01, P1-04, P1-09, P3-01 (P3-02 is in the unit tests).</summary>
public sealed class RemediationPhase1Tests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SemanticCacheRequest Q(string text) => new(text, "model-a");

    [Fact]
    public async Task R101_SemanticRootInvalidateAll_RespectsRequireTenant()
    {
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId();
        await using var runtime = IshanovaRedisCache.Create(builder =>
            builder.AddCache(options => { options.ConnectionString = connection; options.ApplicationId = id; options.RequireTenant = true; })
                .AddSemanticCache(options => options.AllowSemanticSearch = false));
        var root = runtime.GetSemanticCache(string.Empty);
        var tenantA = root.ForTenant("a");
        var tenantB = root.ForTenant("b");
        await tenantA.SetAsync(Q("q"), "A", cancellationToken: Token);
        await tenantB.SetAsync(Q("q"), "B", cancellationToken: Token);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await root.InvalidateAllAsync(CacheInvalidationMode.Hard, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await root.InvalidateAllAsync(CacheInvalidationMode.Soft, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await root.InvalidateAllAsync(Token));
        var aAfterRootAttempts = await tenantA.GetAsync<string>(Q("q"), cancellationToken: Token);
        var bAfterRootAttempts = await tenantB.GetAsync<string>(Q("q"), cancellationToken: Token);
        await tenantA.InvalidateAllAsync(Token);
        var aAfterTenantInvalidation = await tenantA.GetAsync<string>(Q("q"), cancellationToken: Token);
        var bAfterTenantInvalidation = await tenantB.GetAsync<string>(Q("q"), cancellationToken: Token);

        Assert.Equal(CacheResultStatus.Hit, aAfterRootAttempts.Status);
        Assert.Equal(CacheResultStatus.Hit, bAfterRootAttempts.Status);
        Assert.False(aAfterTenantInvalidation.HasValue);
        Assert.Equal("B", bAfterTenantInvalidation.Value);
        Assert.Equal(CacheResultStatus.Hit, bAfterTenantInvalidation.Status);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task R102_FunctionalUpdate_RejectsSourceVersion_BeforeCallingTheFunction()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.Cache.SetAsync("counter", 0, cancellationToken: Token);
        var calls = 0;
        var withVersion = new CacheEntryOptions { SourceVersion = 3 };

        await Assert.ThrowsAsync<ArgumentException>(async () => await test.Cache.UpdateAsync<int>("counter", value => { calls++; return value + 1; }, withVersion, Token));
        Assert.Throws<ArgumentException>(() => test.Cache.Update<int>("counter", value => { calls++; return value + 1; }, withVersion));

        Assert.Equal(0, calls);
        Assert.Equal(0, (await test.Cache.GetAsync<int>("counter", Token)).Value);
    }

    [Fact]
    public async Task R103_FunctionalUpdate_RetriesAfterAConcurrentWrite_AndKeepsIt()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());
        await test.ConnectAsync();
        await test.Cache.SetAsync("counter", 0, cancellationToken: Token);
        var calls = 0;

        var result = await test.Cache.UpdateAsync<int>("counter", value =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                // A concurrent writer stores 10 after the update read 0 and before it writes.
                test.Cache.Set("counter", 10);
            }

            return value + 1;
        }, cancellationToken: Token);

        Assert.Equal(CacheWriteStatus.Written, result.Status);
        Assert.Equal(2, calls);
        Assert.Equal(11, (await test.Cache.GetAsync<int>("counter", Token)).Value);
    }

    [Fact]
    public async Task R104_Set_KeepsItsSourceVersionOrdering()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis());

        var newer = await test.Cache.SetAsync("row", "v2", new CacheEntryOptions { SourceVersion = 2 }, Token);
        var older = await test.Cache.SetAsync("row", "v1", new CacheEntryOptions { SourceVersion = 1 }, Token);

        Assert.Equal(CacheWriteStatus.Written, newer.Status);
        Assert.Equal(CacheWriteStatus.SupersededByNewerVersion, older.Status);
        Assert.Equal("v2", (await test.Cache.GetAsync<string>("row", Token)).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R105_DuplicateInitializationRecords_NeverPutKeysOrPromptsIntoLogsOrExceptions(bool hashKeys)
    {
        const string SecretKey = "customer-4417-ssn-123-45-6789";
        const string SecretPrompt = "what is the balance of account 9988776655";
        var logs = new CapturingLoggerFactory();
        var connection = TestEnvironment.RequireRedis();
        var id = TestCache.NewApplicationId();
        await using var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.UseLoggerFactory(logs);
            builder.AddCache(options => { options.ConnectionString = connection; options.ApplicationId = id; options.HashKeys = hashKeys; })
                .AddSemanticCache(options => options.AllowSemanticSearch = false);
        });

        var regular = await runtime.DefaultCache.InitializeAsync(
            CacheInitializationSource.FromRecords(new[] { new CacheInitializationRecord<int>(SecretKey, 1), new CacheInitializationRecord<int>(SecretKey, 2) }),
            new CacheInitializationOptions { Name = "dup", DuplicateKeys = CacheDuplicateKeyHandling.Fail },
            cancellationToken: Token);
        var semantic = await runtime.GetSemanticCache(string.Empty).InitializeAsync(
            new[] { new SemanticInitializationRecord<string>(Q(SecretPrompt), "x"), new SemanticInitializationRecord<string>(Q(SecretPrompt), "y") },
            new SemanticInitializationOptions { Name = "dup", DuplicateKeys = CacheDuplicateKeyHandling.Fail },
            cancellationToken: Token);

        Assert.Equal(CacheInitializationStatus.Failed, regular.Status);
        Assert.Equal(CacheInitializationStatus.Failed, semantic.Status);
        Assert.Contains("record 2", regular.Exception!.Message, StringComparison.Ordinal);
        Assert.Contains("record 2", semantic.Exception!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretKey, regular.Exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretPrompt, semantic.Exception.ToString(), StringComparison.Ordinal);
        Assert.Contains(logs.Records, record => record.Exceptions.Contains("duplicate key at record 2"));
        Assert.All(logs.AllText(), text =>
        {
            Assert.DoesNotContain(SecretKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain(SecretPrompt, text, StringComparison.Ordinal);
        });
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task R106_MaxTagsPerEntry255_RoundTripsAnEntryWith255Tags()
    {
        await using var test = await TestCache.CreateAsync(TestEnvironment.RequireRedis(), options => options.MaxTagsPerEntry = 255);
        var tags = Enumerable.Range(0, 255).Select(i => "t" + i).ToArray();

        var write = await test.Cache.SetAsync("many-tags", "v", new CacheEntryOptions { Tags = tags }, Token);
        var read = await test.Cache.GetAsync<string>("many-tags", Token);
        await test.Cache.InvalidateTagAsync("t254", Token);
        var afterInvalidation = await test.Cache.GetAsync<string>("many-tags", Token);

        Assert.True(write.IsSuccess);
        Assert.Equal("v", read.Value);
        Assert.False(afterInvalidation.HasValue);
    }
}
