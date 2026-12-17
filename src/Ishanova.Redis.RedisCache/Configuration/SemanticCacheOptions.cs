using Ishanova.Redis.RedisCache.Configuration;
using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache;

/// <summary>Semantic cache settings (ARCHITECTURE.md §5.2). Read once when the cache is created: changes need a restart.</summary>
public sealed class SemanticCacheOptions
{
    /// <summary>
    /// Whether similarity search is permitted for this cache. Default <see langword="true"/>. When <see langword="false"/>,
    /// the semantic cache works by exact prompt only: no prompt is ever embedded, no vector is stored, the search index is
    /// not created, and no embedding generator is required. Callers still have to request similarity matching per call
    /// (double opt-in); this setting can only forbid it.
    /// </summary>
    public bool AllowSemanticSearch { get; set; } = true;

    /// <summary>Embedding dimensions; must match the embedding generator. Required when <see cref="AllowSemanticSearch"/> is <see langword="true"/>.</summary>
    public int Dimensions { get; set; }

    /// <summary>Minimum cosine similarity for a semantic match. Default 0.95; tune per embedding model.</summary>
    public double MinSimilarity { get; set; } = RedisCacheDefaults.SemanticMinSimilarity;

    /// <summary>
    /// Extra KNN candidates fetched beyond the requested matches, because some candidates turn out invalidated or
    /// expired when they are checked. Default 3; between 1 and 20.
    /// </summary>
    public int CandidateCount { get; set; } = RedisCacheDefaults.SemanticCandidateCount;

    /// <summary>The most matches <c>ISemanticCache.SearchAsync</c> returns. Default 5; between 1 and 100.</summary>
    public int MaxResults { get; set; } = RedisCacheDefaults.SemanticMaxResults;

    /// <summary>HNSW M parameter. Default 16.</summary>
    public int HnswM { get; set; } = RedisCacheDefaults.SemanticHnswM;

    /// <summary>HNSW EF_CONSTRUCTION parameter. Default 200.</summary>
    public int HnswEfConstruction { get; set; } = RedisCacheDefaults.SemanticHnswEfConstruction;

    /// <summary>Default time-to-live of stored responses. Default 1 hour.</summary>
    public TimeSpan DefaultExpiration { get; set; } = RedisCacheDefaults.SemanticDefaultExpiration;

    /// <summary>
    /// Per-tenant restrictions, by tenant ID (ordinal), applied to <c>ForTenant(tenantId)</c> views. A policy can forbid
    /// similarity search for the tenant and set its own threshold and result limit; it can never permit what
    /// <see cref="AllowSemanticSearch"/> forbids. Bindable from configuration (<c>"TenantPolicies": { "acme": { "AllowSemanticSearch": false } }</c>).
    /// </summary>
    public IDictionary<string, SemanticSearchPolicy> TenantPolicies { get; } = new Dictionary<string, SemanticSearchPolicy>(StringComparer.Ordinal);

    /// <summary>
    /// Per-group restrictions, by group name (ordinal), applied to responses stored and searched with that
    /// <c>Group</c>. A group policy takes precedence over a tenant policy for the threshold and result limit; similarity
    /// search is permitted only when the cache, the tenant and the group all permit it.
    /// </summary>
    public IDictionary<string, SemanticSearchPolicy> GroupPolicies { get; } = new Dictionary<string, SemanticSearchPolicy>(StringComparer.Ordinal);
}
