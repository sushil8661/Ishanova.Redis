using Ishanova.Redis.RedisCache.Configuration;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>Regression unit tests for the remediation plan (no Redis needed).</summary>
public sealed class RemediationUnitTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(255, true)]
    [InlineData(256, false)]
    public void R301_MaxTagsPerEntry_IsLimitedToTheSnapshotFormat(int maxTags, bool valid)
    {
        var options = new RedisCacheOptions { ConnectionString = "127.0.0.1:6379", ApplicationId = "orders-api", MaxTagsPerEntry = maxTags };

        var result = new RedisCacheOptionsValidator().Validate(string.Empty, options);

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
        {
            Assert.Contains("MaxTagsPerEntry must be between 0 and 255", result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task R302_ZeroRefreshBackoff_RetriesAtOnce_AndReportsTheOriginalFailure()
    {
        var logs = new CapturingLoggerFactory();
        var metrics = new CacheMetrics("r302", CacheSharing.Isolated, () => 0, () => 0, () => 0);
        using var queue = new BackgroundRefreshQueue(1, TimeSpan.Zero, metrics, logs.CreateLogger("test"), "r302", CancellationToken.None);
        var runs = 0;

        // 1. A refresh that reports failure: no backoff marker, the slot is released, the key can refresh again at once.
        var failedResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TrySchedule("k", () => { Interlocked.Increment(ref runs); failedResult.TrySetResult(true); return Task.FromResult(false); });
        await WithinAsync(failedResult.Task);

        // 2. A refresh that throws: its own exception is logged (not an error from the backoff), the slot is released.
        var thrown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await ScheduleWhenSlotFreeAsync(queue, "k", () => { Interlocked.Increment(ref runs); thrown.TrySetResult(true); throw new InvalidOperationException("source down"); });
        await WithinAsync(thrown.Task);

        // 3. The slot comes back and the key is not backing off.
        var third = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await ScheduleWhenSlotFreeAsync(queue, "k", () => { Interlocked.Increment(ref runs); third.TrySetResult(true); return Task.FromResult(true); });
        await WithinAsync(third.Task);

        Assert.Equal(3, runs);
        Assert.False(queue.IsBackingOff("k"));
        await WaitForAsync(() => logs.Records.Any(record => record.Exceptions.Contains("source down")));
        Assert.DoesNotContain(logs.Records, record => record.Exceptions.Contains(nameof(ArgumentOutOfRangeException)));
    }

    /// <summary>Retries until the previous refresh has released its slot (the queue skips while full).</summary>
    private static async Task ScheduleWhenSlotFreeAsync(BackgroundRefreshQueue queue, string key, Func<Task<bool>> refresh)
    {
        var started = 0;
        Task<bool> Wrapped()
        {
            Interlocked.Exchange(ref started, 1);
            return refresh();
        }

        await WaitForAsync(() =>
        {
            if (Volatile.Read(ref started) == 0)
            {
                queue.TrySchedule(key, Wrapped);
            }

            return Volatile.Read(ref started) == 1;
        });
    }

    private static async Task WithinAsync(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10), Token));
        Assert.Same(task, finished);
        await task;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met within 10 s.");
            await Task.Delay(10, Token);
        }
    }
}
