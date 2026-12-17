using Ishanova.Redis.RedisCache.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Integration;

/// <summary>S-01 to S-09 against a search-enabled server (Redis 8 with the query engine).</summary>
[Trait("Category", "RedisSearch")]
public sealed class SemanticTests
{
    private const int Dimensions = 8;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, float[]> s_vectors = new(StringComparer.Ordinal)
    {
        ["What is the capital of France?"] = FixedEmbeddingGenerator.Axis(Dimensions, 0),
        ["Tell me the capital of France"] = FixedEmbeddingGenerator.Axis(Dimensions, 0, tilt: 0.05f),
        ["How do I bake bread?"] = FixedEmbeddingGenerator.Axis(Dimensions, 3),
    };

    private static ValueTask<string> Answer(string text) => new(text);

    [Fact]
    public async Task S02_ExactMatch_NeverCallsTheEmbeddingGenerator()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions, s_vectors);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var request = new SemanticCacheRequest("What is the capital of France?", "model-a");

        var first = await semantic.GetOrCreateAsync(request, _ => Answer("Paris"), cancellationToken: Token);
        var callsAfterWrite = embeddings.Calls;
        var second = await semantic.GetOrCreateAsync(request, _ => Answer("other"), cancellationToken: Token);

        Assert.Equal("Paris", first.Value);
        Assert.Equal(SemanticMatchKind.Exact, second.MatchKind);
        Assert.Equal("Paris", second.Value);
        Assert.Equal(callsAfterWrite, embeddings.Calls);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S03_SimilarPrompt_MatchesAboveThresholdAndUnrelatedPromptMisses()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions, s_vectors);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var allowSemantic = new SemanticCacheEntryOptions { AllowSemanticMatch = true, MinSimilarity = 0.95 };

        await semantic.GetOrCreateAsync(new SemanticCacheRequest("What is the capital of France?", "model-a"), _ => Answer("Paris"), allowSemantic, Token);
        var similar = await semantic.GetAsync<string>(new SemanticCacheRequest("Tell me the capital of France", "model-a"), allowSemantic, Token);
        var unrelated = await semantic.GetAsync<string>(new SemanticCacheRequest("How do I bake bread?", "model-a"), allowSemantic, Token);

        Assert.Equal(SemanticMatchKind.Semantic, similar.MatchKind);
        Assert.Equal("Paris", similar.Value);
        Assert.True(similar.Similarity >= 0.95, "Similarity " + similar.Similarity);
        Assert.False(unrelated.HasValue);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S04_DifferentModelOrParameters_NeverMatchEvenWithIdenticalVectors()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions, s_vectors);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var allowSemantic = new SemanticCacheEntryOptions { AllowSemanticMatch = true, MinSimilarity = 0.9 };
        var prompt = "What is the capital of France?";
        var parameters = new Dictionary<string, string> { ["temperature"] = "0" };

        await semantic.GetOrCreateAsync(new SemanticCacheRequest(prompt, "model-a") { Parameters = parameters }, _ => Answer("Paris"), allowSemantic, Token);
        var otherModel = await semantic.GetAsync<string>(new SemanticCacheRequest(prompt, "model-b") { Parameters = parameters }, allowSemantic, Token);
        var otherParameters = await semantic.GetAsync<string>(new SemanticCacheRequest(prompt, "model-a") { Parameters = new Dictionary<string, string> { ["temperature"] = "1" } }, allowSemantic, Token);
        var otherTenant = await semantic.ForTenant("tenant-x").GetAsync<string>(new SemanticCacheRequest(prompt, "model-a") { Parameters = parameters }, allowSemantic, Token);

        Assert.False(otherModel.HasValue);
        Assert.False(otherParameters.HasValue);
        Assert.False(otherTenant.HasValue);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S06_RemoveAndTagInvalidation_PreventFurtherHits()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions, s_vectors);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var tagged = new SemanticCacheEntryOptions { Tags = new[] { "geography" } };
        var removed = new SemanticCacheRequest("What is the capital of France?", "model-a");
        var invalidated = new SemanticCacheRequest("How do I bake bread?", "model-a");

        await semantic.GetOrCreateAsync(removed, _ => Answer("Paris"), tagged, Token);
        await semantic.GetOrCreateAsync(invalidated, _ => Answer("Knead"), tagged, Token);
        await semantic.RemoveAsync(removed, Token);
        var afterRemove = await semantic.GetAsync<string>(removed, cancellationToken: Token);
        await semantic.InvalidateTagAsync("geography", Token);
        var afterInvalidate = await semantic.GetAsync<string>(invalidated, cancellationToken: Token);

        Assert.False(afterRemove.HasValue);
        Assert.False(afterInvalidate.HasValue);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S08_SemanticMatchNotAllowed_OnlyExactMatches()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions, s_vectors);
        await using var runtime = SemanticRuntime(embeddings, out var semantic);

        await semantic.GetOrCreateAsync(new SemanticCacheRequest("What is the capital of France?", "model-a"), _ => Answer("Paris"), cancellationToken: Token);
        var similar = await semantic.GetAsync<string>(new SemanticCacheRequest("Tell me the capital of France", "model-a"), cancellationToken: Token);

        Assert.False(similar.HasValue);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S09_EmbeddingFailure_StillReturnsAndStoresForExactMatch()
    {
        var embeddings = new FixedEmbeddingGenerator(Dimensions, s_vectors) { Fail = true };
        await using var runtime = SemanticRuntime(embeddings, out var semantic);
        var request = new SemanticCacheRequest("What is the capital of France?", "model-a");
        var allowSemantic = new SemanticCacheEntryOptions { AllowSemanticMatch = true };

        var first = await semantic.GetOrCreateAsync(request, _ => Answer("Paris"), allowSemantic, Token);
        var exact = await semantic.GetAsync<string>(request, cancellationToken: Token);

        Assert.Equal("Paris", first.Value);
        Assert.Equal(SemanticMatchKind.Exact, exact.MatchKind);
        Assert.Equal("Paris", exact.Value);
        await runtime.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    [Fact]
    public async Task S01_ExistingIndexWithOtherDimensions_IsAConfigurationError()
    {
        var connection = TestEnvironment.RequireSearch();
        var applicationId = TestCache.NewApplicationId();
        var embeddings = new FixedEmbeddingGenerator(Dimensions, s_vectors);
        await using (var first = SemanticRuntime(embeddings, out var semantic, applicationId))
        {
            // A semantic lookup waits for the index, so the 8-dimension index certainly exists before the runtime stops.
            await semantic.GetOrCreateAsync(new SemanticCacheRequest("q", "m"), _ => Answer("a"), new SemanticCacheEntryOptions { AllowSemanticMatch = true }, Token);
        }

        await using var second = SemanticRuntime(new FixedEmbeddingGenerator(16), out var mismatched, applicationId, dimensions: 16);
        var exception = await Record.ExceptionAsync(async () =>
            await mismatched.GetOrCreateAsync(new SemanticCacheRequest("q2", "m"), _ => Answer("b"), new SemanticCacheEntryOptions { AllowSemanticMatch = true }, Token));
        var health = await second.GetMaintenance(string.Empty).CheckHealthAsync(Token);

        Assert.True(exception is CacheConfigurationException || health.Status == CacheHealthStatus.Unhealthy,
            "A dimension mismatch was neither reported as a configuration error nor as unhealthy. Exception: " + exception);
        await second.GetMaintenance(string.Empty).PurgeScopeAsync(cancellationToken: Token);
    }

    private static RedisCacheRuntime SemanticRuntime(FixedEmbeddingGenerator embeddings, out ISemanticCache semantic, string? applicationId = null, int dimensions = Dimensions)
    {
        var connection = TestEnvironment.RequireSearch();
        var id = applicationId ?? TestCache.NewApplicationId();
        var runtime = IshanovaRedisCache.Create(builder =>
        {
            builder.UseEmbeddingGenerator(embeddings);
            builder.AddCache(options => { options.ConnectionString = connection; options.ApplicationId = id; })
                .AddSemanticCache(options => options.Dimensions = dimensions);
        });
        semantic = runtime.GetSemanticCache(string.Empty);
        return runtime;
    }
}
