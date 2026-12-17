namespace Ishanova.Redis.RedisCache.Internal.Compatibility;

/// <summary>
/// Thread-safe, non-cryptographic randomness for TTL jitter, XFetch and backoff jitter.
/// Uses <c>Random.Shared</c> on net8.0 and one <see cref="Random"/> per thread elsewhere.
/// </summary>
internal static class ThreadSafeRandom
{
#if NET8_0_OR_GREATER
    /// <summary>Returns a value in [0, 1).</summary>
    public static double NextDouble() => Random.Shared.NextDouble();
#else
    [ThreadStatic]
    private static Random? s_threadRandom;

    private static int s_seed = Environment.TickCount;

    /// <summary>Returns a value in [0, 1).</summary>
    public static double NextDouble()
    {
        s_threadRandom ??= new Random(Interlocked.Increment(ref s_seed));
        return s_threadRandom.NextDouble();
    }
#endif
}
