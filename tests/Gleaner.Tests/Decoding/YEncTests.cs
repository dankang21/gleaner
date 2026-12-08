using System.Buffers;
using System.Globalization;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

public sealed class YEncTests
{
    // Input bytes that become a critical character after adding 42.
    private const byte EncNul = 0xD6, EncLf = 0xE0, EncCr = 0xE3, EncEq = 0x13, EncTab = 0xDF, EncSpace = 0xF6, EncDot = 0x04;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(1000)]
    [InlineData(750000)]
    public void Roundtrip_SinglePart(int size)
    {
        var data = TestData.Random(size, seed: size);
        var body = YEnc.Encode(data, "file.bin", data.Length, 1, 1, 0);

        var (part, decoded) = TestData.YDecode(body);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.Equal(BodyEncoding.YEnc, part.Encoding);
        Assert.Equal("file.bin", part.FileName);
        Assert.Equal(size, part.FileSize);
        Assert.Equal(0, part.Part);
        Assert.Equal(0, part.Total);
        Assert.Equal(0, part.Offset);
        Assert.Equal(size, part.DeclaredSize);
        Assert.Equal(size, part.DataLength);
        Assert.Equal(Crc32.Compute(data), part.ComputedCrc);
        Assert.Equal(Crc32.Compute(data), part.ExpectedCrc);
        Assert.Null(part.FileCrc);
        Assert.True(part.HasTrailer);
        Assert.False(part.CrcMismatch);
        Assert.False(part.SizeMismatch);
        Assert.Empty(part.Warnings);
    }

    [Fact]
    public void Roundtrip_AllByteValues()
    {
        var data = new byte[256 * 8];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 256 ^ (i / 256 * 37));
        foreach (int lineLength in new[] { 1, 2, 3, 61, 128, 997 })
        {
            var body = YEnc.Encode(data, "all.bin", data.Length, 1, 1, 0, lineLength);
            AssertWellFormedDataLines(body, lineLength);
            var (part, decoded) = TestData.YDecode(body);
            Assert.NotNull(part);
            Assert.Equal(data, decoded);
            Assert.False(part.CrcMismatch);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(128)]
    public void Encode_EscapesCriticalCharactersAtLineStartAndEnd(int lineLength)
    {
        byte[] alphabet = [EncNul, EncLf, EncCr, EncEq, EncTab, EncSpace, EncDot, 0x00, 0x41, 0xFF];
        var rng = new Random(lineLength);
        var data = new byte[5000];
        for (int i = 0; i < data.Length; i++) data[i] = alphabet[rng.Next(alphabet.Length)];

        var body = YEnc.Encode(data, "critical.bin", data.Length, 1, 1, 0, lineLength);

        AssertWellFormedDataLines(body, lineLength);
        var (part, decoded) = TestData.YDecode(body);
        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.False(part.CrcMismatch);
    }

    [Fact]
    public void Encode_SinglePartLayout()
    {
        var body = YEnc.Encode("abc"u8, "a b.txt", 3, 1, 1, 0);
        var lines = TestData.Lines(body);
        Assert.Equal("=ybegin line=128 size=3 name=a b.txt", lines[0]);
        Assert.Equal("=yend size=3 crc32=" + Crc32.Compute("abc"u8).ToString("x8", CultureInfo.InvariantCulture), lines[2]);
        Assert.Equal("", lines[3]);
        Assert.Equal(4, lines.Length);
    }

    [Fact]
    public void Encode_MultipartLayout()
    {
        var data = TestData.Random(200, seed: 9);
        var body = YEnc.Encode(data, "f.bin", 1000, 2, 5, 200, 128, fullFileCrc: 0x0012ABCDu);
        var lines = TestData.Lines(body);
        Assert.Equal("=ybegin part=2 total=5 line=128 size=1000 name=f.bin", lines[0]);
        Assert.Equal("=ypart begin=201 end=400", lines[1]);
        Assert.Equal($"=yend size=200 part=2 pcrc32={Crc32.Compute(data):x8} crc32=0012abcd", lines[^2]);
    }

    [Fact]
    public void Multipart_EncodeAndReassembleByOffset()
    {
        var file = TestData.Random(1_000_003, seed: 11);
        uint fileCrc = Crc32.Compute(file);
        const int partSize = 150_000;
        int total = (file.Length + partSize - 1) / partSize;
        var bodies = new List<(int Part, byte[] Body)>();
        for (int p = 0; p < total; p++)
        {
            int offset = p * partSize;
            int len = Math.Min(partSize, file.Length - offset);
            bool last = p == total - 1;
            bodies.Add((p + 1, YEnc.Encode(file.AsSpan(offset, len), "big file.bin", file.Length, p + 1, total, offset,
                fullFileCrc: last ? fileCrc : null)));
        }

        var rebuilt = new byte[file.Length];
        var rng = new Random(12);
        uint combined = 0;
        var crcs = new uint[total];
        foreach (var (partNo, body) in bodies.OrderBy(_ => rng.Next()))
        {
            var (part, data) = TestData.YDecode(body);
            Assert.NotNull(part);
            Assert.Equal("big file.bin", part.FileName);
            Assert.Equal(file.Length, part.FileSize);
            Assert.Equal(partNo, part.Part);
            Assert.Equal(total, part.Total);
            Assert.Equal((long)(partNo - 1) * partSize, part.Offset);
            Assert.Equal(data.Length, part.DeclaredSize);
            Assert.Equal(Crc32.Compute(data), part.ExpectedCrc);
            Assert.False(part.CrcMismatch);
            Assert.False(part.SizeMismatch);
            Assert.True(part.HasTrailer);
            Assert.Empty(part.Warnings);
            if (partNo == total) Assert.Equal(fileCrc, part.FileCrc);
            else Assert.Null(part.FileCrc);
            data.CopyTo(rebuilt, part.Offset);
            crcs[partNo - 1] = part.ComputedCrc;
        }
        Assert.Equal(file, rebuilt);
        for (int p = 0; p < total; p++)
            combined = Crc32.Combine(combined, crcs[p], Math.Min(partSize, file.Length - (p * partSize)));
        Assert.Equal(fileCrc, combined);
    }

    [Fact]
    public void CorruptedData_ReportsCrcMismatch()
    {
        var data = TestData.Random(5000, seed: 13);
        var body = YEnc.Encode(data, "x.bin", data.Length, 1, 1, 0);
        CorruptOneDataChar(body);

        var (part, decoded) = TestData.YDecode(body);

        Assert.NotNull(part);
        Assert.Equal(data.Length, decoded.Length);
        Assert.NotEqual(data, decoded);
        Assert.Equal(Crc32.Compute(data), part.ExpectedCrc);
        Assert.Equal(Crc32.Compute(decoded), part.ComputedCrc);
        Assert.True(part.CrcMismatch);
        Assert.Contains(part.Warnings, w => w.StartsWith("crc mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void CorruptedMultipartData_ReportsPartCrcMismatch_AndKeepsFileCrc()
    {
        var data = TestData.Random(3000, seed: 14);
        var body = YEnc.Encode(data, "x.bin", 9000, 3, 3, 6000, fullFileCrc: 0xDEADBEEF);
        CorruptOneDataChar(body);

        var (part, _) = TestData.YDecode(body);

        Assert.NotNull(part);
        Assert.True(part.CrcMismatch);
        Assert.Equal(Crc32.Compute(data), part.ExpectedCrc);
        Assert.Equal(0xDEADBEEFu, part.FileCrc);
        Assert.Equal(6000, part.Offset);
    }

    [Fact]
    public void NameWithSpaces_QuotesAndTrailingWhitespace()
    {
        var (part, _) = TestData.YDecode(TestData.Bytes("=ybegin line=128 size=0 name=  my file (1) [x].bin \t\r\r\n=yend size=0\r\n"));
        Assert.Equal("my file (1) [x].bin", part!.FileName);

        (part, _) = TestData.YDecode(TestData.Bytes("=ybegin line=128 size=0 name=\"quoted name.bin\"\r\n=yend size=0\r\n"));
        Assert.Equal("quoted name.bin", part!.FileName);

        (part, _) = TestData.YDecode(TestData.Bytes("=ybegin line=128 size=0 name=\r\n=yend size=0\r\n"));
        Assert.Null(part!.FileName);

        (part, _) = TestData.YDecode(TestData.Bytes("=ybegin line=128 size=0\r\n=yend size=0\r\n"));
        Assert.Null(part!.FileName);
    }

    [Fact]
    public void Name_Utf8AndLatin1()
    {
        var utf8 = TestData.Concat(TestData.Bytes("=ybegin line=128 size=0 name="), "사진 é.jpg"u8.ToArray(), TestData.Bytes("\r\n=yend size=0\r\n"));
        Assert.Equal("사진 é.jpg", TestData.YDecode(utf8).Part!.FileName);

        var latin1 = TestData.Bytes("=ybegin line=128 size=0 name=café.jpg\r\n=yend size=0\r\n");
        Assert.Equal("café.jpg", TestData.YDecode(latin1).Part!.FileName);
    }

    [Fact]
    public void MissingYEnd_DecodesToEndWithWarning()
    {
        var data = TestData.Random(1000, seed: 15);
        var text = TestData.Text(YEnc.Encode(data, "x.bin", data.Length, 1, 1, 0));
        var body = TestData.Bytes(text.Substring(0, text.IndexOf("=yend", StringComparison.Ordinal)));

        var (part, decoded) = TestData.YDecode(body);

        Assert.NotNull(part);
        Assert.Equal(data, decoded);
        Assert.False(part.HasTrailer);
        Assert.Null(part.ExpectedCrc);
        Assert.False(part.CrcMismatch);
        Assert.Equal(data.Length, part.DeclaredSize);
        Assert.Contains("missing =yend", part.Warnings);
    }

    [Fact]
    public void TruncatedBody_ReportsSizeMismatch()
    {
        var data = TestData.Random(1000, seed: 16);
        var text = TestData.Text(YEnc.Encode(data, "x.bin", data.Length, 1, 1, 0));
        var body = TestData.Bytes(text.Substring(0, text.Length / 2));

        var (part, decoded) = TestData.YDecode(body);

        Assert.NotNull(part);
        Assert.True(decoded.Length < data.Length);
        Assert.Equal(data.AsSpan(0, decoded.Length).ToArray(), decoded);
        Assert.True(part.SizeMismatch);
        Assert.False(part.HasTrailer);
    }

    [Fact]
    public void MissingYEnd_Multipart_UsesYPartRange()
    {
        var data = TestData.Random(500, seed: 17);
        var text = TestData.Text(YEnc.Encode(data, "x.bin", 2000, 2, 4, 500));
        var body = TestData.Bytes(text.Substring(0, text.IndexOf("=yend", StringComparison.Ordinal)));

        var (part, decoded) = TestData.YDecode(body);

        Assert.Equal(data, decoded);
        Assert.Equal(500, part!.Offset);
        Assert.Equal(500, part.DeclaredSize);
        Assert.False(part.SizeMismatch);
        Assert.False(part.HasTrailer);
    }

    [Fact]
    public void GarbageBeforeYBegin_IsSkipped()
    {
        var data = TestData.Random(3000, seed: 18);
        var body = TestData.Concat(
            TestData.Bytes("Some text before\r\n =ybegin not at line start\r\nx=ybegin line=1\r\n=ybeginx size=1\r\n\r\n"),
            YEnc.Encode(data, "x.bin", data.Length, 1, 1, 0),
            TestData.Bytes("trailing garbage\r\n=ybegin line=128 size=5 name=other\r\n"));

        var (part, decoded) = TestData.YDecode(body);

        Assert.Equal(data, decoded);
        Assert.Equal("x.bin", part!.FileName);
        Assert.True(part.HasTrailer);
        Assert.False(part.CrcMismatch);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\r\n")]
    public void OtherLineEndings_AreTolerated(string lineEnd)
    {
        var data = TestData.Random(20_000, seed: 19);
        var body = TestData.WithLineEndings(YEnc.Encode(data, "x.bin", data.Length, 1, 1, 0), lineEnd);

        var (part, decoded) = TestData.YDecode(body);

        Assert.Equal(data, decoded);
        Assert.False(part!.CrcMismatch);
        Assert.Equal("x.bin", part.FileName);
    }

    [Fact]
    public void CrcHex_UppercasePrefixedAndShort()
    {
        // Find data whose CRC has a leading zero nibble so it can be written with fewer than 8 digits.
        byte[] data;
        uint crc;
        int i = 0;
        do
        {
            data = BitConverter.GetBytes(i++);
            crc = Crc32.Compute(data);
        } while (crc >= 0x10000000u);
        string encoded = EncodedLines(data);

        foreach (string hex in new[] { crc.ToString("X8"), crc.ToString("x"), crc.ToString("X"), "0x" + crc.ToString("X8"), "0X" + crc.ToString("x") })
        {
            var body = TestData.Bytes($"=ybegin line=128 size=4 name=x\r\n{encoded}=yend size=4 crc32={hex}\r\n");
            var (part, decoded) = TestData.YDecode(body);
            Assert.Equal(data, decoded);
            Assert.Equal(crc, part!.ExpectedCrc);
            Assert.False(part.CrcMismatch);
        }
    }

    [Fact]
    public void KeywordOrder_AndExtraSpaces_AreTolerated()
    {
        var data = "abc"u8.ToArray();
        uint crc = Crc32.Compute(data);
        string enc = EncodedLines(data);

        var single = TestData.Bytes($"=ybegin  size=3   line=128 name=abc.txt\r\n{enc}=yend   crc32={crc:x8}  size=3  \r\n");
        var (part, decoded) = TestData.YDecode(single);
        Assert.Equal(data, decoded);
        Assert.Equal("abc.txt", part!.FileName);
        Assert.Equal(3, part.FileSize);
        Assert.Equal(crc, part.ExpectedCrc);
        Assert.Empty(part.Warnings);

        var multi = TestData.Bytes($"=ybegin total=3 line=128 part=2 size=9 name=f.bin\r\n=ypart end=6 begin=4\r\n{enc}=yend pcrc32={crc:X8} part=2 size=3\r\n");
        (part, decoded) = TestData.YDecode(multi);
        Assert.Equal(data, decoded);
        Assert.Equal(2, part!.Part);
        Assert.Equal(3, part.Total);
        Assert.Equal(3, part.Offset);
        Assert.Equal(3, part.DeclaredSize);
        Assert.Equal(crc, part.ExpectedCrc);
        Assert.Empty(part.Warnings);
    }

    [Fact]
    public void MissingTotal_IsZero()
    {
        string enc = EncodedLines("abc"u8.ToArray());
        var body = TestData.Bytes($"=ybegin part=2 line=128 size=9 name=f.bin\r\n=ypart begin=4 end=6\r\n{enc}=yend size=3 part=2\r\n");
        var (part, _) = TestData.YDecode(body);
        Assert.Equal(2, part!.Part);
        Assert.Equal(0, part.Total);
        Assert.Equal(3, part.Offset);
    }

    [Fact]
    public void SecondYBegin_StopsDecoding()
    {
        var a = TestData.Random(300, seed: 20);
        var b = TestData.Random(300, seed: 21);
        var first = TestData.Text(YEnc.Encode(a, "a.bin", a.Length, 1, 1, 0));
        first = first.Substring(0, first.IndexOf("=yend", StringComparison.Ordinal));
        var body = TestData.Concat(TestData.Bytes(first), YEnc.Encode(b, "b.bin", b.Length, 1, 1, 0));

        var (part, decoded) = TestData.YDecode(body);

        Assert.Equal(a, decoded);
        Assert.Equal("a.bin", part!.FileName);
        Assert.False(part.HasTrailer);
        Assert.Contains(part.Warnings, w => w.Contains("=ybegin", StringComparison.Ordinal));
    }

    [Fact]
    public void LoneEscapeAtLineEnd_IsIgnored()
    {
        var body = TestData.Bytes("=ybegin line=128 size=2 name=x\r\n" + (char)('a' + 42) + "=\r\n" + (char)('b' + 42) + "\r\n=yend size=2\r\n");
        var (part, decoded) = TestData.YDecode(body);
        Assert.Equal("ab"u8.ToArray(), decoded);
        Assert.False(part!.SizeMismatch);
    }

    [Fact]
    public void LinesStartingWithEscapedY_AreData()
    {
        // "=y" at line start is an escape (0x79 - 64 - 42 = 0x0F), not a control line, unless the keyword is complete.
        var body = TestData.Bytes("=ybegin line=128 size=20 name=x\r\n=yABC\r\n=yendless\r\n=ypartial\r\n=yend size=20\r\n");
        var (part, decoded) = TestData.YDecode(body);

        byte[] expected = [0x0F, (byte)('A' - 42), (byte)('B' - 42), (byte)('C' - 42),
            0x0F, .. "endless"u8.ToArray().Select(c => (byte)(c - 42)),
            0x0F, .. "partial"u8.ToArray().Select(c => (byte)(c - 42))];
        Assert.Equal(expected, decoded);
        Assert.True(part!.HasTrailer);
        Assert.False(part.SizeMismatch);
    }

    [Fact]
    public void StrayCarriageReturnsInsideLines_AreSkipped()
    {
        var body = TestData.Bytes("=ybegin line=128 size=3 name=x\r\n" + (char)('a' + 42) + "\r" + (char)('b' + 42) + "\r\r" + (char)('c' + 42) + "\r\n=yend size=3\r\n");
        Assert.Equal("abc"u8.ToArray(), TestData.YDecode(body).Data);
    }

    [Fact]
    public void IsYEnc_RequiresYBeginAtLineStartFollowedByBlank()
    {
        Assert.False(YEnc.IsYEnc(ReadOnlySpan<byte>.Empty));
        Assert.False(YEnc.IsYEnc("just some text"u8));
        Assert.False(YEnc.IsYEnc("text =ybegin line=128 size=1 name=x"u8));
        Assert.False(YEnc.IsYEnc("=ybeginline=128"u8));
        Assert.False(YEnc.IsYEnc("=ybegin"u8));
        Assert.True(YEnc.IsYEnc("=ybegin line=128 size=1 name=x"u8));
        Assert.True(YEnc.IsYEnc("=ybegin\tline=128 size=1 name=x"u8));
        Assert.True(YEnc.IsYEnc("junk\r\n=ybegin line=128"u8));
        Assert.True(YEnc.IsYEnc("junk\n=ybegin line=128"u8));
    }

    [Fact]
    public void TryDecode_WithoutYBegin_ReturnsNullAndWritesNothing()
    {
        var writer = new ArrayBufferWriter<byte>();
        Assert.Null(YEnc.TryDecode("hello\r\nworld\r\n=yend size=0\r\n"u8, writer));
        Assert.Equal(0, writer.WrittenCount);
    }

    [Fact]
    public void Decode_WithStrictBufferWriter_UsesProtocolCorrectly()
    {
        var data = TestData.Random(400_000, seed: 22);
        var body = YEnc.Encode(data, "x.bin", data.Length, 1, 1, 0);
        var writer = new StrictBufferWriter();

        var part = YEnc.TryDecode(body, writer);

        Assert.NotNull(part);
        Assert.Equal(data, writer.ToArray());
        Assert.False(part.CrcMismatch);
    }

    [Fact]
    public void HostileHeaders_DoNotThrow()
    {
        string enc = EncodedLines("abc"u8.ToArray());

        var (part, _) = TestData.YDecode(TestData.Bytes($"=ybegin part=99999999999999999999 total=-5 line=x size=184467440737095516160 name=x\r\n{enc}=yend size=3\r\n"));
        Assert.Equal(0, part!.FileSize);
        Assert.Equal(0, part.Total);

        (part, _) = TestData.YDecode(TestData.Bytes($"=ybegin part=1 total=2 line=128 size=10 name=x\r\n=ypart begin=8 end=2\r\n{enc}=yend size=3 part=1\r\n"));
        Assert.Contains("invalid =ypart range", part!.Warnings);
        Assert.Equal(0, part.Offset);

        (part, _) = TestData.YDecode(TestData.Bytes($"=ybegin part=2 total=2 line=128 size=10 name=x\r\n=ypart begin=1000 end=1002\r\n{enc}=yend size=3 part=2\r\n"));
        Assert.Equal(-1, part!.Offset);
        Assert.Contains(part.Warnings, w => w.Contains("outside", StringComparison.Ordinal));

        (part, _) = TestData.YDecode(TestData.Bytes($"=ybegin part=3 total=5 line=128 size=10 name=x\r\n{enc}=yend size=3 part=3 pcrc32=zz crc32=123456789abcdef01\r\n"));
        Assert.Equal(-1, part!.Offset);
        Assert.Contains("missing =ypart", part.Warnings);
        Assert.Null(part.ExpectedCrc);
        Assert.Null(part.FileCrc);

        (part, var decoded) = TestData.YDecode(TestData.Bytes("=ybegin line=128 size=1 name=x\r\n="));
        Assert.Empty(decoded);
        Assert.True(part!.SizeMismatch);

        (part, decoded) = TestData.YDecode(TestData.Bytes("=ybegin "));
        Assert.Empty(decoded);
        Assert.False(part!.HasTrailer);
    }

    [Fact]
    public void Fuzz_MutatedBodies_NeverThrow()
    {
        var rng = new Random(23);
        var data = TestData.Random(2000, seed: 24);
        var valid = YEnc.Encode(data, "fuzz.bin", 6000, 2, 3, 2000, lineLength: 64, fullFileCrc: 1);
        string[] inserts = ["=ybegin ", "=ypart ", "=yend ", "=yend", "\r\n", "\n", "=", "\r", "name=", "size=-1 ", "part=0 "];
        for (int iteration = 0; iteration < 3000; iteration++)
        {
            var body = new List<byte>(valid);
            int edits = rng.Next(1, 8);
            for (int e = 0; e < edits && body.Count > 0; e++)
            {
                int at = rng.Next(body.Count);
                switch (rng.Next(4))
                {
                    case 0: body[at] = (byte)rng.Next(256); break;
                    case 1: body.RemoveRange(at, Math.Min(rng.Next(1, 50), body.Count - at)); break;
                    case 2: body.InsertRange(at, TestData.Bytes(inserts[rng.Next(inserts.Length)])); break;
                    default: body.RemoveRange(at, body.Count - at); break;
                }
            }
            var bytes = body.ToArray();
            var writer = new ArrayBufferWriter<byte>();
            var part = YEnc.TryDecode(bytes, writer);
            if (part is not null)
            {
                Assert.Equal(writer.WrittenCount, part.DataLength);
                Assert.True(part.DataLength <= bytes.Length);
                Assert.Equal(Crc32.Compute(writer.WrittenSpan), part.ComputedCrc);
            }
        }
    }

    [Fact]
    public void Fuzz_RandomBytesAfterYBegin_NeverThrow()
    {
        var rng = new Random(25);
        for (int i = 0; i < 500; i++)
        {
            var body = TestData.Concat(TestData.Bytes("=ybegin line=128 size=1000 name=r\r\n"), TestData.Random(rng.Next(0, 5000), seed: i));
            var (part, decoded) = TestData.YDecode(body);
            Assert.NotNull(part);
            Assert.Equal(decoded.Length, part.DataLength);
        }
    }

    /// <summary>yEnc data lines (with CRLF) for small data, using the encoder's own output.</summary>
    private static string EncodedLines(byte[] data)
    {
        var lines = TestData.Lines(YEnc.Encode(data, "t", data.Length, 1, 1, 0));
        return string.Concat(lines.Skip(1).Take(lines.Length - 3).Select(l => l + "\r\n"));
    }

    /// <summary>Changes one plain (unescaped) character on the first data line to another plain character.</summary>
    private static void CorruptOneDataChar(byte[] body)
    {
        int lineStart = Array.IndexOf(body, (byte)'\n') + 1;
        if (TestData.Text(body).AsSpan(lineStart).StartsWith("=ypart ")) lineStart = Array.IndexOf(body, (byte)'\n', lineStart) + 1;
        for (int i = lineStart + 5; i < body.Length; i++)
        {
            byte c = body[i];
            if (c is (byte)'=' or (byte)'\r' or (byte)'\n' || body[i - 1] == (byte)'=') continue;
            body[i] = c == (byte)'A' ? (byte)'B' : (byte)'A';
            return;
        }
        throw new InvalidOperationException("No data character found.");
    }

    /// <summary>Checks the encoder's line rules: length, no leading/trailing TAB/SPACE, no leading '.', no split escape.</summary>
    private static void AssertWellFormedDataLines(byte[] body, int lineLength)
    {
        var lines = TestData.Lines(body);
        Assert.StartsWith("=ybegin ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("=yend ", lines[^2], StringComparison.Ordinal);
        Assert.Equal("", lines[^1]);
        for (int i = 1; i < lines.Length - 2; i++)
        {
            string line = lines[i];
            Assert.NotEmpty(line);
            Assert.True(line.Length <= lineLength + 1, $"line {i} too long: {line.Length}");
            Assert.DoesNotContain('\0', line);
            Assert.DoesNotContain('\r', line);
            Assert.DoesNotContain('\n', line);
            Assert.False(line[0] is '\t' or ' ' or '.', $"line {i} starts with a critical character");
            Assert.False(line[^1] is '\t' or ' ', $"line {i} ends with whitespace");
            for (int k = 0; k < line.Length; k++)
            {
                if (line[k] != '=') continue;
                Assert.True(k + 1 < line.Length, $"line {i} ends with a lone escape");
                k++;
            }
        }
    }
}
