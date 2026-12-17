using Ishanova.Redis.RedisCache.Configuration;
using Ishanova.Redis.RedisCache.Semantic;
using Microsoft.Extensions.Configuration;

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>Semantic permission settings: validation rules and binding from configuration.</summary>
public sealed class SemanticOptionsTests
{
    private static readonly SemanticCacheOptionsValidator s_validator = new();

    [Fact]
    public void U20_SemanticOff_NeedsNoDimensions_SemanticOn_Does()
    {
        Assert.True(s_validator.Validate(null, new SemanticCacheOptions { AllowSemanticSearch = false }).Succeeded);
        Assert.False(s_validator.Validate(null, new SemanticCacheOptions()).Succeeded);
        Assert.True(s_validator.Validate(null, new SemanticCacheOptions { Dimensions = 8 }).Succeeded);
    }

    public static TheoryData<string, Action<SemanticCacheOptions>> InvalidOptions() => new()
    {
        { "MaxResults", options => options.MaxResults = 0 },
        { "MaxResults", options => options.MaxResults = 101 },
        { "MinSimilarity", options => options.MinSimilarity = 0 },
        { "TenantPolicies['t'].MinSimilarity", options => options.TenantPolicies["t"] = new SemanticSearchPolicy { MinSimilarity = 1.5 } },
        { "GroupPolicies['g'].MaxResults", options => options.GroupPolicies["g"] = new SemanticSearchPolicy { MaxResults = 0 } },
        { "GroupPolicies cannot contain an empty key", options => options.GroupPolicies[" "] = new SemanticSearchPolicy() },
        { "Dimensions cannot be negative", options => { options.AllowSemanticSearch = false; options.Dimensions = -1; } },
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void U20_InvalidSemanticOptions_AreRejectedWithTheirName(string expected, Action<SemanticCacheOptions> configure)
    {
        var options = new SemanticCacheOptions { Dimensions = 8 };
        configure(options);

        var result = s_validator.Validate("faq", options);

        Assert.False(result.Succeeded);
        Assert.Contains(expected, result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("Semantic cache 'faq'", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void U21_PermissionsAndPolicies_BindFromConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AllowSemanticSearch"] = "true",
                ["Dimensions"] = "384",
                ["MaxResults"] = "7",
                ["TenantPolicies:acme:AllowSemanticSearch"] = "false",
                ["GroupPolicies:faq:MinSimilarity"] = "0.8",
                ["GroupPolicies:faq:MaxResults"] = "3",
            })
            .Build();
        var options = new SemanticCacheOptions();

        configuration.Bind(options);

        Assert.True(options.AllowSemanticSearch);
        Assert.Equal(7, options.MaxResults);
        Assert.False(options.TenantPolicies["acme"].AllowSemanticSearch);
        Assert.Equal(0.8, options.GroupPolicies["faq"].MinSimilarity);
        Assert.Equal(3, options.GroupPolicies["faq"].MaxResults);
        Assert.True(options.GroupPolicies["faq"].AllowSemanticSearch);
        Assert.True(s_validator.Validate(null, options).Succeeded);
    }
}
