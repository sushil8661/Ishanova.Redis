namespace Ishanova.Redis.RedisCache;

/// <summary>The health of one named cache, as seen by this process.</summary>
public enum CacheHealthStatus
{
    /// <summary>Redis answered and the server supports every feature this cache uses.</summary>
    Healthy,

    /// <summary>
    /// Redis answered, but the cache is recovering: the circuit breaker is half-open, or the server capability check has
    /// not completed yet. Operations work; some may fall back to the data source.
    /// </summary>
    Degraded,

    /// <summary>
    /// Redis did not answer, the circuit breaker is open, or the server lacks a required capability. Reads fall back to
    /// the data source; removes and invalidations throw.
    /// </summary>
    Unhealthy,
}

/// <summary>The result of <see cref="IRedisCacheMaintenance.CheckHealthAsync"/>.</summary>
/// <param name="Status">The overall status.</param>
/// <param name="Description">A short human-readable explanation, free of keys, values and connection secrets.</param>
/// <param name="Latency">The round-trip time of the probe, when Redis answered.</param>
/// <param name="Failure">Why Redis could not be used, or <see cref="CacheFailureReason.None"/>.</param>
public sealed record CacheHealthReport(CacheHealthStatus Status, string Description, TimeSpan? Latency, CacheFailureReason Failure);
