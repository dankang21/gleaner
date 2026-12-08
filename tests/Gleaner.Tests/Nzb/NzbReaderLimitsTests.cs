using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Gleaner.Core.Nzb;
using Xunit.Abstractions;

namespace Gleaner.Tests.Nzb;

/// <summary>The NZB reader keeps memory and time bounded on hostile input, without rejecting real files.</summary>
public sealed class NzbReaderLimitsTests
{
    private const long MB = 1024 * 1024;
    private const string OneSegment = "<segments><segment bytes=\"10\" number=\"1\">a@b</segment></segments>";

    private readonly ITestOutputHelper _output;

    public NzbReaderLimitsTests(ITestOutputHelper output) => _output = output;

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static byte[] Gzip(Action<Stream> write)
    {
        using var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) write(z);
        return ms.ToArray();
    }

    /// <summary>Runs <paramref name="read"/>; returns its exception (or null) and the bytes allocated on this thread.</summary>
    private static (Exception? Error, long Allocated) Measure(Action read)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Record.Exception(read);
        return (ex, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static string Doc(string files) => $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><nzb>{files}</nzb>";

    // ---- Token limit (attributes, text, CDATA) ---------------------------------------------------------------

    [Fact]
    public void HugeAttribute_PlainInput_IsRejectedBeforeItIsBuffered()
    {
        var bytes = Utf8(Doc("<file subject=\"" + new string('A', 16 * (int)MB) + "\">" + OneSegment + "</file>"));
        var (ex, allocated) = Measure(() => NzbSerializer.Read(new MemoryStream(bytes)));
        Assert.IsType<InvalidDataException>(ex);
        _output.WriteLine($"16 MB attribute: {allocated / MB} MB allocated");
        Assert.True(allocated < 48 * MB, $"allocated {allocated / MB} MB");
    }

    /// <summary>
    /// A single value is bounded, not only the decompressed size: a ~130 KB .nzb.gz whose one subject attribute is 128 MB
    /// of 'A' is rejected (InvalidDataException) or read with far less than 256 MB. Buffered whole by XmlReader, whose
    /// char buffer grows by doubling, and then copied into a string, the value would cost about 6x its size.
    /// </summary>
    [Fact]
    public void Read_GzipNzbWithOneHugeAttribute_DoesNotAllocateGigabytes()
    {
        byte[] compressed;
        using (var gz = new MemoryStream())
        {
            using (var z = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write("<nzb><file subject=\""u8);
                var chunk = new byte[1 << 20];
                Array.Fill(chunk, (byte)'A');
                for (int i = 0; i < 128; i++) z.Write(chunk);
                z.Write("\"><segments><segment number=\"1\">a@b</segment></segments></file></nzb>"u8);
            }
            compressed = gz.ToArray();
        }
        Assert.True(compressed.Length < 1024 * 1024, $"compressed size {compressed.Length}");

        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Record.Exception(() => NzbSerializer.Read(new MemoryStream(compressed)));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(ex is null or InvalidDataException, ex?.ToString());
        Assert.True(allocated < 256L * 1024 * 1024,
            $"reading a {compressed.Length / 1024} KB .nzb.gz allocated {allocated / (1024 * 1024)} MB");
    }

    public static TheoryData<string> OverlongTokens() => new()
    {
        Doc("<file subject=\"s\"><segments><segment number=\"1\">" + new string('a', 2 * (int)MB) + "</segment></segments></file>"),
        Doc("<file subject=\"s\"><segments><segment number=\"1\"><![CDATA[" + string.Concat(Enumerable.Repeat("aaaaaaa<", 300_000)) + "]]></segment></segments></file>"),
        Doc("<head><meta type=\"title\">" + new string('t', 2 * (int)MB) + "</meta></head>"),
        Doc(new string(' ', 2 * (int)MB)),
        Doc("<file " + string.Concat(Enumerable.Range(0, 60).Select(i => $"a{i}=\"{new string('v', 20_000)}\" ")) + "/>"),
        Doc("<file subject=\"" + string.Concat(Enumerable.Repeat("aaaaaaa>", 300_000)) + "\">" + OneSegment + "</file>"),
    };

    [Theory]
    [MemberData(nameof(OverlongTokens))]
    public void OverlongTagsTextAndCdata_AreRejected(string xml)
    {
        var ex = Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(Utf8(xml))));
        Assert.Contains("NZB", ex.Message);
    }

    [Fact]
    public void LargeButAllowedValues_AreRead()
    {
        string subject = new('S', 600_000);
        string id = "x@" + new string('i', 900);
        var doc = NzbSerializer.Read(new MemoryStream(Utf8(Doc(
            $"<file subject=\"{subject}\"><segments><segment number=\"1\"><![CDATA[{id}]]></segment></segments></file>"))));
        var file = Assert.Single(doc.Files);
        Assert.Equal(subject, file.Subject);
        Assert.Equal(id, file.Segments[0].MessageId);
    }

    [Fact]
    public void Utf16And32Input_IsLimitedPerCharacter()
    {
        string huge = Doc("<file subject=\"" + new string('A', 2 * (int)MB) + "\">" + OneSegment + "</file>").Replace("UTF-8", "UTF-16");
        var le = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(huge)).ToArray();
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(le)));
        var beWithoutBom = Encoding.BigEndianUnicode.GetBytes(huge);
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(beWithoutBom)));

        // Normal wide documents still load, also when delivered one byte at a time.
        string small = "<nzb><file subject=\"ü 😀\"><segments><segment number=\"1\"><![CDATA[a@b]]></segment></segments></file></nzb>";
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(small)).ToArray();
        var utf32 = Encoding.UTF32.GetPreamble().Concat(Encoding.UTF32.GetBytes(small)).ToArray();
        foreach (var bytes in new[] { utf16, utf32 })
        {
            var doc = NzbSerializer.Read(new NzbSerializerTests.NonSeekableStream(bytes, maxChunk: 1));
            Assert.Equal("ü 😀", Assert.Single(doc.Files).Subject);
            Assert.Equal("a@b", doc.Files[0].Segments[0].MessageId);
        }
    }

    [Fact]
    public void CommentsProcessingInstructionsAndDtdSubsets_AreNotLimitedAndNotMisread()
    {
        // XmlReader skips these without buffering them; markup-like text inside must not confuse the guard.
        var sb = new StringBuilder("<?xml version=\"1.0\"?>\n<!DOCTYPE nzb [\n");
        for (int i = 0; i < 60_000; i++) sb.Append("<!ENTITY e").Append(i).Append(" \"x\">\n");
        sb.Append("]>\n<!--");
        for (int i = 0; i < 200_000; i++) sb.Append(" <![CDATA[ a < b ]]> <? ");
        sb.Append("-->\n<?generator ");
        for (int i = 0; i < 200_000; i++) sb.Append(" <!-- <![CDATA[ x ");
        sb.Append("?>\n<nzb><file subject=\"s\"><segments><segment number=\"1\">a@b</segment></segments></file></nzb>");
        Assert.True(sb.Length > 8 * MB);

        var doc = NzbSerializer.Read(new MemoryStream(Utf8(sb.ToString())));
        Assert.Equal("s", Assert.Single(doc.Files).Subject);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4096)]
    public void ChunkBoundaries_DoNotChangeTheResult(int chunk)
    {
        string xml = Doc("""
            <!-- a comment with <markup> <![CDATA[ and - dashes - inside --><?pi data ?x?>
            <file poster="p &amp; q" subject="s &lt;1&gt; ]]&gt; &#x1F600;" date="5">
              <groups><group>alt.binaries.x</group></groups>
              <segments>
                <segment bytes="1" number="2"><![CDATA[b@x]]]]><![CDATA[]]></segment>
                <segment bytes="2" number="1"> a@x <!-- c --> </segment>
              </segments>
            </file>
            """);
        var plain = Utf8(xml);
        var expected = NzbSerializer.Read(new MemoryStream(plain));
        Assert.Equal("s <1> ]]> 😀", expected.Files[0].Subject);
        Assert.Equal(new[] { "a@x", "b@x]]" }, expected.Files[0].Segments.Select(s => s.MessageId));

        NzbSerializerTests.AssertEqual(expected, NzbSerializer.Read(new NzbSerializerTests.NonSeekableStream(plain, chunk)));
        var gz = Gzip(z => z.Write(plain));
        NzbSerializerTests.AssertEqual(expected, NzbSerializer.Read(new NzbSerializerTests.NonSeekableStream(gz, chunk)));
    }

    [Fact]
    public void TokenGuard_StateMachine()
    {
        static void Feed(string text, int limit, int chunk)
        {
            var guard = new XmlTokenGuard(limit);
            var bytes = Encoding.ASCII.GetBytes(text);
            for (int i = 0; i < bytes.Length; i += chunk) guard.Feed(bytes.AsSpan(i, Math.Min(chunk, bytes.Length - i)));
        }

        foreach (int chunk in new[] { 1, 2, 5, 1000 })
        {
            // Within the limit (16 units from a '<' to the next one).
            Feed("<a b='01234'/>xx<c>0123456789</c>", 16, chunk);
            Feed("<!-- -" + new string('x', 100) + "--><a/>", 16, chunk);
            Feed("<?pi " + new string('x', 100) + "?><a/>", 16, chunk);
            Feed("<![CDATA[0123456789]]><a/>", 16, chunk);
            Feed("<![INCLUDE[<a/>", 16, chunk);
            // Over the limit.
            Assert.Throws<InvalidDataException>(() => Feed("<a b='" + new string('x', 20) + "'/>", 16, chunk));
            Assert.Throws<InvalidDataException>(() => Feed("<a>" + new string('x', 20), 16, chunk));
            Assert.Throws<InvalidDataException>(() => Feed("<![CDATA[" + new string('<', 20) + "]]>", 16, chunk));
            Assert.Throws<InvalidDataException>(() => Feed("<![CDATA[x]]x]>" + new string('<', 20), 16, chunk));
            // A comment or PI end that is not one keeps the state.
            Feed("<!-- -> --x> --><a/>", 16, chunk);
            Feed("<?pi ? > ?x> ?><a/>", 16, chunk);
        }
    }

    [Theory]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, 0x3C }, 1, false)]
    [InlineData(new byte[] { 0x3C, 0x3F, 0x78, 0x6D }, 1, false)]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x3C, 0x00 }, 2, false)]
    [InlineData(new byte[] { 0xFE, 0xFF, 0x00, 0x3C }, 2, true)]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }, 4, false)]
    [InlineData(new byte[] { 0x00, 0x00, 0xFE, 0xFF }, 4, true)]
    [InlineData(new byte[] { 0x3C, 0x00, 0x3F, 0x00 }, 2, false)]
    [InlineData(new byte[] { 0x00, 0x3C, 0x00, 0x3F }, 2, true)]
    [InlineData(new byte[] { 0x3C, 0x00, 0x00, 0x00 }, 4, false)]
    [InlineData(new byte[] { 0x00, 0x00, 0x00, 0x3C }, 4, true)]
    [InlineData(new byte[] { 0x3C }, 1, false)]
    [InlineData(new byte[] { 0x3C, 0x00 }, 2, false)]
    public void EncodingSniff_FindsTheCodeUnitSize(byte[] start, int unitSize, bool bigEndian) =>
        Assert.Equal((unitSize, bigEndian), NzbXmlInputStream.SniffCodeUnits(start));

    // ---- Depth and names --------------------------------------------------------------------------------------

    [Fact]
    public void DeepNesting_IsRejectedWithoutGrowingTheReader()
    {
        var deep = Utf8("<nzb>" + string.Concat(Enumerable.Repeat("<x>", 1_000_000)));
        var (ex, allocated) = Measure(() => NzbSerializer.Read(new MemoryStream(deep)));
        Assert.IsType<InvalidDataException>(ex);
        Assert.True(allocated < 16 * MB, $"allocated {allocated / MB} MB");

        // Also below the known elements (the text reader and the skip paths move node by node).
        string Nested(int levels) => string.Concat(Enumerable.Repeat("<b>", levels)) + "a@b" + string.Concat(Enumerable.Repeat("</b>", levels));
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(Utf8(Doc(
            "<file subject=\"s\"><segments><segment number=\"1\">" + Nested(100) + "</segment></segments></file>")))));
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(Utf8(Doc(
            "<file subject=\"s\"><extra>" + Nested(100) + "</extra>" + OneSegment + "</file>")))));
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(Utf8(Doc(
            "<head><meta type=\"t\">" + Nested(100) + "</meta></head>")))));

        // Reasonable nesting of unknown elements is fine.
        var ok = NzbSerializer.Read(new MemoryStream(Utf8(Doc(
            "<file subject=\"s\"><extra>" + Nested(20) + "</extra><segments><segment number=\"1\">" + Nested(20) + "</segment></segments></file>"))));
        Assert.Equal("a@b", Assert.Single(ok.Files).Segments[0].MessageId);
    }

    [Fact]
    public void ManyDistinctNames_AreRejected()
    {
        string elements = Doc(string.Concat(Enumerable.Range(0, 20_000).Select(i => $"<n{i}/>")));
        string attributes = Doc("<file " + string.Concat(Enumerable.Range(0, 20_000).Select(i => $"a{i}=\"\" ")) + ">" + OneSegment + "</file>");
        string namespaces = Doc(string.Concat(Enumerable.Range(0, 20_000).Select(i => $"<x xmlns=\"urn:{i}\"/>")));
        foreach (var xml in new[] { elements, attributes, namespaces })
        {
            var (ex, allocated) = Measure(() => NzbSerializer.Read(new MemoryStream(Utf8(xml))));
            Assert.IsType<InvalidDataException>(ex);
            Assert.True(allocated < 32 * MB, $"allocated {allocated / MB} MB");
        }

        // Real documents use a handful of names, prefixes and namespaces.
        var doc = NzbSerializer.Read(new MemoryStream(Utf8(
            "<n:nzb xmlns:n=\"http://www.newzbin.com/DTD/2003/nzb\" xmlns:x=\"urn:x\"><n:file x:extra=\"1\" subject=\"s\" poster=\"p\" date=\"1\">"
            + "<n:groups><n:group>g</n:group></n:groups><n:segments><n:segment bytes=\"1\" number=\"1\">a@b</n:segment></n:segments></n:file></n:nzb>")));
        Assert.Equal("s", Assert.Single(doc.Files).Subject);
    }

    // ---- Gzip expansion ---------------------------------------------------------------------------------------

    [Fact]
    public void GzipBombOfDuplicateSegments_IsStoppedByTheExpansionRatio()
    {
        var segment = Utf8("<segment number=\"1\">a@b</segment>");
        var compressed = Gzip(z =>
        {
            z.Write(Utf8("<nzb><file subject=\"s\"><segments>"));
            for (long written = 0; written < 40 * MB; written += segment.Length) z.Write(segment);
            z.Write(Utf8("</segments></file></nzb>"));
        });
        _output.WriteLine($"40 MB of duplicate segments compress to {compressed.Length / 1024} KB");
        Assert.True(compressed.Length < MB);

        var sw = Stopwatch.StartNew();
        var (ex, allocated) = Measure(() => NzbSerializer.Read(new MemoryStream(compressed)));
        _output.WriteLine($"rejected after {sw.ElapsedMilliseconds} ms, {allocated / MB} MB allocated");
        var invalid = Assert.IsType<InvalidDataException>(ex);
        Assert.Contains("expands", invalid.Message);
        Assert.True(allocated < 256 * MB, $"allocated {allocated / MB} MB");
    }

    [Fact]
    public void LargeRealisticGzipNzb_PassesTheExpansionCheck()
    {
        // Sequential numbers and ids from one poster: about as compressible as real NZB files get.
        var random = new Random(5);
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">\n");
        for (int f = 1; f <= 200; f++)
        {
            string token = Convert.ToHexString(BitConverter.GetBytes(random.NextInt64()));
            sb.Append($" <file poster=\"poster &lt;poster@example.com&gt;\" date=\"1700000000\" subject=\"Big.Release.2024 [{f:000}/200] - &quot;big.release.2024.part{f:000}.rar&quot; yEnc (1/1000)\">\n");
            sb.Append("  <groups><group>alt.binaries.test</group></groups>\n  <segments>\n");
            for (int s = 1; s <= 1000; s++)
                sb.Append($"   <segment bytes=\"{739_000 + random.Next(1000)}\" number=\"{s}\">part{s}of1000.{token}@uploader-2000AA.local</segment>\n");
            sb.Append("  </segments>\n </file>\n");
        }
        sb.Append("</nzb>\n");
        var plain = Utf8(sb.ToString());
        var compressed = Gzip(z => z.Write(plain));
        double ratio = (double)plain.Length / compressed.Length;
        _output.WriteLine($"{plain.Length / MB} MB NZB, gzip ratio {ratio:F1}:1");
        Assert.True(plain.Length > 16 * MB);

        var doc = NzbSerializer.Read(new MemoryStream(compressed));
        Assert.Equal(200, doc.Files.Count);
        Assert.All(doc.Files, f => Assert.Equal(1000, f.Segments.Count));
    }

    // ---- Counts -----------------------------------------------------------------------------------------------

    [Fact]
    public void SegmentCount_IsLimitedPerDocument_DuplicatesIncluded()
    {
        var limits = NzbReaderLimits.Default with { MaxSegments = 1000 };
        string Segments(int count, bool unique) => Doc("<file subject=\"a\"><segments>"
            + string.Concat(Enumerable.Range(1, count).Select(i => $"<segment number=\"{(unique ? i : 1)}\">{i}@x</segment>"))
            + "</segments></file>");

        Assert.Equal(1000, Assert.Single(NzbSerializer.Read(new MemoryStream(Utf8(Segments(1000, true))), limits).Files).Segments.Count);
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(Utf8(Segments(1001, true))), limits));
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(Utf8(Segments(1001, false))), limits));

        // The limit counts the whole document, not one file.
        string twoFiles = Doc(string.Concat(Enumerable.Range(0, 2).Select(f => "<file subject=\"f\"><segments>"
            + string.Concat(Enumerable.Range(1, 600).Select(i => $"<segment number=\"{i}\">{f}-{i}@x</segment>")) + "</segments></file>")));
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(Utf8(twoFiles)), limits));
        Assert.Equal(2, NzbSerializer.Read(new MemoryStream(Utf8(twoFiles))).Files.Count);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void GroupsAndMetaEntries_AreCapped_AndStayLinear()
    {
        string groups = Doc("<file subject=\"s\"><groups>"
            + string.Concat(Enumerable.Range(0, 100_000).Select(i => $"<group>alt.binaries.g{i}</group>"))
            + "</groups>" + OneSegment + "</file>");
        string metas = Doc("<head>" + string.Concat(Enumerable.Range(0, 5_000).Select(i => $"<meta type=\"t{i % 3000}\">v{i}</meta>")) + "</head>");

        var sw = Stopwatch.StartNew();
        var file = Assert.Single(NzbSerializer.Read(new MemoryStream(Utf8(groups))).Files);
        var head = NzbSerializer.Read(new MemoryStream(Utf8(metas)));
        sw.Stop();

        Assert.Equal(100, file.Groups.Count);
        Assert.Equal("alt.binaries.g0", file.Groups[0]);
        Assert.Equal(256, head.Meta.Count);
        Assert.Equal("v0", head.Meta["t0"]);
        Assert.True(sw.Elapsed < TestTiming.Limit(5_000), $"took {sw.Elapsed}");
    }

    [Fact]
    public void AbsurdByteCounts_AreUnknown_AndTotalsSaturate()
    {
        var doc = NzbSerializer.Read(new MemoryStream(Utf8(Doc("<file subject=\"s\"><segments>"
            + "<segment bytes=\"2147483647\" number=\"1\">a@x</segment>"
            + "<segment bytes=\"2147483648\" number=\"2\">b@x</segment>"
            + "<segment bytes=\"9223372036854775807\" number=\"3\">c@x</segment>"
            + "<segment bytes=\"99999999999999999999999\" number=\"4\">d@x</segment>"
            + "</segments></file>"))));
        Assert.Equal(new long[] { int.MaxValue, 0, 0, 0 }, doc.Files[0].Segments.Select(s => s.Bytes));

        var built = new NzbDocument();
        for (int f = 0; f < 3; f++)
        {
            var file = new NzbFile();
            file.Segments.Add(new NzbSegment(1, long.MaxValue, "a@x"));
            file.Segments.Add(new NzbSegment(2, long.MaxValue, "b@x"));
            file.Segments.Add(new NzbSegment(3, -5, "c@x"));
            built.Files.Add(file);
        }
        built.Files.Add(null!);
        Assert.Equal(long.MaxValue, built.Files[0].TotalBytes);
        Assert.Equal(long.MaxValue, built.TotalBytes);
    }
}
