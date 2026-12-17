namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Some, but possibly not all, parts of a multi-part invalidation or removal succeeded. Each part is independently
/// atomic; the set is not. Parts that succeeded stay applied, and retrying the whole operation is safe.
/// </summary>
/// <remarks>
/// <see cref="FailedTags"/> and <see cref="SucceededTags"/> contain the application's own tag names, epoch shard names
/// (<c>epoch-shard-3</c>) or, for bulk removes, key hashes. Tag names are reported because the caller needs them to
/// retry; avoid putting personal data in tag names if exception details are logged.
/// </remarks>
public sealed partial class CacheInvalidationException : RedisCacheException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="failedTags">Parts whose invalidation was not confirmed.</param>
    /// <param name="succeededTags">Parts that were invalidated.</param>
    /// <param name="innerException">The first underlying failure, if any.</param>
    public CacheInvalidationException(
        string message,
        IReadOnlyList<string> failedTags,
        IReadOnlyList<string> succeededTags,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailedTags = failedTags ?? Array.Empty<string>();
        SucceededTags = succeededTags ?? Array.Empty<string>();
    }

    /// <summary>
    /// Tags (or, for <c>InvalidateAllAsync</c>, epoch shards such as <c>epoch-shard-3</c>; for bulk removes, key hashes)
    /// whose invalidation was not confirmed.
    /// </summary>
    public IReadOnlyList<string> FailedTags { get; }

    /// <summary>Tags, epoch shards or key hashes that were invalidated.</summary>
    public IReadOnlyList<string> SucceededTags { get; }
}
