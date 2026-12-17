using System.Net.Sockets;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Internal.Resilience;

namespace Ishanova.Redis.RedisCache.Tests.Unit;

/// <summary>U-01 (key encoding), U-02 (envelope) and U-16 (error classification).</summary>
[Trait("Category", "Unit")]
public sealed class KeyAndEnvelopeTests
{
    [Fact]
    public void U01_ReadableKey_IsLengthPrefixedSoTenantAndKeyCannotCollide()
    {
        var first = KeySegmentEncoder.EncodeIdentifier("ab", "c");
        var second = KeySegmentEncoder.EncodeIdentifier("a", "bc");

        Assert.Equal("r:2:ab:c", first);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("has{brace}")]
    [InlineData("line\nbreak")]
    [InlineData("tab\there")]
    public void U01_KeyWithHashTagOrControlCharacters_IsHashed(string key)
    {
        var encoded = KeySegmentEncoder.EncodeIdentifier(null, key);

        Assert.StartsWith("h:", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("{", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("}", encoded, StringComparison.Ordinal);
    }

    [Fact]
    public void U01_VeryLongKey_IsHashedToBoundedLength()
    {
        var encoded = KeySegmentEncoder.EncodeIdentifier("tenant", new string('k', 10_000));

        Assert.StartsWith("h:", encoded, StringComparison.Ordinal);
        Assert.True(encoded.Length < 100, "Hashed identifier has length " + encoded.Length);
    }

    [Fact]
    public void U01_HashKeysOption_HashesEvenReadableKeys()
    {
        Assert.StartsWith("h:", KeySegmentEncoder.EncodeIdentifier(null, "user@example.com", alwaysHash: true), StringComparison.Ordinal);
    }

    [Fact]
    public void U01_EntryKey_PutsTheIdentifierInsideOneHashTag()
    {
        var builder = new CacheKeyBuilder("isc", "a3-app-default", schemaVersion: 1, scopeEpochShards: 16, lruPartitions: 16, scopeInvalidation: true, hashKeys: false);

        var keys = builder.ForEntry("t1", "order:1");

        Assert.Equal("isc:a3-app-default:v1:e:{r:2:t1:order:1}", keys.EntryKey);
    }

    [Theory]
    [InlineData("valid_Name-1", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("colon:no", false)]
    public void U01_NameValidation_AcceptsOnlyTheDocumentedAlphabet(string name, bool expected)
    {
        Assert.Equal(expected, KeySegmentEncoder.IsValidName(name));
    }

    [Fact]
    public void U01_IsolatedAndSharedScopes_NeverProduceTheSameSegment()
    {
        var isolated = KeySegmentEncoder.BuildScopeSegment(CacheSharing.Isolated, "s1-x", "default", null);
        var shared = KeySegmentEncoder.BuildScopeSegment(CacheSharing.Shared, null, "default", "x");

        Assert.NotEqual(isolated, shared);
        Assert.Equal("a4-s1-x-default", isolated);
        Assert.Equal("s1-x-default", shared);
    }

    [Fact]
    public void U01_ScopeSegment_SeparatesNamespacesInBothModes()
    {
        Assert.NotEqual(
            KeySegmentEncoder.BuildScopeSegment(CacheSharing.Shared, null, "orders", "catalog"),
            KeySegmentEncoder.BuildScopeSegment(CacheSharing.Shared, null, "billing", "catalog"));
        Assert.NotEqual(
            KeySegmentEncoder.BuildScopeSegment(CacheSharing.Isolated, "app", "orders", null),
            KeySegmentEncoder.BuildScopeSegment(CacheSharing.Isolated, "app", "billing", null));

        // Length prefixes keep (name, namespace) pairs unambiguous even when names contain the separator.
        Assert.NotEqual(
            KeySegmentEncoder.BuildScopeSegment(CacheSharing.Shared, null, "c", "a-b"),
            KeySegmentEncoder.BuildScopeSegment(CacheSharing.Shared, null, "b-c", "a"));
    }

    [Fact]
    public void U02_Envelope_RoundTripsEveryField()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5 };
        var written = EntryEnvelopeCodec.Write(new EntryEnvelope
        {
            Kind = EntryKind.Value,
            OriginalTtlMs = 60_000,
            FreshForMs = 30_000,
            SlidingMs = 0,
            MaxLifetimeMs = 120_000,
            RetentionMs = 42_000,
            LastFactoryDurationMs = 17,
            TypeFingerprint = 0xDEADBEEF,
            SerializerFingerprint = 0x01020304,
            IsCompressed = true,
            Payload = payload,
        });

        var read = EntryEnvelopeCodec.Read(written);

        Assert.NotNull(read.Envelope);
        var envelope = read.Envelope!;
        Assert.Equal(EntryKind.Value, envelope.Kind);
        Assert.Equal(60_000, envelope.OriginalTtlMs);
        Assert.Equal(30_000, envelope.FreshForMs);
        Assert.Equal(120_000, envelope.MaxLifetimeMs);
        Assert.Equal(17, envelope.LastFactoryDurationMs);
        Assert.Equal(0xDEADBEEFu, envelope.TypeFingerprint);
        Assert.Equal(0x01020304u, envelope.SerializerFingerprint);
        Assert.True(envelope.IsCompressed);
        Assert.Equal(payload, envelope.Payload.ToArray());
    }

    [Fact]
    public void U02_ForeignValue_IsReportedAsForeign()
    {
        var read = EntryEnvelopeCodec.Read(System.Text.Encoding.UTF8.GetBytes("plain string written by another client"));

        Assert.Equal(EntryState.Foreign, read.State);
        Assert.Null(read.Envelope);
    }

    [Fact]
    public void U02_TruncatedEnvelope_IsNeverDecoded()
    {
        var written = EntryEnvelopeCodec.Write(new EntryEnvelope { Kind = EntryKind.Value, Payload = new byte[100] });

        for (var length = 2; length < written.Length; length += 7)
        {
            var read = EntryEnvelopeCodec.Read(written.Take(length).ToArray());
            Assert.Null(read.Envelope);
        }
    }

    [Fact]
    public void U16_Classifier_MapsEachErrorFamily()
    {
        // The message-only constructor exists in StackExchange.Redis 2.x and 3.x (obsolete in 3.x); the tests compile against both (X-05).
#pragma warning disable CS0618
        var oom = RedisErrorClassifier.Classify(new RedisServerException("OOM command not allowed when used memory > 'maxmemory'."))!;
        var readOnly = RedisErrorClassifier.Classify(new RedisServerException("READONLY You can't write against a read only replica."))!;
        var wrongType = RedisErrorClassifier.Classify(new RedisServerException("WRONGTYPE Operation against a key holding the wrong kind of value"))!;
#pragma warning restore CS0618
        var socket = RedisErrorClassifier.Classify(new SocketException())!;

        Assert.True(oom.IsOutOfMemory);
        Assert.False(oom.CountsTowardCircuit);
        Assert.True(readOnly.OutcomeUnknown);
        Assert.True(readOnly.CountsTowardCircuit);
        Assert.Equal(CacheWriteFailureReason.ForeignValue, wrongType.Reason);
        Assert.Equal(CacheWriteFailureReason.RedisUnavailable, socket.Reason);
        Assert.True(socket.CountsTowardCircuit);
        Assert.Null(RedisErrorClassifier.Classify(new InvalidOperationException("not a Redis error")));
    }
}
