using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>
/// XFetch probabilistic early refresh (§9.8): refresh when remaining ≤ −duration × β × ln(U), U ~ Uniform(0, 1].
/// Slow factories and entries close to expiry refresh earlier, which spreads refreshes over time.
/// </summary>
internal static class EarlyRefreshPolicy
{
    public static bool ShouldRefresh(long remainingMs, int lastFactoryDurationMs, double beta)
    {
        if (lastFactoryDurationMs <= 0 || beta <= 0)
        {
            return false;
        }

        // 1 − [0, 1) gives (0, 1], so the logarithm is finite.
        var uniform = 1.0 - ThreadSafeRandom.NextDouble();
        var threshold = -lastFactoryDurationMs * beta * Math.Log(uniform);
        return remainingMs <= threshold;
    }
}
