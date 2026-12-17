using Ishanova.Redis.RedisCache.Configuration;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Resilience;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>U-06 (SingleFlight), U-08 (circuit breaker) and U-10 (option validation).</summary>
[Trait("Category", "Unit")]
public sealed class CoordinationAndValidationTests
{
    [Fact]
    public async Task U06_SingleFlight_RunsOneLoadForConcurrentCallers()
    {
        var flight = new SingleFlight();
        var loads = 0;
        var joins = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Load()
        {
            Interlocked.Increment(ref loads);
            await gate.Task;
            return "value";
        }

        var callers = Enumerable.Range(0, 50)
            .Select(_ => flight.RunAsync("key", Load, () => Interlocked.Increment(ref joins), CancellationToken.None))
            .ToArray();
        gate.SetResult(true);
        var results = await Task.WhenAll(callers);

        Assert.Equal(1, loads);
        Assert.Equal(49, joins);
        Assert.All(results, result => Assert.Equal("value", result));
    }

    [Fact]
    public async Task U06_SingleFlight_FansOutExceptionsAndStartsAFreshFlightAfterwards()
    {
        var flight = new SingleFlight();
        var attempts = 0;
        Task<string> Failing()
        {
            Interlocked.Increment(ref attempts);
            return Task.FromException<string>(new InvalidOperationException("load failed"));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => flight.RunAsync("key", Failing, () => { }, CancellationToken.None));
        var next = await flight.RunAsync("key", () => Task.FromResult("recovered"), () => { }, CancellationToken.None);

        Assert.Equal("recovered", next);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task U06_SingleFlight_CallerCancellationDoesNotCancelTheSharedLoad()
    {
        var flight = new SingleFlight();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = new CancellationTokenSource();

        var impatient = flight.RunAsync("key", () => gate.Task, () => { }, cancelled.Token);
        var patient = flight.RunAsync("key", () => gate.Task, () => { }, CancellationToken.None);
        cancelled.Cancel();

        // The cancelled caller must stop waiting while the shared load is still running. Completing the load only after
        // that keeps the test deterministic: a caller whose result arrives at the same moment as its cancellation may
        // legitimately receive either outcome.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);
        Assert.False(patient.IsCompleted);
        gate.SetResult("done");
        Assert.Equal("done", await patient);
    }

    /// <summary>A breaker with only the consecutive-failure rule (the ratio rule is tested separately).</summary>
    private static RedisCircuitBreaker Breaker(int threshold, TimeSpan breakDuration, TimeProvider time) =>
        new(new CircuitBreakerOptions { ConsecutiveFailureThreshold = threshold, BreakDuration = breakDuration, FailureRatioThreshold = 0 }, time, NullLogger.Instance, "test");

    [Fact]
    public void U08_CircuitBreaker_OpensAtThresholdAndAllowsOneProbeAfterBreak()
    {
        var time = new FakeTimeProvider();
        var breaker = Breaker(3, TimeSpan.FromSeconds(10), time);

        breaker.RecordFailure();
        breaker.RecordFailure();
        Assert.Equal(CircuitState.Closed, breaker.State);
        breaker.RecordFailure();
        Assert.Equal(CircuitState.Open, breaker.State);
        Assert.False(breaker.TryAcquirePermission());

        time.Advance(TimeSpan.FromSeconds(11));
        Assert.True(breaker.TryAcquirePermission());
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        Assert.False(breaker.TryAcquirePermission());

        breaker.RecordSuccess();
        Assert.Equal(CircuitState.Closed, breaker.State);
        Assert.True(breaker.TryAcquirePermission());
    }

    [Fact]
    public void U08_CircuitBreaker_FailedProbeReopens()
    {
        var time = new FakeTimeProvider();
        var breaker = Breaker(1, TimeSpan.FromSeconds(5), time);

        breaker.RecordFailure();
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(breaker.TryAcquirePermission());
        breaker.RecordFailure();

        Assert.Equal(CircuitState.Open, breaker.State);
        Assert.False(breaker.TryAcquirePermission());
    }

    [Fact]
    public void U08_CircuitBreaker_SuccessResetsTheFailureCount()
    {
        var breaker = Breaker(2, TimeSpan.FromSeconds(5), new FakeTimeProvider());

        breaker.RecordFailure();
        breaker.RecordSuccess();
        breaker.RecordFailure();

        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void U10_ValidOptions_PassValidation()
    {
        var result = new RedisCacheOptionsValidator().Validate("orders", ValidOptions());

        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void U10_InvalidOptions_AreRejectedWithAMessage(string expectedFragment, Action<RedisCacheOptions> breakIt)
    {
        var options = ValidOptions();
        breakIt(options);

        var result = new RedisCacheOptionsValidator().Validate(string.Empty, options);

        Assert.True(result.Failed);
        Assert.Contains(expectedFragment, result.FailureMessage, StringComparison.Ordinal);
    }

    public static TheoryData<string, Action<RedisCacheOptions>> InvalidOptions() => new()
    {
        { "ConnectionString", options => options.ConnectionString = null },
        { "ApplicationId", options => options.ApplicationId = "has space" },
        { "SharedScopeName", options => { options.Sharing = CacheSharing.Shared; options.SharedScopeName = null; } },
        { "SharedScopeName must be unset", options => options.SharedScopeName = "x" },
        { "ApplicationId must be unset when Sharing = Shared", options => { options.Sharing = CacheSharing.Shared; options.SharedScopeName = "x"; } },
        { "JitterRatio", options => options.JitterRatio = 0.9 },
        { "ScopeEpochShards", options => options.ScopeEpochShards = 0 },
        { "LocalCache.Enabled requires TagValidation = Bounded", options => options.LocalCache.Enabled = true },
        { "ExactLru.Capacity", options => options.ExactLru.Enabled = true },
        { "Reclaim.BatchSize", options => options.Reclaim.BatchSize = 0 },
        { "CircuitBreaker.ConsecutiveFailureThreshold", options => options.CircuitBreaker.ConsecutiveFailureThreshold = 0 },
    };

    private static RedisCacheOptions ValidOptions() => new()
    {
        ConnectionString = "127.0.0.1:6379",
        ApplicationId = "orders-api",
    };
}
