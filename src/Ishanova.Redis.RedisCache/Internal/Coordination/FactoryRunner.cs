using System.Runtime.ExceptionServices;
using Ishanova.Redis.RedisCache.Internal.Diagnostics;
using Ishanova.Redis.RedisCache.Internal.Resilience;

namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>The outcome of one factory call.</summary>
internal sealed class FactoryRun<T>
{
    private FactoryRun(T? result, int durationMs, bool timedOut, ExceptionDispatchInfo? error)
    {
        Result = result;
        DurationMs = durationMs;
        TimedOut = timedOut;
        Error = error;
    }

    public T? Result { get; }

    public int DurationMs { get; }

    public bool TimedOut { get; }

    public ExceptionDispatchInfo? Error { get; }

    public bool Succeeded => !TimedOut && Error is null;

    public static FactoryRun<T> Success(T result, int durationMs) => new(result, durationMs, false, null);

    public static FactoryRun<T> Timeout() => new(default, 0, true, null);

    public static FactoryRun<T> Failure(ExceptionDispatchInfo error) => new(default, 0, false, error);

    /// <summary>Rethrows the failure: <see cref="CacheFactoryTimeoutException"/> for a timeout, otherwise the factory's own exception.</summary>
    public Exception ThrowFailure(TimeSpan timeout)
    {
        if (TimedOut)
        {
            throw new CacheFactoryTimeoutException(timeout);
        }

        Error!.Throw();
        return new InvalidOperationException("Unreachable: the factory exception was rethrown.");
    }
}

/// <summary>
/// Calls data-source factories under the source concurrency limit and the factory timeout (§9.2, §12.3). A result that
/// arrives after the timeout is discarded and never written; only its failure is logged. Factory exceptions are
/// returned, never cached.
/// </summary>
internal sealed class FactoryRunner
{
    private readonly CacheContext _context;

    public FactoryRunner(CacheContext context)
    {
        _context = context;
    }

    /// <param name="factory">Starts the factory with a token that is cancelled at the timeout or on shutdown.</param>
    /// <param name="timeout">The factory timeout.</param>
    /// <param name="trigger">The metric tag: foreground, background or early.</param>
    /// <param name="logKey">The key whose hash identifies the call in logs.</param>
    public async Task<FactoryRun<T>> RunAsync<T>(Func<CancellationToken, ValueTask<T>> factory, TimeSpan timeout, string trigger, string logKey)
    {
        var slot = await _context.SourceLimiter.AcquireAsync(_context.Redis.IsDegraded, _context.ShutdownToken).ConfigureAwait(false);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(_context.ShutdownToken);
        long started;
        Task<T> factoryTask;
        try
        {
            _context.Metrics.FactoryCall(trigger);
            timeoutSource.CancelAfter(timeout);
            started = _context.TimeProvider.GetTimestamp();
            factoryTask = Start(factory, timeoutSource.Token);
        }
        catch
        {
            slot.Dispose();
            throw;
        }

        // The slot belongs to the factory, not to this wait: a factory that outlives its timeout keeps its slot until it
        // really finishes, so the source concurrency limit also counts abandoned calls (P1-06). Released exactly once.
        ReleaseWhenFinished(factoryTask, slot);

        if (!await CompletesBeforeCancellationAsync(factoryTask, timeoutSource.Token).ConfigureAwait(false))
        {
            _context.ShutdownToken.ThrowIfCancellationRequested();
            ObserveLateResult(factoryTask, timeout, logKey);
            return FactoryRun<T>.Timeout();
        }

        // A factory can block synchronously past its deadline and then complete successfully. Its token is cancelled by
        // a timer that can itself be delayed, so check the monotonic clock independently (P1-05).
        if (timeoutSource.IsCancellationRequested || _context.TimeProvider.GetElapsedTime(started) >= timeout)
        {
            _context.ShutdownToken.ThrowIfCancellationRequested();
            ObserveLateResult(factoryTask, timeout, logKey);
            return FactoryRun<T>.Timeout();
        }

        var duration = _context.TimeProvider.GetElapsedTime(started);
        _context.Metrics.FactoryDuration(duration);
        try
        {
            var result = await factoryTask.ConfigureAwait(false);
            return FactoryRun<T>.Success(result, (int)Math.Min(int.MaxValue, duration.TotalMilliseconds));
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !_context.ShutdownToken.IsCancellationRequested)
        {
            return FactoryRun<T>.Timeout();
        }
        catch (Exception exception)
        {
            return FactoryRun<T>.Failure(ExceptionDispatchInfo.Capture(exception));
        }
    }

    private static void ReleaseWhenFinished<T>(Task<T> factoryTask, SourceSlot slot) =>
        _ = factoryTask.ContinueWith(
            static (_, state) => ((SourceSlot)state!).Dispose(),
            slot,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static Task<T> Start<T>(Func<CancellationToken, ValueTask<T>> factory, CancellationToken cancellationToken)
    {
        try
        {
            return factory(cancellationToken).AsTask();
        }
        catch (Exception exception)
        {
            // A factory that throws synchronously is treated like one that faults asynchronously.
            return Task.FromException<T>(exception);
        }
    }

    private static async Task<bool> CompletesBeforeCancellationAsync(Task task, CancellationToken cancellationToken)
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled))
        {
            var first = await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
            return first == task;
        }
    }

    private void ObserveLateResult<T>(Task<T> factoryTask, TimeSpan timeout, string logKey)
    {
        var keyHash = LogKey.Hash(logKey);
        Log.FactoryTimedOut(_context.Logger, _context.Name, keyHash, timeout);
        _ = factoryTask.ContinueWith(
            static (task, state) =>
            {
                var (context, hash) = ((CacheContext, string))state!;
                var failure = task.Exception!.GetBaseException();
                Log.LateFactoryFailure(context.Logger, context.Name, hash, failure);
            },
            (_context, keyHash),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
