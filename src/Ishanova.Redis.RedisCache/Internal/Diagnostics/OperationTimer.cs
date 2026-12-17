namespace Ishanova.Redis.RedisCache.Internal.Diagnostics;

/// <summary>Records one public operation's duration in <c>cache.operation.duration</c>. A struct, so timing allocates nothing.</summary>
internal readonly struct OperationTimer
{
    private readonly CacheMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly string _operation;
    private readonly long _started;

    public OperationTimer(CacheMetrics metrics, TimeProvider timeProvider, string operation)
    {
        _metrics = metrics;
        _timeProvider = timeProvider;
        _operation = operation;
        _started = timeProvider.GetTimestamp();
    }

    public void Stop() => _metrics.OperationDuration(_operation, _timeProvider.GetElapsedTime(_started));
}
