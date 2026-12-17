namespace Ishanova.Redis.RedisCache.Semantic;

/// <summary>How a semantic cache result was matched.</summary>
public enum SemanticMatchKind
{
    /// <summary>No match.</summary>
    None,

    /// <summary>The normalized prompt, tenant, model and parameters matched exactly.</summary>
    Exact,

    /// <summary>A different prompt with the same tenant, model and parameters was similar enough.</summary>
    Semantic,
}

/// <summary>The result of a semantic cache operation.</summary>
/// <typeparam name="T">The response type.</typeparam>
public readonly record struct SemanticCacheResult<T>
{
    internal SemanticCacheResult(
        CacheResultStatus status,
        CacheValueSource source,
        SemanticMatchKind matchKind,
        double? similarity,
        T? value,
        CacheWriteResult? writeResult,
        CacheFailureReason failure = CacheFailureReason.None)
    {
        Status = status;
        Source = source;
        MatchKind = matchKind;
        Similarity = similarity;
        Value = value;
        WriteResult = writeResult;
        Failure = failure;
    }

    /// <summary>The outcome category.</summary>
    public CacheResultStatus Status { get; }

    /// <summary>Where the response came from.</summary>
    public CacheValueSource Source { get; }

    /// <summary>How the response was matched.</summary>
    public SemanticMatchKind MatchKind { get; }

    /// <summary>The cosine similarity of a <see cref="SemanticMatchKind.Semantic"/> match; otherwise <see langword="null"/>.</summary>
    public double? Similarity { get; }

    /// <summary>The response when <see cref="HasValue"/> is <see langword="true"/>.</summary>
    public T? Value { get; }

    /// <summary><see langword="true"/> when a response is available.</summary>
    public bool HasValue => Status is CacheResultStatus.Hit or CacheResultStatus.StaleHit;

    /// <summary>The outcome of storing the factory's response, when this call ran the factory.</summary>
    public CacheWriteResult? WriteResult { get; }

    /// <summary>
    /// Why Redis could not be read, or <see cref="CacheFailureReason.None"/>. A miss with a failure means the cache could
    /// not be consulted, not that no response was cached.
    /// </summary>
    public CacheFailureReason Failure { get; }
}
