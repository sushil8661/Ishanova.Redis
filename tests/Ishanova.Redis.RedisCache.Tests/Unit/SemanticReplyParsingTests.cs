using Ishanova.Redis.RedisCache.Internal.Semantic;

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>
/// FT.SEARCH replies as Redis 8.12.2 sends them under each protocol (shapes captured from the server). The protocol is the
/// application's connection setting: StackExchange.Redis 3.x defaults to RESP3, 2.x to RESP2.
/// </summary>
public sealed class SemanticReplyParsingTests
{
    private const string DocumentKey = "isc:s-x:v1:sem:doc:1";

    [Fact]
    public void Resp2Reply_YieldsTheCandidate()
    {
        var reply = Array(
            Integer(1),
            Bulk(DocumentKey),
            Array(Bulk("dist"), Bulk("0.25"), Bulk("content"), Bulk("c1"), Bulk("ver"), Bulk("v1"), Bulk("meta"), Bulk("")));

        AssertSingleCandidate(SemanticIndex.ParseCandidates(reply));
    }

    [Fact]
    public void Resp3Reply_YieldsTheCandidate()
    {
        var result = Map(
            Simple("id"), Bulk(DocumentKey),
            Simple("extra_attributes"), Map(Bulk("dist"), Bulk("0.25"), Bulk("content"), Bulk("c1"), Bulk("ver"), Bulk("v1"), Bulk("meta"), Bulk("")),
            Simple("values"), Array());
        var reply = Map(
            Simple("attributes"), Array(),
            Simple("format"), Simple("STRING"),
            Simple("results"), Array(result),
            Simple("total_results"), Integer(1),
            Simple("warning"), Array());

        AssertSingleCandidate(SemanticIndex.ParseCandidates(reply));
    }

    [Fact]
    public void Resp3Reply_WithoutResults_YieldsNothing()
    {
        var reply = Map(Simple("results"), Array(), Simple("total_results"), Integer(0));

        Assert.Empty(SemanticIndex.ParseCandidates(reply));
    }

    private static void AssertSingleCandidate(List<SemanticCandidate> candidates)
    {
        var candidate = Assert.Single(candidates);
        Assert.Equal(DocumentKey, candidate.DocumentKey);
        Assert.Equal("c1", candidate.ContentKey);
        Assert.Equal("v1", candidate.Version);
        Assert.Equal(0.75, candidate.Similarity, 6);
    }

    private static RedisResult Array(params RedisResult[] items) => RedisResult.Create(items, ResultType.Array);

    private static RedisResult Map(params RedisResult[] items) => RedisResult.Create(items, ResultType.Map);

    private static RedisResult Bulk(string value) => RedisResult.Create((RedisValue)value, ResultType.BulkString);

    private static RedisResult Simple(string value) => RedisResult.Create((RedisValue)value, ResultType.SimpleString);

    private static RedisResult Integer(long value) => RedisResult.Create((RedisValue)value, ResultType.Integer);
}
