namespace Ishanova.Redis.RedisCache.Internal.Compatibility;

/// <summary>Lets a caller stop waiting for a read it no longer needs (E-12).</summary>
internal static class ValueTaskCancellation
{
    /// <summary>
    /// Completes with the task's result, or throws <see cref="OperationCanceledException"/> when
    /// <paramref name="cancellationToken"/> is cancelled first. The underlying read keeps running; reads have no effect
    /// that cancellation would need to undo. Costs nothing when the token cannot be cancelled or the task already finished.
    /// </summary>
    public static ValueTask<T> WaitAsync<T>(this ValueTask<T> task, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled || task.IsCompleted)
        {
            return task;
        }

        return new ValueTask<T>(task.AsTask().WaitAsync(cancellationToken));
    }
}
