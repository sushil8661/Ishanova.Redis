using Microsoft.Extensions.Logging;

namespace Ishanova.Redis.RedisCache.Internal.Diagnostics;

/// <summary>
/// Observes fire-and-forget tasks (connection wiring, startup checks, failover replay, capability re-checks), so an
/// unexpected exception in background work is logged and counted instead of disappearing into
/// <see cref="TaskScheduler.UnobservedTaskException"/>. Background work never throws into the application.
/// </summary>
internal sealed class BackgroundWork
{
    private readonly ILogger _logger;
    private readonly string _cacheName;
    private readonly Action<string> _countFailure;

    public BackgroundWork(ILogger logger, string cacheName, Action<string> countFailure)
    {
        _logger = logger;
        _cacheName = cacheName;
        _countFailure = countFailure;
    }

    /// <summary>Lets <paramref name="task"/> run unawaited and reports it if it faults.</summary>
    /// <param name="task">The started background task.</param>
    /// <param name="operation">A fixed operation name for logs and the <c>cache.background.failures</c> metric.</param>
    public void Observe(Task task, string operation)
    {
        if (task.IsCompleted)
        {
            Report(task, operation);
            return;
        }

        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var (self, name) = ((BackgroundWork, string))state!;
                self.Report(completed, name);
            },
            (this, operation),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Starts <paramref name="work"/> on the thread pool and observes it.</summary>
    public void Run(Func<Task> work, string operation) => Observe(Task.Run(work, CancellationToken.None), operation);

    private void Report(Task task, string operation)
    {
        if (!task.IsFaulted)
        {
            return;
        }

        var exception = task.Exception!.GetBaseException();
        if (exception is OperationCanceledException or ObjectDisposedException)
        {
            // Shutdown: the cache was stopped or disposed while the work ran.
            return;
        }

        _countFailure(operation);
        Log.BackgroundOperationFailed(_logger, _cacheName, operation, exception);
    }
}
