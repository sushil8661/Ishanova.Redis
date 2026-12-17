using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Tags;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Internal.Semantic;

/// <summary>Everything derived from one semantic request before Redis is touched.</summary>
internal sealed class SemanticLookup
{
    public SemanticLookup(
        string? tenant,
        string prompt,
        string scopeFingerprint,
        string documentId,
        string documentKey,
        string? scopeEpochKey,
        string? tenantEpochKey,
        bool allowSemanticMatch,
        double minSimilarity,
        TimeSpan expiration,
        TimeSpan notFoundExpiration,
        VersionKeySet versionKeys,
        string? group,
        bool searchPermitted,
        int maxResults,
        string? storedPrompt)
    {
        Group = group;
        GroupTag = SemanticScope.GroupTag(group);
        SearchPermitted = searchPermitted;
        MaxResults = maxResults;
        StoredPrompt = storedPrompt;
        Tenant = tenant;
        Prompt = prompt;
        ScopeFingerprint = scopeFingerprint;
        DocumentId = documentId;
        DocumentKey = documentKey;
        ScopeEpochKey = scopeEpochKey;
        TenantEpochKey = tenantEpochKey;
        AllowSemanticMatch = allowSemanticMatch;
        MinSimilarity = minSimilarity;
        Expiration = expiration;
        NotFoundExpiration = notFoundExpiration;
        VersionKeys = versionKeys;
    }

    public string? Tenant { get; }

    /// <summary>The normalized prompt.</summary>
    public string Prompt { get; }

    public string ScopeFingerprint { get; }

    public string DocumentId { get; }

    public string DocumentKey { get; }

    public string? ScopeEpochKey { get; }

    public string? TenantEpochKey { get; }

    public bool AllowSemanticMatch { get; }

    public double MinSimilarity { get; }

    public TimeSpan Expiration { get; }

    public TimeSpan NotFoundExpiration { get; }

    /// <summary>The tags and group context the response is stored under.</summary>
    public VersionKeySet VersionKeys { get; }

    /// <summary>The logical group: stored responses belong to it, and similarity searches never leave it.</summary>
    public string? Group { get; }

    /// <summary>The indexed form of <see cref="Group"/>.</summary>
    public string GroupTag { get; }

    /// <summary>Whether the configuration (cache, tenant and group) permits similarity search, and so embedding and indexing.</summary>
    public bool SearchPermitted { get; }

    /// <summary>Double opt-in: the caller requested similarity matching and the configuration permits it.</summary>
    public bool SemanticSearchEnabled => AllowSemanticMatch && SearchPermitted;

    /// <summary>The most matches a search returns.</summary>
    public int MaxResults { get; }

    /// <summary>The prompt stored with the response, or <see langword="null"/> when the cache hashes keys.</summary>
    public string? StoredPrompt { get; }
}

/// <summary>The outcome of a lookup or load, shared by all callers of one flight.</summary>
internal sealed class SemanticOutcome<T>
{
    public static SemanticOutcome<T> Unavailable(CacheFailureReason failure) =>
        new(CacheResultStatus.Miss, CacheValueSource.None, SemanticMatchKind.None, null, default, EntryState.Absent, null, null, failure);

    public SemanticOutcome(
        CacheResultStatus status,
        CacheValueSource source,
        SemanticMatchKind matchKind,
        double? similarity,
        T? value,
        EntryState observed,
        byte[]? embedding,
        CacheWriteResult? writeResult,
        CacheFailureReason failure = CacheFailureReason.None)
    {
        Status = status;
        Source = source;
        MatchKind = matchKind;
        Similarity = similarity;
        Value = value;
        Observed = observed;
        Embedding = embedding;
        WriteResult = writeResult;
        Failure = failure;
    }

    public CacheResultStatus Status { get; }

    public CacheValueSource Source { get; }

    public SemanticMatchKind MatchKind { get; }

    public double? Similarity { get; }

    public T? Value { get; }

    /// <summary>The exact document's state when it was read; the write after a miss expects it (G-E3, G-E4).</summary>
    public EntryState Observed { get; }

    /// <summary>The prompt embedding when one was computed during the lookup, reused for the write.</summary>
    public byte[]? Embedding { get; }

    public CacheWriteResult? WriteResult { get; }

    /// <summary>
    /// When the flight that produced this outcome started (<see cref="System.Diagnostics.Stopwatch"/> ticks): before its
    /// snapshot capture, so before anything its factory saw. Set once by the flight, before any caller receives it.
    /// </summary>
    public long ObservedFrom { get; set; }

    /// <summary>Why Redis could not be read, or <see cref="CacheFailureReason.None"/>.</summary>
    public CacheFailureReason Failure { get; }

    public bool RedisAvailable => Failure == CacheFailureReason.None;

    /// <summary>Whether the lookup answered the request: a current value or a cached not-found answer.</summary>
    public bool IsHit => Status is CacheResultStatus.Hit or CacheResultStatus.NotFound;

    /// <summary>A soft-invalidated value: returned by <c>GetAsync</c>, and served by a load whose factory fails.</summary>
    public bool IsStale => Status == CacheResultStatus.StaleHit;

    public static SemanticOutcome<T> Miss(EntryState observed, byte[]? embedding) =>
        new(CacheResultStatus.Miss, CacheValueSource.None, SemanticMatchKind.None, null, default, observed, embedding, null);

    public SemanticOutcome<T> WithEmbedding(byte[]? embedding) =>
        new(Status, Source, MatchKind, Similarity, Value, Observed, embedding, WriteResult, Failure);

    public SemanticOutcome<T> WithFailure(CacheFailureReason failure) =>
        new(Status, Source, MatchKind, Similarity, Value, Observed, Embedding, WriteResult, failure) { ObservedFrom = ObservedFrom };

    public SemanticCacheResult<T> ToResult(CacheFailureReason failure) => new(Status, Source, MatchKind, Similarity, Value, WriteResult, failure);

    public SemanticCacheResult<T> ToResult() => ToResult(Failure);
}
