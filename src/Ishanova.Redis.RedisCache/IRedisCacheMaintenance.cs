namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Explicit, heavy maintenance operations for operators, registered alongside each named cache (keyed the same way).
/// Never use these on request paths.
/// </summary>
public interface IRedisCacheMaintenance
{
    /// <summary>
    /// Physically deletes the keys of this cache's scope (or of one tenant) to reclaim memory immediately.
    /// </summary>
    /// <remarks>
    /// <para>First invalidates the scope (or tenant) logically, so readers stop seeing entries before deletion starts.
    /// Then walks the keyspace with cursor-based SCAN limited to the scope's key prefix, on every primary, and deletes
    /// matches with UNLINK, rate-limited by <c>Maintenance.PurgeMaxKeysPerSecond</c>. Never uses FLUSHDB, FLUSHALL or KEYS.</para>
    /// <para>Tag and epoch version keys are kept, so version tokens stay unique. Cost grows with the size of the whole
    /// Redis keyspace, because SCAN walks all of it.</para>
    /// </remarks>
    /// <param name="tenantId">When set, only that tenant's keys are deleted.</param>
    /// <param name="cancellationToken">Stops the purge between batches; the result reports <c>Completed = false</c>.</param>
    /// <exception cref="CacheInvalidationException">The logical invalidation that precedes deletion failed.</exception>
    /// <exception cref="CacheUnavailableException">Redis could not be reached.</exception>
    ValueTask<CachePurgeResult> PurgeScopeAsync(string? tenantId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Probes Redis with one PING and reports the cache's health: connection, circuit breaker and server capabilities.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for the probe.</param>
    /// <returns>The health report. Never throws because Redis is unavailable; that is reported as <see cref="CacheHealthStatus.Unhealthy"/>.</returns>
    /// <remarks>
    /// Cost: one round trip. The probe passes through the circuit breaker like any command, so while the circuit is open
    /// it reports <see cref="CacheHealthStatus.Unhealthy"/> without contacting Redis. For ASP.NET Core health endpoints,
    /// register it with <c>AddHealthChecks().AddIshanovaRedisCache()</c>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The cache was disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<CacheHealthReport> CheckHealthAsync(CancellationToken cancellationToken = default);
}
