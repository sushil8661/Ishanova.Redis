namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>
/// Fixed offsets and sizes of the entry envelope (ARCHITECTURE.md §7.1, §7.2). The control block is ASCII so the Lua
/// scripts can read and compare it with <c>GETRANGE</c> and string comparison, without parsing binary data.
/// </summary>
/// <remarks>
/// Control block (format '2', 85 bytes): magic "IC", format, kind, incarnation (16 hex), counter (16 hex),
/// created-at (16 hex, written by Lua), source-version flag ('0' none, '1' set), source version (16 hex, order-preserving),
/// fail-safe retention in milliseconds (16 hex).
/// </remarks>
internal static class EnvelopeLayout
{
    public const byte MagicFirst = (byte)'I';
    public const byte MagicSecond = (byte)'C';
    public const byte FormatVersion = (byte)'2';
    public const int FormatOffset = 2;
    public const int KindOffset = 3;
    public const int IncarnationOffset = 4;
    public const int CounterOffset = 20;
    public const int CreatedAtOffset = 36;
    public const int SourceVersionFlagOffset = 52;
    public const int SourceVersionOffset = 53;
    public const int RetentionOffset = 69;
    public const int HexFieldLength = 16;

    /// <summary>Flipping the sign bit maps signed source versions onto unsigned values in the same order.</summary>
    private const ulong SignBit = 0x8000_0000_0000_0000UL;
    public const int ControlBlockLength = RetentionOffset + HexFieldLength;

    /// <summary>Offset of the original-TTL metadata field (after the control block and the metadata length); patched by <c>entry_expire.lua</c>.</summary>
    public const int OriginalTtlOffset = ControlBlockLength + sizeof(int);

    public const byte NoSourceVersion = (byte)'0';
    public const byte HasSourceVersion = (byte)'1';

    /// <summary>Byte length of a token in binary metadata: uint64 incarnation + int64 counter.</summary>
    public const int BinaryTokenLength = 16;

    /// <summary>Payload flag: raw Deflate compression.</summary>
    public const byte CompressedFlag = 1;

    /// <summary>Longest encoded tag or group identifier, in bytes (uint16 length prefix).</summary>
    public const int MaxTagIdBytes = ushort.MaxValue;

    /// <summary>
    /// Encodes a source version as 16 lowercase hex digits whose string order equals the numeric order of signed
    /// versions (the sign bit is flipped), so Lua compares versions as strings without 64-bit arithmetic.
    /// </summary>
    public static string EncodeSourceVersion(long version) =>
        Compatibility.TextEncoding.ToHex16((ulong)version ^ SignBit);

    public static long DecodeSourceVersion(ulong encoded) => (long)(encoded ^ SignBit);
}
