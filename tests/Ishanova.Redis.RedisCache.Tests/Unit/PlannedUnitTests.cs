using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Resilience;

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>Planned unit tests that had no implementation yet (ARCHITECTURE.md §16): U-05, U-07, U-09.</summary>
public sealed class PlannedUnitTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- U-05: probabilistic early refresh (XFetch) ----

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(100, 0.0)]
    [InlineData(100, -1.0)]
    public void U05_EarlyRefresh_IsNeverTriggeredWhenDisabledOrWithoutAFactoryDuration(int factoryMs, double beta)
    {
        for (var i = 0; i < 10_000; i++)
        {
            Assert.False(EarlyRefreshPolicy.ShouldRefresh(remainingMs: 1, factoryMs, beta));
        }
    }

    [Fact]
    public void U05_EarlyRefresh_ProbabilityIncreasesTowardExpiry()
    {
        static double Rate(long remainingMs)
        {
            var hits = 0;
            for (var i = 0; i < 20_000; i++)
            {
                if (EarlyRefreshPolicy.ShouldRefresh(remainingMs, lastFactoryDurationMs: 100, beta: 1.0))
                {
                    hits++;
                }
            }

            return hits / 20_000.0;
        }

        var far = Rate(1_000);
        var middle = Rate(200);
        var near = Rate(10);

        // P(refresh) = exp(-remaining / (duration * beta)): about 0.00005, 0.135 and 0.905.
        Assert.True(far < 0.01, "far " + far);
        Assert.InRange(middle, 0.10, 0.17);
        Assert.InRange(near, 0.88, 0.93);
        Assert.True(far < middle && middle < near);
    }

    // ---- U-07: re-entrance ----

    [Fact]
    public async Task U07_Reentrance_DirectAndIndirectCyclesThrow_ParallelSiblingsDoNot()
    {
        await Task.Run(() =>
        {
            ReentrancyGuard.MarkLoading("a");
            Assert.Throws<CacheReentrancyException>(() => ReentrancyGuard.ThrowIfLoading("a", "a"));
            ReentrancyGuard.MarkLoading("b");
            Assert.Throws<CacheReentrancyException>(() => ReentrancyGuard.ThrowIfLoading("a", "a"));
            ReentrancyGuard.ThrowIfLoading("c", "c");
        }, Token);

        // Another flow (a parallel sibling) does not inherit the frames.
        await Task.Run(() => ReentrancyGuard.ThrowIfLoading("a", "a"), Token);
    }

    // ---- U-09: source concurrency limiter ----

    [Fact]
    public async Task U09_Limiter_CapsConcurrencyAndTimesOutTheQueue()
    {
        var limiter = new SourceConcurrencyLimiter(
            new SourceConcurrencyOptions { MaxConcurrentFactoryCalls = 2, MaxConcurrentFactoryCallsWhileDegraded = 1, QueueTimeout = TimeSpan.FromMilliseconds(200) },
            Metrics());

        var first = await limiter.AcquireAsync(degraded: false, Token);
        var second = await limiter.AcquireAsync(degraded: false, Token);
        var overloaded = await Record.ExceptionAsync(async () => await limiter.AcquireAsync(degraded: false, Token));
        first.Dispose();
        var third = await limiter.AcquireAsync(degraded: false, Token);
        second.Dispose();
        third.Dispose();

        var degraded = await limiter.AcquireAsync(degraded: true, Token);
        var degradedOverloaded = await Record.ExceptionAsync(async () => await limiter.AcquireAsync(degraded: true, Token));
        degraded.Dispose();

        Assert.IsType<CacheSourceOverloadedException>(overloaded);
        Assert.IsType<CacheSourceOverloadedException>(degradedOverloaded);
    }

    [Fact]
    public async Task U09_Limiter_WithoutAHealthyCap_NeverWaits()
    {
        var limiter = new SourceConcurrencyLimiter(new SourceConcurrencyOptions { MaxConcurrentFactoryCalls = null }, Metrics());

        var slots = new List<SourceSlot>();
        for (var i = 0; i < 1_000; i++)
        {
            slots.Add(await limiter.AcquireAsync(degraded: false, Token));
        }

        slots.ForEach(slot => slot.Dispose());
    }

    private static CacheMetrics Metrics() => new("test", CacheSharing.Isolated, () => 0, () => 0, () => 0);
}
