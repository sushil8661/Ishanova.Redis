namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>One monotonic budget for capture, source queue, factory, encoding and final write admission.</summary>
internal readonly struct LoadDeadline
{
    private readonly TimeProvider? _clock;
    private readonly long _start;
    private readonly TimeSpan _budget;

    public LoadDeadline(CacheContext context, TimeSpan factoryTimeout)
    {
        _clock = context.TimeProvider;
        _start = _clock.GetTimestamp();
        _budget = context.LeaseTtl(factoryTimeout);
    }

    // Direct Set and initialization have no read-through budget.
    public bool IsActive => _clock is not null;

    public TimeSpan Remaining => _clock is null ? TimeSpan.MaxValue : _budget - _clock.GetElapsedTime(_start);

    public bool Expired => Remaining <= TimeSpan.Zero;
}
