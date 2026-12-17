namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>
/// The timeout bound (defect: calls overran the configured timeout by up to about 1 s). Runs alone: with every other
/// test running in parallel on .NET Framework, one call in five once took 1.8 s because the thread pool was starved,
/// which delays any timeout callback. That case is a documented limitation, not what this test measures.
/// </summary>
[Trait("Category", "FaultInjection")]
[Collection(IsolatedGroup.Name)]
public sealed class TimeoutBoundTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X23_StalledConnection_CallsReturnWithinTheTimeoutPlusASmallMargin()
    {
        await using var proxy = await Toxiproxy.CreateAsync();
        await using var test = await TestCache.CreateAsync(
            proxy.ConnectionString + ",syncTimeout=500,asyncTimeout=500",
            o => o.CircuitBreaker = new CircuitBreakerOptions { ConsecutiveFailureThreshold = 1_000, FailureRatioThreshold = 0 });
        await test.Cache.SetAsync("k", "v", cancellationToken: Token);

        await proxy.AddLatencyAsync(10_000);
        var durations = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var read = await test.Cache.GetAsync<string>("k", Token);
            durations.Add(started.Elapsed);
            Assert.False(read.IsCacheAvailable);
        }

        await proxy.RemoveToxicAsync("latency");

        // Before the heartbeat fix, timeouts were only detected on a 1 s timer, so calls took up to ~1.5 s.
        Assert.All(durations, d => Assert.True(d < TimeSpan.FromMilliseconds(900), "A call took " + d.TotalMilliseconds + " ms with a 500 ms timeout."));
    }
}
