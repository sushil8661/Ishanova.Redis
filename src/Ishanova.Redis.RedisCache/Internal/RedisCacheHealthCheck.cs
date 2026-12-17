using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ishanova.Redis.RedisCache.Internal;

/// <summary>Adapts <see cref="IRedisCacheMaintenance.CheckHealthAsync"/> to ASP.NET Core health checks.</summary>
internal sealed class RedisCacheHealthCheck : IHealthCheck
{
    private readonly IRedisCacheMaintenance _maintenance;
    private readonly string _cacheName;

    public RedisCacheHealthCheck(IRedisCacheMaintenance maintenance, string cacheName)
    {
        _maintenance = maintenance;
        _cacheName = cacheName;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var report = await _maintenance.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["cache"] = _cacheName,
            ["failure"] = report.Failure.ToString(),
        };
        if (report.Latency is { } latency)
        {
            data["latencyMs"] = latency.TotalMilliseconds;
        }

        var status = report.Status switch
        {
            CacheHealthStatus.Healthy => HealthStatus.Healthy,
            CacheHealthStatus.Degraded => HealthStatus.Degraded,
            _ => context.Registration.FailureStatus,
        };
        return new HealthCheckResult(status, report.Description, exception: null, data);
    }
}
