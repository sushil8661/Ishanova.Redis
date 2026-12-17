namespace Ishanova.Redis.RedisCache.Internal.Coordination;

/// <summary>
/// Detects a factory that requests its own key, directly or through a cycle, which would otherwise wait for itself
/// forever (§10.4). The keys being loaded flow with the async call chain; sibling keys and parallel flows are unaffected.
/// </summary>
internal static class ReentrancyGuard
{
    private static readonly AsyncLocal<LoadingFrame?> s_current = new();

    /// <exception cref="CacheReentrancyException">The current async flow is already loading <paramref name="loadKey"/>.</exception>
    public static void ThrowIfLoading(string loadKey, string userKey)
    {
        for (var frame = s_current.Value; frame is not null; frame = frame.Parent)
        {
            if (string.Equals(frame.LoadKey, loadKey, StringComparison.Ordinal))
            {
                throw new CacheReentrancyException(userKey);
            }
        }
    }

    /// <summary>
    /// Marks <paramref name="loadKey"/> as loading for the rest of the calling async method. Call it inside the async
    /// method that runs the factory: the change is undone automatically when that method returns.
    /// </summary>
    public static void MarkLoading(string loadKey) => s_current.Value = new LoadingFrame(loadKey, s_current.Value);

    private sealed class LoadingFrame
    {
        public LoadingFrame(string loadKey, LoadingFrame? parent)
        {
            LoadKey = loadKey;
            Parent = parent;
        }

        public string LoadKey { get; }

        public LoadingFrame? Parent { get; }
    }
}
