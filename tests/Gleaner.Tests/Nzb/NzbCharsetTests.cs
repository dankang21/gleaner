using System.IO.Compression;
using System.Text;
using System.Text.Unicode;
using Gleaner.Core.Nzb;

namespace Gleaner.Tests.Nzb;

/// <summary>NZB charsets follow the header rules (docs/DESIGN.md "Charsets").</summary>
public sealed class NzbCharsetTests
{
    private static readonly Encoding Cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;

    /// <summary>"똠" exists only in CP949 (UHC), not in KS X 1001 (strict EUC-KR, code page 51949).</summary>
    private const string Korean = "똠방각하 한글";

    private static string Doc(string declaration, string title) =>
        declaration + $"<nzb><head><meta type=\"title\">{title}</meta></head>"
        + $"<file poster=\"p@x\" date=\"1\" subject=\"{title}.rar\"><groups><group>alt.binaries.test</group></groups>"
        + "<segments><segment bytes=\"10\" number=\"1\">a@b</segment></segments></file></nzb>";

    private static string Declared(string label) => $"<?xml version=\"1.0\" encoding=\"{label}\"?>";

    private static NzbDocument Read(byte[] bytes, Encoding? fallback = null) =>
        NzbSerializer.Read(new MemoryStream(bytes), NzbReaderLimits.Default, fallback);

    private static string Escape(string text) =>
        string.Concat(text.Where(c => c > 0x7E).Select(c => $"U+{(int)c:X4} "));

    [Theory]
    [InlineData("euc-kr")]
    [InlineData("EUC-KR")]
    [InlineData("ks_c_5601-1987")]
    [InlineData("cp949")]
    [InlineData("uhc")]
    [InlineData("windows-949")]
    public void Korean_labels_read_as_cp949(string label)
    {
        var doc = Read(Cp949.GetBytes(Doc(Declared(label), Korean)));
        Assert.Equal(Korean + ".rar", Assert.Single(doc.Files).Subject);
        Assert.Equal(Korean, doc.Meta["title"]);
    }

    [Fact]
    public void Undeclared_ansi_text_is_read_with_the_fallback_charset()
    {
        // Saved by an ANSI editor without a declaration: like a header, strict UTF-8 first, then the fallback.
        Assert.Equal(Korean + ".rar", Assert.Single(Read(Cp949.GetBytes(Doc("", Korean)), Cp949).Files).Subject);
        Assert.Equal(Korean + ".rar",
            Assert.Single(Read(Cp949.GetBytes(Doc("<?xml version=\"1.0\"?>", Korean)), Cp949).Files).Subject);
        // Declared UTF-8 although it is not: same rule instead of rejecting the whole file.
        Assert.Equal(Korean + ".rar", Assert.Single(Read(Cp949.GetBytes(Doc(Declared("UTF-8"), Korean)), Cp949).Files).Subject);
        // "us-ascii" on 8-bit text means nothing, like in headers.
        Assert.Equal(Korean + ".rar", Assert.Single(Read(Cp949.GetBytes(Doc(Declared("us-ascii"), Korean)), Cp949).Files).Subject);
    }

    [Fact]
    public void Valid_utf8_stays_utf8_whatever_the_fallback()
    {
        string text = Korean + " ü 😀";
        Assert.Equal(text + ".rar", Assert.Single(Read(Encoding.UTF8.GetBytes(Doc("", text)), Cp949).Files).Subject);
        Assert.Equal(text + ".rar", Assert.Single(Read(Encoding.UTF8.GetBytes(Doc(Declared("utf-8"), text)), Cp949).Files).Subject);

        byte[] withBom = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(Doc(Declared("UTF-8"), text))];
        Assert.Equal(text + ".rar", Assert.Single(Read(withBom, Cp949).Files).Subject);
    }

    /// <summary>
    /// NZB text follows the charset decision of article headers: raw 8-bit text is decoded as UTF-8 only when the whole
    /// text is valid UTF-8, else entirely with the fallback charset (HeaderDecoder.DecodeRaw, OverviewParser.DecodeText,
    /// HeaderDecoder.DecodeText for "us-ascii"). CP949 text whose first characters happen to be valid UTF-8 byte pairs
    /// (lead C2-DF, trail 80-BF: 캡, 처, 회, 카, 탑, 화, ...) does not keep those characters as Latin letters, as a decoder
    /// that switches to the fallback at the first invalid sequence would ("캡처 화면" → "ĸó ȭ면", "[1회]" → "[1ȸ]").
    /// </summary>
    [Theory]
    [InlineData("캡처 화면")]
    [InlineData("[1회] 드라마")]
    [InlineData("카메라 자막")]
    public void Undeclared_cp949_nzb_text_is_decoded_like_the_same_bytes_in_a_header(string text)
    {
        byte[] raw = Cp949.GetBytes(text);
        // The header rule for these bytes: not valid UTF-8 as a whole, so the fallback charset decodes all of them.
        Assert.False(Utf8.IsValid(raw));
        Assert.Equal(text, Cp949.GetString(raw));

        string subject = text + " - \"a.rar\" yEnc (1/1)";
        string xml = "<?xml version=\"1.0\"?>\n<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">\n"
                     + $"<file poster=\"poster@example.invalid\" date=\"1700000000\" subject=\"{subject.Replace("\"", "&quot;")}\">"
                     + "<groups><group>alt.binaries.test</group></groups>"
                     + "<segments><segment bytes=\"100\" number=\"1\">part1@example.invalid</segment></segments></file>\n</nzb>\n";

        var doc = NzbSerializer.Read(new MemoryStream(Cp949.GetBytes(xml)), NzbReaderLimits.Default, Cp949);

        string read = Assert.Single(doc.Files).Subject;
        Assert.True(read == subject,
            $"the NZB subject reads \"{read}\" ({Escape(read)}), the same bytes in a header read \"{subject}\"");
    }

    /// <summary>
    /// Same rule, other face: an undeclared NZB whose generator copied raw header bytes mixes posters' encodings, a CP949
    /// subject and then a UTF-8 one. Headers decide per text, so both read right; the NZB reader decides per text too
    /// instead of switching to the fallback for the rest of the document at the first CP949 byte.
    /// </summary>
    [Fact]
    public void A_utf8_subject_after_a_cp949_subject_in_an_undeclared_nzb_stays_utf8()
    {
        const string ansiSubject = "똠방각하 [1/2] - \"a.part1.rar\" yEnc (1/1)";
        const string utf8Subject = "한글 자막 [2/2] - \"a.part2.rar\" yEnc (1/1)";
        Assert.False(Utf8.IsValid(Cp949.GetBytes(ansiSubject)));

        static string FileXml(string subject, int n) =>
            $"<file poster=\"poster@example.invalid\" date=\"1700000000\" subject=\"{subject.Replace("\"", "&quot;")}\">"
            + "<groups><group>alt.binaries.test</group></groups>"
            + $"<segments><segment bytes=\"100\" number=\"1\">part{n}@example.invalid</segment></segments></file>\n";

        using var bytes = new MemoryStream();
        bytes.Write(Encoding.ASCII.GetBytes("<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">\n"));
        bytes.Write(Cp949.GetBytes(FileXml(ansiSubject, 1)));
        bytes.Write(Encoding.UTF8.GetBytes(FileXml(utf8Subject, 2)));
        bytes.Write(Encoding.ASCII.GetBytes("</nzb>\n"));
        bytes.Position = 0;

        var doc = NzbSerializer.Read(bytes, NzbReaderLimits.Default, Cp949);

        Assert.Equal(2, doc.Files.Count);
        Assert.Equal(ansiSubject, doc.Files[0].Subject);
        string read = doc.Files[1].Subject;
        Assert.True(read == utf8Subject,
            $"the UTF-8 subject of the second file reads \"{read}\" ({Escape(read)}), as a header it reads \"{utf8Subject}\"");
    }

    [Fact]
    public void Default_fallback_is_the_header_setting_and_does_not_reject_ansi_files()
    {
        var doc = NzbSerializer.Read(new MemoryStream(Cp949.GetBytes(Doc("", "한글"))));
        Assert.EndsWith(".rar", Assert.Single(doc.Files).Subject);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4096)]
    public void Chunk_boundaries_and_gzip_do_not_change_the_result(int chunk)
    {
        // Long enough that the text continues well past the declaration window that is read ahead.
        string title = string.Concat(Enumerable.Repeat(Korean + " ", 400));
        foreach (string declaration in new[] { "", Declared("euc-kr") })
        {
            byte[] plain = Cp949.GetBytes(Doc(declaration, title));
            var gz = new MemoryStream();
            using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true)) z.Write(plain);
            foreach (byte[] input in new[] { plain, gz.ToArray() })
            {
                var doc = NzbSerializer.Read(new NzbSerializerTests.NonSeekableStream(input, chunk), NzbReaderLimits.Default, Cp949);
                Assert.Equal(title + ".rar", Assert.Single(doc.Files).Subject);
            }
        }
    }

    [Fact]
    public void Unknown_and_contradictory_labels_are_still_rejected()
    {
        Assert.Throws<InvalidDataException>(() => Read(Encoding.ASCII.GetBytes(Doc(Declared("no-such-charset"), "x"))));
        Assert.Throws<InvalidDataException>(() => Read(Encoding.ASCII.GetBytes(Doc(Declared("UTF-16"), "x"))));
    }

    [Fact]
    public void Declared_legacy_code_pages_still_work()
    {
        byte[] latin1 = Encoding.Latin1.GetBytes(Doc(Declared("iso-8859-1"), "Café"));
        Assert.Equal("Café.rar", Assert.Single(Read(latin1, Cp949).Files).Subject);
        byte[] cp1252 = Encoding.Latin1.GetBytes(Doc(Declared("windows-1252"), "\u0093q\u0094"));
        Assert.Equal("“q”.rar", Assert.Single(Read(cp1252, Cp949).Files).Subject);
    }

    [Theory]
    [InlineData("<?xml version=\"1.0\" encoding=\"euc-kr\"?><nzb/>", true, "euc-kr")]
    [InlineData("<?xml version='1.0' encoding='ks_c_5601-1987' standalone='yes'?>", true, "ks_c_5601-1987")]
    [InlineData("<?xml version=\"1.0\"\r\n  encoding = \"UTF-8\" ?>", true, "UTF-8")]
    [InlineData("<?xml version=\"1.0\"?><nzb encoding=\"x\"/>", true, null)]
    [InlineData("<?xml version=\"1.0\" standalone=\"no\"?>", true, null)]
    [InlineData("<nzb/>", true, null)]
    [InlineData("<?xml-stylesheet href=\"a.xsl\"?><nzb/>", true, null)]
    [InlineData("", true, null)]
    [InlineData("<?xml version=\"1.0\" encoding=\"bad label\"?>", false, null)]
    [InlineData("<?xml version=\"1.0\" encoding=\"\"?>", false, null)]
    [InlineData("<?xml version=\"1.0\" encoding=\"utf-8", false, null)]
    public void Declaration_label_is_read_from_the_first_bytes(string head, bool readable, string? label)
    {
        Assert.Equal(readable, NzbCharset.TryGetDeclaredLabel(Encoding.ASCII.GetBytes(head), out string? found));
        Assert.Equal(label, found);
    }
}
