namespace Ishanova.Redis.RedisCache.Semantic;

/// <summary>Per-call semantic cache options.</summary>
public sealed record SemanticCacheEntryOptions
{
    /// <summary>
    /// Whether a similar (not identical) prompt may be answered from the cache. Defaults to <see langword="false"/>:
    /// exact matches only, because a wrong semantic match returns a wrong answer.
    /// </summary>
    public bool AllowSemanticMatch { get; init; }

    /// <summary>Overrides <c>SemanticCacheOptions.MinSimilarity</c> (cosine similarity in (0, 1]).</summary>
    public double? MinSimilarity { get; init; }

    /// <summary>Time-to-live of the stored response; defaults to <c>SemanticCacheOptions.DefaultExpiration</c>.</summary>
    public TimeSpan? Expiration { get; init; }

    /// <summary>Tags for logical invalidation, shared with the regular cache of the same name.</summary>
    public IReadOnlyCollection<string>? Tags { get; init; }

    /// <summary>
    /// The group context of the stored response, shared with the regular cache of the same name: <c>InvalidateGroupAsync</c>
    /// on either API invalidates it, and a fixed <see cref="GroupExpiration"/> bounds the response's lifetime.
    /// </summary>
    public string? Group { get; init; }

    /// <summary>A fixed lifetime for a group context created by this write; see <c>CacheEntryOptions.GroupExpiration</c>.</summary>
    public TimeSpan? GroupExpiration { get; init; }

    /// <summary>
    /// How long a not-found answer (a factory returning <c>CacheFactoryResult.NotFound()</c>) is cached; defaults to the
    /// cache's <c>DefaultEntryOptions.NotFoundExpiration</c>. Not-found answers are matched exactly, never semantically.
    /// </summary>
    public TimeSpan? NotFoundExpiration { get; init; }
}
