using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace Gleaner.Core.Decoding;

/// <summary>
/// yEnc 1.3 encoder/decoder. Input bodies are NNTP bodies that were already dot-unstuffed by the NNTP client
/// (CRLF line endings, but must also tolerate bare LF).
/// Decoding: skip any lines before "=ybegin "; parse =ybegin (line, size, part, total, name — name is the rest of the
/// line and may contain spaces), optional =ypart (begin, end), data lines until "=yend" (size, part, pcrc32, crc32).
/// Byte rule: '=' escapes the next byte (subtract 64), then subtract 42 (mod 256); CR/LF are not data.
/// Tolerate: missing =yend (warning), missing CRC, keyword order differences, uppercase hex, garbage after =yend.
/// Must be fast (span-based, no per-line allocations).
/// </summary>
public static class YEnc
{
    /// <summary>Largest span requested from the output writer at once.</summary>
    private const int MaxChunk = 1 << 20;

    /// <summary>True when the body contains a line starting with "=ybegin ".</summary>
    public static bool IsYEnc(ReadOnlySpan<byte> body) => FindBeginLine(body, 0) >= 0;

    /// <summary>Decodes into <paramref name="output"/>. Returns null when no =ybegin line exists.</summary>
    public static DecodedPart? TryDecode(ReadOnlySpan<byte> body, IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        int start = FindBeginLine(body, 0);
        return start < 0 ? null : DecodeAt(body, start, output, out _);
    }

    /// <summary>
    /// Encodes one part as an article body (CRLF lines, NOT dot-stuffed). For total &lt;= 1 a single-part body is produced
    /// ("=ybegin line= size= name=" ... "=yend size= crc32="). Otherwise "=ybegin part= total= line= size= name=",
    /// "=ypart begin= end=" (1-based, inclusive) and "=yend size= part= pcrc32= [crc32=fullFileCrc]".
    /// Escapes NUL, LF, CR, '=' always; TAB and SPACE at line start/end; '.' at line start.
    /// </summary>
    /// <param name="data">This part's bytes.</param>
    /// <param name="offset">0-based offset of <paramref name="data"/> within the file.</param>
    /// <param name="fullFileCrc">Optional whole-file CRC to put on the =yend line (multipart).</param>
    public static byte[] Encode(ReadOnlySpan<byte> data, string fileName, long fileSize, int part, int total, long offset,
        int lineLength = 128, uint? fullFileCrc = null)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentOutOfRangeException.ThrowIfLessThan(lineLength, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(fileSize);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        bool multipart = total > 1;
        if (multipart) ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);

        uint crc = Crc32.Compute(data);
        string name = CleanName(fileName);
        var inv = CultureInfo.InvariantCulture;
        string head = multipart
            ? string.Create(inv, $"=ybegin part={part} total={total} line={lineLength} size={fileSize} name={name}\r\n=ypart begin={offset + 1} end={offset + data.Length}\r\n")
            : string.Create(inv, $"=ybegin line={lineLength} size={fileSize} name={name}\r\n");
        string tail = multipart
            ? string.Create(inv, $"=yend size={data.Length} part={part} pcrc32={crc:x8}")
              + (fullFileCrc is uint f ? string.Create(inv, $" crc32={f:x8}") : "") + "\r\n"
            : string.Create(inv, $"=yend size={data.Length} crc32={crc:x8}\r\n");

        int headLen = Encoding.UTF8.GetByteCount(head);
        int tailLen = Encoding.UTF8.GetByteCount(tail);
        // Every byte needs at most 2 chars, and every line holds at least ceil(lineLength / 2) bytes.
        long worst = (2L * data.Length) + (2L * ((data.Length / ((lineLength + 1L) / 2)) + 2)) + headLen + tailLen;
        if (worst > Array.MaxLength) throw new ArgumentException("Data is too large to encode in one part.", nameof(data));

        byte[] rented = ArrayPool<byte>.Shared.Rent((int)worst);
        try
        {
            int w = Encoding.UTF8.GetBytes(head, rented);
            w += EncodeData(data, rented.AsSpan(w), lineLength);
            w += Encoding.UTF8.GetBytes(tail, rented.AsSpan(w));
            return rented.AsSpan(0, w).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int EncodeData(ReadOnlySpan<byte> data, Span<byte> dst, int lineLength)
    {
        int w = 0, col = 0;
        int last = data.Length - 1;
        for (int i = 0; i < data.Length; i++)
        {
            byte c = (byte)(data[i] + 42);
            bool escape = c switch
            {
                0 or (byte)'\n' or (byte)'\r' or (byte)'=' => true,
                (byte)'\t' or (byte)' ' => col == 0 || col >= lineLength - 1 || i == last,
                (byte)'.' => col == 0,
                _ => false,
            };
            if (escape)
            {
                dst[w++] = (byte)'=';
                dst[w++] = (byte)(c + 64);
                col += 2;
            }
            else
            {
                dst[w++] = c;
                col++;
            }
            if (col >= lineLength)
            {
                dst[w++] = (byte)'\r';
                dst[w++] = (byte)'\n';
                col = 0;
            }
        }
        if (col > 0)
        {
            dst[w++] = (byte)'\r';
            dst[w++] = (byte)'\n';
        }
        return w;
    }

    /// <summary>A header line must never be broken by the file name.</summary>
    private static string CleanName(string name)
    {
        if (name.AsSpan().IndexOfAny('\r', '\n', '\0') < 0) return name.Trim();
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name) sb.Append(ch is '\r' or '\n' or '\0' ? '_' : ch);
        return sb.ToString().Trim();
    }

    // ---- Decoding --------------------------------------------------------------------------------------------

    /// <summary>Offset of the first line at or after <paramref name="from"/> that is a "=ybegin " line, -1 when none.</summary>
    internal static int FindBeginLine(ReadOnlySpan<byte> body, int from)
    {
        if (from < 0) from = 0;
        while (from < body.Length)
        {
            int k = body.Slice(from).IndexOf("=ybegin"u8);
            if (k < 0) return -1;
            int at = from + k;
            if ((at == 0 || body[at - 1] == (byte)'\n') && IsBeginLine(ByteText.LineAt(body, at))) return at;
            from = at + 1;
        }
        return -1;
    }

    internal static bool IsBeginLine(ReadOnlySpan<byte> line) => IsControl(line, "=ybegin"u8, allowBare: false);

    /// <summary>
    /// Decodes the yEnc block whose =ybegin line starts at <paramref name="beginLineStart"/>.
    /// <paramref name="end"/> receives the offset just after the consumed block (after =yend, or where a new =ybegin
    /// starts, or the end of the body).
    /// </summary>
    internal static DecodedPart DecodeAt(ReadOnlySpan<byte> body, int beginLineStart, IBufferWriter<byte> output, out int end)
    {
        var part = new DecodedPart { Encoding = BodyEncoding.YEnc };
        var reader = new ByteLineReader(body, beginLineStart);
        reader.MoveNext();

        var args = reader.Current.Length > 7 ? reader.Current.Slice(7) : default;
        int nameAt = FindName(args);
        var keywords = nameAt < 0 ? args : args.Slice(0, nameAt);
        if (nameAt >= 0) part.FileName = DecodeName(args.Slice(nameAt + 5));
        long size = Number(keywords, "size"u8);
        long partNo = Number(keywords, "part"u8);
        long total = Number(keywords, "total"u8);
        part.FileSize = Math.Max(size, 0);
        part.Part = partNo is > 0 and <= int.MaxValue ? (int)partNo : 0;
        part.Total = total is > 0 and <= int.MaxValue ? (int)total : 0;

        var sink = new DecodeSink(output);
        bool trailer = false, dataSeen = false, ypart = false;
        long ypBegin = -1, ypEnd = -1, endSize = -1, endPart = -1;
        uint? pcrc = null, crc = null;
        end = body.Length;

        while (reader.MoveNext())
        {
            var line = reader.Current;
            if (line.Length >= 5 && line[0] == (byte)'=' && line[1] == (byte)'y')
            {
                if (IsControl(line, "=yend"u8, allowBare: true))
                {
                    var a = line.Slice(5);
                    trailer = true;
                    endSize = Number(a, "size"u8);
                    endPart = Number(a, "part"u8);
                    pcrc = Hex(a, "pcrc32"u8);
                    crc = Hex(a, "crc32"u8);
                    end = reader.NextLineStart;
                    break;
                }
                if (IsControl(line, "=ypart"u8, allowBare: false))
                {
                    if (!dataSeen && !ypart)
                    {
                        ypart = true;
                        var a = line.Slice(6);
                        ypBegin = Number(a, "begin"u8);
                        ypEnd = Number(a, "end"u8);
                    }
                    else
                    {
                        part.Warnings.Add("unexpected =ypart line ignored");
                    }
                    continue;
                }
                if (IsControl(line, "=ybegin"u8, allowBare: false))
                {
                    part.Warnings.Add("new =ybegin before =yend; decoding stopped there");
                    end = reader.LineStart;
                    break;
                }
            }
            if (line.IsEmpty) continue;
            dataSeen = true;
            var dest = sink.GetSpan(line.Length, Math.Min(body.Length - reader.LineStart, MaxChunk));
            sink.Advance(DecodeLine(line, dest));
        }
        sink.Flush();

        part.DataLength = (int)sink.Total;
        part.ComputedCrc = sink.Crc;
        part.HasTrailer = trailer;
        if (!trailer) part.Warnings.Add("missing =yend");
        ApplyTrailer(part, size, ypart, ypBegin, ypEnd, endSize, endPart, pcrc, crc);
        return part;
    }

    private static void ApplyTrailer(DecodedPart part, long size, bool ypart, long ypBegin, long ypEnd, long endSize,
        long endPart, uint? pcrc, uint? crc)
    {
        var inv = CultureInfo.InvariantCulture;
        if (part.Part == 0 && endPart is > 0 and <= int.MaxValue)
        {
            part.Part = (int)endPart;
        }
        else if (part.Part > 0 && endPart > 0 && endPart != part.Part)
        {
            part.Warnings.Add(string.Create(inv, $"part number mismatch (=ybegin {part.Part}, =yend {endPart})"));
        }

        if (part.Part > 0 || ypart)
        {
            bool rangeOk = true;
            if (ypart && ypBegin >= 1 && ypEnd >= ypBegin - 1)
            {
                part.Offset = ypBegin - 1;
                part.DeclaredSize = ypEnd - ypBegin + 1;
            }
            else if (ypart && ypBegin == 0 && ypEnd >= 0)
            {
                part.Offset = 0;
                part.DeclaredSize = ypEnd + 1;
                part.Warnings.Add("=ypart begin=0 treated as 0-based");
            }
            else
            {
                rangeOk = false;
                part.Warnings.Add(ypart ? "invalid =ypart range" : "missing =ypart");
                part.Offset = part.Part == 1 ? 0 : -1;
                part.DeclaredSize = endSize;
            }
            if (rangeOk && endSize >= 0 && endSize != part.DeclaredSize)
                part.Warnings.Add(string.Create(inv, $"=yend size={endSize} differs from the =ypart range ({part.DeclaredSize})"));

            part.ExpectedCrc = pcrc;
            part.FileCrc = crc;
            // A one-part "multipart" post: crc32 covers the whole file, which is this part.
            if (pcrc is null && crc.HasValue && part.Offset == 0 && part.FileSize > 0 && part.DeclaredSize == part.FileSize)
                part.ExpectedCrc = crc;

            if (part.Offset >= 0 && part.FileSize > 0
                && part.Offset + Math.Max(part.DeclaredSize, part.DataLength) > part.FileSize)
            {
                part.Warnings.Add("part range lies outside the declared file size; offset ignored");
                part.Offset = -1;
            }
        }
        else
        {
            part.Offset = 0;
            part.DeclaredSize = endSize >= 0 ? endSize : size;
            part.ExpectedCrc = crc ?? pcrc;
            if (endSize >= 0 && size >= 0 && endSize != size)
                part.Warnings.Add(string.Create(inv, $"=yend size={endSize} differs from =ybegin size={size}"));
        }

        if (part.CrcMismatch)
            part.Warnings.Add(string.Create(inv, $"crc mismatch (expected {part.ExpectedCrc.GetValueOrDefault():x8}, computed {part.ComputedCrc:x8})"));
        if (part.SizeMismatch)
            part.Warnings.Add(string.Create(inv, $"size mismatch (declared {part.DeclaredSize}, decoded {part.DataLength})"));
    }

    private static bool IsControl(ReadOnlySpan<byte> line, ReadOnlySpan<byte> keyword, bool allowBare) =>
        line.StartsWith(keyword) && (line.Length == keyword.Length ? allowBare : ByteText.IsBlank(line[keyword.Length]));

    /// <summary>Position of the "name=" keyword (it must start a token); -1 when absent.</summary>
    private static int FindName(ReadOnlySpan<byte> args)
    {
        int from = 0;
        while (from < args.Length)
        {
            int k = args.Slice(from).IndexOf((byte)'=');
            if (k < 0) return -1;
            int eq = from + k;
            int s = eq - 4;
            if (s >= 0 && (s == 0 || ByteText.IsWhite(args[s - 1])) && Ascii.EqualsIgnoreCase(args.Slice(s, 4), "name"u8))
                return s;
            from = eq + 1;
        }
        return -1;
    }

    private static string? DecodeName(ReadOnlySpan<byte> raw)
    {
        raw = ByteText.Trim(raw);
        if (raw.Length >= 2 && raw[0] == (byte)'"' && raw[^1] == (byte)'"') raw = ByteText.Trim(raw[1..^1]);
        return raw.IsEmpty ? null : HeaderDecoder.DecodeRaw(raw);
    }

    private static long Number(ReadOnlySpan<byte> args, ReadOnlySpan<byte> key) =>
        ByteText.TryGetKeyword(args, key, out var v) && ByteText.TryParseDecimal(v, out long n) ? n : -1;

    private static uint? Hex(ReadOnlySpan<byte> args, ReadOnlySpan<byte> key) =>
        ByteText.TryGetKeyword(args, key, out var v) && ByteText.TryParseHex32(v, out uint n) ? n : null;

    /// <summary>Decodes one data line (no CR/LF terminator) into <paramref name="dest"/> (at least line.Length long).</summary>
    private static int DecodeLine(ReadOnlySpan<byte> line, Span<byte> dest)
    {
        int w = 0;
        int i = 0;
        while (i < line.Length)
        {
            var rest = line.Slice(i);
            int k = rest.IndexOfAny((byte)'=', (byte)'\r');
            if (k < 0)
            {
                Subtract42(rest, dest.Slice(w));
                return w + rest.Length;
            }
            if (k > 0)
            {
                Subtract42(rest.Slice(0, k), dest.Slice(w));
                w += k;
                i += k;
            }
            if (line[i] == (byte)'=')
            {
                if (i + 1 >= line.Length) break; // a lone '=' at the end of a line carries no data
                dest[w++] = (byte)(line[i + 1] - 106);
                i += 2;
            }
            else
            {
                i++; // stray CR inside a line is not data
            }
        }
        return w;
    }

    /// <summary>dst[i] = src[i] - 42 (mod 256), vectorized.</summary>
    private static void Subtract42(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length;
        dst = dst.Slice(0, n);
        ref byte s = ref MemoryMarshal.GetReference(src);
        ref byte d = ref MemoryMarshal.GetReference(dst);

        if (Vector256.IsHardwareAccelerated && n >= Vector256<byte>.Count)
        {
            var k = Vector256.Create((byte)42);
            nuint lastBlock = (nuint)(n - Vector256<byte>.Count);
            for (nuint i = 0; i < lastBlock; i += (nuint)Vector256<byte>.Count)
                (Vector256.LoadUnsafe(ref s, i) - k).StoreUnsafe(ref d, i);
            // Overlapping final block: recomputing a few bytes is cheaper than a scalar tail.
            (Vector256.LoadUnsafe(ref s, lastBlock) - k).StoreUnsafe(ref d, lastBlock);
            return;
        }
        if (Vector128.IsHardwareAccelerated && n >= Vector128<byte>.Count)
        {
            var k = Vector128.Create((byte)42);
            nuint lastBlock = (nuint)(n - Vector128<byte>.Count);
            for (nuint i = 0; i < lastBlock; i += (nuint)Vector128<byte>.Count)
                (Vector128.LoadUnsafe(ref s, i) - k).StoreUnsafe(ref d, i);
            (Vector128.LoadUnsafe(ref s, lastBlock) - k).StoreUnsafe(ref d, lastBlock);
            return;
        }
        for (int i = 0; i < n; i++) Unsafe.Add(ref d, i) = (byte)(Unsafe.Add(ref s, i) - 42);
    }
}
