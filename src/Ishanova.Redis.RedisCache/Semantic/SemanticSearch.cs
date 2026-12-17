namespace Ishanova.Redis.RedisCache.Semantic;

/// <summary>Options of <c>ISemanticCache.SearchAsync</c>.</summary>
public sealed record SemanticSearchOptions
{
    /// <summary>
    /// The caller's explicit request for similarity matching. Default <see langword="false"/>: only the exact request is
    /// looked up. Similarity search runs only when this is <see langword="true"/> <em>and</em> the configuration permits
    /// it for the cache, the tenant and the group (double opt-in).
    /// </summary>
    public bool AllowSemanticMatch { get; init; }

    /// <summary>The minimum cosine similarity, in (0, 1]; <see langword="null"/> uses the group, tenant or cache setting.</summary>
    public double? MinSimilarity { get; init; }

    /// <summary>The most matches to return, 1 to 100; <see langword="null"/> uses the group, tenant or cache setting.</summary>
    public int? MaxResults { get; init; }

    /// <summary>
    /// The logical group to search. Only responses stored with this exact group are returned; <see langword="null"/>
    /// searches only responses stored without a group. Searches never cross groups.
    /// </summary>
    public string? Group { get; init; }
}

/// <summary>Whether a search compared prompts by similarity, and if not, why not.</summary>
public enum SemanticSearchMode
{
    /// <summary>The caller did not request similarity matching; only the exact request was looked up.</summary>
    ExactOnlyNotRequested,

    /// <summary>The configuration forbids similarity search for this cache, tenant or group; only the exact request was looked up.</summary>
    ExactOnlyNotPermitted,

    /// <summary>Similarity search was requested and permitted, but the prompt could not be embedded; only the exact request was looked up.</summary>
    ExactOnlyEmbeddingFailed,

    /// <summary>The exact request and similar prompts were looked up.</summary>
    Similarity,
}

/// <summary>One cached response returned by <c>ISemanticCache.SearchAsync</c>.</summary>
/// <typeparam name="T">The response type.</typeparam>
public sealed class SemanticSearchMatch<T>
{
    internal SemanticSearchMatch(string? prompt, T value, double similarity, SemanticMatchKind matchKind, string? group)
    {
        Prompt = prompt;
        Value = value;
        Similarity = similarity;
        MatchKind = matchKind;
        Group = group;
    }

    /// <summary>
    /// The normalized prompt the response was stored for (its key). <see langword="null"/> when the cache uses
    /// <c>HashKeys</c>, because prompts are then never stored in plain text.
    /// </summary>
    public string? Prompt { get; }

    /// <summary>The cached response.</summary>
    public T Value { get; }

    /// <summary>The cosine similarity to the searched prompt; 1 for the exact match.</summary>
    public double Similarity { get; }

    /// <summary><see cref="SemanticMatchKind.Exact"/> for the searched request itself, otherwise <see cref="SemanticMatchKind.Semantic"/>.</summary>
    public SemanticMatchKind MatchKind { get; }

    /// <summary>The logical group the response belongs to (always the searched group); <see langword="null"/> for none.</summary>
    public string? Group { get; }
}

/// <summary>The outcome of <c>ISemanticCache.SearchAsync</c>: zero or more current responses, best first.</summary>
/// <typeparam name="T">The response type.</typeparam>
public sealed class SemanticSearchResult<T>
{
    internal SemanticSearchResult(IReadOnlyList<SemanticSearchMatch<T>> matches, SemanticSearchMode mode, CacheFailureReason failure)
    {
        Matches = matches;
        Mode = mode;
        Failure = failure;
    }

    /// <summary>
    /// The matches, the exact request first, then by descending similarity. Only current responses are returned (not
    /// soft-invalidated, expired or not-found answers), at most the effective <c>MaxResults</c>.
    /// </summary>
    public IReadOnlyList<SemanticSearchMatch<T>> Matches { get; }

    /// <summary>Whether similar prompts were searched, and if not, why not.</summary>
    public SemanticSearchMode Mode { get; }

    /// <summary>
    /// Why Redis could not be read, or <see cref="CacheFailureReason.None"/>. No matches with a failure means the cache
    /// could not be consulted, not that nothing was cached.
    /// </summary>
    public CacheFailureReason Failure { get; }
}
