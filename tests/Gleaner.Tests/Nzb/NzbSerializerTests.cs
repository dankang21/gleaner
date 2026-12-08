using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gleaner.Core.Nzb;

namespace Gleaner.Tests.Nzb;

public sealed class NzbSerializerTests : IDisposable
{
    /// <summary>The example from the NZB 1.1 specification (declared as ISO-8859-1).</summary>
    internal const string CanonicalExample = """
        <?xml version="1.0" encoding="iso-8859-1" ?>
        <!DOCTYPE nzb PUBLIC "-//newzBin//DTD NZB 1.1//EN" "http://www.newzbin.com/DTD/nzb/nzb-1.1.dtd">
        <nzb xmlns="http://www.newzbin.com/DTD/2003/nzb">
         <head>
           <meta type="title">Your File!</meta>
           <meta type="tag">Example</meta>
         </head>
         <file poster="Joe Bloggs &lt;bloggs@nowhere.example&gt;" date="1071674882" subject="Here's your file!  abc-mr2a.r01 (1/2)">
           <groups>
             <group>alt.binaries.newzbin</group>
             <group>alt.binaries.mojo</group>
           </groups>
           <segments>
             <segment bytes="102394" number="1">123456789abcdef@news.newzbin.com</segment>
             <segment bytes="4501" number="2">987654321fedbca@news.newzbin.com</segment>
           </segments>
         </file>
        </nzb>
        """;

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "gleaner-nzb-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    internal static NzbDocument ReadString(string xml, Encoding? encoding = null) =>
        NzbSerializer.Read(new MemoryStream((encoding ?? Encoding.UTF8).GetBytes(xml)));

    private static string WriteString(NzbDocument doc)
    {
        var ms = new MemoryStream();
        NzbSerializer.Write(doc, ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string Wrap(string files, string ns = " xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"") =>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<nzb{ns}>{files}</nzb>";

    internal static void AssertEqual(NzbDocument expected, NzbDocument actual)
    {
        Assert.Equal(expected.Meta.OrderBy(m => m.Key), actual.Meta.OrderBy(m => m.Key));
        Assert.Equal(expected.Files.Count, actual.Files.Count);
        for (int i = 0; i < expected.Files.Count; i++)
        {
            var e = expected.Files[i];
            var a = actual.Files[i];
            Assert.Equal(e.Poster, a.Poster);
            Assert.Equal(e.Date, a.Date);
            Assert.Equal(e.Subject, a.Subject);
            Assert.Equal(e.Groups, a.Groups);
            Assert.Equal(e.Segments, a.Segments);
        }
    }

    [Fact]
    public void Read_CanonicalExample()
    {
        var doc = ReadString(CanonicalExample, Encoding.Latin1);
        Assert.Equal("Your File!", doc.Meta["title"]);
        Assert.Equal("Example", doc.Meta["TAG"]);
        var file = Assert.Single(doc.Files);
        Assert.Equal("Joe Bloggs <bloggs@nowhere.example>", file.Poster);
        Assert.Equal(1071674882, file.Date);
        Assert.Equal("Here's your file!  abc-mr2a.r01 (1/2)", file.Subject);
        Assert.Equal(new[] { "alt.binaries.newzbin", "alt.binaries.mojo" }, file.Groups);
        Assert.Equal(new[]
        {
            new NzbSegment(1, 102394, "123456789abcdef@news.newzbin.com"),
            new NzbSegment(2, 4501, "987654321fedbca@news.newzbin.com"),
        }, file.Segments);
        Assert.Equal(106895, doc.TotalBytes);
        Assert.Equal(106895, file.TotalBytes);
    }

    [Fact]
    public void Write_ProducesTheCanonicalLayout()
    {
        var doc = new NzbDocument();
        doc.Meta["title"] = "A & B";
        var file = new NzbFile { Poster = "Joe <joe@x.example>", Date = 1071674882, Subject = "\"a.rar\" yEnc (1/2)" };
        file.Groups.Add("alt.binaries.test");
        file.Segments.Add(new NzbSegment(1, 100, "<id1@x>"));
        file.Segments.Add(new NzbSegment(2, 50, "id2@x"));
        doc.Files.Add(file);

        var bytes = new MemoryStream();
        NzbSerializer.Write(doc, bytes);
        var raw = bytes.ToArray();
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF, "no BOM");
        string xml = Encoding.UTF8.GetString(raw);

        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE nzb PUBLIC \"-//newzBin//DTD NZB 1.1//EN\" \"http://www.newzbin.com/DTD/nzb/nzb-1.1.dtd\">", xml);
        Assert.Contains("<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">", xml);
        Assert.Contains("<head>", xml);
        Assert.Contains("<meta type=\"title\">A &amp; B</meta>", xml);
        Assert.Contains("<file poster=\"Joe &lt;joe@x.example&gt;\" date=\"1071674882\" subject=\"&quot;a.rar&quot; yEnc (1/2)\">", xml);
        Assert.Contains("<group>alt.binaries.test</group>", xml);
        Assert.Contains("<segment bytes=\"100\" number=\"1\">id1@x</segment>", xml);
        Assert.Contains("<segment bytes=\"50\" number=\"2\">id2@x</segment>", xml);
        Assert.Equal(1, CountOf(xml, "xmlns="));

        var noMeta = new NzbDocument();
        noMeta.Files.Add(file);
        Assert.DoesNotContain("<head", WriteString(noMeta));
    }

    private static int CountOf(string text, string value)
    {
        int count = 0, i = 0;
        while ((i = text.IndexOf(value, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += value.Length;
        }
        return count;
    }

    [Fact]
    public void Roundtrip_PreservesEverythingIncludingEntitiesAndUnicode()
    {
        var doc = new NzbDocument();
        doc.Meta["title"] = "Ünïcödé & <Title> \"quoted\" 한국어 🎬";
        doc.Meta["password"] = "p&ss<word>";
        for (int f = 0; f < 3; f++)
        {
            var file = new NzbFile
            {
                Poster = $"Pöster {f} <poster{f}@example.com>",
                Date = 1_700_000_000 + f,
                Subject = $"Release & Co [{f + 1:00}/03] - \"файл {f}.rar\" yEnc (1/{f + 2}) 'tick' \"quote\" <tag> tab\there\nnewline 🎉",
            };
            file.Groups.Add("alt.binaries.test");
            file.Groups.Add("alt.binaries.ünïcode");
            for (int s = 1; s <= f + 2; s++) file.Segments.Add(new NzbSegment(s, 700_000 + s, $"part{s}of{f}.&amp;x@news.example.com"));
            doc.Files.Add(file);
        }

        var back = ReadString(WriteString(doc));
        AssertEqual(doc, back);
    }

    [Fact]
    public void Write_ReplacesCharactersXmlCannotRepresent()
    {
        var doc = new NzbDocument();
        var file = new NzbFile { Subject = "bad\u0001char \uD800 lone", Poster = "p\u0000" };
        file.Segments.Add(new NzbSegment(1, 1, "a@b"));
        doc.Files.Add(file);
        var back = ReadString(WriteString(doc));
        Assert.Equal("bad�char � lone", back.Files[0].Subject);
        Assert.Equal("p�", back.Files[0].Poster);
    }

    [Fact]
    public void Read_ToleratesNamespacesCaseWhitespaceAndBrackets()
    {
        string files = """
            <file poster="p" date="5" subject="s">
              <groups><group>  alt.binaries.x  </group><group>alt.binaries.x</group><group></group></groups>
              <segments>
                <segment bytes="10" number="3">
                    &lt;c@x&gt;
                </segment>
                <segment number="1"><![CDATA[<a@x>]]></segment>
                <segment bytes="20" number="2"> b@x </segment>
                <segment bytes="99" number="2">dup@x</segment>
                <segment bytes="7" number="0">zero@x</segment>
                <unknown>ignored</unknown>
              </segments>
              <extra><nested/></extra>
            </file>
            """;
        foreach (var ns in new[] { "", " xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"", " xmlns=\"urn:other\"", " xmlns:n=\"urn:x\"" })
        {
            var doc = ReadString(Wrap(files, ns));
            var file = Assert.Single(doc.Files);
            Assert.Equal(new[] { "alt.binaries.x" }, file.Groups);
            Assert.Equal(new[]
            {
                new NzbSegment(0, 7, "zero@x"),
                new NzbSegment(1, 0, "a@x"),
                new NzbSegment(2, 20, "b@x"),
                new NzbSegment(3, 10, "c@x"),
            }, file.Segments);
        }

        var upper = ReadString("<NZB><HEAD><META TYPE=\"Title\">T</META></HEAD><FILE SUBJECT=\"s\"><SEGMENTS><SEGMENT NUMBER=\"1\" BYTES=\"5\">x@y</SEGMENT></SEGMENTS></FILE></NZB>");
        Assert.Equal("T", upper.Meta["title"]);
        Assert.Equal("s", upper.Files[0].Subject);
        Assert.Equal(new NzbSegment(1, 5, "x@y"), upper.Files[0].Segments[0]);
    }

    [Fact]
    public void Read_NumbersMissingSegmentsAfterTheHighestAndDropsEmptyFilesAndBadIds()
    {
        string files = """
            <file subject="numbered"><segments>
              <segment bytes="1" number="2">b@x</segment>
              <segment bytes="1">late1@x</segment>
              <segment bytes="1" number="bogus">late2@x</segment>
              <segment bytes="1" number="-4">late3@x</segment>
              <segment bytes="1" number="1">a@x</segment>
            </segments></file>
            <file subject="empty"><groups><group>g</group></groups><segments/></file>
            <file subject="nosegments"/>
            <file subject="bad ids"><segments>
              <segment number="1"></segment>
              <segment number="2">   </segment>
              <segment number="3">a b@x</segment>
              <segment number="4">inject@x&#13;&#10;QUIT</segment>
              <segment number="5">ctl&#1;@x</segment>
              <segment number="6">x&lt;y@z</segment>
            </segments></file>
            <file subject="dates" date="-5"><segments><segment number="1" bytes="-9">d@x</segment></segments></file>
            <file subject="float date" date="1700000000.75"><segments><segment number="1">f@x</segment></segments></file>
            """;
        var doc = ReadString(Wrap(files));
        Assert.Equal(new[] { "numbered", "dates", "float date" }, doc.Files.Select(f => f.Subject));
        Assert.Equal(new[] { (1, "a@x"), (2, "b@x"), (3, "late1@x"), (4, "late2@x"), (5, "late3@x") },
            doc.Files[0].Segments.Select(s => (s.Number, s.MessageId)));
        Assert.Equal(0, doc.Files[1].Date);
        Assert.Equal(0, doc.Files[1].Segments[0].Bytes);
        Assert.Equal(1700000000, doc.Files[2].Date);
    }

    [Fact]
    public void Read_FirstMetaOfATypeWins()
    {
        var doc = ReadString(Wrap("<head><meta type=\"title\">First</meta><meta type=\"TITLE\">Second</meta><meta>no type</meta><meta type=\"empty\"> </meta></head>"));
        Assert.Equal("First", doc.Meta["title"]);
        Assert.Single(doc.Meta);
        Assert.Empty(doc.Files);
    }

    [Fact]
    public void Read_GzipInput()
    {
        var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.Latin1.GetBytes(CanonicalExample);
            z.Write(bytes);
        }
        gz.Position = 0;
        var doc = NzbSerializer.Read(gz);
        AssertEqual(ReadString(CanonicalExample, Encoding.Latin1), doc);
    }

    [Fact]
    public void Read_NonSeekableStreamAndOtherEncodings()
    {
        var doc = NzbSerializer.Read(new NonSeekableStream(Encoding.Latin1.GetBytes(CanonicalExample)));
        Assert.Equal("Your File!", doc.Meta["title"]);

        // UTF-16 with BOM.
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(
            Wrap("<file subject=\"ü\"><segments><segment number=\"1\">a@b</segment></segments></file>").Replace("UTF-8", "UTF-16"))).ToArray();
        Assert.Equal("ü", NzbSerializer.Read(new MemoryStream(utf16)).Files[0].Subject);

        // Declared windows-1252 (smart quotes are 0x93/0x94 there).
        var cp1252 = Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"windows-1252\"?><nzb><file subject=\"\u0093q\u0094\"><segments><segment number=\"1\">a@b</segment></segments></file></nzb>");
        Assert.Equal("“q”", NzbSerializer.Read(new MemoryStream(cp1252)).Files[0].Subject);
    }

    [Fact]
    public void Read_ShortReads_DoNotConfuseTheEncodingSniffing()
    {
        // UTF-16 without BOM whose first read returns a single byte: must not be "cleaned" as a byte encoding.
        var utf16 = Encoding.Unicode.GetBytes("<nzb/>");
        using (var input = new NzbXmlInputStream(new NonSeekableStream(utf16, maxChunk: 1), 1 << 20))
        {
            var copy = new MemoryStream();
            input.CopyTo(copy);
            Assert.Equal(utf16, copy.ToArray());
        }

        // End to end: gzip-compressed UTF-16 delivered one byte at a time.
        var xml = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(
            Wrap("<file subject=\"ü\"><segments><segment number=\"1\">a@b</segment></segments></file>").Replace("UTF-8", "UTF-16"))).ToArray();
        var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true)) z.Write(xml);
        var doc = NzbSerializer.Read(new NonSeekableStream(gz.ToArray(), maxChunk: 1));
        Assert.Equal("ü", Assert.Single(doc.Files).Subject);
    }

    [Fact]
    public void Read_ToleratesRawControlCharacters()
    {
        var xml = Wrap("<file subject=\"bad\u0001\u0002subject\"><segments><segment number=\"1\">a@b</segment></segments></file>");
        var doc = ReadString(xml);
        Assert.Equal("bad  subject", doc.Files[0].Subject);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void Read_EntityExpansionIsNotPerformed()
    {
        string billionLaughs = """
            <?xml version="1.0"?>
            <!DOCTYPE nzb [
              <!ENTITY lol "lol">
              <!ENTITY lol1 "&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;">
              <!ENTITY lol2 "&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;">
              <!ENTITY lol3 "&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;">
              <!ENTITY lol4 "&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;">
              <!ENTITY lol5 "&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;&lol4;">
              <!ENTITY lol6 "&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;&lol5;">
              <!ENTITY lol7 "&lol6;&lol6;&lol6;&lol6;&lol6;&lol6;&lol6;&lol6;&lol6;&lol6;">
              <!ENTITY lol8 "&lol7;&lol7;&lol7;&lol7;&lol7;&lol7;&lol7;&lol7;&lol7;&lol7;">
              <!ENTITY lol9 "&lol8;&lol8;&lol8;&lol8;&lol8;&lol8;&lol8;&lol8;&lol8;&lol8;">
            ]>
            <nzb><file subject="&lol9;"><segments><segment number="1">a@b</segment></segments></file></nzb>
            """;
        var sw = Stopwatch.StartNew();
        Assert.Throws<InvalidDataException>(() => ReadString(billionLaughs));
        Assert.True(sw.Elapsed < TestTiming.Limit(2_000), $"took {sw.Elapsed}");

        // A DTD that is declared but not referenced is simply ignored.
        var ok = ReadString(billionLaughs.Replace("subject=\"&lol9;\"", "subject=\"plain\""));
        Assert.Equal("plain", ok.Files[0].Subject);
    }

    [Fact]
    public void Read_ExternalEntitiesAndDtdsNeverTouchTheNetworkOrDisk()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string secret = Path.Combine(_tempDir, "secret.txt");
            Directory.CreateDirectory(_tempDir);
            File.WriteAllText(secret, "TOP-SECRET");
            string secretUri = new Uri(secret).AbsoluteUri;

            string xxe = $"""
                <?xml version="1.0"?>
                <!DOCTYPE nzb SYSTEM "http://127.0.0.1:{port}/nzb.dtd" [
                  <!ENTITY net SYSTEM "http://127.0.0.1:{port}/steal">
                  <!ENTITY file SYSTEM "{secretUri}">
                  <!ENTITY % param SYSTEM "http://127.0.0.1:{port}/param.dtd">
                  %param;
                ]>
                <nzb><file subject="&net;&file;"><segments><segment number="1">a@b</segment></segments></file></nzb>
                """;
            var ex = Assert.Throws<InvalidDataException>(() => ReadString(xxe));
            Assert.DoesNotContain("TOP-SECRET", ex.ToString());

            string externalDtdOnly = $"""
                <?xml version="1.0"?>
                <!DOCTYPE nzb PUBLIC "-//newzBin//DTD NZB 1.1//EN" "http://127.0.0.1:{port}/nzb-1.1.dtd">
                <nzb><file subject="ok"><segments><segment number="1">a@b</segment></segments></file></nzb>
                """;
            Assert.Equal("ok", ReadString(externalDtdOnly).Files[0].Subject);

            Thread.Sleep(50);
            Assert.False(listener.Pending(), "the reader must not open network connections");
        }
        finally
        {
            listener.Stop();
        }
    }

    public static TheoryData<byte[]> MalformedInputs()
    {
        var random = new Random(7);
        var noise = new byte[4096];
        random.NextBytes(noise);
        var data = new TheoryData<byte[]>
        {
            Array.Empty<byte>(),
            Encoding.UTF8.GetBytes("   \n\t  "),
            Encoding.UTF8.GetBytes("this is not xml"),
            Encoding.UTF8.GetBytes("<html><body>nope</body></html>"),
            Encoding.UTF8.GetBytes("<nzb><file subject=\"x\"><segments><segment number=\"1\">a@b</segment>"),
            Encoding.UTF8.GetBytes("<nzb><file subject=\"unterminated></file></nzb>"),
            Encoding.UTF8.GetBytes("<nzb><file subject=\"&undefined;\"/></nzb>"),
            Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"no-such-charset\"?><nzb/>"),
            new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05 },   // gzip magic, corrupt body
            new byte[] { 0x1F },
            new byte[] { 0xFF, 0xFE, 0x00 },
            noise,
        };
        using (var gz = new MemoryStream())
        {
            using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true)) z.Write("garbage, not xml"u8);
            data.Add(gz.ToArray());
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(MalformedInputs))]
    public void Read_MalformedInput_ThrowsInvalidDataException(byte[] input)
    {
        Assert.Throws<InvalidDataException>(() => NzbSerializer.Read(new MemoryStream(input)));
    }

    [Fact]
    public void Read_EmptyNzbElement_IsAnEmptyDocument()
    {
        Assert.Empty(ReadString("<nzb/>").Files);
        Assert.Empty(ReadString(Wrap("")).Files);
    }

    [Fact]
    public void Read_ArgumentChecks()
    {
        Assert.Throws<ArgumentNullException>(() => NzbSerializer.Read(null!));
        Assert.Throws<ArgumentNullException>(() => NzbSerializer.Write(null!, new MemoryStream()));
        Assert.Throws<ArgumentNullException>(() => NzbSerializer.Write(new NzbDocument(), null!));
    }

    [Fact]
    public void SaveAndLoad_File_PlainAndGzip()
    {
        var doc = ReadString(CanonicalExample, Encoding.Latin1);
        string plain = Path.Combine(_tempDir, "sub dir", "example.nzb");
        NzbSerializer.Save(doc, plain);
        AssertEqual(doc, NzbSerializer.Load(plain));

        // Overwrite works and leaves no temp files behind.
        doc.Meta["title"] = "Changed";
        NzbSerializer.Save(doc, plain);
        Assert.Equal("Changed", NzbSerializer.Load(plain).Meta["title"]);
        Assert.Equal(new[] { "example.nzb" }, Directory.GetFiles(Path.GetDirectoryName(plain)!).Select(Path.GetFileName));

        string gz = Path.Combine(_tempDir, "example.nzb.gz");
        NzbSerializer.Save(doc, gz);
        var raw = File.ReadAllBytes(gz);
        Assert.Equal(0x1F, raw[0]);
        Assert.Equal(0x8B, raw[1]);
        AssertEqual(doc, NzbSerializer.Load(gz));

        Assert.Throws<FileNotFoundException>(() => NzbSerializer.Load(Path.Combine(_tempDir, "missing.nzb")));
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void Read_LargeDocument_IsFast()
    {
        var doc = new NzbDocument();
        for (int f = 0; f < 100; f++)
        {
            var file = new NzbFile { Subject = $"Big [{f + 1}/100] - \"big.part{f + 1:000}.rar\" yEnc (1/1000)", Date = 1_700_000_000, Poster = "p@x" };
            file.Groups.Add("alt.binaries.test");
            for (int s = 1000; s >= 1; s--) file.Segments.Add(new NzbSegment(s, 790_000, $"{f}-{s}-abcdefghijklmnop@news.example.com"));
            doc.Files.Add(file);
        }
        var ms = new MemoryStream();
        NzbSerializer.Write(doc, ms);
        ms.Position = 0;
        var sw = Stopwatch.StartNew();
        var back = NzbSerializer.Read(ms);
        sw.Stop();
        Assert.Equal(100, back.Files.Count);
        Assert.All(back.Files, f => Assert.Equal(Enumerable.Range(1, 1000), f.Segments.Select(s => s.Number)));
        Assert.True(sw.Elapsed < TestTiming.Limit(10_000), $"took {sw.Elapsed}");
    }

    internal sealed class NonSeekableStream(byte[] data, int maxChunk = 7) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, maxChunk));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
