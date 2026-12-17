using System.Buffers.Binary;
using System.Text;

namespace Ishanova.Redis.RedisCache.Internal.Entries;

/// <summary>
/// Little-endian binary writer for envelope metadata. Explicit endianness keeps the wire format identical across
/// frameworks and machines, so applications on different runtimes can share a scope (§1.7.4).
/// </summary>
internal ref struct BinaryWriterCursor
{
    private readonly Span<byte> _buffer;
    private int _position;

    public BinaryWriterCursor(Span<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
    }

    public int Position => _position;

    public void WriteByte(byte value) => _buffer[_position++] = value;

    public void WriteInt32(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.Slice(_position), value);
        _position += sizeof(int);
    }

    public void WriteUInt32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.Slice(_position), value);
        _position += sizeof(uint);
    }

    public void WriteInt64(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.Slice(_position), value);
        _position += sizeof(long);
    }

    public void WriteToken(VersionToken token)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.Slice(_position), token.Incarnation);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.Slice(_position + sizeof(ulong)), token.Counter);
        _position += EnvelopeLayout.BinaryTokenLength;
    }

    public void WriteLengthPrefixedUtf8(byte[] utf8)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.Slice(_position), (ushort)utf8.Length);
        _position += sizeof(ushort);
        WriteBytes(utf8);
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(_buffer.Slice(_position));
        _position += bytes.Length;
    }
}

/// <summary>Bounds-checked little-endian reader. Every read fails softly, so corrupt data reads as invalid instead of throwing.</summary>
internal ref struct BinaryReaderCursor
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _position;

    public BinaryReaderCursor(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
    }

    public int Position => _position;

    public int Remaining => _buffer.Length - _position;

    public bool TryReadByte(out byte value)
    {
        value = 0;
        if (Remaining < 1)
        {
            return false;
        }

        value = _buffer[_position++];
        return true;
    }

    public bool TryReadInt32(out int value)
    {
        value = 0;
        if (Remaining < sizeof(int))
        {
            return false;
        }

        value = BinaryPrimitives.ReadInt32LittleEndian(_buffer.Slice(_position));
        _position += sizeof(int);
        return true;
    }

    public bool TryReadUInt32(out uint value)
    {
        value = 0;
        if (Remaining < sizeof(uint))
        {
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.Slice(_position));
        _position += sizeof(uint);
        return true;
    }

    public bool TryReadInt64(out long value)
    {
        value = 0;
        if (Remaining < sizeof(long))
        {
            return false;
        }

        value = BinaryPrimitives.ReadInt64LittleEndian(_buffer.Slice(_position));
        _position += sizeof(long);
        return true;
    }

    public bool TryReadToken(out VersionToken token)
    {
        token = default;
        if (Remaining < EnvelopeLayout.BinaryTokenLength)
        {
            return false;
        }

        var incarnation = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.Slice(_position));
        var counter = BinaryPrimitives.ReadInt64LittleEndian(_buffer.Slice(_position + sizeof(ulong)));
        _position += EnvelopeLayout.BinaryTokenLength;
        token = new VersionToken(incarnation, counter);
        return true;
    }

    public bool TryReadLengthPrefixedUtf8(out string text)
    {
        text = string.Empty;
        if (Remaining < sizeof(ushort))
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.Slice(_position));
        if (Remaining - sizeof(ushort) < length)
        {
            return false;
        }

        text = Encoding.UTF8.GetString(_buffer.Slice(_position + sizeof(ushort), length).ToArray());
        _position += sizeof(ushort) + length;
        return true;
    }

    public bool TrySkip(int count)
    {
        if (count < 0 || Remaining < count)
        {
            return false;
        }

        _position += count;
        return true;
    }
}
