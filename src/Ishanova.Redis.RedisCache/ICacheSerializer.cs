using System.Buffers;

namespace Ishanova.Redis.RedisCache;

/// <summary>
/// Converts cached values to and from bytes. Implementations must be thread-safe.
/// The default is <see cref="SystemTextJsonCacheSerializer"/>.
/// </summary>
/// <remarks>
/// Byte arrays and strings never reach the serializer: they are stored raw. A serializer exception during a write is
/// reported as <see cref="CacheWriteFailureReason.SerializationFailed"/>; during a read, the entry is treated as a miss,
/// logged (rate-limited) and counted in <c>cache.payload.invalid</c>. Serializer exceptions never escape cache calls.
/// </remarks>
/// <example>
/// <code language="csharp">
/// services.AddIshanovaRedisCache(options =&gt; options.ConnectionString = "localhost:6379")
///         .UseSerializer&lt;MyMessagePackSerializer&gt;();
/// </code>
/// </example>
public interface ICacheSerializer
{
    /// <summary>
    /// A stable identifier stored (as a fingerprint) in every entry. Changing it makes existing entries read as misses,
    /// never as wrongly decoded data. Applications sharing a scope must use the same serializer name.
    /// </summary>
    string Name { get; }

    /// <summary>Writes <paramref name="value"/> to <paramref name="destination"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <param name="destination">The buffer to write to.</param>
    void Serialize<T>(T value, IBufferWriter<byte> destination);

    /// <summary>Reads a value of type <typeparamref name="T"/> from <paramref name="source"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="source">The serialized bytes.</param>
    /// <returns>The deserialized value. Throw on malformed input; the cache treats the entry as a miss.</returns>
    T Deserialize<T>(ReadOnlySequence<byte> source);
}
