namespace Ishanova.Redis.RedisCache.Semantic;

/// <summary>
/// A configured restriction of similarity search for one tenant or one group (see
/// <c>SemanticCacheOptions.TenantPolicies</c> and <c>GroupPolicies</c>). Policies only restrict: a policy cannot enable
/// similarity search for a cache whose <c>AllowSemanticSearch</c> is <see langword="false"/>.
/// </summary>
public sealed class SemanticSearchPolicy
{
    /// <summary>
    /// Whether similarity search is permitted. Default <see langword="true"/>. When <see langword="false"/>, responses of
    /// this tenant or group are stored without a vector (no embedding call) and matched by exact prompt only.
    /// </summary>
    public bool AllowSemanticSearch { get; set; } = true;

    /// <summary>The default similarity threshold for this tenant or group, in (0, 1]; <see langword="null"/> inherits it.</summary>
    public double? MinSimilarity { get; set; }

    /// <summary>The default result limit of <c>SearchAsync</c> for this tenant or group, 1 to 100; <see langword="null"/> inherits it.</summary>
    public int? MaxResults { get; set; }
}
