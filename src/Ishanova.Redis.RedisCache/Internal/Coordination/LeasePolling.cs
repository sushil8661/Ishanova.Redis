using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>How a wait for another process's load ended.</summary>
internal enum LeaseWaitOutcome
{
    /// <summary>The other load published a usable result.</summary>
    Published,

    /// <summary>The lease disappeared without a usable result: its holder failed, timed out or crashed.</summary>
    Released,

    /// <summary>The wait reached <c>LockWaitTimeout</c>.</summary>
    TimedOut,
}

/// <summary>The result of <see cref="LeasePolling.WaitAsync{TRead}"/>.</summary>
internal readonly struct LeaseWait<TRead>
    where TRead : class
{
    public LeaseWait(LeaseWaitOutcome outcome, TRead? read)
    {
        Outcome = outcome;
        Read = read;
    }

    public LeaseWaitOutcome Outcome { get; }

    /// <summary>The usable read when <see cref="Outcome"/> is <see cref="LeaseWaitOutcome.Published"/>.</summary>
    public TRead? Read { get; }
}

/// <summary>
/// Waits for another process that holds a lease to publish its result (§10.6): polls from 10 ms, doubling to 200 ms,
/// with ±20% jitter so waiters do not poll in lockstep. Each poll reads the entry and checks the lease together. The
/// wait ends as soon as a usable result appears or the lease is gone (the holder failed), so waiters never sit out a
/// failed load; it gives up at <c>LockWaitTimeout</c>.
/// </summary>
internal static class LeasePolling
{
    private static readonly TimeSpan s_initialDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan s_maxDelay = TimeSpan.FromMilliseconds(200);
    private const double JitterRatio = 0.2;

    /// <param name="read">Reads the current state.</param>
    /// <param name="isLeaseHeld">Whether the lease still exists; a failed check counts as held.</param>
    /// <param name="isUsable">Whether a read can be returned instead of loading.</param>
    /// <param name="observe">Receives every unusable read, so the caller can keep the latest observed state.</param>
    /// <param name="timeout">The longest time to wait.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="cancellationToken">Stops waiting (shutdown).</param>
    public static async Task<LeaseWait<TRead>> WaitAsync<TRead>(
        Func<Task<TRead>> read,
        Func<Task<bool>> isLeaseHeld,
        Func<TRead, bool> isUsable,
        Action<TRead> observe,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
        where TRead : class
    {
        var started = timeProvider.GetTimestamp();
        var delay = s_initialDelay;
        while (timeProvider.GetElapsedTime(started) < timeout)
        {
            await Task.Delay(Jittered(delay), cancellationToken).ConfigureAwait(false);

            // Both commands are sent before either is awaited, so a poll costs one round trip. The read is checked first:
            // a holder publishes its value before releasing the lease, so "released" with no value means it failed.
            var currentTask = read();
            var heldTask = isLeaseHeld();
            var current = await currentTask.ConfigureAwait(false);
            var held = await heldTask.ConfigureAwait(false);
            if (isUsable(current))
            {
                return new LeaseWait<TRead>(LeaseWaitOutcome.Published, current);
            }

            observe(current);
            if (!held)
            {
                return new LeaseWait<TRead>(LeaseWaitOutcome.Released, null);
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, s_maxDelay.Ticks));
        }

        return new LeaseWait<TRead>(LeaseWaitOutcome.TimedOut, null);
    }

    private static TimeSpan Jittered(TimeSpan delay)
    {
        var factor = 1.0 + (((ThreadSafeRandom.NextDouble() * 2) - 1) * JitterRatio);
        return TimeSpan.FromTicks((long)(delay.Ticks * factor));
    }
}
