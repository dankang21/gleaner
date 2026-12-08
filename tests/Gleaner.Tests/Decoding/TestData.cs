using System.Buffers;
using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

internal static class TestData
{
    public static byte[] Random(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static byte[] Bytes(string latin1) => Encoding.Latin1.GetBytes(latin1);

    public static string Text(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    public static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        int offset = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, offset);
            offset += p.Length;
        }
        return result;
    }

    /// <summary>Replaces every CRLF with <paramref name="lineEnd"/>.</summary>
    public static byte[] WithLineEndings(byte[] body, string lineEnd) =>
        Bytes(Text(body).Replace("\r\n", lineEnd, StringComparison.Ordinal));

    public static (DecodedPart? Part, byte[] Data) YDecode(byte[] body)
    {
        var writer = new ArrayBufferWriter<byte>();
        var part = YEnc.TryDecode(body, writer);
        return (part, writer.WrittenSpan.ToArray());
    }

    public static (DecodedPart? Part, byte[] Data) UUDecode(byte[] body, bool allowHeaderless = false)
    {
        var writer = new ArrayBufferWriter<byte>();
        var part = UUEncoding.TryDecode(body, writer, allowHeaderless);
        return (part, writer.WrittenSpan.ToArray());
    }

    public static string[] Lines(byte[] body) =>
        Text(body).Split("\r\n", StringSplitOptions.None);
}

/// <summary>
/// Strict <see cref="IBufferWriter{T}"/>: every GetSpan returns a fresh buffer of exactly the requested size, and only
/// advanced bytes are kept, so writing outside the GetSpan/Advance protocol shows up as wrong data.
/// </summary>
internal sealed class StrictBufferWriter : IBufferWriter<byte>
{
    private readonly List<byte> _data = new();
    private byte[]? _current;

    public int GetSpanCalls { get; private set; }

    public byte[] ToArray() => _data.ToArray();

    public void Advance(int count)
    {
        if (_current is null) throw new InvalidOperationException("Advance without GetSpan.");
        if (count < 0 || count > _current.Length) throw new ArgumentOutOfRangeException(nameof(count));
        _data.AddRange(_current.AsSpan(0, count).ToArray());
        _current = null;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        GetSpanCalls++;
        _current = new byte[Math.Max(1, sizeHint)];
        Array.Fill(_current, (byte)0xCC);
        return _current;
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
}
