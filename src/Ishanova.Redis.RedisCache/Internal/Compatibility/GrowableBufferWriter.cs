using System.Buffers;

namespace Ishanova.Redis.RedisCache.Internal.Compatibility;

/// <summary>
/// A minimal <see cref="IBufferWriter{T}"/> over a growing array. <c>ArrayBufferWriter</c> is not available on
/// netstandard2.0 or .NET Framework, so this keeps serialization code identical on every target.
/// </summary>
internal sealed class GrowableBufferWriter : IBufferWriter<byte>
{
    private const int DefaultInitialCapacity = 256;

    private byte[] _buffer;
    private int _written;

    public GrowableBufferWriter(int initialCapacity = DefaultInitialCapacity)
    {
        _buffer = new byte[Math.Max(initialCapacity, 1)];
    }

    public int WrittenCount => _written;

    public ReadOnlySpan<byte> WrittenSpan => new(_buffer, 0, _written);

    public void Advance(int count)
    {
        if (count < 0 || _written + count > _buffer.Length)
        {
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        }

        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    public byte[] ToArray() => WrittenSpan.ToArray();

    private void EnsureCapacity(int sizeHint)
    {
        var required = _written + Math.Max(sizeHint, 1);
        if (required <= _buffer.Length)
        {
            return;
        }

        var newSize = Math.Max(required, _buffer.Length * 2);
        Array.Resize(ref _buffer, newSize);
    }
}
