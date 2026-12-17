using Ishanova.Redis.RedisCache.Internal.Compatibility;

namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>The result of decoding a stored entry value.</summary>
internal readonly struct EnvelopeReadResult
{
    public EnvelopeReadResult(EntryState state, EntryEnvelope? envelope, string? invalidReason)
    {
        State = state;
        Envelope = envelope;
        InvalidReason = invalidReason;
    }

    /// <summary>The state the scripts would observe for this value; used as the expected state of a later write.</summary>
    public EntryState State { get; }

    /// <summary>The decoded envelope, or <see langword="null"/> when the value is unreadable.</summary>
    public EntryEnvelope? Envelope { get; }

    /// <summary>Why the value is unreadable (a bounded metric tag value), or <see langword="null"/>.</summary>
    public string? InvalidReason { get; }
}

/// <summary>
/// Writes and reads entry envelopes (ARCHITECTURE.md §7). The envelope layout lives here and in <see cref="EnvelopeLayout"/>
/// only. Span-based code is used because this runs on every read and write.
/// </summary>
internal static class EntryEnvelopeCodec
{
    public const string ReasonTruncated = "truncated";
    public const string ReasonUnknownFormat = "unknown_format";
    public const string ReasonForeign = "foreign";

    /// <summary>
    /// Fixed metadata bytes after the metadata-length field: TTL, fresh-for, sliding, max lifetime (4 × int64),
    /// factory duration (int32), type and serializer fingerprints (2 × uint32) and the payload flags byte.
    /// </summary>
    private const int FixedMetadataLength = (4 * sizeof(long)) + sizeof(int) + (2 * sizeof(uint)) + 1;

    /// <summary>
    /// Builds the stored value. The token and created-at fields are zeros; <c>entry_write.lua</c> patches them atomically.
    /// </summary>
    public static byte[] Write(EntryEnvelope envelope)
    {
        var encodedIds = SnapshotCodec.EncodeIds(envelope.Snapshot);
        var metadataLength = FixedMetadataLength + SnapshotCodec.GetLength(encodedIds);
        var payload = envelope.Payload.Span;
        var totalLength = EnvelopeLayout.ControlBlockLength + sizeof(int) + metadataLength + sizeof(int) + payload.Length;

        var buffer = new byte[totalLength];
        WriteControlBlock(buffer, envelope);

        var writer = new BinaryWriterCursor(buffer.AsSpan(EnvelopeLayout.ControlBlockLength));
        writer.WriteInt32(metadataLength);
        writer.WriteInt64(envelope.OriginalTtlMs);
        writer.WriteInt64(envelope.FreshForMs);
        writer.WriteInt64(envelope.SlidingMs);
        writer.WriteInt64(envelope.MaxLifetimeMs);
        writer.WriteInt32(envelope.LastFactoryDurationMs);
        writer.WriteUInt32(envelope.TypeFingerprint);
        writer.WriteUInt32(envelope.SerializerFingerprint);
        writer.WriteByte(envelope.IsCompressed ? EnvelopeLayout.CompressedFlag : (byte)0);
        SnapshotCodec.Write(ref writer, envelope.Snapshot, encodedIds);
        writer.WriteInt32(payload.Length);
        writer.WriteBytes(payload);
        return buffer;
    }

    /// <summary>
    /// Decodes a stored value. The observed state follows the same rules as <c>read_entry</c> in the Lua prelude, so the
    /// client and the scripts always agree on it: no "IC" magic is foreign; a readable token is the state even for an
    /// unknown format revision (so the entry can be replaced); anything else written by the library is invalid.
    /// </summary>
    public static EnvelopeReadResult Read(byte[] value)
    {
        if (value.Length < 2 || value[0] != EnvelopeLayout.MagicFirst || value[1] != EnvelopeLayout.MagicSecond)
        {
            return new EnvelopeReadResult(EntryState.Foreign, null, ReasonForeign);
        }

        if (!TryReadToken(value, out var token))
        {
            return new EnvelopeReadResult(EntryState.Invalid, null, ReasonTruncated);
        }

        var state = EntryState.FromToken(token);
        if (value[EnvelopeLayout.FormatOffset] != EnvelopeLayout.FormatVersion)
        {
            return new EnvelopeReadResult(state, null, ReasonUnknownFormat);
        }

        if (!TryReadControlBlock(value, token, out var block))
        {
            return new EnvelopeReadResult(state, null, ReasonTruncated);
        }

        if (block.Kind == EntryKind.Tombstone)
        {
            return new EnvelopeReadResult(state, new EntryEnvelope { Kind = block.Kind, Token = block.Token, CreatedAtMs = block.CreatedAtMs }, null);
        }

        var envelope = TryReadMetadata(value, block);
        return envelope is null
            ? new EnvelopeReadResult(state, null, ReasonTruncated)
            : new EnvelopeReadResult(state, envelope, null);
    }

    private static void WriteControlBlock(byte[] buffer, EntryEnvelope envelope)
    {
        buffer[0] = EnvelopeLayout.MagicFirst;
        buffer[1] = EnvelopeLayout.MagicSecond;
        buffer[EnvelopeLayout.FormatOffset] = EnvelopeLayout.FormatVersion;
        buffer[EnvelopeLayout.KindOffset] = (byte)envelope.Kind;
        for (var i = EnvelopeLayout.IncarnationOffset; i < EnvelopeLayout.SourceVersionFlagOffset; i++)
        {
            buffer[i] = (byte)'0';
        }

        buffer[EnvelopeLayout.SourceVersionFlagOffset] = envelope.SourceVersion is null ? EnvelopeLayout.NoSourceVersion : EnvelopeLayout.HasSourceVersion;
        WriteAscii(buffer, EnvelopeLayout.SourceVersionOffset, EnvelopeLayout.EncodeSourceVersion(envelope.SourceVersion ?? 0));
        WriteAscii(buffer, EnvelopeLayout.RetentionOffset, TextEncoding.ToHex16((ulong)envelope.RetentionMs));
    }

    private static void WriteAscii(byte[] buffer, int offset, string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            buffer[offset + i] = (byte)text[i];
        }
    }

    /// <summary>Reads the token, which sits at the same offsets in every format revision.</summary>
    private static bool TryReadToken(byte[] value, out VersionToken token)
    {
        token = default;
        if (value.Length < EnvelopeLayout.CreatedAtOffset
            || !TryParseHex(value, EnvelopeLayout.IncarnationOffset, out var incarnation)
            || !TryParseHex(value, EnvelopeLayout.CounterOffset, out var counter))
        {
            return false;
        }

        token = new VersionToken(incarnation, (long)counter);
        return true;
    }

    private static bool TryReadControlBlock(byte[] value, VersionToken token, out ControlBlock block)
    {
        block = default;
        if (value.Length < EnvelopeLayout.ControlBlockLength
            || !TryParseHex(value, EnvelopeLayout.CreatedAtOffset, out var created)
            || !TryParseHex(value, EnvelopeLayout.SourceVersionOffset, out var sourceVersion)
            || !TryParseHex(value, EnvelopeLayout.RetentionOffset, out var retention))
        {
            return false;
        }

        var kind = (EntryKind)value[EnvelopeLayout.KindOffset];
        long? version = value[EnvelopeLayout.SourceVersionFlagOffset] == EnvelopeLayout.HasSourceVersion
            ? EnvelopeLayout.DecodeSourceVersion(sourceVersion)
            : null;
        block = new ControlBlock(kind, token, (long)created, version, (long)retention);
        return kind is EntryKind.Value or EntryKind.NotFound or EntryKind.Tombstone;
    }

    private static EntryEnvelope? TryReadMetadata(byte[] value, ControlBlock block)
    {
        var reader = new BinaryReaderCursor(value.AsSpan(EnvelopeLayout.ControlBlockLength));
        if (!reader.TryReadInt32(out var metadataLength) || metadataLength < FixedMetadataLength)
        {
            return null;
        }

        var metadataStart = reader.Position;
        if (!reader.TryReadInt64(out var originalTtl)
            || !reader.TryReadInt64(out var freshFor)
            || !reader.TryReadInt64(out var sliding)
            || !reader.TryReadInt64(out var maxLifetime)
            || !reader.TryReadInt32(out var factoryDuration)
            || !reader.TryReadUInt32(out var typeFingerprint)
            || !reader.TryReadUInt32(out var serializerFingerprint)
            || !reader.TryReadByte(out var flags)
            || !SnapshotCodec.TryRead(ref reader, out var snapshot))
        {
            return null;
        }

        // Skips metadata fields appended by a later format revision that still uses format byte '1'.
        if (!reader.TrySkip(metadataLength - (reader.Position - metadataStart))
            || !reader.TryReadInt32(out var payloadLength)
            || payloadLength < 0
            || payloadLength != reader.Remaining)
        {
            return null;
        }

        var payloadOffset = EnvelopeLayout.ControlBlockLength + reader.Position;
        return new EntryEnvelope
        {
            Kind = block.Kind,
            Token = block.Token,
            CreatedAtMs = block.CreatedAtMs,
            OriginalTtlMs = originalTtl,
            FreshForMs = freshFor,
            SlidingMs = sliding,
            MaxLifetimeMs = maxLifetime,
            RetentionMs = block.RetentionMs,
            SourceVersion = block.SourceVersion,
            LastFactoryDurationMs = factoryDuration,
            TypeFingerprint = typeFingerprint,
            SerializerFingerprint = serializerFingerprint,
            IsCompressed = (flags & EnvelopeLayout.CompressedFlag) != 0,
            Snapshot = snapshot,
            Payload = new ReadOnlyMemory<byte>(value, payloadOffset, payloadLength),
        };
    }

    private static bool TryParseHex(byte[] value, int offset, out ulong result)
    {
        result = 0;
        for (var i = offset; i < offset + EnvelopeLayout.HexFieldLength; i++)
        {
            var digit = TextEncoding.HexDigitValue(value[i]);
            if (digit < 0)
            {
                return false;
            }

            result = (result << 4) | (uint)digit;
        }

        return true;
    }
}

/// <summary>The decoded fields of an entry's control block.</summary>
internal readonly struct ControlBlock
{
    public ControlBlock(EntryKind kind, VersionToken token, long createdAtMs, long? sourceVersion, long retentionMs)
    {
        Kind = kind;
        Token = token;
        CreatedAtMs = createdAtMs;
        SourceVersion = sourceVersion;
        RetentionMs = retentionMs;
    }

    public EntryKind Kind { get; }

    public VersionToken Token { get; }

    public long CreatedAtMs { get; }

    public long? SourceVersion { get; }

    public long RetentionMs { get; }
}
