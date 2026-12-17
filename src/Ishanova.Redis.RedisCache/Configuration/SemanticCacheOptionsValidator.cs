using Ishanova.Redis.RedisCache.Semantic;
using Microsoft.Extensions.Options;

namespace Ishanova.Redis.RedisCache.Configuration;

/// <summary>Startup validation of <see cref="SemanticCacheOptions"/> (§5.2, §5.3).</summary>
internal sealed class SemanticCacheOptionsValidator : IValidateOptions<SemanticCacheOptions>
{
    /// <summary>Each candidate costs validation reads; beyond this, a lower threshold is the better tool.</summary>
    private const int MaxCandidateCount = 20;

    public ValidateOptionsResult Validate(string? name, SemanticCacheOptions options)
    {
        var failures = new List<string>();
        if (options.AllowSemanticSearch && options.Dimensions < 1)
        {
            failures.Add("Dimensions is required when AllowSemanticSearch is true, and must match the embedding generator.");
        }

        if (options.Dimensions < 0)
        {
            failures.Add("Dimensions cannot be negative.");
        }

        if (!IsValidSimilarity(options.MinSimilarity))
        {
            failures.Add("MinSimilarity must be greater than 0 and at most 1.");
        }

        if (options.CandidateCount is < 1 or > MaxCandidateCount)
        {
            failures.Add("CandidateCount must be between 1 and " + MaxCandidateCount + ".");
        }

        if (!IsValidMaxResults(options.MaxResults))
        {
            failures.Add("MaxResults must be between 1 and " + RedisCacheDefaults.SemanticMaxResultsLimit + ".");
        }

        if (options.HnswM < 1 || options.HnswEfConstruction < 1)
        {
            failures.Add("HnswM and HnswEfConstruction must be at least 1.");
        }

        if (options.DefaultExpiration <= TimeSpan.Zero)
        {
            failures.Add("DefaultExpiration must be greater than zero.");
        }

        ValidatePolicies(options.TenantPolicies, "TenantPolicies", failures);
        ValidatePolicies(options.GroupPolicies, "GroupPolicies", failures);

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures.ConvertAll(failure => "Semantic cache '" + (string.IsNullOrEmpty(name) ? "default" : name) + "': " + failure));
    }

    internal static bool IsValidSimilarity(double value) => value is > 0 and <= 1;

    internal static bool IsValidMaxResults(int value) => value >= 1 && value <= RedisCacheDefaults.SemanticMaxResultsLimit;

    private static void ValidatePolicies(IDictionary<string, SemanticSearchPolicy> policies, string property, List<string> failures)
    {
        foreach (var policy in policies)
        {
            if (string.IsNullOrWhiteSpace(policy.Key))
            {
                failures.Add(property + " cannot contain an empty key.");
            }

            if (policy.Value is null)
            {
                failures.Add(property + "['" + policy.Key + "'] is null.");
                continue;
            }

            if (policy.Value.MinSimilarity is double similarity && !IsValidSimilarity(similarity))
            {
                failures.Add(property + "['" + policy.Key + "'].MinSimilarity must be greater than 0 and at most 1.");
            }

            if (policy.Value.MaxResults is int maxResults && !IsValidMaxResults(maxResults))
            {
                failures.Add(property + "['" + policy.Key + "'].MaxResults must be between 1 and " + RedisCacheDefaults.SemanticMaxResultsLimit + ".");
            }
        }
    }
}
