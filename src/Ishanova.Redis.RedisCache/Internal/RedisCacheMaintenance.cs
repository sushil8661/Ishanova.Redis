using Ishanova.Redis.RedisCache.Internal.Compatibility;
using Ishanova.Redis.RedisCache.Internal.Connection;
using Ishanova.Redis.RedisCache.Internal.Resilience;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>The <see cref="IRedisCacheMaintenance"/> implementation for one named cache.</summary>
internal sealed class RedisCacheMaintenance : IRedisCacheMaintenance
{
    private readonly CacheContext _context;

    public RedisCacheMaintenance(CacheContext context)
    {
        _context = context;
    }

    public ValueTask<CachePurgeResult> PurgeScopeAsync(string? tenantId = null, CancellationToken cancellationToken = default)
    {
        _context.ThrowIfDisposed();
        if (tenantId is not null)
        {
            Guard.Tenant(tenantId, nameof(tenantId));
        }

        return _context.Purger.PurgeAsync(tenantId, cancellationToken);
    }

    public async ValueTask<CacheHealthReport> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        _context.ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        // PING alone succeeds for an ACL user without key permissions; the pipelined entry read fails for it (NOPERM).
        var probe = await _context.Redis.TryAsync("health", async database =>
        {
            var ping = database.PingAsync();
            var read = Entries.EntryStore.ReadAsync(database, _context.Keys.HealthProbeKey);
            await Task.WhenAll(ping, read).ConfigureAwait(false);
            return await ping.ConfigureAwait(false);
        }).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_context.Capabilities.State == CapabilityState.Unsupported)
        {
            return new CacheHealthReport(
                CacheHealthStatus.Unhealthy,
                "The Redis server lacks a required capability: " + _context.Capabilities.UnsupportedReason,
                probe.Succeeded ? probe.Value : null,
                CacheFailureReason.ServerUnsupported);
        }

        if (!probe.Succeeded)
        {
            var failure = probe.Failure!;
            var description = failure.Reason switch
            {
                CacheWriteFailureReason.AuthenticationFailed => "Redis refused the connection's credentials (AuthenticationFailed).",
                CacheWriteFailureReason.PermissionDenied => "Redis answered, but the ACL user lacks permission for the cache's commands or keys (PermissionDenied).",
                _ => "Redis is unavailable: " + failure.Describe() + ".",
            };
            return new CacheHealthReport(CacheHealthStatus.Unhealthy, description, null, failure.ReadFailure);
        }

        if (_context.CircuitState != CircuitState.Closed)
        {
            return new CacheHealthReport(CacheHealthStatus.Degraded, "Redis answered; the circuit breaker is recovering.", probe.Value, CacheFailureReason.None);
        }

        if (_context.Capabilities.State == CapabilityState.Unknown)
        {
            return new CacheHealthReport(CacheHealthStatus.Degraded, "Redis answered; the server capability check has not completed yet.", probe.Value, CacheFailureReason.None);
        }

        return new CacheHealthReport(CacheHealthStatus.Healthy, "Redis answered.", probe.Value, CacheFailureReason.None);
    }
}
