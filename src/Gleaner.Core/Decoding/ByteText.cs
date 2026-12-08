using System.Buffers;
using System.Runtime.CompilerServices;

namespace Gleaner.Core.Decoding;

/// <summary>
/// Allocation-free line enumerator over a byte span. Lines are split on LF; trailing CRs are removed, so "\r\n",
/// "\n" and the real-world "\r\r\n" all end a line. A last line without terminator is returned as well; a
/// terminator at the very end does not produce an extra empty line.
/// </summary>
internal ref struct ByteLineReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _next;

    public ByteLineReader(ReadOnlySpan<byte> data, int start = 0)
    {
        _data = data;
        _next = Math.Clamp(start, 0, data.Length);
        Current = default;
        LineStart = _next;
    }

    /// <summary>The current line without its terminator.</summary>
    public ReadOnlySpan<byte> Current { get; private set; }

    /// <summary>Offset of the current line in the data.</summary>
    public int LineStart { get; private set; }

    /// <summary>Offset just after the current line's terminator (start of the next line).</summary>
    public readonly int NextLineStart => _next;

    public bool MoveNext()
    {
        if (_next >= _data.Length) return false;
        var rest = _data.Slice(_next);
        LineStart = _next;
        int lf = rest.IndexOf((byte)'\n');
        ReadOnlySpan<byte> line;
        if (lf < 0)
        {
            line = rest;
            _next = _data.Length;
        }
        else
        {
            line = rest.Slice(0, lf);
            _next += lf + 1;
        }
        Current = ByteText.TrimEndCr(line);
        return true;
    }
}

/// <summary>
/// Decoded bytes go straight into <see cref="IBufferWriter{T}"/> spans; this keeps one span open across many lines
/// (one GetSpan/Advance pair per chunk instead of per line) and computes the CRC32 of everything committed.
/// </summary>
internal ref struct DecodeSink
{
    private readonly IBufferWriter<byte> _writer;
    private Span<byte> _span;
    private int _pos;
    private uint _crc;
    private long _committed;

    public DecodeSink(IBufferWriter<byte> writer)
    {
        _writer = writer;
        _span = default;
        _pos = 0;
        _crc = 0;
        _committed = 0;
    }

    /// <summary>CRC32 of all bytes written so far (valid after <see cref="Flush"/>).</summary>
    public readonly uint Crc => _crc;

    /// <summary>Bytes written so far (including the not yet flushed ones).</summary>
    public readonly long Total => _committed + _pos;

    /// <summary>Returns a span with room for at least <paramref name="sizeHint"/> bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int sizeHint, int chunkHint)
    {
        if (_span.Length - _pos < sizeHint) Renew(sizeHint, chunkHint);
        return _span.Slice(_pos);
    }

    public void Advance(int count) => _pos += count;

    public void Flush()
    {
        if (_pos > 0)
        {
            _crc = Crc32.Update(_crc, _span.Slice(0, _pos));
            _writer.Advance(_pos);
            _committed += _pos;
        }
        _span = default;
        _pos = 0;
    }

    private void Renew(int sizeHint, int chunkHint)
    {
        Flush();
        _span = _writer.GetSpan(Math.Max(sizeHint, chunkHint));
        if (_span.Length < sizeHint)
            throw new InvalidOperationException("The output buffer writer returned a span smaller than requested.");
    }
}

/// <summary>Small ASCII helpers for byte spans (protocol text).</summary>
internal static class ByteText
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBlank(byte b) => b == (byte)' ' || b == (byte)'\t';

    /// <summary>Space, tab, CR or LF.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWhite(byte b) => b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n';

    public static ReadOnlySpan<byte> TrimEndCr(ReadOnlySpan<byte> s)
    {
        int n = s.Length;
        while (n > 0 && s[n - 1] == (byte)'\r') n--;
        return s.Slice(0, n);
    }

    /// <summary>Trims spaces, tabs, CRs and LFs on both sides.</summary>
    public static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> s)
    {
        int a = 0, b = s.Length;
        while (a < b && IsWhite(s[a])) a++;
        while (b > a && IsWhite(s[b - 1])) b--;
        return s.Slice(a, b - a);
    }

    public static bool IsAllBlank(ReadOnlySpan<byte> s)
    {
        foreach (byte b in s)
        {
            if (!IsWhite(b)) return false;
        }
        return true;
    }

    /// <summary>Line (without terminator) starting at <paramref name="start"/>.</summary>
    public static ReadOnlySpan<byte> LineAt(ReadOnlySpan<byte> data, int start)
    {
        var rest = data.Slice(start);
        int lf = rest.IndexOf((byte)'\n');
        return TrimEndCr(lf < 0 ? rest : rest.Slice(0, lf));
    }

    /// <summary>Parses the leading decimal digits (at most 18); false when there are none.</summary>
    public static bool TryParseDecimal(ReadOnlySpan<byte> s, out long value)
    {
        value = 0;
        int i = 0;
        if (i < s.Length && s[i] == (byte)'+') i++;
        int digits = 0;
        long v = 0;
        for (; i < s.Length; i++)
        {
            uint d = (uint)(s[i] - '0');
            if (d > 9) break;
            if (++digits > 18) return false;
            v = (v * 10) + d;
        }
        if (digits == 0) return false;
        value = v;
        return true;
    }

    /// <summary>
    /// Parses a CRC-style hex number: optional "0x" prefix, upper/lower case, fewer than 8 digits allowed, trailing
    /// non-hex characters ignored. False when there are no digits or the value does not fit 32 bits.
    /// </summary>
    public static bool TryParseHex32(ReadOnlySpan<byte> s, out uint value)
    {
        value = 0;
        if (s.Length >= 2 && s[0] == (byte)'0' && (s[1] | 0x20) == 'x') s = s.Slice(2);
        ulong v = 0;
        int digits = 0;
        foreach (byte b in s)
        {
            int d = HexValue(b);
            if (d < 0) break;
            if (++digits > 16) return false;
            v = (v << 4) | (uint)d;
        }
        if (digits == 0 || v > uint.MaxValue) return false;
        value = (uint)v;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HexValue(int c)
    {
        if ((uint)(c - '0') <= 9) return c - '0';
        int l = c | 0x20;
        if ((uint)(l - 'a') <= 5) return l - 'a' + 10;
        return -1;
    }

    /// <summary>
    /// Finds the value of "key=value" in a blank-separated keyword list (yEnc header lines). Keys are compared
    /// case-insensitively; the value runs to the next blank.
    /// </summary>
    public static bool TryGetKeyword(ReadOnlySpan<byte> args, ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
    {
        int i = 0;
        while (i < args.Length)
        {
            while (i < args.Length && IsWhite(args[i])) i++;
            int start = i;
            while (i < args.Length && !IsWhite(args[i])) i++;
            var token = args.Slice(start, i - start);
            int eq = token.IndexOf((byte)'=');
            if (eq == key.Length && System.Text.Ascii.EqualsIgnoreCase(token.Slice(0, eq), key))
            {
                value = token.Slice(eq + 1);
                return true;
            }
        }
        value = default;
        return false;
    }
}
