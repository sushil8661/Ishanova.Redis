#if !NET8_0_OR_GREATER
// Declared in the BCL namespace so call sites use the same `task.WaitAsync(token)` syntax on every target,
// without conditional using directives outside Internal/Compatibility (§1.7.4).
namespace System.Threading.Tasks;

/// <summary>
/// Polyfill for <c>Task.WaitAsync(CancellationToken)</c>, which .NET Framework and netstandard2.0 lack.
/// On net8.0 the inbox instance method is used instead, so call sites are identical on every target.
/// </summary>
internal static class TaskWaitExtensions
{
    /// <summary>Waits for <paramref name="task"/> until it completes or <paramref name="cancellationToken"/> is cancelled.</summary>
    /// <remarks>Cancellation abandons only this wait; the task itself keeps running (§10.1).</remarks>
    public static async Task WaitAsync(this Task task, CancellationToken cancellationToken)
    {
        if (task.IsCompleted || !cancellationToken.CanBeCanceled)
        {
            await task.ConfigureAwait(false);
            return;
        }

        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled))
        {
            var first = await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
            if (first != task)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        await task.ConfigureAwait(false);
    }

    /// <summary>Waits for <paramref name="task"/> until it completes or <paramref name="cancellationToken"/> is cancelled.</summary>
    public static async Task<T> WaitAsync<T>(this Task<T> task, CancellationToken cancellationToken)
    {
        await ((Task)task).WaitAsync(cancellationToken).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }
}
#endif
