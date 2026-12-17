using System.Buffers;
using System.Text.Json;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// The default <see cref="ICacheSerializer"/>, based on System.Text.Json. Polymorphic type-name handling is never
/// enabled by the library. Thread-safe.
/// </summary>
public sealed class SystemTextJsonCacheSerializer : ICacheSerializer
{
    private const string SerializerName = "System.Text.Json";

    private readonly JsonSerializerOptions? _options;

    /// <summary>Creates a serializer with System.Text.Json defaults.</summary>
    public SystemTextJsonCacheSerializer()
    {
    }

    /// <summary>Creates a serializer with the given options, for example with a source-generated context.</summary>
    /// <remarks>Applications sharing a scope must use compatible options, or reads may fail and be treated as misses.</remarks>
    public SystemTextJsonCacheSerializer(JsonSerializerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <inheritdoc />
    public string Name => SerializerName;

    /// <inheritdoc />
    public void Serialize<T>(T value, IBufferWriter<byte> destination)
    {
        using var writer = new Utf8JsonWriter(destination);
        JsonSerializer.Serialize(writer, value, _options);
    }

    /// <inheritdoc />
    public T Deserialize<T>(ReadOnlySequence<byte> source)
    {
        var reader = new Utf8JsonReader(source);
        return JsonSerializer.Deserialize<T>(ref reader, _options)!;
    }
}
