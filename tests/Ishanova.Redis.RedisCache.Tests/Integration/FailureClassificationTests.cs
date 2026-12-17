namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// Real-server failure classification: refused credentials, missing ACL permissions, an unreachable endpoint and a
/// stalled connection (timeout bound). Every failure must be reported as one, never as a success.
/// </summary>
[Trait("Category", "Redis")]
public sealed class FailureClassificationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string FastTimeouts = ",abortConnect=false,connectTimeout=500,syncTimeout=500,asyncTimeout=500,connectRetry=0";

    [Fact]
    [Trait("Category", "RedisAuthRequired")]
    public async Task X20_WrongPassword_IsReportedAsAuthenticationFailed_AndOpensTheCircuitAtOnce()
    {
        // Needs a server whose default user is disabled: when the default user is enabled without a password, Redis
        // refuses the AUTH but the connection stays usable as "default", so every command (correctly) succeeds.
        var (endpoint, _, _) = TestEnvironment.RequireAuthRequiredRedis();
        await using var test = await TestCache.CreateAsync(
            endpoint + ",user=nobody-" + Guid.NewGuid().ToString("N")[..8] + ",password=wrong-password" + FastTimeouts,
            o => o.CircuitBreaker = new CircuitBreakerOptions { BreakDuration = TimeSpan.FromMinutes(1) });
        var transitions = new List<CacheEvent>();
        using var subscription = test.Cache.Events.Subscribe(CacheEventTypes.CircuitStateChanged, e => { lock (transitions) { transitions.Add(e); } });

        var read = await test.Cache.GetAsync<string>("k", Token);
        var write = await test.Cache.SetAsync("k", "v", cancellationToken: Token);
        var second = await test.Cache.GetAsync<string>("k", Token);
        var removal = await Record.ExceptionAsync(async () => await test.Cache.RemoveAsync("k", Token));
        var health = await test.Maintenance.CheckHealthAsync(Token);
        var detail = "read=" + read.Failure + " write=" + write.Status + "/" + write.FailureReason + " second=" + second.Failure
            + " health=" + health.Status + "/" + health.Failure + " (" + health.Description + ")";

        Assert.False(read.HasValue);
        Assert.True(read.Failure is CacheFailureReason.AuthenticationFailed or CacheFailureReason.CircuitOpen, detail);
        Assert.False(write.IsSuccess, detail);
        Assert.Equal(CacheFailureReason.CircuitOpen, second.Failure);
        Assert.IsType<CacheUnavailableException>(removal);
        Assert.Equal(CacheHealthStatus.Unhealthy, health.Status);
        await FeatureTests.WaitUntilAsync(() => Task.FromResult(transitions.Count > 0));
        Assert.Equal("AuthenticationFailed", transitions[0].Status);
    }

    [Fact]
    public async Task X21_MissingPermissions_AreReportedAsPermissionDenied_ForReadsWritesAndHealth()
    {
        var connection = TestEnvironment.RequireRedis();
        var user = "noperm-" + Guid.NewGuid().ToString("N")[..8];
        await using var admin = await ConnectionMultiplexer.ConnectAsync(connection + ",allowAdmin=true");

        // May connect and PING, but has no key access and no scripting.
        await admin.GetDatabase().ExecuteAsync("ACL", "SETUSER", user, "on", ">pw", "resetkeys", "resetchannels", "-@all", "+@connection", "+info", "+time");
        try
        {
            await using var test = await TestCache.CreateAsync(connection + ",user=" + user + ",password=pw,tiebreaker=,configChannel=" + FastTimeouts);

            var read = await test.Cache.GetAsync<string>("k", Token);
            var write = await test.Cache.SetAsync("k", "v", cancellationToken: Token);
            var removal = await Record.ExceptionAsync(async () => await test.Cache.RemoveAsync("k", Token));
            var health = await test.Maintenance.CheckHealthAsync(Token);

            Assert.Equal(CacheFailureReason.PermissionDenied, read.Failure);
            Assert.Equal(CacheWriteStatus.Failed, write.Status);
            Assert.Equal(CacheWriteFailureReason.PermissionDenied, write.FailureReason);
            Assert.IsType<CacheUnavailableException>(removal);
            Assert.Equal(CacheHealthStatus.Unhealthy, health.Status);
            Assert.Equal(CacheFailureReason.PermissionDenied, health.Failure);
        }
        finally
        {
            await admin.GetDatabase().ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    [Fact]
    public async Task X22_UnreachableEndpoint_IsAMissWithAFailure_AndRemovesThrow()
    {
        await using var test = await TestCache.CreateAsync("127.0.0.1:1" + FastTimeouts);

        var read = await test.Cache.GetAsync<string>("k", Token);
        var exists = await Record.ExceptionAsync(async () => await test.Cache.ExistsAsync("k", Token));
        var loaded = await test.Cache.GetOrCreateAsync("k", _ => new ValueTask<string>("from source"), cancellationToken: Token);
        var write = await test.Cache.SetAsync("k", "v", cancellationToken: Token);
        var removal = await Record.ExceptionAsync(async () => await test.Cache.RemoveAsync("k", Token));
        var invalidation = await Record.ExceptionAsync(async () => await test.Cache.InvalidateTagAsync("t", Token));
        var health = await test.Maintenance.CheckHealthAsync(Token);

        Assert.False(read.HasValue);
        Assert.False(read.IsCacheAvailable);
        Assert.IsType<CacheUnavailableException>(exists);
        Assert.Equal("from source", loaded.Value);
        Assert.Equal(CacheValueSource.Factory, loaded.Source);
        Assert.False(write.IsSuccess);
        Assert.IsType<CacheUnavailableException>(removal);
        Assert.IsType<CacheUnavailableException>(invalidation);
        Assert.Equal(CacheHealthStatus.Unhealthy, health.Status);
    }

}
