using System.Buffers;

namespace Gleaner.Core.Decoding;

/// <summary>Auto-detecting decoder for binary article bodies: yEnc first, then UUencode.</summary>
public static class BodyDecoder
{
    /// <summary>Returns null when the body carries no recognizable binary encoding.</summary>
    public static DecodedPart? Decode(ReadOnlySpan<byte> body, IBufferWriter<byte> output, bool allowHeaderlessUU = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        // Both decoders return null without writing anything when their format is absent.
        return YEnc.TryDecode(body, output) ?? UUEncoding.TryDecode(body, output, allowHeaderlessUU);
    }

    /// <summary>Convenience overload returning the decoded bytes.</summary>
    public static DecodedPart? Decode(ReadOnlySpan<byte> body, out byte[] data, bool allowHeaderlessUU = false)
    {
        // Decoded data is never larger than the encoded body, so one buffer of that size avoids regrowth.
        using var buffer = new PooledBufferWriter(body.Length);
        var part = Decode(body, buffer, allowHeaderlessUU);
        data = part is null ? Array.Empty<byte>() : buffer.ToArray();
        return part;
    }
}
