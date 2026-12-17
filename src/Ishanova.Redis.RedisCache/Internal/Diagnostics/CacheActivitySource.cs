using System.Diagnostics;

namespace Ishanova.Redis.RedisCache.Internal.Diagnostics;

/// <summary>Tracing for GetOrCreate, factory calls, invalidation and semantic search (§14).</summary>
internal static class CacheActivitySource
{
    public const string Name = "Ishanova.Redis.RedisCache";

    public static readonly ActivitySource Instance = new(Name, typeof(CacheActivitySource).Assembly.GetName().Version?.ToString());

    public static Activity? Start(string operation, string cacheName)
    {
        var activity = Instance.StartActivity(operation);
        activity?.SetTag("cache.name", cacheName);
        return activity;
    }
}
