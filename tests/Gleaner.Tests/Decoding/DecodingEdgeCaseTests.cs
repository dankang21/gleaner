using System.Buffers;
using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

/// <summary>
/// Decoding edge cases: plain text that looks like headerless UU, UU blocks with blank or stripped terminator lines, the
/// buffer-writer protocol, yEnc CRC fields and the "us-ascii" header encoding.
/// </summary>
public sealed class DecodingEdgeCaseTests
{
    // ---- Headerless UU: plain text must NOT be decoded ----------------------------------------------------------

    /// <summary>
    /// Headerless continuation parts (allowHeaderless) are accepted only when nearly all lines are valid UU lines with
    /// consistent lengths, so plain text is not decoded as UU. Ordinary text separator lines happen to be well-formed UU
    /// lines ('-' is the length char for 13 bytes, and 19-23 dashes is a valid encoding), and a following
    /// whitespace-only line looks like the "`"/" " terminator; one such line out of 7 is not enough to "decode" a text
    /// article.
    /// </summary>
    [Theory]
    [InlineData("--------------------")]                       // 20 dashes
    [InlineData("==========================================")] // 42 '='
    [InlineData("****************")]                           // 16 '*'
    [InlineData("#####")]
    [InlineData("+--------------+")]                           // ASCII table border
    public void HeaderlessUU_PlainTextWithSeparatorLine_IsNotDecoded(string separator)
    {
        var body = TestData.Bytes(
            "Hello everyone,\r\n" +
            "\r\n" +
            "here are this week's results.\r\n" +
            separator + "\r\n" +
            " \r\n" + // whitespace-only line, common in hand-written posts
            "Thanks for reading, see you next week.\r\n");

        var writer = new ArrayBufferWriter<byte>();
        var uu = UUEncoding.TryDecode(body, writer, allowHeaderless: true);
        var any = BodyDecoder.Decode(body, writer, allowHeaderlessUU: true);

        Assert.True(uu is null, $"plain text decoded as UU: {uu?.DataLength} bytes");
        Assert.True(any is null, $"BodyDecoder returned {any?.Encoding} with {any?.DataLength} bytes for plain text");
        Assert.Equal(0, writer.WrittenCount);
    }

    /// <summary>A genuine headerless continuation part after a short banner line still decodes.</summary>
    [Fact]
    public void HeaderlessUU_RealContinuationPartAfterBanner_IsStillDecoded()
    {
        var data = TestData.Random(45 * 30, seed: 31);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x.zip"));
        var middle = string.Concat(lines.Skip(11).Take(15).Select(l => l + "\r\n")); // data lines 10..24, no begin/end
        var body = TestData.Bytes("Part 2 of 3\r\n\r\n" + middle);

        var (part, decoded) = TestData.UUDecode(body, allowHeaderless: true);

        Assert.NotNull(part);
        Assert.Equal(data.AsSpan(45 * 10, 45 * 15).ToArray(), decoded);
        Assert.Equal(-1, part.Offset);
    }

    // ---- Headerless UU: final part whose " " terminator line was stripped ----------------------------------------

    /// <summary>
    /// Old encoders write the zero-length line as " "; transports strip it to an empty line, so the final part of a
    /// multi-part UU post ends with data, "", "end". The headerless decoder looks past the empty line for "end", as the
    /// begin-framed one does: the final part is decoded (else the file would lose its tail) and reports HasTrailer.
    /// </summary>
    [Theory]
    [InlineData(2)]  // final part with 3 data lines: a small part is not rejected
    [InlineData(20)] // final part with 21 data lines: HasTrailer is set
    public void HeaderlessUU_FinalPartWithStrippedSpaceTerminator_IsDecodedWithTrailer(int fullLines)
    {
        var data = TestData.Random((45 * (fullLines + 1)) + 10, seed: 40 + fullLines);
        var lines = TestData.Lines(UUEncoding.Encode(data, "multi.bin"));
        // lines: begin, (fullLines + 1) "M" lines, one 10-byte line, "`", "end", "". The previous part carried the
        // begin line and the first data line; this final part has the rest, then "" (stripped " ") and "end".
        var rest = lines.Skip(2).Take(fullLines + 1);
        var body = TestData.Bytes(string.Concat(rest.Select(l => l + "\r\n")) + "\r\nend\r\n");

        var (part, decoded) = TestData.UUDecode(body, allowHeaderless: true);

        Assert.True(part is not null, "final UU part with a stripped terminator line was rejected");
        Assert.Equal(data.AsSpan(45).ToArray(), decoded);
        Assert.True(part.HasTrailer, "\"end\" follows the stripped terminator line but HasTrailer is false");
    }

    /// <summary>Same layout with a begin line: the begin-framed decoder recognises the stripped terminator too.</summary>
    [Fact]
    public void FramedUU_StrippedSpaceTerminator_IsRecognised()
    {
        var data = TestData.Random((45 * 3) + 10, seed: 43);
        var lines = TestData.Lines(UUEncoding.Encode(data, "a.bin"));
        var body = TestData.Bytes(string.Concat(lines.Take(5).Select(l => l + "\r\n")) + "\r\nend\r\n");

        var (part, decoded) = TestData.UUDecode(body);

        Assert.Equal(data, decoded);
        Assert.True(part!.HasTrailer);
    }

    // ---- Begin-framed UU: blank lines ---------------------------------------------------------------------------

    /// <summary>
    /// Extra whitespace, blank lines included, is tolerated: an empty line inside a UU block that continues with
    /// well-formed lines and ends with "`"/"end" is not taken for the terminator, so nothing after it is dropped
    /// ("missing end").
    /// </summary>
    [Fact]
    public void FramedUU_EmptyLineInsideData_DoesNotTruncateTheFile()
    {
        var data = TestData.Random(500, seed: 41);
        var lines = TestData.Lines(UUEncoding.Encode(data, "a.bin")).ToList();
        lines.Insert(5, ""); // after the 4th data line (180 bytes)
        var body = TestData.Bytes(string.Join("\r\n", lines));

        var (part, decoded) = TestData.UUDecode(body);

        Assert.NotNull(part);
        Assert.True(decoded.Length == data.Length, $"decoded {decoded.Length} of {data.Length} bytes");
        Assert.Equal(data, decoded);
        Assert.True(part.HasTrailer);
    }

    /// <summary>
    /// data, "", "`", "end": the look-ahead after the empty line accepts "`" as well as "end", so the complete block is
    /// not reported as truncated (HasTrailer false, "missing end"; the article placeholder would then say "incomplete").
    /// </summary>
    [Fact]
    public void FramedUU_EmptyLineBeforeTerminatorLine_KeepsTrailer()
    {
        var data = TestData.Random(500, seed: 42);
        var text = TestData.Text(UUEncoding.Encode(data, "a.bin")).Replace("\r\n`\r\nend", "\r\n\r\n`\r\nend", StringComparison.Ordinal);

        var (part, decoded) = TestData.UUDecode(TestData.Bytes(text));

        Assert.Equal(data, decoded);
        Assert.True(part!.HasTrailer);
        Assert.DoesNotContain("missing end", part.Warnings);
    }

    // ---- UU buffer-writer protocol ------------------------------------------------------------------------------

    [Fact]
    public void UU_DecodesThroughStrictBufferWriter()
    {
        var data = TestData.Random(200_000, seed: 44);
        var body = UUEncoding.Encode(data, "s.bin");
        var writer = new StrictBufferWriter();

        var part = UUEncoding.TryDecode(body, writer);

        Assert.NotNull(part);
        Assert.Equal(data, writer.ToArray());
        Assert.Equal(Crc32.Compute(data), part.ComputedCrc);

        var lines = TestData.Lines(body);
        var headerless = TestData.Bytes(string.Concat(lines.Skip(1).Take(100).Select(l => l + "\r\n")));
        writer = new StrictBufferWriter();
        part = UUEncoding.TryDecode(headerless, writer, allowHeaderless: true);
        Assert.NotNull(part);
        Assert.Equal(data.AsSpan(0, 4500).ToArray(), writer.ToArray());
    }

    // ---- yEnc CRC fields ----------------------------------------------------------------------------------------

    /// <summary>Posting tools write single-file posts as part=1 total=1 with =ypart, pcrc32 and crc32.</summary>
    [Fact]
    public void YEnc_OneOfOneMultipart_FieldsAreConsistent()
    {
        var data = TestData.Random(5000, seed: 45);
        uint crc = Crc32.Compute(data);
        var body = YEnc.Encode(data, "one.bin", data.Length, 1, 1, 0); // single-part layout
        var lines = TestData.Lines(body);
        string dataLines = string.Concat(lines.Skip(1).Take(lines.Length - 3).Select(l => l + "\r\n"));
        var multi = TestData.Bytes(
            $"=ybegin part=1 total=1 line=128 size={data.Length} name=one.bin\r\n=ypart begin=1 end={data.Length}\r\n" +
            dataLines + $"=yend size={data.Length} part=1 pcrc32={crc:x8} crc32={crc:x8}\r\n");

        var (part, decoded) = TestData.YDecode(multi);

        Assert.Equal(data, decoded);
        Assert.Equal(0, part!.Offset);
        Assert.Equal(data.Length, part.DeclaredSize);
        Assert.Equal(crc, part.ExpectedCrc);
        Assert.Equal(crc, part.FileCrc);
        Assert.False(part.CrcMismatch);
        Assert.Empty(part.Warnings);
    }

    /// <summary>Some encoders repeat the whole-file crc32 on every part and omit pcrc32: not a part CRC error.</summary>
    [Fact]
    public void YEnc_NonLastPartWithOnlyWholeFileCrc_IsNotACrcMismatch()
    {
        var data = TestData.Random(300, seed: 46);
        var lines = TestData.Lines(YEnc.Encode(data, "t", data.Length, 1, 1, 0));
        string dataLines = string.Concat(lines.Skip(1).Take(lines.Length - 3).Select(l => l + "\r\n"));
        var body = TestData.Bytes(
            "=ybegin part=1 total=3 line=128 size=900 name=f.bin\r\n=ypart begin=1 end=300\r\n" +
            dataLines + "=yend size=300 part=1 crc32=deadbeef\r\n");

        var (part, decoded) = TestData.YDecode(body);

        Assert.Equal(data, decoded);
        Assert.Null(part!.ExpectedCrc);
        Assert.False(part.CrcMismatch);
        Assert.Equal(0xDEADBEEFu, part.FileCrc);
        Assert.Equal(0, part.Offset);
    }

    // ---- HeaderDecoder.GetEncoding("us-ascii") -----------------------------------------------------------------

    /// <summary>
    /// GetEncoding returns a public System.Text.Encoding for "us-ascii" and similar labels that picks UTF-8 or the
    /// fallback per call. Its decoder (used by StreamReader, File.ReadAllText, ...) gives the same result as GetString on
    /// the whole buffer: a UTF-8 character split across a chunk boundary does not make the chunk "invalid UTF-8" and
    /// decode it with the fallback (mojibake).
    /// </summary>
    [Fact]
    public void UsAsciiEncoding_ChunkedDecoding_MatchesGetString()
    {
        var encoding = HeaderDecoder.GetEncoding("us-ascii", Encoding.Latin1);
        string text = string.Concat(Enumerable.Repeat("한글 본문 줄입니다. naïve text ✓\r\n", 100));
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Assert.Equal(text, encoding.GetString(bytes));

        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: false);
        Assert.Equal(text, reader.ReadToEnd());

        var decoder = encoding.GetDecoder();
        byte[] two = Encoding.UTF8.GetBytes("한글"); // 6 bytes, split after 4
        var chars = new char[16];
        int n = decoder.GetChars(two, 0, 4, chars, 0, flush: false);
        n += decoder.GetChars(two, 4, 2, chars, n, flush: true);
        Assert.Equal("한글", new string(chars, 0, n));
    }
}
