using System.Buffers;

namespace Gleaner.Core.Decoding;

/// <summary>Growable <see cref="IBufferWriter{T}"/> backed by <see cref="ArrayPool{T}.Shared"/>. Dispose to return the buffer.</summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer;
    private int _written;

    public PooledBufferWriter(int initialCapacity = 256)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Clamp(initialCapacity, 256, Array.MaxLength));
    }

    public int WrittenCount => _written;

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    public void Clear() => _written = 0;

    public byte[] ToArray() => _written == 0 ? Array.Empty<byte>() : _buffer.AsSpan(0, _written).ToArray();

    public void Advance(int count)
    {
        if ((uint)count > (uint)(_buffer.Length - _written)) throw new ArgumentOutOfRangeException(nameof(count));
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        data.CopyTo(GetSpan(data.Length));
        _written += data.Length;
    }

    public void Write(byte b)
    {
        GetSpan(1)[0] = b;
        _written++;
    }

    private void Ensure(int sizeHint)
    {
        if (sizeHint < 1) sizeHint = 1;
        if (_buffer.Length - _written >= sizeHint) return;

        long needed = (long)_written + sizeHint;
        if (needed > Array.MaxLength) throw new OutOfMemoryException("Decoded data exceeds the maximum buffer size.");
        long size = Math.Max(needed, Math.Min((long)Math.Max(_buffer.Length, 256) * 2, Array.MaxLength));
        var next = ArrayPool<byte>.Shared.Rent((int)size);
        _buffer.AsSpan(0, _written).CopyTo(next);
        var old = _buffer;
        _buffer = next;
        if (old.Length > 0) ArrayPool<byte>.Shared.Return(old);
    }

    public void Dispose()
    {
        var old = _buffer;
        _buffer = Array.Empty<byte>();
        _written = 0;
        if (old.Length > 0) ArrayPool<byte>.Shared.Return(old);
    }
}
