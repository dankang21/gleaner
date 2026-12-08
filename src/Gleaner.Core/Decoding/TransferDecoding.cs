using System.Text;

namespace Gleaner.Core.Decoding;

/// <summary>Tolerant decoders for MIME transfer encodings: base64, quoted-printable, RFC 2047 "Q", RFC 2231 percent.</summary>
internal static class TransferDecoding
{
    private static readonly sbyte[] Base64Map = BuildBase64Map();

    /// <summary>
    /// Base64 that ignores whitespace and every other character outside the alphabet and tolerates missing padding.
    /// '=' closes the current quantum, so concatenated, separately padded chunks decode correctly.
    /// </summary>
    public static void DecodeBase64(ReadOnlySpan<byte> input, PooledBufferWriter output)
    {
        var dest = output.GetSpan((input.Length / 4 * 3) + 3);
        var map = Base64Map;
        int w = 0, acc = 0, bits = 0;
        foreach (byte b in input)
        {
            int v = map[b];
            if (v < 0)
            {
                if (b == (byte)'=')
                {
                    acc = 0;
                    bits = 0;
                }
                continue;
            }
            acc = (acc << 6) | v;
            bits += 6;
            if (bits >= 8)
            {
                bits -= 8;
                dest[w++] = (byte)(acc >> bits);
                acc &= (1 << bits) - 1;
            }
        }
        output.Advance(w);
    }

    public static byte[] DecodeBase64(ReadOnlySpan<byte> input)
    {
        using var buffer = new PooledBufferWriter((input.Length / 4 * 3) + 3);
        DecodeBase64(input, buffer);
        return buffer.ToArray();
    }

    /// <summary>
    /// Quoted-printable (RFC 2045): "=XY" hex escapes (either case), soft line breaks ("=" + optional blanks + line
    /// end), invalid escapes kept literally. With <paramref name="qEncoding"/> (RFC 2047 "Q"), '_' means space and
    /// there are no soft line breaks.
    /// </summary>
    public static void DecodeQuotedPrintable(ReadOnlySpan<byte> input, PooledBufferWriter output, bool qEncoding = false)
    {
        var dest = output.GetSpan(input.Length);
        int w = 0, n = input.Length;
        for (int i = 0; i < n; i++)
        {
            byte b = input[i];
            if (b == (byte)'=')
            {
                int h1 = i + 1 < n ? ByteText.HexValue(input[i + 1]) : -1;
                int h2 = i + 2 < n ? ByteText.HexValue(input[i + 2]) : -1;
                if (h1 >= 0 && h2 >= 0)
                {
                    dest[w++] = (byte)((h1 << 4) | h2);
                    i += 2;
                    continue;
                }
                if (!qEncoding)
                {
                    int j = i + 1;
                    while (j < n && ByteText.IsBlank(input[j])) j++;
                    while (j < n && input[j] == (byte)'\r') j++;
                    if (j == n || input[j] == (byte)'\n')
                    {
                        i = j; // soft line break: drop "=", blanks and the line end
                        continue;
                    }
                }
                dest[w++] = b;
                continue;
            }
            dest[w++] = qEncoding && b == (byte)'_' ? (byte)' ' : b;
        }
        output.Advance(w);
    }

    public static byte[] DecodeQuotedPrintable(ReadOnlySpan<byte> input, bool qEncoding = false)
    {
        using var buffer = new PooledBufferWriter(input.Length);
        DecodeQuotedPrintable(input, buffer, qEncoding);
        return buffer.ToArray();
    }

    /// <summary>RFC 2231 extended value: "%XY" escapes; other characters as UTF-8 (normally plain ASCII).</summary>
    public static void DecodePercent(ReadOnlySpan<char> input, PooledBufferWriter output)
    {
        Span<byte> utf8 = stackalloc byte[4];
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '%' && i + 2 < input.Length)
            {
                int h1 = ByteText.HexValue(input[i + 1]);
                int h2 = ByteText.HexValue(input[i + 2]);
                if (h1 >= 0 && h2 >= 0)
                {
                    output.Write((byte)((h1 << 4) | h2));
                    i += 2;
                    continue;
                }
            }
            if (c < 0x80)
            {
                output.Write((byte)c);
            }
            else if (char.IsSurrogate(c))
            {
                if (char.IsHighSurrogate(c) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    int len = Encoding.UTF8.GetBytes(input.Slice(i, 2), utf8);
                    output.Write(utf8.Slice(0, len));
                    i++;
                }
            }
            else
            {
                int len = Encoding.UTF8.GetBytes(input.Slice(i, 1), utf8);
                output.Write(utf8.Slice(0, len));
            }
        }
    }

    private static sbyte[] BuildBase64Map()
    {
        var map = new sbyte[256];
        Array.Fill(map, (sbyte)-1);
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        for (int i = 0; i < alphabet.Length; i++) map[alphabet[i]] = (sbyte)i;
        return map;
    }
}
