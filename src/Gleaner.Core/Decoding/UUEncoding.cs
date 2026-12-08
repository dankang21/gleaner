using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;

namespace Gleaner.Core.Decoding;

/// <summary>
/// UUencode decoder/encoder ("begin &lt;mode&gt; &lt;name&gt;" ... "`" or " " ... "end").
/// Decoding tolerates: text before "begin", missing "end", lines padded with trailing garbage or missing
/// trailing spaces, '`' used for zero, blank lines inside the data, and (when <c>allowHeaderless</c>) continuation
/// parts of multi-part UU posts that have no "begin" line. Such a part is accepted only when nearly all of its lines
/// form one consistent UU data block (the first char gives the length) and there is evidence that it is UU data.
/// </summary>
public static class UUEncoding
{
    private const int MaxChunk = 1 << 20;

    /// <summary>A UU line encodes at most 63 bytes.</summary>
    private const int MaxLineBytes = 64;

    /// <summary>Non-blank lines allowed outside a headerless block (banner, signature), plus 1 per 20 data lines.</summary>
    private const int MaxOutsideLines = 3;

    private enum LineKind : byte
    {
        /// <summary>Well-formed data line.</summary>
        Data,
        /// <summary>Data line missing trailing characters (stripped trailing spaces); decoded with zero fill.</summary>
        Short,
        /// <summary>Zero-length line ("`", " " or empty).</summary>
        Terminator,
        End,
        Invalid,
    }

    /// <summary>True when a line matches "begin NNN name".</summary>
    public static bool HasBeginLine(ReadOnlySpan<byte> body) => FindBeginLine(body, 0) >= 0;

    /// <summary>Decodes into <paramref name="output"/>; null when no UU data was found.</summary>
    public static DecodedPart? TryDecode(ReadOnlySpan<byte> body, IBufferWriter<byte> output, bool allowHeaderless = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        int from = 0;
        while (true)
        {
            int at = FindBeginLine(body, from);
            if (at < 0) break;
            var part = DecodeAt(body, at, output, out _);
            if (part is not null) return part;
            from = at + 1; // "begin 123 reasons ..." in plain text: keep looking
        }
        return allowHeaderless ? DecodeHeaderless(body, output) : null;
    }

    /// <summary>Encodes a complete UU file body (CRLF lines, 45 bytes per line, "`" for zero, "begin mode name" / "end").</summary>
    public static byte[] Encode(ReadOnlySpan<byte> data, string fileName, string mode = "644")
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(mode);
        if (mode.Length is < 3 or > 4 || mode.AsSpan().IndexOfAnyExceptInRange('0', '7') >= 0)
            throw new ArgumentException("The mode must be 3 or 4 octal digits.", nameof(mode));
        string name = CleanName(fileName);
        if (name.Length == 0) throw new ArgumentException("A file name is required.", nameof(fileName));

        byte[] head = Encoding.UTF8.GetBytes("begin " + mode + " " + name + "\r\n");
        int full = data.Length / 45, rem = data.Length % 45;
        long size = head.Length + (63L * full) + (rem > 0 ? 3 + ((rem + 2) / 3 * 4) : 0) + "`\r\nend\r\n".Length;
        if (size > Array.MaxLength) throw new ArgumentException("Data is too large to encode.", nameof(data));

        var buf = new byte[size];
        head.CopyTo(buf, 0);
        int w = head.Length;
        for (int i = 0; i < data.Length; i += 45)
        {
            int n = Math.Min(45, data.Length - i);
            buf[w++] = Sym(n);
            for (int j = 0; j < n; j += 3)
            {
                int b0 = data[i + j];
                int b1 = j + 1 < n ? data[i + j + 1] : 0;
                int b2 = j + 2 < n ? data[i + j + 2] : 0;
                buf[w++] = Sym(b0 >> 2);
                buf[w++] = Sym(((b0 << 4) | (b1 >> 4)) & 0x3F);
                buf[w++] = Sym(((b1 << 2) | (b2 >> 6)) & 0x3F);
                buf[w++] = Sym(b2 & 0x3F);
            }
            buf[w++] = (byte)'\r';
            buf[w++] = (byte)'\n';
        }
        "`\r\nend\r\n"u8.CopyTo(buf.AsSpan(w));
        return buf;
    }

    private static byte Sym(int v) => v == 0 ? (byte)'`' : (byte)(v + 0x20);

    private static string CleanName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name) sb.Append(ch is '\r' or '\n' or '\0' ? '_' : ch);
        return sb.ToString().Trim();
    }

    // ---- Decoding --------------------------------------------------------------------------------------------

    /// <summary>Offset of the first "begin NNN name" line at or after <paramref name="from"/>, -1 when none.</summary>
    internal static int FindBeginLine(ReadOnlySpan<byte> body, int from)
    {
        if (from < 0) from = 0;
        while (from < body.Length)
        {
            int k = body.Slice(from).IndexOf("begin"u8);
            if (k < 0) return -1;
            int at = from + k;
            if ((at == 0 || body[at - 1] == (byte)'\n') && TryParseBeginLine(ByteText.LineAt(body, at), out _)) return at;
            from = at + 1;
        }
        return -1;
    }

    /// <summary>Matches "begin &lt;3-4 octal digits&gt; &lt;name&gt;" and returns the trimmed name.</summary>
    internal static bool TryParseBeginLine(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> name)
    {
        name = default;
        if (line.Length < 11 || !line.StartsWith("begin"u8) || !ByteText.IsBlank(line[5])) return false;
        int i = 5;
        while (i < line.Length && ByteText.IsBlank(line[i])) i++;
        int digitsStart = i;
        while (i < line.Length && (uint)(line[i] - '0') <= 7) i++;
        int digits = i - digitsStart;
        if (digits is < 3 or > 4 || i >= line.Length || !ByteText.IsBlank(line[i])) return false;
        name = ByteText.Trim(line.Slice(i));
        return !name.IsEmpty;
    }

    /// <summary>
    /// Decodes the UU block whose begin line starts at <paramref name="beginLineStart"/>; null when no data line and no
    /// "end" follows (a false "begin" in plain text). <paramref name="end"/> receives the offset after the consumed block.
    /// </summary>
    internal static DecodedPart? DecodeAt(ReadOnlySpan<byte> body, int beginLineStart, IBufferWriter<byte> output, out int end)
    {
        var reader = new ByteLineReader(body, beginLineStart);
        reader.MoveNext();
        TryParseBeginLine(reader.Current, out var nameBytes);
        int dataStart = reader.NextLineStart;

        var block = ScanBlock(body, dataStart);
        end = block.End;
        if (block.DataLines == 0 && !block.HasEnd) return null;

        var sink = new DecodeSink(output);
        DecodeLines(body, dataStart, block.DataEnd, ref sink);
        sink.Flush();

        var part = new DecodedPart
        {
            Encoding = BodyEncoding.UUEncode,
            FileName = nameBytes.IsEmpty ? null : HeaderDecoder.DecodeRaw(nameBytes),
            Offset = 0,
            DataLength = (int)sink.Total,
            ComputedCrc = sink.Crc,
            HasTrailer = block.HasEnd,
        };
        if (!block.HasEnd) part.Warnings.Add("missing end");
        return part;
    }

    /// <summary>
    /// Continuation part without "begin". The longest run of UU data lines is taken as the data (banner lines can
    /// contain separator lines that happen to be valid UU lines). It is accepted only when it is consistent (same
    /// length character on all but the last line, nearly all lines well-formed), there is evidence that it is UU data
    /// (an "end" trailer, a "`" line that ends the body, or at least 8 lines of 20+ bytes) and nearly all non-blank
    /// lines of the body belong to it: a few banner lines before it and, when no "end" closes it, a few signature lines
    /// after it (more for long blocks). Plain text with a stray UU-like line is rejected.
    /// </summary>
    private static DecodedPart? DecodeHeaderless(ReadOnlySpan<byte> body, IBufferWriter<byte> output)
    {
        BlockInfo best = default;
        int bestStart = -1;
        var reader = new ByteLineReader(body);
        while (reader.MoveNext())
        {
            if (Classify(reader.Current) != LineKind.Data) continue;
            int start = reader.LineStart;
            var block = ScanBlock(body, start);
            if (block.DataLines > best.DataLines)
            {
                best = block;
                bestStart = start;
            }
            reader = new ByteLineReader(body, Math.Max(block.DataEnd, reader.NextLineStart));
        }
        if (bestStart < 0 || !IsContinuationPart(body, bestStart, best)) return null;

        var sink = new DecodeSink(output);
        DecodeLines(body, bestStart, best.DataEnd, ref sink);
        sink.Flush();

        var part = new DecodedPart
        {
            Encoding = BodyEncoding.UUEncode,
            Offset = -1,
            DataLength = (int)sink.Total,
            ComputedCrc = sink.Crc,
            HasTrailer = best.HasEnd,
        };
        part.Warnings.Add("no begin line (continuation part)");
        return part;
    }

    private static bool IsContinuationPart(ReadOnlySpan<byte> body, int start, in BlockInfo block)
    {
        int n = block.DataLines;
        if (n == 0) return false;
        bool consistent = block.Mismatched <= n / 50;
        bool mostlyStrict = block.StrictLines * 20L >= n * 19L;
        if (!consistent || !mostlyStrict) return false;

        int bytesPerLine = (block.FirstChar - 0x20) & 0x3F;
        bool evidence = block.HasEnd
                        || (block.Terminator && ByteText.IsAllBlank(body.Slice(block.End)))
                        || (n >= 8 && bytesPerLine >= 20);
        if (!evidence) return false;

        // Lines after "end" do not matter: the block is closed.
        int allowed = MaxOutsideLines + (n / 20);
        int outside = CountNonBlankLines(body.Slice(0, start), allowed + 1);
        if (!block.HasEnd) outside += CountNonBlankLines(body.Slice(block.End), allowed + 1);
        return outside <= allowed;
    }

    private static int CountNonBlankLines(ReadOnlySpan<byte> text, int limit)
    {
        int count = 0;
        var reader = new ByteLineReader(text);
        while (count < limit && reader.MoveNext())
        {
            if (!ByteText.IsAllBlank(reader.Current)) count++;
        }
        return count;
    }

    /// <summary>Extent of a UU data block found by <see cref="ScanBlock"/>.</summary>
    private struct BlockInfo
    {
        /// <summary>Data lines (well-formed or accepted short ones); blank lines between them are not counted.</summary>
        public int DataLines;

        /// <summary>Well-formed data lines (not missing trailing characters).</summary>
        public int StrictLines;

        /// <summary>Data lines that follow a line whose length character differs from the first line's.</summary>
        public int Mismatched;

        /// <summary>Length character of the first data line.</summary>
        public byte FirstChar;

        /// <summary>Offset just after the last data line.</summary>
        public int DataEnd;

        /// <summary>Offset just after the block: after "end", else after the "`" line, else <see cref="DataEnd"/>.</summary>
        public int End;

        /// <summary>A "`" (zero-length) line follows the data.</summary>
        public bool Terminator;

        /// <summary>An "end" line closes the block.</summary>
        public bool HasEnd;
    }

    /// <summary>
    /// Scans the UU data lines from <paramref name="start"/> on; shared by the begin-framed and the headerless decoder.
    /// Blank lines inside the data are skipped when the data goes on after them (<see cref="ContinuesAfterBlank"/>);
    /// otherwise they end it (an old encoder's " " terminator line, stripped in transit). The trailer is: blank lines,
    /// an optional "`" line, blank lines, "end".
    /// </summary>
    private static BlockInfo ScanBlock(ReadOnlySpan<byte> body, int start)
    {
        var info = new BlockInfo { DataEnd = start };
        var reader = new ByteLineReader(body, start);
        int stop = body.Length;
        byte prevFirst = 0;
        while (reader.MoveNext())
        {
            var line = reader.Current;
            if (ByteText.IsAllBlank(line))
            {
                if (ContinuesAfterBlank(reader, prevFirst)) continue;
                stop = reader.LineStart;
                break;
            }
            var kind = Classify(line);
            if (kind == LineKind.Short && !AcceptShort(line, prevFirst, reader)) kind = LineKind.Invalid;
            if (kind is not (LineKind.Data or LineKind.Short))
            {
                stop = reader.LineStart; // "`", "end", or anything else (e.g. a missing "end" followed by text)
                break;
            }
            if (info.DataLines == 0) info.FirstChar = line[0];
            else if (prevFirst != info.FirstChar) info.Mismatched++; // only the last line may differ
            info.DataLines++;
            if (kind == LineKind.Data) info.StrictLines++;
            prevFirst = line[0];
            info.DataEnd = reader.NextLineStart;
        }

        info.End = info.DataEnd;
        var trailer = new ByteLineReader(body, stop);
        while (trailer.MoveNext())
        {
            var line = trailer.Current;
            if (ByteText.IsAllBlank(line)) continue;
            if (!info.Terminator && IsZeroLengthLine(line))
            {
                info.Terminator = true;
                info.End = trailer.NextLineStart;
                continue;
            }
            if (IsEndLine(line))
            {
                info.HasEnd = true;
                info.End = trailer.NextLineStart;
            }
            break;
        }
        return info;
    }

    /// <summary>
    /// Blank lines (positioned at <paramref name="ahead"/>) are inside the data when the next non-blank line continues
    /// it: a line with the previous line's length character, or the last, shorter line followed by the trailer. Right
    /// after "begin" (<paramref name="prevFirst"/> = 0) any data line continues.
    /// </summary>
    private static bool ContinuesAfterBlank(ByteLineReader ahead, byte prevFirst)
    {
        while (ahead.MoveNext())
        {
            var line = ahead.Current;
            if (ByteText.IsAllBlank(line)) continue;
            return Classify(line) switch
            {
                LineKind.Data => prevFirst == 0 || line[0] == prevFirst || TrailerFollows(ahead),
                LineKind.Short => AcceptShort(line, prevFirst, ahead),
                _ => false,
            };
        }
        return false;
    }

    /// <summary>Decodes the data lines in [<paramref name="start"/>, <paramref name="end"/>), skipping blank lines.</summary>
    private static void DecodeLines(ReadOnlySpan<byte> body, int start, int end, ref DecodeSink sink)
    {
        var reader = new ByteLineReader(body.Slice(0, end), start);
        while (reader.MoveNext())
        {
            var line = reader.Current;
            if (ByteText.IsAllBlank(line)) continue;
            var dest = sink.GetSpan(MaxLineBytes, Math.Min(end - reader.LineStart, MaxChunk));
            sink.Advance(DecodeLine(line, dest));
        }
    }

    private static bool IsEndLine(ReadOnlySpan<byte> line) =>
        line.StartsWith("end"u8) && ByteText.IsAllBlank(line.Slice(3));

    /// <summary>The explicit end-of-data line: "`" or " " (a line of length zero).</summary>
    private static bool IsZeroLengthLine(ReadOnlySpan<byte> line) =>
        !line.IsEmpty && line[0] is (byte)'`' or (byte)' ' && line.Slice(1).IndexOfAnyExcept((byte)' ', (byte)'`') < 0;

    /// <summary>
    /// A line missing trailing characters (trailing spaces stripped in transit) is accepted when it continues lines
    /// with the same length character, or when it is the last data line (only blank lines, then "`" or "end" follow).
    /// This rejects e.g. a "-- " signature after a block without "end".
    /// The first data line of a block (<paramref name="previousFirst"/> = 0) is accepted when the block carries on
    /// with the same length character up to a well-formed line, or ends properly (an optional last line of another
    /// length, then the trailer): old encoders wrote zero as ' ', so files starting with zero bytes begin with short
    /// lines once trailing spaces are stripped. Scanning stops at the first line that breaks the pattern.
    /// </summary>
    private static bool AcceptShort(ReadOnlySpan<byte> line, byte previousFirst, ByteLineReader rest)
    {
        if (line[0] == previousFirst) return true;
        if (previousFirst == 0)
        {
            var probe = rest;
            while (probe.MoveNext() && !probe.Current.IsEmpty)
            {
                var next = probe.Current;
                var kind = Classify(next);
                if (kind is LineKind.End or LineKind.Terminator) break;
                if (kind == LineKind.Invalid) return false;
                if (next[0] != line[0]) return TrailerFollows(probe); // the last data line
                if (kind == LineKind.Data) return true;
                rest = probe; // another short line of the same length
            }
        }
        return TrailerFollows(rest);
    }

    /// <summary>True when the next non-blank line after the current one is "end" or a "`" line.</summary>
    private static bool TrailerFollows(ByteLineReader rest)
    {
        while (rest.MoveNext())
        {
            var next = rest.Current;
            if (ByteText.IsAllBlank(next)) continue;
            return IsEndLine(next) || IsZeroLengthLine(next);
        }
        return false;
    }

    private static LineKind Classify(ReadOnlySpan<byte> line)
    {
        if (line.IsEmpty) return LineKind.Terminator;
        if (IsEndLine(line)) return LineKind.End;
        byte first = line[0];
        if (first < 0x20 || first > 0x60) return LineKind.Invalid;
        int n = (first - 0x20) & 0x3F;
        if (n == 0) return LineKind.Terminator;
        var rest = line.Slice(1);
        if (rest.IndexOfAnyExceptInRange((byte)0x20, (byte)0x60) >= 0) return LineKind.Invalid;
        int min = ((4 * n) + 2) / 3;           // without padding of the last group
        int max = (((n + 2) / 3) * 4) + 2;     // padded, plus up to 2 checksum/garbage chars
        if (rest.Length > max) return rest.Slice(max).IndexOfAnyExcept((byte)' ') < 0 ? LineKind.Data : LineKind.Invalid;
        return rest.Length >= min ? LineKind.Data : LineKind.Short;
    }

    /// <summary>Decodes one data line (first char = byte count); missing characters count as zero.</summary>
    private static int DecodeLine(ReadOnlySpan<byte> line, Span<byte> dest)
    {
        int n = (line[0] - 0x20) & 0x3F;
        var src = line.Slice(1);
        dest = dest.Slice(0, n);
        int w = 0, i = 0;
        while (w < n)
        {
            int c0 = Sextet(src, i), c1 = Sextet(src, i + 1), c2 = Sextet(src, i + 2), c3 = Sextet(src, i + 3);
            i += 4;
            dest[w++] = (byte)((c0 << 2) | (c1 >> 4));
            if (w < n) dest[w++] = (byte)((c1 << 4) | (c2 >> 2));
            if (w < n) dest[w++] = (byte)((c2 << 6) | c3);
        }
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sextet(ReadOnlySpan<byte> s, int i) => (uint)i < (uint)s.Length ? (s[i] - 0x20) & 0x3F : 0;
}
