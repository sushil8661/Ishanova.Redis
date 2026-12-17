using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Semantic;
using Ishanova.Redis.RedisCache.Semantic;
using Ishanova.Redis.RedisCache.Serialization;

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>Planned unit tests that had no dedicated implementation (ARCHITECTURE.md §16.1): U-04, U-11 to U-14.</summary>
public sealed class RemainingPlannedUnitTests
{
    private static EntryEnvelope Envelope(long originalTtlMs, long freshForMs = 0, long slidingMs = 0, long retentionMs = 0) => new()
    {
        Kind = EntryKind.Value,
        OriginalTtlMs = originalTtlMs,
        FreshForMs = freshForMs,
        SlidingMs = slidingMs,
        RetentionMs = retentionMs,
    };

    [Theory]
    [InlineData(-1, "Fresh")]   // no expiry: a foreign key; never treated as expired
    [InlineData(-2, "Expired")] // the key disappeared between commands
    [InlineData(0, "Expired")]
    [InlineData(1, "Fresh")]
    public void U04_Freshness_FromSpecialPttlValues(long pttl, string expected)
    {
        Assert.Equal(expected, EntryFreshness.Classify(Envelope(10_000), pttl).ToString());
    }

    [Fact]
    public void U04_Freshness_RetentionIsNotPartOfTheLogicalLifetime()
    {
        var envelope = Envelope(11_000, retentionMs: 1_000);

        Assert.Equal(FreshnessState.Expired, EntryFreshness.Classify(envelope, 1_000));
        Assert.Equal(FreshnessState.Fresh, EntryFreshness.Classify(envelope, 1_001));
        Assert.Equal(1, EntryFreshness.LogicalRemainingMs(envelope, 1_001));
        Assert.Equal(-1, EntryFreshness.LogicalRemainingMs(envelope, -1));
    }

    [Fact]
    public void U04_Freshness_FreshForBoundary_AndSlidingEntriesAreAlwaysFresh()
    {
        var envelope = Envelope(10_000, freshForMs: 4_000);

        Assert.Equal(FreshnessState.Fresh, EntryFreshness.Classify(envelope, 6_001)); // age 3 999 ms
        Assert.Equal(FreshnessState.Stale, EntryFreshness.Classify(envelope, 6_000)); // age 4 000 ms
        Assert.Equal(FreshnessState.Fresh, EntryFreshness.Classify(Envelope(10_000, freshForMs: 4_000, slidingMs: 5_000), 100));
        Assert.Equal(1, EntryFreshness.RemainingUntilRefreshBoundaryMs(envelope, 6_001));
    }

    public sealed record Order(int Id, string Customer, decimal Total, IReadOnlyList<string> Lines);

    [Fact]
    public void U11_Serializer_RoundTripsAValue_AndFingerprintsDistinguishTypes()
    {
        var codec = new PayloadCodec(new SystemTextJsonCacheSerializer(), maxPayloadBytes: 1 << 20, compressionThresholdBytes: 64);
        var order = new Order(7, "Ada", 12.5m, Enumerable.Range(0, 50).Select(i => "line " + i).ToList());

        var encoded = codec.Encode(order);
        var decoded = codec.TryDecode<Order>(encoded.Bytes, encoded.IsCompressed, out var value, out var error);

        Assert.True(encoded.Succeeded);
        Assert.True(encoded.IsCompressed); // above the 64-byte threshold
        Assert.True(decoded, error?.ToString());
        Assert.Equal(order.Id, value.Id);
        Assert.Equal(order.Lines, value.Lines);
        Assert.NotEqual(TypeFingerprint<Order>.Value, TypeFingerprint<string>.Value);
        Assert.NotEqual(TypeFingerprint<List<int>>.Value, TypeFingerprint<List<long>>.Value);
        Assert.Equal(TypeFingerprint<Order>.Value, TypeFingerprint<Order>.Value);
    }

    [Fact]
    public void U11_Serializer_PayloadAboveTheLimit_IsRejectedWithoutThrowing()
    {
        var codec = new PayloadCodec(new SystemTextJsonCacheSerializer(), maxPayloadBytes: 100, compressionThresholdBytes: 1 << 20);

        var encoded = codec.Encode(new string('x', 1_000));

        Assert.False(encoded.Succeeded);
        Assert.Equal(CacheWriteFailureReason.PayloadTooLarge, encoded.Failure);
    }

    [Fact]
    public void U12_PromptNormalization_KeepsCaseAndInnerSpaces_TrimsAndComposes()
    {
        Assert.Equal("Café au lait", PromptNormalizer.Normalize("  Café au lait \n"));
        Assert.NotEqual(PromptNormalizer.Normalize("Hello  world"), PromptNormalizer.Normalize("Hello world"));
        Assert.NotEqual(PromptNormalizer.Normalize("hello"), PromptNormalizer.Normalize("Hello"));
    }

    [Fact]
    public void U12_ScopeFingerprint_IsDeterministic_AndIndependentOfParameterOrder()
    {
        var first = new SemanticCacheRequest("q", "model") { Parameters = new Dictionary<string, string> { ["temperature"] = "0", ["system"] = "s1" } };
        var reordered = new SemanticCacheRequest("q", "model") { Parameters = new Dictionary<string, string> { ["system"] = "s1", ["temperature"] = "0" } };
        var otherValue = new SemanticCacheRequest("q", "model") { Parameters = new Dictionary<string, string> { ["system"] = "s1", ["temperature"] = "1" } };

        Assert.Equal(SemanticScope.Fingerprint(null, first), SemanticScope.Fingerprint(null, reordered));
        Assert.NotEqual(SemanticScope.Fingerprint(null, first), SemanticScope.Fingerprint(null, otherValue));
        Assert.NotEqual(SemanticScope.Fingerprint(null, first), SemanticScope.Fingerprint("tenant", first));
        Assert.NotEqual(SemanticScope.Fingerprint(null, first), SemanticScope.Fingerprint(null, first with { ModelId = "other" }));

        // Length prefixes: moving characters between fields never produces the same fingerprint.
        Assert.NotEqual(
            SemanticScope.Fingerprint(null, new SemanticCacheRequest("q", "ab") { Parameters = new Dictionary<string, string> { ["c"] = "" } }),
            SemanticScope.Fingerprint(null, new SemanticCacheRequest("q", "a") { Parameters = new Dictionary<string, string> { ["bc"] = "" } }));
    }

    [Fact]
    public void U12_GroupTag_SeparatesGroupsAndTheUngroupedSpace()
    {
        Assert.Equal(SemanticScope.NoGroupTag, SemanticScope.GroupTag(null));
        Assert.NotEqual(SemanticScope.GroupTag("a"), SemanticScope.GroupTag("b"));
        Assert.NotEqual(SemanticScope.NoGroupTag, SemanticScope.GroupTag("none"));
        Assert.Equal(SemanticScope.GroupTag("crm"), SemanticScope.GroupTag("crm"));
        Assert.Matches("^[0-9a-f]{32}$", SemanticScope.GroupTag("any name: with {braces}, spaces | and pipes"));
    }

    [Theory]
    [InlineData("0", 1.0)]
    [InlineData("0.05", 0.95)]
    [InlineData("1", 0.0)]
    [InlineData("2", -1.0)]
    [InlineData("1e-07", 0.9999999)]
    public void U13_CosineDistance_ConvertsToSimilarity(string distance, double similarity)
    {
        var reply = RedisResult.Create(
            new[]
            {
                RedisResult.Create((RedisValue)1, ResultType.Integer),
                RedisResult.Create((RedisValue)"doc", ResultType.BulkString),
                RedisResult.Create(
                    new[]
                    {
                        RedisResult.Create((RedisValue)"dist", ResultType.BulkString), RedisResult.Create((RedisValue)distance, ResultType.BulkString),
                        RedisResult.Create((RedisValue)"prompt", ResultType.BulkString), RedisResult.Create((RedisValue)"stored prompt", ResultType.BulkString),
                    },
                    ResultType.Array),
            },
            ResultType.Array);

        var candidate = Assert.Single(SemanticIndex.ParseCandidates(reply));

        Assert.Equal(similarity, candidate.Similarity, 9);
        Assert.Equal("stored prompt", candidate.Prompt);
    }

    [Theory]
    [InlineData(CacheWriteStatus.Written, true)]
    [InlineData(CacheWriteStatus.SupersededByNewerVersion, true)]
    [InlineData(CacheWriteStatus.ConditionNotMet, true)]
    [InlineData(CacheWriteStatus.Failed, false)]
    [InlineData(CacheWriteStatus.OutcomeUnknown, false)]
    public void U14_WriteResult_IsSuccess_OnlyWhenTheCacheHoldsCurrentData(CacheWriteStatus status, bool success)
    {
        var result = status switch
        {
            CacheWriteStatus.Written => CacheWriteResult.Written,
            CacheWriteStatus.SupersededByNewerVersion => CacheWriteResult.Superseded,
            CacheWriteStatus.ConditionNotMet => CacheWriteResult.ConditionNotMet,
            CacheWriteStatus.Failed => CacheWriteResult.Failed(CacheWriteFailureReason.Timeout),
            _ => CacheWriteResult.Unknown(CacheWriteFailureReason.Timeout, null),
        };

        Assert.Equal(status, result.Status);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(success ? CacheWriteFailureReason.None : CacheWriteFailureReason.Timeout, result.FailureReason);
    }
}
