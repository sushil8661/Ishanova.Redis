using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text;
using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Serialization;

/// <summary>An encoded payload, or why encoding failed.</summary>
internal readonly struct EncodedPayload
{
    private EncodedPayload(byte[] bytes, bool isCompressed, CacheWriteFailureReason failure, Exception? exception)
    {
        Bytes = bytes;
        IsCompressed = isCompressed;
        Failure = failure;
        Exception = exception;
    }

    public byte[] Bytes { get; }

    public bool IsCompressed { get; }

    public CacheWriteFailureReason Failure { get; }

    public Exception? Exception { get; }

    public bool Succeeded => Failure == CacheWriteFailureReason.None;

    public static EncodedPayload Success(byte[] bytes, bool isCompressed) => new(bytes, isCompressed, CacheWriteFailureReason.None, null);

    public static EncodedPayload Failed(CacheWriteFailureReason reason, Exception? exception = null) =>
        new(Array.Empty<byte>(), false, reason, exception);
}

/// <summary>
/// Serializes values and applies the size limit and Deflate compression (§7.2). Deflate rather than Brotli,
/// because .NET Framework and netstandard2.0 have no Brotli, and shared scopes must interoperate across frameworks.
/// </summary>
/// <remarks>
/// Byte-array and <see cref="string"/> values bypass the serializer: bytes are stored as-is and strings as
/// UTF-8. JSON would grow a byte array by a third (Base64) and add quotes and escaping to strings, and these are exactly
/// the values of API-response and <c>IDistributedCache</c> caching. Raw entries carry their own serializer fingerprint,
/// so they never decode through, or as, a serializer's format.
/// </remarks>
internal sealed class PayloadCodec
{
    private const int DecompressionCopyBufferBytes = 16 * 1024;
    private const string RawSerializerName = "ishanova.raw";

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly ICacheSerializer _serializer;
    private readonly int _maxPayloadBytes;
    private readonly int _compressionThresholdBytes;

    public PayloadCodec(ICacheSerializer serializer, int maxPayloadBytes, int compressionThresholdBytes)
    {
        _serializer = serializer;
        _maxPayloadBytes = maxPayloadBytes;
        _compressionThresholdBytes = compressionThresholdBytes;
        SerializerFingerprint = Fingerprint.Of(serializer.Name);
    }

    public uint SerializerFingerprint { get; }

    /// <summary>The fingerprint stored with, and required of, entries of type <typeparamref name="T"/>.</summary>
    public uint FingerprintFor<T>() => IsRaw<T>() ? RawFingerprint.Value : SerializerFingerprint;

    public EncodedPayload Encode<T>(T value)
    {
        byte[] bytes;
        try
        {
            bytes = Serialize(value);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return EncodedPayload.Failed(CacheWriteFailureReason.SerializationFailed, exception);
        }

        if (bytes.Length > _maxPayloadBytes)
        {
            return EncodedPayload.Failed(CacheWriteFailureReason.PayloadTooLarge);
        }

        if (bytes.Length < _compressionThresholdBytes)
        {
            return EncodedPayload.Success(bytes, isCompressed: false);
        }

        var compressed = Compress(bytes);

        // Incompressible data is stored as-is, so reads never pay for useless decompression.
        return compressed.Length < bytes.Length
            ? EncodedPayload.Success(compressed, isCompressed: true)
            : EncodedPayload.Success(bytes, isCompressed: false);
    }

    /// <summary>Decodes a payload. Returns <see langword="false"/> for corrupt or oversized data (read as a miss), with the cause in <paramref name="error"/> when one was thrown.</summary>
    public bool TryDecode<T>(ReadOnlyMemory<byte> payload, bool isCompressed, out T value, out Exception? error)
    {
        value = default!;
        error = null;
        try
        {
            var bytes = payload;
            if (isCompressed)
            {
                var decompressed = TryDecompress(payload);
                if (decompressed is null)
                {
                    return false;
                }

                bytes = decompressed;
            }

            value = Deserialize<T>(bytes);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            error = exception;
            return false;
        }
    }

    private static bool IsRaw<T>() => typeof(T) == typeof(byte[]) || typeof(T) == typeof(string);

    private byte[] Serialize<T>(T value)
    {
        if (typeof(T) == typeof(byte[]))
        {
            return (byte[]?)(object?)value ?? throw new ArgumentNullException(nameof(value), "A null byte array cannot be cached.");
        }

        if (typeof(T) == typeof(string))
        {
            return s_utf8.GetBytes((string?)(object?)value ?? throw new ArgumentNullException(nameof(value), "A null string cannot be cached."));
        }

        var buffer = new GrowableBufferWriter();
        _serializer.Serialize(value, buffer);
        return buffer.ToArray();
    }

    private T Deserialize<T>(ReadOnlyMemory<byte> bytes)
    {
        if (typeof(T) == typeof(byte[]))
        {
            return (T)(object)bytes.ToArray();
        }

        if (typeof(T) == typeof(string))
        {
            return (T)(object)TextEncoding.GetUtf8String(s_utf8, bytes.Span);
        }

        return _serializer.Deserialize<T>(new ReadOnlySequence<byte>(bytes));
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Decompresses with a size cap, so a corrupt or hostile payload in a shared scope cannot exhaust memory.
    /// </summary>
    private byte[]? TryDecompress(ReadOnlyMemory<byte> payload)
    {
        using var input = new MemoryStream(payload.ToArray(), writable: false);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var copyBuffer = new byte[DecompressionCopyBufferBytes];
        int read;
        while ((read = deflate.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
        {
            if (output.Length + read > _maxPayloadBytes)
            {
                return null;
            }

            output.Write(copyBuffer, 0, read);
        }

        return output.ToArray();
    }

    /// <summary>Computed once: the fingerprint of the built-in raw byte/string format.</summary>
    private static class RawFingerprint
    {
        public static readonly uint Value = Fingerprint.Of(RawSerializerName);
    }
}
