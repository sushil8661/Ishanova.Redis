using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Ishanova.Redis.RedisCache.Internal.Coordination;
using Ishanova.Redis.RedisCache.Internal.Entries;
using Ishanova.Redis.RedisCache.Internal.Keys;
using Ishanova.Redis.RedisCache.Serialization;

namespace Ishanova.Redis.RedisCache.Benchmarks;

/// <summary>Per-operation CPU and allocation cost of the code every read and write runs.</summary>
[MemoryDiagnoser]
public class HotPathBenchmarks
{
    private readonly CacheKeyBuilder _keys = new("isc", "a10-orders-api-default", 1, 16, 16, scopeInvalidation: true, hashKeys: false);
    private readonly PayloadCodec _codec = new(new SystemTextJsonCacheSerializer(), 1024 * 1024, 4 * 1024);
    private readonly SingleFlight _flight = new();
    private Order _order = null!;
    private byte[] _payload = null!;
    private byte[] _envelope = null!;

    [Params(256, 4096, 65536)]
    public int PayloadBytes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _order = new Order(42, "customer-42", new string('n', PayloadBytes));
        var encoded = _codec.Encode(_order);
        _payload = encoded.Bytes;
        _envelope = EntryEnvelopeCodec.Write(new EntryEnvelope
        {
            Kind = EntryKind.Value,
            OriginalTtlMs = 600_000,
            RetentionMs = 42_000,
            TypeFingerprint = 1,
            SerializerFingerprint = 2,
            IsCompressed = encoded.IsCompressed,
            Payload = _payload,
        });
    }

    [Benchmark]
    public string BuildEntryKeys() => _keys.ForEntry("tenant-1", "order:42").EntryKey;

    [Benchmark]
    public byte[] EncodePayload() => _codec.Encode(_order).Bytes;

    [Benchmark]
    public Order? DecodePayload()
    {
        var envelope = EntryEnvelopeCodec.Read(_envelope).Envelope!;
        _codec.TryDecode<Order>(envelope.Payload, envelope.IsCompressed, out var value, out _);
        return value;
    }

    [Benchmark]
    public byte[] WriteEnvelope() => EntryEnvelopeCodec.Write(new EntryEnvelope
    {
        Kind = EntryKind.Value,
        OriginalTtlMs = 600_000,
        RetentionMs = 42_000,
        Payload = _payload,
    });

    [Benchmark]
    public long ReadEnvelope() => EntryEnvelopeCodec.Read(_envelope).Envelope!.OriginalTtlMs;

    [Benchmark]
    public Task<string> SingleFlightUncontended() => _flight.RunAsync("key", static () => Task.FromResult("value"), static () => { }, CancellationToken.None);

    public sealed record Order(int Id, string Customer, string Notes);
}
