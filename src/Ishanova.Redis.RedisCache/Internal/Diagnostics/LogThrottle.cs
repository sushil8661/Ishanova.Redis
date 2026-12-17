namespace Ishanova.Redis.RedisCache.Internal.Diagnostics;

/// <summary>
/// Lets one log message through per interval, so a persistent problem (a corrupted key read on every request, a
/// misconfigured server) cannot flood the logs. Callers still count every occurrence in metrics.
/// </summary>
internal sealed class LogThrottle
{
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _interval;
    private long _lastLogged;

    public LogThrottle(TimeProvider timeProvider, TimeSpan interval)
    {
        _timeProvider = timeProvider;
        _interval = interval;
    }

    /// <summary>Returns <see langword="true"/> for at most one caller per interval.</summary>
    public bool TryEnter()
    {
        var now = _timeProvider.GetTimestamp();
        var last = Interlocked.Read(ref _lastLogged);
        return (last == 0 || _timeProvider.GetElapsedTime(last, now) >= _interval)
            && Interlocked.CompareExchange(ref _lastLogged, now, last) == last;
    }
}
