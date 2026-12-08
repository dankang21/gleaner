using System.Buffers;
using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

public sealed class UUEncodingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(44)]
    [InlineData(45)]
    [InlineData(46)]
    [InlineData(1000)]
    [InlineData(100_000)]
    public void Roundtrip(int size)
    {
        var data = TestData.Random(size, seed: size + 100);
        var body = UUEncoding.Encode(data, "file name.bin");

        var (part, decoded) = TestData.UUDecode(body);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.Equal(BodyEncoding.UUEncode, part.Encoding);
        Assert.Equal("file name.bin", part.FileName);
        Assert.Equal(0, part.Offset);
        Assert.Equal(size, part.DataLength);
        Assert.Equal(Crc32.Compute(data), part.ComputedCrc);
        Assert.Null(part.ExpectedCrc);
        Assert.True(part.HasTrailer);
        Assert.Empty(part.Warnings);
    }

    [Fact]
    public void Encode_Layout()
    {
        var data = new byte[50]; // zeros: must be written as '`', never as spaces
        var lines = TestData.Lines(UUEncoding.Encode(data, "z.bin", "0755"));
        Assert.Equal("begin 0755 z.bin", lines[0]);
        Assert.Equal('M', lines[1][0]);
        Assert.Equal(61, lines[1].Length);
        Assert.Equal((char)(5 + 32), lines[2][0]);
        Assert.Equal(1 + 8, lines[2].Length);
        Assert.DoesNotContain(' ', lines[1] + lines[2]);
        Assert.Equal("`", lines[3]);
        Assert.Equal("end", lines[4]);
        Assert.Equal("", lines[5]);
    }

    [Fact]
    public void Encode_RejectsBadArguments()
    {
        Assert.Throws<ArgumentException>(() => UUEncoding.Encode([1], "x", "64"));
        Assert.Throws<ArgumentException>(() => UUEncoding.Encode([1], "x", "0x44"));
        Assert.Throws<ArgumentException>(() => UUEncoding.Encode([1], "  "));
    }

    [Fact]
    public void TextBeforeBegin_LfEndingsAndMissingEnd()
    {
        var data = TestData.Random(500, seed: 1);
        string encoded = TestData.Text(UUEncoding.Encode(data, "a.bin"));
        string noEnd = encoded.Substring(0, encoded.IndexOf("`\r\nend", StringComparison.Ordinal));
        var body = TestData.WithLineEndings(TestData.Bytes("Hello, here is the file.\r\nbegin is a nice word\r\n\r\n" + noEnd + "-- \r\nsignature\r\n"), "\n");

        var (part, decoded) = TestData.UUDecode(body);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.Equal("a.bin", part.FileName);
        Assert.False(part.HasTrailer);
        Assert.Contains("missing end", part.Warnings);
    }

    [Fact]
    public void OldStyleSpaces_WithStrippedTrailingSpaces()
    {
        // Zero bytes in the middle and at the end of lines, encoded with spaces (old encoders), then the
        // trailing spaces stripped in transit.
        var data = new byte[45 * 6 + 10];
        new Random(2).NextBytes(data.AsSpan(0, 45));
        new Random(3).NextBytes(data.AsSpan(135, 20));

        var (part, decoded) = TestData.UUDecode(OldStyleStripped(UUEncoding.Encode(data, "z.bin")));

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.True(part.HasTrailer);
    }

    public static TheoryData<byte[]> ShortFirstLineCases() => new()
    {
        new byte[] { 1, 2, 3, 4, 5, 0, 0, 0, 0, 0 },                     // a single short line
        TestData.Concat(new byte[45 * 3], TestData.Random(50, seed: 9)), // zero lines, then well-formed lines
        new byte[140],                                                   // zero bytes only: a shorter last line
        TestData.Concat(new byte[45], new byte[] { 1, 2, 3, 4, 5 }),     // one zero line, then the last line
    };

    [Theory]
    [MemberData(nameof(ShortFirstLineCases))]
    public void OldStyleSpaces_ShortFirstLines_AreAccepted(byte[] data)
    {
        var encoded = UUEncoding.Encode(data, "zeros.iso");
        var body = OldStyleStripped(encoded);
        Assert.True(TestData.Lines(body)[1].Length < TestData.Lines(encoded)[1].Length, "the first data line should be short");

        var (part, decoded) = TestData.UUDecode(body);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.True(part.HasTrailer);
        Assert.Empty(part.Warnings);
    }

    /// <summary>Old encoders wrote zero as ' ' (also the " " terminator line), and transports strip trailing spaces.</summary>
    private static byte[] OldStyleStripped(byte[] encoded)
    {
        var sb = new StringBuilder();
        foreach (var line in TestData.Lines(encoded))
        {
            if (line.Length > 0 && line != "end" && !line.StartsWith("begin", StringComparison.Ordinal))
                sb.Append(line.Replace('`', ' ').TrimEnd(' ')).Append("\r\n");
            else if (line.Length > 0)
                sb.Append(line).Append("\r\n");
        }
        return TestData.Bytes(sb.ToString());
    }

    [Fact]
    public void TrailingGarbageCharacterPerLine_IsIgnored()
    {
        var data = TestData.Random(400, seed: 4);
        var sb = new StringBuilder();
        foreach (var line in TestData.Lines(UUEncoding.Encode(data, "g.bin")))
        {
            if (line.Length == 0) continue;
            bool dataLine = line != "`" && line != "end" && !line.StartsWith("begin", StringComparison.Ordinal);
            sb.Append(line).Append(dataLine ? "X" : "").Append("\r\n");
        }
        var (part, decoded) = TestData.UUDecode(TestData.Bytes(sb.ToString()));
        Assert.Equal(data, decoded);
        Assert.True(part!.HasTrailer);
    }

    [Fact]
    public void HeaderlessContinuationParts()
    {
        var data = TestData.Random(10_000, seed: 5);
        var lines = TestData.Lines(UUEncoding.Encode(data, "multi.zip"));
        // lines: begin, 223 data lines (45 bytes) incl. a short last one, "`", "end", ""
        string Join(IEnumerable<string> ls) => string.Concat(ls.Select(l => l + "\r\n"));
        var part1 = TestData.Bytes("Part 1 of 3\r\n\r\n" + Join(lines.Take(1 + 60)));
        var part2 = TestData.Bytes(Join(lines.Skip(61).Take(80)) + "-- \r\nposted with some tool\r\n");
        var part3 = TestData.Bytes("Part 3 of 3\r\n" + Join(lines.Skip(141)));

        var (p1, d1) = TestData.UUDecode(part1);
        Assert.Equal("multi.zip", p1!.FileName);
        Assert.False(p1.HasTrailer);

        Assert.Null(TestData.UUDecode(part2).Part);
        var (p2, d2) = TestData.UUDecode(part2, allowHeaderless: true);
        Assert.NotNull(p2);
        Assert.Null(p2.FileName);
        Assert.Equal(-1, p2.Offset);
        Assert.False(p2.HasTrailer);

        var (p3, d3) = TestData.UUDecode(part3, allowHeaderless: true);
        Assert.NotNull(p3);
        Assert.True(p3.HasTrailer);

        Assert.Equal(data, TestData.Concat(d1, d2, d3));
    }

    [Fact]
    public void HeaderlessShortLastPart_WithTerminator_IsAccepted()
    {
        var data = TestData.Random(100, seed: 6);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x"));
        var body = TestData.Bytes(string.Concat(lines.Skip(2).Select(l => l + "\r\n"))); // 2nd data line, "`", "end"
        var (part, decoded) = TestData.UUDecode(body, allowHeaderless: true);
        Assert.NotNull(part);
        Assert.Equal(data.AsSpan(45).ToArray(), decoded);
    }

    // ---- Blank lines and trailer variants ------------------------------------------------------------------------

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void Framed_BlankLinesInsideData_AreSkipped(string eol)
    {
        var data = TestData.Random((45 * 12) + 7, seed: 20);
        var lines = TestData.Lines(UUEncoding.Encode(data, "b.bin")).ToList();
        // begin, 12 full lines, a 7-byte line, "`", "end", "" (inserted from the back so the indexes stay valid)
        lines.Insert(13, "");    // before the last, shorter line
        lines.Insert(8, " \t "); // whitespace only
        lines.Insert(3, "");
        lines.Insert(3, "");
        lines.Insert(1, "");     // right after begin
        var body = TestData.Bytes(string.Join(eol, lines));

        var (part, decoded) = TestData.UUDecode(body);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.True(part.HasTrailer);
        Assert.Empty(part.Warnings);
    }

    [Theory]
    [InlineData("\r\n\r\n`\r\n\r\nend\r\n")] // blank lines around the "`" line
    [InlineData("\r\n \r\nend\r\n")]         // an old encoder's " " terminator line
    [InlineData("\r\n\r\nend\r\n")]          // the same line with its space stripped in transit
    [InlineData("\r\nend\r\n")]              // no terminator line at all
    [InlineData("\r\n`\r\nend")]             // no line break after "end"
    public void Framed_TrailerVariants_AreRecognised(string trailer)
    {
        var data = TestData.Random(200, seed: 21);
        string text = TestData.Text(UUEncoding.Encode(data, "t.bin"));
        string body = text.Substring(0, text.IndexOf("`\r\nend", StringComparison.Ordinal) - 2) + trailer;

        var (part, decoded) = TestData.UUDecode(TestData.Bytes(body));

        Assert.Equal(data, decoded);
        Assert.True(part!.HasTrailer);
        Assert.Empty(part.Warnings);
    }

    [Theory]
    [InlineData("`\r\n")]
    [InlineData(" \r\n")]
    [InlineData("\r\n")]
    [InlineData("")]
    public void Framed_EmptyFile_WithAnyTerminatorLine(string terminator)
    {
        var (part, decoded) = TestData.UUDecode(TestData.Bytes("begin 644 empty.txt\r\n" + terminator + "end\r\n"));

        Assert.NotNull(part);
        Assert.Empty(decoded);
        Assert.Equal("empty.txt", part.FileName);
        Assert.True(part.HasTrailer);
    }

    [Theory]
    [InlineData("`")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("")]
    public void Headerless_FinalPart_WithAnyTerminatorLine(string terminator)
    {
        var data = TestData.Random((45 * 3) + 10, seed: 30);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x")); // begin, 3 full lines, a 10-byte line, "`", "end", ""
        var body = TestData.Bytes(lines[3] + "\r\n" + lines[4] + "\r\n" + terminator + "\r\nend\r\n");

        var (part, decoded) = TestData.UUDecode(body, allowHeaderless: true);

        Assert.NotNull(part);
        Assert.Equal(data.AsSpan(90).ToArray(), decoded);
        Assert.True(part.HasTrailer);
    }

    [Fact]
    public void Framed_BlankLineFollowedByText_EndsTheData()
    {
        // Missing "end": the data ends at the blank line. "#####" happens to be a valid UU line of another length, but
        // no trailer follows it, so it is text, not the last data line.
        var data = TestData.Random(45 * 4, seed: 22);
        string text = TestData.Text(UUEncoding.Encode(data, "m.bin"));
        string body = text.Substring(0, text.IndexOf("`\r\nend", StringComparison.Ordinal)) + "\r\n#####\r\nThanks for reading\r\n";

        var (part, decoded) = TestData.UUDecode(TestData.Bytes(body));

        Assert.Equal(data, decoded);
        Assert.False(part!.HasTrailer);
        Assert.Contains("missing end", part.Warnings);
    }

    [Fact]
    public void Headerless_BlankLinesInsideData_AreSkipped()
    {
        var data = TestData.Random((45 * 30) + 20, seed: 28);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x")).Skip(1).ToList(); // 30 full lines, a 20-byte line, "`", "end", ""
        lines.Insert(30, "");
        lines.Insert(15, "");
        lines.Insert(15, " ");

        var (part, decoded) = TestData.UUDecode(TestData.Bytes(string.Join("\r\n", lines)), allowHeaderless: true);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.True(part.HasTrailer);
    }

    [Fact]
    public void Headerless_CutLinesThatLookLikeUU_DoNotHideTheData()
    {
        // 20 dashes form a valid 13-byte UU line: the longest run of lines is the data, the cut lines are banner text.
        var data = TestData.Random(45 * 40, seed: 24);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x"));
        string uu = string.Concat(lines.Skip(1).Take(40).Select(l => l + "\r\n"));
        var body = TestData.Bytes("--------------------\r\n\r\n" + uu + "\r\n--------------------\r\n");

        var (part, decoded) = TestData.UUDecode(body, allowHeaderless: true);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.False(part.HasTrailer);
    }

    [Fact]
    public void Headerless_LargeMiddlePart_ToleratesBannerAndSignature()
    {
        var data = TestData.Random(45 * 200, seed: 25);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x"));
        string uu = string.Concat(lines.Skip(1).Take(200).Select(l => l + "\r\n"));
        string banner = "section 2 of 5 of file holiday.zip\r\n\r\nposted by someone\r\nwith some tool\r\n\r\n";
        string after = "\r\nsum -r/size 12345/9000 section (from \"begin\" to \"end\")\r\n-- \r\nsignature line 1\r\nsignature line 2\r\n";

        var (part, decoded) = TestData.UUDecode(TestData.Bytes(banner + uu + after), allowHeaderless: true);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.Equal(-1, part.Offset);
    }

    [Fact]
    public void Headerless_FinalPart_LinesAfterEndAreIgnored()
    {
        var data = TestData.Random((45 * 2) + 5, seed: 26);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x")); // begin, 2 full lines, a 5-byte line, "`", "end", ""
        string rest = string.Concat(lines.Skip(2).Select(l => l + "\r\n"));
        var body = TestData.Bytes("Part 3 of 3\r\n" + rest +
            "sum -r/size 1/2 entire input file\r\n-- \r\nSome One\r\nhttps://example.invalid/\r\n");

        var (part, decoded) = TestData.UUDecode(body, allowHeaderless: true);

        Assert.NotNull(part);
        Assert.Equal(data.AsSpan(45).ToArray(), decoded);
        Assert.True(part.HasTrailer);
    }

    [Fact]
    public void Headerless_FinalPartEndingWithBacktickLine_IsAccepted()
    {
        var data = TestData.Random(45 + 5, seed: 27);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x")); // begin, a full line, a 5-byte line, "`", "end", ""
        var body = TestData.Bytes(lines[2] + "\r\n`\r\n\r\n");

        var (part, decoded) = TestData.UUDecode(body, allowHeaderless: true);

        Assert.NotNull(part);
        Assert.Equal(data.AsSpan(45).ToArray(), decoded);
        Assert.False(part.HasTrailer);
    }

    [Fact]
    public void Headerless_UULinesInsideALongTextArticle_AreNotDecoded()
    {
        var data = TestData.Random(45 * 10, seed: 23);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x"));
        string uu = string.Concat(lines.Skip(1).Take(10).Select(l => l + "\r\n"));
        string text = string.Concat(Enumerable.Range(1, 6).Select(i => $"Paragraph {i} of a normal text article.\r\n"));

        Assert.Null(TestData.UUDecode(TestData.Bytes(text + uu + text), allowHeaderless: true).Part);
    }

    [Theory]
    [InlineData("Hello everyone,\r\n\r\nhere are the results.\r\n--------------------\r\n \r\n")]  // whitespace line at the end
    [InlineData("Results:\r\n==========================================\r\n`\r\nMore text follows here.\r\n")]
    [InlineData("Intro.\r\n--------------------\r\n\r\nMiddle.\r\n--------------------\r\n\r\nEnd of it.\r\n--------------------\r\n")]
    [InlineData("+--------------+\r\n#####\r\n+--------------+\r\n")]                                // lines of different lengths
    [InlineData("--------------------\r\n\r\n--------------------\r\n\r\n--------------------\r\n")] // few short lines only
    public void Headerless_SeparatorLines_AreNotDecoded(string text)
    {
        var writer = new ArrayBufferWriter<byte>();
        Assert.Null(UUEncoding.TryDecode(TestData.Bytes(text), writer, allowHeaderless: true));
        Assert.Equal(0, writer.WrittenCount);
    }

    [Theory]
    [InlineData("Hello world,\r\nthis is a perfectly normal article.\r\nRegards\r\n")]
    [InlineData("THIS IS ALL CAPS TEXT\r\nWRITTEN BY SOMEONE WHO SHOUTS\r\nALL THE TIME!!! 1234567890\r\nMORE LINES HERE\r\nAND HERE\r\nAND HERE TOO\r\nSTILL SHOUTING\r\nLAST LINE\r\nOK ONE MORE\r\n")]
    [InlineData("M\r\nM\r\nM\r\nM\r\nM\r\nM\r\nM\r\nM\r\nM\r\nM\r\n")]
    [InlineData("int main() {\r\n  return 0;\r\n}\r\n")]
    [InlineData("-- \r\nsignature\r\n")]
    [InlineData("begin 644 is the mode we use\r\nand this is just text about it\r\nend\r\n")]
    [InlineData("")]
    [InlineData("\r\n\r\n\r\n")]
    [InlineData("`\r\nend\r\n")]
    [InlineData("begin 644 notes\r\nTHE QUICK\r\nTHE END\r\n")]
    [InlineData("begin 644 notes\r\nTHE QUICK\r\n\r\nTHE END\r\nend\r\n")]
    public void PlainText_IsNotDecodedAsUU(string text)
    {
        var writer = new ArrayBufferWriter<byte>();
        Assert.Null(UUEncoding.TryDecode(TestData.Bytes(text), writer, allowHeaderless: true));
        Assert.Null(BodyDecoder.Decode(TestData.Bytes(text), writer, allowHeaderlessUU: true));
        Assert.Equal(0, writer.WrittenCount);
    }

    [Fact]
    public void FalseBeginLine_ThenRealBlock()
    {
        var data = TestData.Random(200, seed: 7);
        var body = TestData.Concat(TestData.Bytes("begin 123 reasons to read this\r\nfirst reason\r\n\r\n"), UUEncoding.Encode(data, "real.bin"));
        var (part, decoded) = TestData.UUDecode(body);
        Assert.Equal("real.bin", part!.FileName);
        Assert.Equal(data, decoded);
    }

    [Theory]
    [InlineData("begin 644 file.txt", true)]
    [InlineData("begin 0755 a b.txt", true)]
    [InlineData("begin  644   spaced.bin  ", true)]
    [InlineData("text\r\nbegin 600 x\r\n", true)]
    [InlineData("begin 64 x", false)]
    [InlineData("begin 12345 x", false)]
    [InlineData("begin 648 x", false)]
    [InlineData("begin-base64 644 x", false)]
    [InlineData(" begin 644 x", false)]
    [InlineData("begin 644", false)]
    [InlineData("begin 644 ", false)]
    [InlineData("beginning 644 x", false)]
    public void HasBeginLine(string text, bool expected)
    {
        Assert.Equal(expected, UUEncoding.HasBeginLine(TestData.Bytes(text)));
    }

    [Fact]
    public void BeginLineName_IsTrimmed()
    {
        var body = TestData.Bytes("begin  644   spaced name.bin  \r\n`\r\nend\r\n");
        var (part, decoded) = TestData.UUDecode(body);
        Assert.Equal("spaced name.bin", part!.FileName);
        Assert.Empty(decoded);
        Assert.True(part.HasTrailer);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void LargeAndHostileBodies_AreDecodedInLinearTime()
    {
        var data = TestData.Random(4_000_000, seed: 29);
        var encoded = UUEncoding.Encode(data, "big.bin");
        var lines = TestData.Lines(encoded); // begin, data lines, "`", "end", ""
        var headerless = TestData.Bytes(string.Concat(lines.Skip(1).Take(lines.Length - 4).Select(l => l + "\r\n")));

        static string Repeat(string s, int n) => new System.Text.StringBuilder(s.Length * n).Insert(0, s, n).ToString();
        var hostile = new (string Name, byte[] Body, bool Headerless)[]
        {
            ("framed", encoded, false),
            ("headerless", headerless, true),
            ("separator runs", TestData.Bytes(Repeat("--------------------\r\n\r\ntext line\r\n", 150_000)), true),
            ("blank lines", TestData.Bytes(lines[1] + "\r\n" + Repeat("\r\n", 2_000_000) + "x\r\n"), true),
            ("alternating lengths", TestData.Bytes(Repeat("#####\r\n\r\n$$$$$$$\r\n \r\n", 150_000)), true),
            ("short lines after begin", TestData.Bytes("begin 644 z\r\n" + Repeat("M\r\n", 500_000) + "text\r\n"), true),
            ("false begin lines", TestData.Bytes(Repeat("begin 644 x\r\n\r\ntext\r\n", 150_000)), true),
        };
        foreach (var (name, body, allowHeaderless) in hostile)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var writer = new ArrayBufferWriter<byte>();
            var part = UUEncoding.TryDecode(body, writer, allowHeaderless);
            watch.Stop();
            Assert.True(watch.Elapsed < TestTiming.Limit(5_000), $"{name}: {watch.Elapsed}");
            if (name is "framed" or "headerless") Assert.Equal(data, writer.WrittenSpan.ToArray());
            else Assert.Null(part);
            if (part is not null) Assert.Equal(writer.WrittenCount, part.DataLength);
        }
    }

    [Fact]
    public void Fuzz_MutatedBodies_NeverThrow()
    {
        var rng = new Random(8);
        var valid = UUEncoding.Encode(TestData.Random(3000, seed: 9), "f.bin");
        for (int iteration = 0; iteration < 2000; iteration++)
        {
            var body = (byte[])valid.Clone();
            int edits = rng.Next(1, 10);
            for (int e = 0; e < edits; e++) body[rng.Next(body.Length)] = (byte)rng.Next(256);
            var input = body.AsSpan(0, rng.Next(body.Length + 1));
            foreach (bool headerless in new[] { false, true })
            {
                AssertConsistent(input, headerless);
            }
        }
        for (int i = 0; i < 300; i++)
        {
            AssertConsistent(TestData.Random(rng.Next(0, 4000), seed: 1000 + i), headerless: true);
        }
    }

    private static void AssertConsistent(ReadOnlySpan<byte> input, bool headerless)
    {
        var writer = new ArrayBufferWriter<byte>();
        var part = UUEncoding.TryDecode(input, writer, headerless);
        if (part is null)
        {
            Assert.Equal(0, writer.WrittenCount);
            return;
        }
        Assert.Equal(writer.WrittenCount, part.DataLength);
        Assert.Equal(Crc32.Compute(writer.WrittenSpan), part.ComputedCrc);
    }
}
