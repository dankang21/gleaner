using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Unicode;
using Gleaner.Core.Nzb;

namespace Gleaner.Tests.Nzb;

/// <summary>
/// Documents without a reliable charset (no declaration, "UTF-8", "us-ascii", a UTF-8 byte order mark) are decoded per
/// value like header fields (HeaderDecoder.DecodeRaw): UTF-8 when the value's bytes are valid UTF-8, else the fallback.
/// Character references keep their characters whatever bytes are next to them (one to an ASCII character is that byte,
/// as in a header).
/// </summary>
public sealed class NzbRawTextTests
{
    private static readonly Encoding Cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;

    private const string Ns = " xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"";

    /// <summary>The header rule: the whole text as UTF-8 when it is valid UTF-8, else with the fallback.</summary>
    private static string HeaderRule(byte[] raw, Encoding fallback) =>
        Utf8.IsValid(raw) ? Encoding.UTF8.GetString(raw) : fallback.GetString(raw);

    private static string XmlEscape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static byte[] Concat(params object[] parts) =>
        parts.SelectMany(p => p switch
        {
            byte[] b => b,
            string s => Encoding.ASCII.GetBytes(s),
            _ => throw new ArgumentException("bytes or ASCII text"),
        }).ToArray();

    private static NzbDocument Read(byte[] bytes, Encoding fallback, int chunk = 0, bool gzip = false)
    {
        byte[] input = bytes;
        if (gzip)
        {
            using var ms = new MemoryStream();
            using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(bytes);
            input = ms.ToArray();
        }
        Stream stream = chunk > 0 ? new NzbSerializerTests.NonSeekableStream(input, chunk) : new MemoryStream(input);
        return NzbSerializer.Read(stream, NzbReaderLimits.Default, fallback);
    }

    // ---- Documents ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("<?xml version=\"1.0\"?>\n")]
    [InlineData("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n")]
    [InlineData("<?xml version=\"1.0\" encoding=\"us-ascii\"?>\n")]
    [InlineData("BOM")]
    public void Each_value_is_decoded_on_its_own_like_a_header_field(string declaration)
    {
        // CP949 values whose first characters are valid UTF-8 byte pairs (캡 C4 B8, 회 C8 B8, 카 C4 AB), next to UTF-8
        // values in the same document, before and after them.
        byte[] title = Cp949.GetBytes("[1회] 드라마");
        byte[] tag = Encoding.UTF8.GetBytes("태그 ü");
        byte[] poster1 = Cp949.GetBytes(XmlEscape("홍길동 <hong@example.invalid>"));
        byte[] subject1 = Encoding.UTF8.GetBytes(XmlEscape("한글 자막 [1/3] - \"a.part1.rar\" yEnc (1/1)"));
        byte[] poster2 = Encoding.UTF8.GetBytes(XmlEscape("Jürgen <j@example.invalid>"));
        byte[] subject2 = Cp949.GetBytes(XmlEscape("캡처 화면 [2/3] - \"a.part2.rar\" yEnc (1/1)"));
        byte[] subject3 = Encoding.UTF8.GetBytes(XmlEscape("Ünïcödé 😀 [3/3] - \"a.part3.rar\" yEnc (1/1)"));
        byte[] group = Cp949.GetBytes("alt.binaries.카메라");
        byte[] id = Encoding.Latin1.GetBytes("café@example.invalid");

        byte[] doc = Concat(
            declaration == "BOM" ? new byte[] { 0xEF, 0xBB, 0xBF } : Encoding.ASCII.GetBytes(declaration),
            $"<nzb{Ns}><head><meta type=\"title\">", title, "</meta><meta type=\"tag\">", tag, "</meta></head>\n",
            "<file poster=\"", poster1, "\" date=\"1\" subject=\"", subject1, "\"><groups><group>", group,
            "</group></groups><segments><segment number=\"1\">", id, "</segment></segments></file>\n",
            "<file poster=\"", poster2, "\" date=\"2\" subject=\"", subject2,
            "\"><segments><segment number=\"1\">b@x</segment></segments></file>\n",
            "<file poster=\"p\" date=\"3\" subject=\"", subject3,
            "\"><segments><segment number=\"1\">c@x</segment></segments></file>\n</nzb>\n");

        foreach (var (chunk, gzip) in new[] { (0, false), (1, false), (2, false), (3, true), (4096, true) })
        {
            var read = Read(doc, Cp949, chunk, gzip);
            Assert.Equal("[1회] 드라마", read.Meta["title"]);
            Assert.Equal("태그 ü", read.Meta["tag"]);
            Assert.Equal(3, read.Files.Count);
            Assert.Equal("홍길동 <hong@example.invalid>", read.Files[0].Poster);
            Assert.Equal("한글 자막 [1/3] - \"a.part1.rar\" yEnc (1/1)", read.Files[0].Subject);
            Assert.Equal(new[] { "alt.binaries.카메라" }, read.Files[0].Groups);
            Assert.Equal("Jürgen <j@example.invalid>", read.Files[1].Poster);
            Assert.Equal("캡처 화면 [2/3] - \"a.part2.rar\" yEnc (1/1)", read.Files[1].Subject);
            Assert.Equal("Ünïcödé 😀 [3/3] - \"a.part3.rar\" yEnc (1/1)", read.Files[2].Subject);
        }
        // A message-id that is not UTF-8 is decoded with the fallback too, as OverviewParser does.
        Assert.Equal("café@example.invalid", Read(doc, Encoding.Latin1).Files[0].Segments[0].MessageId);
    }

    [Fact]
    public void Random_documents_follow_the_header_rule_for_every_value()
    {
        // Text with CP949 syllables whose byte pairs are valid UTF-8 (캡처화회카탑), others that are not, Latin letters,
        // markup characters that need escaping, and characters only UTF-8 can carry (also U+10FE26 and U+10FE80-U+10FEFF,
        // which the markers look like).
        string[] alphabet =
        [
            "a", "Z", "0", " ", "-", ".", "[", "]", "(", ")", "'", "&", "<", ">", "\"",
            "캡", "처", "화", "회", "카", "탑", "한", "글", "자", "막", "똠", "방", "é", "ß", "😀", "中",
            "\U0010FE26", "\U0010FE80", "\U0010FEFF",
        ];
        var random = new Random(4211);
        var parts = new List<object> { $"<nzb{Ns}>" };
        var expected = new List<(string Subject, string Poster)>();
        for (int f = 0; f < 300; f++)
        {
            string subject = RandomText(random, alphabet), poster = RandomText(random, alphabet);
            byte[] subjectBytes = EncodeRandomly(random, subject), posterBytes = EncodeRandomly(random, poster);
            parts.AddRange(["<file poster=\"", Escaped(posterBytes), "\" subject=\"", Escaped(subjectBytes),
                $"\"><segments><segment number=\"1\">s{f}@x</segment></segments></file>\n"]);
            expected.Add((HeaderRule(subjectBytes, Cp949), HeaderRule(posterBytes, Cp949)));
        }
        parts.Add("</nzb>");
        byte[] doc = Concat([.. parts]);

        foreach (int chunk in new[] { 0, 1, 5, 4096 })
        {
            var read = Read(doc, Cp949, chunk, gzip: chunk == 5);
            Assert.Equal(expected.Count, read.Files.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Subject, read.Files[i].Subject);
                Assert.Equal(expected[i].Poster, read.Files[i].Poster);
            }
        }

        static string RandomText(Random random, string[] alphabet)
        {
            var sb = new StringBuilder();
            int length = random.Next(1, 24);
            for (int i = 0; i < length; i++) sb.Append(alphabet[random.Next(alphabet.Length)]);
            return sb.ToString();
        }

        // UTF-8, or CP949 when the text has a CP949 form (no emoji, no 中 or ß, no private-use character).
        static byte[] EncodeRandomly(Random random, string text)
        {
            bool cp949 = random.Next(2) == 0 && !text.Contains("😀") && !text.Contains('中') && !text.Contains('ß')
                && !text.Contains("\U0010FE26") && !text.Contains("\U0010FE80") && !text.Contains("\U0010FEFF");
            return cp949 ? Cp949.GetBytes(text) : Encoding.UTF8.GetBytes(text);
        }
    }

    /// <summary>
    /// Escapes markup bytes; they are ASCII, so the escaping is the same in UTF-8 and CP949 (whose trail bytes are never
    /// '&amp;', '&lt;', '&gt;' or '"').
    /// </summary>
    private static byte[] Escaped(byte[] raw)
    {
        var output = new List<byte>(raw.Length + 16);
        foreach (byte b in raw)
        {
            string? entity = b switch { (byte)'&' => "&amp;", (byte)'<' => "&lt;", (byte)'>' => "&gt;", (byte)'"' => "&quot;", _ => null };
            if (entity is null) output.Add(b);
            else output.AddRange(Encoding.ASCII.GetBytes(entity));
        }
        return [.. output];
    }

    [Fact]
    public void Text_and_cdata_of_one_element_are_decided_together()
    {
        // "캡처" alone is valid UTF-8 ("ĸó"); with "화면" after it, the value as a whole is not, so all of it is CP949.
        byte[] doc = Concat($"<nzb{Ns}><head><meta type=\"title\">", Cp949.GetBytes("캡처"), "<![CDATA[",
            Cp949.GetBytes("화면"), "]]></meta></head></nzb>");
        Assert.Equal("캡처화면", Read(doc, Cp949).Meta["title"]);
    }

    [Fact]
    public void Entities_and_character_references_keep_their_meaning()
    {
        byte[] ddom = Cp949.GetBytes("똠");
        Assert.True(ddom is [>= 0x81, < 0x80], "똠 is a CP949 character with an ASCII trail byte");
        byte[] doc = Concat(
            $"<nzb{Ns}>",
            "<file subject=\"", Cp949.GetBytes("캡처 &amp; 화면 &lt;1&gt; &quot;x&quot; &#38;"),
            "\"><segments><segment number=\"1\">a@x</segment></segments></file>",
            "<file subject=\"", Encoding.UTF8.GetBytes("한글 &#233; &#xAC00; &#x1F600;"),
            "\"><segments><segment number=\"1\">b@x</segment></segments></file>",
            // Only ASCII bytes: the referenced characters are not decoded again with the fallback.
            "<file subject=\"caf&#233; &#xC9; &#x2603;\"><segments><segment number=\"1\">c@x</segment></segments></file>",
            // A reference is ASCII text in the file: a CP949 lead byte right before it is not joined with the character.
            "<file subject=\"", Cp949.GetBytes("한"), new byte[] { 0xC7 }, "&#xAC00;", Cp949.GetBytes("글"),
            "\"><segments><segment number=\"1\">d@x</segment></segments></file>",
            // A reference to an ASCII character is that byte, also as the trail byte of a double-byte character (똠 = 8C 63,
            // with 63 'c' written as a reference): the same bytes in a header give the same character.
            "<file subject=\"", ddom[..1], $"&#{ddom[1]};", Cp949.GetBytes("방"),
            "\"><segments><segment number=\"1\">e@x</segment></segments></file>",
            "</nzb>");
        var read = Read(doc, Cp949);
        Assert.Equal("캡처 & 화면 <1> \"x\" &", read.Files[0].Subject);
        Assert.Equal("한글 é 가 😀", read.Files[1].Subject);
        Assert.Equal("café É ☃", read.Files[2].Subject);
        Assert.Equal("한" + Cp949.GetString([0xC7]) + "가글", read.Files[3].Subject);
        Assert.Equal("똠방", read.Files[4].Subject);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<?xml version=\"1.0\"?>\n")]
    [InlineData("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n")]
    [InlineData("<?xml version=\"1.0\" encoding=\"us-ascii\"?>\n")]
    [InlineData("BOM")]
    public void Character_references_keep_their_characters_next_to_bytes_that_are_not_utf8(string declaration)
    {
        // A generator that copies raw (CP949) header bytes and writes some characters as references, in every kind of
        // value. The references also stand for characters that look like the reader's markers (U+10FE80, U+10FE26). In a
        // CDATA section a reference is plain text; there "캡처 " (valid UTF-8 on its own) and " 화면 " are decided together.
        byte[] doc = Concat(
            declaration == "BOM" ? new byte[] { 0xEF, 0xBB, 0xBF } : Encoding.ASCII.GetBytes(declaration),
            $"<nzb{Ns}><head><meta type=\"title\">", Cp949.GetBytes("캡처 &#xE9;"), "<![CDATA[",
            Cp949.GetBytes(" 화면 &#233;"), "]]></meta></head>",
            "<file poster=\"", Cp949.GetBytes("홍길동 &#x1F600;&#x10FE80;&#x10FE26;"), "\" date=\"1\" subject=\"",
            Cp949.GetBytes("[1회] 드라마 &#233; &#x2603; &#xAC00; &#65;"), "\"><groups><group>",
            Cp949.GetBytes("alt.binaries.카메라&#46;&#xE9;"), "</group></groups><segments><segment number=\"1\">",
            Cp949.GetBytes("한글&#x2603;@example.invalid"), "</segment></segments></file></nzb>");

        foreach (var (chunk, gzip) in new[] { (0, false), (1, false), (2, false), (3, true) })
        {
            var read = Read(doc, Cp949, chunk, gzip);
            Assert.Equal("캡처 é 화면 &#233;", read.Meta["title"]);
            var file = Assert.Single(read.Files);
            Assert.Equal("홍길동 😀\U0010FE80\U0010FE26", file.Poster);
            Assert.Equal("[1회] 드라마 é ☃ 가 A", file.Subject);
            Assert.Equal(new[] { "alt.binaries.카메라.é" }, file.Groups);
            Assert.Equal("한글☃@example.invalid", Assert.Single(file.Segments).MessageId);
        }
    }

    private static byte[] Head(string kind) => kind switch
    {
        "none" => [],
        "no-encoding" => Encoding.ASCII.GetBytes("<?xml version=\"1.0\"?>"),
        "utf-8" => Encoding.ASCII.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>"),
        "us-ascii" => Encoding.ASCII.GetBytes("<?xml version=\"1.0\" encoding=\"us-ascii\"?>"),
        "utf-8-bom" => [0xEF, 0xBB, 0xBF],
        "euc-kr" => Encoding.ASCII.GetBytes("<?xml version=\"1.0\" encoding=\"euc-kr\"?>"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// A character reference stands for its character, whatever bytes are next to it. An NZB whose generator copies the
    /// raw (CP949) header bytes and writes some characters as references reads "한글 &amp;#233; &amp;#x2603;" as
    /// "한글 é ☃" in the subject, the poster and the job name (meta title), just like the declared path. Decoding the
    /// UTF-8 bytes of the referenced characters with the fallback together with the CP949 bytes would turn é (C3 A9)
    /// into "챕" and ☃ (E2 98 83) into "??".
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("no-encoding")]
    [InlineData("utf-8")]
    [InlineData("us-ascii")]
    [InlineData("utf-8-bom")]
    public void Character_references_next_to_cp949_bytes_keep_their_characters(string head)
    {
        byte[] body = Concat(
            $"<nzb{Ns}><head><meta type=\"title\">", Cp949.GetBytes("드라마 &#233;"), "</meta></head>",
            "<file poster=\"", Cp949.GetBytes("홍길동 &#x2603;"), "\" date=\"1700000000\" subject=\"",
            Cp949.GetBytes("한글 &#233; &#x2603; [1/1]"),
            "\"><groups><group>alt.binaries.test</group></groups>",
            "<segments><segment bytes=\"10\" number=\"1\">a@x</segment></segments></file></nzb>");

        // The same bytes with their charset declared: the references keep their characters.
        var declared = Read(Concat(Head("euc-kr"), body), Cp949);
        Assert.Equal("한글 é ☃ [1/1]", declared.Files[0].Subject);

        var read = Read(Concat(Head(head), body), Cp949);
        Assert.Equal("한글 é ☃ [1/1]", read.Files[0].Subject);
        Assert.Equal("홍길동 ☃", read.Files[0].Poster);
        Assert.Equal("드라마 é", read.Meta["title"]);
    }

    [Fact]
    public void References_to_ascii_characters_are_valid_where_xml_reader_checks_the_value_itself()
    {
        // XmlReader checks xml:space and a declaration of the prefix xml itself. Written with references to ASCII
        // characters they are valid, also in a document whose values are decoded one by one.
        byte[] doc = Concat($"<nzb{Ns} xml:space=\"&#112;reserve\" xmlns:xml=\"http&#x3A;//www.w3.org/XML/1998/namespace\">",
            "<file subject=\"", Cp949.GetBytes("드라마 &#233; &#x41;&#0000038;"),
            "\"><segments><segment number=\"1\">a@x</segment></segments></file></nzb>");
        foreach (int chunk in new[] { 0, 1, 2, 3 })
        {
            Assert.Equal("드라마 é A&", Assert.Single(Read(doc, Cp949, chunk).Files).Subject);
        }
    }

    [Fact]
    public void Random_documents_with_character_references_keep_them_and_follow_the_header_rule_around_them()
    {
        // Values of text (UTF-8, or CP949 when every character has a CP949 form) and character references, decimal or
        // hexadecimal, to ASCII (bytes of the value), BMP and supplementary characters, also to characters that look like
        // the reader's markers.
        string[] alphabet = ["a", "Z", "0", " ", "-", "[", "]", "&", "<", "\"", "캡", "처", "화", "회", "한", "글", "똠", "é", "😀", "中"];
        int[] referenced = ['A', '&', '<', '#', ';', ' ', 0xE9, 0x2603, 0xAC00, 0xD7A3, 0x1F600, 0x10FE26, 0x10FE7F, 0x10FE80, 0x10FEFF];
        var random = new Random(1026);
        var parts = new List<object> { $"<nzb{Ns}>" };
        var expected = new List<string>();
        for (int f = 0; f < 300; f++)
        {
            bool cp949 = random.Next(2) == 0;
            var document = new List<byte>();
            var value = new StringBuilder();
            var piece = new List<byte>();
            var pieces = new List<(byte[] Bytes, string? Reference)>();
            int tokens = random.Next(1, 16);
            for (int t = 0; t < tokens; t++)
            {
                if (random.Next(3) == 0)
                {
                    int scalar = referenced[random.Next(referenced.Length)];
                    document.AddRange(Encoding.ASCII.GetBytes(random.Next(2) == 0 ? $"&#{scalar};" : $"&#x{scalar:X};"));
                    if (scalar < 0x80)
                    {
                        piece.Add((byte)scalar);
                    }
                    else
                    {
                        pieces.Add((piece.ToArray(), char.ConvertFromUtf32(scalar)));
                        piece.Clear();
                    }
                    continue;
                }
                string text = alphabet[random.Next(alphabet.Length)];
                byte[] bytes = cp949 && Cp949.GetString(Cp949.GetBytes(text)) == text ? Cp949.GetBytes(text) : Encoding.UTF8.GetBytes(text);
                piece.AddRange(bytes);
                document.AddRange(Escaped(bytes));
            }
            pieces.Add((piece.ToArray(), null));

            bool utf8 = pieces.All(p => Utf8.IsValid(p.Bytes));
            foreach (var (bytes, reference) in pieces)
            {
                value.Append(utf8 ? Encoding.UTF8.GetString(bytes) : Cp949.GetString(bytes)).Append(reference);
            }
            parts.AddRange(["<file subject=\"", document.ToArray(), $"\"><segments><segment number=\"1\">s{f}@x</segment></segments></file>\n"]);
            expected.Add(value.ToString());
        }
        parts.Add("</nzb>");
        byte[] doc = Concat([.. parts]);

        foreach (int chunk in new[] { 0, 1, 5, 4096 })
        {
            var read = Read(doc, Cp949, chunk, gzip: chunk == 5);
            Assert.Equal(expected, read.Files.Select(file => file.Subject));
        }
    }

    [Fact]
    public void Numbers_written_as_character_references_are_read()
    {
        // Also a reference padded with more zeros than the reader looks at: it gets the reference marker, which the
        // number does not keep.
        byte[] doc = Concat($"<nzb{Ns}><file subject=\"s\" date=\"&#49;&#x37;00000000\"><segments>",
            "<segment number=\"&#x00000000032;\" bytes=\"&#x31;0\">b@x</segment><segment number=\"1\" bytes=\"5\">a@x</segment>",
            "</segments></file></nzb>");
        var file = Assert.Single(Read(doc, Cp949).Files);
        Assert.Equal(1_700_000_000, file.Date);
        Assert.Equal(new[] { new NzbSegment(1, 5, "a@x"), new NzbSegment(2, 10, "b@x") }, file.Segments);
    }

    [Fact]
    public void Valid_utf8_documents_read_exactly_as_utf8()
    {
        // Private-use characters (also the ones the markers look like, U+10FE80-U+10FEFF, and their neighbours),
        // supplementary characters, non-ASCII element and attribute names of unknown elements, comments and processing
        // instructions.
        string subject = "\uE000\uF780\uF8FF \U0010FC00 \U00100000 \U0010FE25\U0010FE26\U0010FE27 \U0010FE7F\U0010FE80\U0010FEE9 \U0010FEFF\U0010FF00 😀 한글 é";
        string poster = "\U0010FEB0\U0010FEB0 <p@example.invalid>";
        string title = "\U0010FE80";
        string group = "alt.binaries.\U0010FEC8";
        string id = "\U0010FEFFa@x";
        string xml = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><!-- 주석 \U0010FE80 --><?생성기 한글?>"
                     + $"<nzb{Ns}><head><meta type=\"title\">{title}</meta><meta type=\"refs\">&#x10FE80;&#x10FE26;&#xE9;</meta></head>"
                     + "<파일정보 이름=\"값\"><하위/></파일정보>"
                     + $"<file poster=\"{XmlEscape(poster)}\" subject=\"{subject}\"><groups><group>{group}</group></groups>"
                     + $"<segments><segment number=\"1\">{id}</segment></segments></file></nzb>";
        foreach (int chunk in new[] { 0, 1, 2, 3, 4096 })
        {
            var read = Read(Encoding.UTF8.GetBytes(xml), Cp949, chunk);
            var file = Assert.Single(read.Files);
            Assert.Equal(subject, file.Subject);
            Assert.Equal(poster, file.Poster);
            Assert.Equal(title, read.Meta["title"]);
            Assert.Equal("\U0010FE80\U0010FE26é", read.Meta["refs"]);
            Assert.Equal(new[] { group }, file.Groups);
            Assert.Equal(id, Assert.Single(file.Segments).MessageId);
        }
    }

    [Fact]
    public void A_character_that_looks_like_a_marker_next_to_bytes_that_are_not_utf8_follows_the_header_rule()
    {
        // U+10FE80-U+10FEFF in the same value as CP949 bytes: the value is not valid UTF-8, so all of it is decoded with
        // the fallback, as a header field with these bytes would be; in the next value the character is UTF-8 again.
        byte[] mixed = [.. Encoding.UTF8.GetBytes("\U0010FE80 "), .. Cp949.GetBytes("캡처 화면"), .. Encoding.UTF8.GetBytes("\U0010FEFF\U0010FE26")];
        byte[] doc = Concat($"<nzb{Ns}><file subject=\"", mixed, "\"><segments><segment number=\"1\">a@x</segment></segments></file>",
            "<file subject=\"", Encoding.UTF8.GetBytes("\U0010FE80 캡처"),
            "\"><segments><segment number=\"1\">b@x</segment></segments></file></nzb>");
        foreach (int chunk in new[] { 0, 1, 3 })
        {
            var read = Read(doc, Cp949, chunk);
            Assert.Equal(HeaderRule(mixed, Cp949), read.Files[0].Subject);
            Assert.Equal("\U0010FE80 캡처", read.Files[1].Subject);
        }
    }

    [Fact]
    public void Bytes_that_are_not_utf8_in_comments_instructions_and_the_dtd_are_harmless()
    {
        byte[] korean = Cp949.GetBytes("똠방각하");
        byte[] doc = Concat("<?xml version=\"1.0\"?><!DOCTYPE nzb [<!-- ", korean, " --><!ENTITY e \"", korean, "\">]>",
            "<!-- ", korean, " --><?generator ", korean, "?>",
            $"<nzb{Ns}><file subject=\"", korean, "\"><segments><segment number=\"1\">a@x</segment></segments></file></nzb>");
        Assert.Equal("똠방각하", Assert.Single(Read(doc, Cp949).Files).Subject);
    }

    [Fact]
    public void Values_ending_in_an_incomplete_character_follow_the_header_rule()
    {
        // A CP949 lead byte or a truncated UTF-8 sequence right before the closing quote or tag.
        byte[] lead = [.. Cp949.GetBytes("한글"), 0xB0];
        byte[] truncated = [.. Encoding.UTF8.GetBytes("한글"), 0xED, 0x95];
        byte[] doc = Concat($"<nzb{Ns}><head><meta type=\"a\">", lead, "</meta><meta type=\"b\">", truncated, "</meta></head>",
            "<file subject=\"", truncated, "\"><segments><segment number=\"1\">a@x</segment></segments></file></nzb>");
        foreach (int chunk in new[] { 0, 1, 2 })
        {
            var read = Read(doc, Cp949, chunk);
            Assert.Equal(HeaderRule(lead, Cp949).Trim(), read.Meta["a"]);
            Assert.Equal(HeaderRule(truncated, Cp949).Trim(), read.Meta["b"]);
            Assert.Equal(HeaderRule(truncated, Cp949), Assert.Single(read.Files).Subject);
        }
    }

    [Fact]
    public void A_name_that_is_not_utf8_is_reported_as_invalid_data()
    {
        // Documented limit: XML names have to be valid UTF-8 (NZB names are ASCII).
        byte[] doc = Concat($"<nzb{Ns}><", Cp949.GetBytes("똠"), "/></nzb>");
        Assert.Throws<InvalidDataException>(() => Read(doc, Cp949));
    }

    [Fact]
    public void Declared_legacy_charsets_still_decode_the_whole_document()
    {
        // A declaration names one charset for everything, like a charset label on a header.
        byte[] doc = Concat("<?xml version=\"1.0\" encoding=\"euc-kr\"?>", $"<nzb{Ns}><file subject=\"",
            Cp949.GetBytes("캡처 화면"), "\"><segments><segment number=\"1\">a@x</segment></segments></file></nzb>");
        Assert.Equal("캡처 화면", Assert.Single(Read(doc, Encoding.Latin1).Files).Subject);
    }

    // ---- Reader and Decode --------------------------------------------------------------------------------------

    /// <summary>
    /// The reader's output: valid UTF-8 decoded; every other byte, and the bytes of the characters that look like markers
    /// (U+10FE26, U+10FE80-U+10FEFF), as U+10FE00 + byte; U+10FE26 before every "&amp;#" that does not start a reference
    /// to an ASCII character.
    /// </summary>
    private static string Reference(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder();
        while (!bytes.IsEmpty)
        {
            if (bytes is [(byte)'&', (byte)'#', ..] && !StartsWithAsciiReference(bytes)) sb.Append("\U0010FE26");
            if (Rune.DecodeFromUtf8(bytes, out var rune, out int consumed) == OperationStatus.Done
                && rune.Value is not (0x10FE26 or (>= 0x10FE80 and <= 0x10FEFF)))
            {
                sb.Append(rune.ToString());
                bytes = bytes[consumed..];
            }
            else
            {
                // The lead byte of a look-alike here; its continuation bytes are not valid on their own.
                sb.Append('\uDBFF').Append((char)(0xDE00 | bytes[0]));
                bytes = bytes[1..];
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Whether <paramref name="bytes"/> start with a reference to an ASCII character as the reader tells one: "&amp;#",
    /// decimal digits or 'x' and hexadecimal digits, ';', at most 12 bytes in all.
    /// </summary>
    private static bool StartsWithAsciiReference(ReadOnlySpan<byte> bytes)
    {
        int end = bytes[..Math.Min(bytes.Length, 12)].IndexOf((byte)';');
        if (end < 0 || bytes is not [(byte)'&', (byte)'#', ..]) return false;
        var digits = bytes[2..end];
        bool hex = digits is [(byte)'x', ..];
        if (hex) digits = digits[1..];
        return digits.Length > 0
            && long.TryParse(Encoding.ASCII.GetString(digits), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out long value)
            && value < 0x80;
    }

    private static string ReadAll(byte[] bytes, int chunk, int chars)
    {
        using var reader = new NzbRawText.Reader(new NzbSerializerTests.NonSeekableStream(bytes, chunk), bufferSize: 16);
        var sb = new StringBuilder();
        var buffer = new char[chars];
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0) sb.Append(buffer, 0, n);
        Assert.Equal(0, reader.Read(buffer, 0, buffer.Length));
        return sb.ToString();
    }

    /// <summary>
    /// Valid UTF-8 of every length (also the characters the markers look like), invalid bytes of every kind, and
    /// sequences cut by the end of the input.
    /// </summary>
    private static byte[] RandomBytes(Random random)
    {
        var bytes = new List<byte>();
        int pieces = random.Next(0, 40);
        for (int i = 0; i < pieces; i++)
        {
            switch (random.Next(9))
            {
                case 0:
                    bytes.Add((byte)random.Next(0x20, 0x7F));
                    break;
                case 1:
                    int scalar;
                    do scalar = random.Next(0x80, 0x110000);
                    while (scalar is >= 0xD800 and <= 0xDFFF);
                    bytes.AddRange(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(scalar)));
                    break;
                case 6:
                    // U+10FE70-U+10FF0F: the marker range U+10FE80-U+10FEFF and its neighbours.
                    bytes.AddRange(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(random.Next(0x10FE70, 0x10FF10))));
                    break;
                case 2:
                    bytes.Add((byte)random.Next(0x80, 0x100));
                    break;
                case 3:
                    byte[] cut = Encoding.UTF8.GetBytes(char.ConvertFromUtf32(random.Next(0x800, 0x10000) is int c and (< 0xD800 or > 0xDFFF) ? c : 0x4E00));
                    bytes.AddRange(cut.AsSpan(0, random.Next(1, cut.Length)).ToArray());
                    break;
                case 4:
                    bytes.AddRange(Cp949.GetBytes("캡처 화면 똠방각하"));
                    break;
                case 7:
                    // References (to ASCII characters, also padded with zeros, and others) and other ampersands, as the
                    // reader sees them (it does not resolve anything).
                    string[] ampersands =
                    [
                        "&#", "&#x2603;", "&", "&amp;", "#", "&#65;", "&#x3c;", "&#127;", "&#128;", "&#x7F", "&#0000038;",
                        "&#x0000007F;", "&#x00000007F;", "&#;", "&#X41;", "&#1a;",
                    ];
                    bytes.AddRange(Encoding.ASCII.GetBytes(ampersands[random.Next(ampersands.Length)]));
                    break;
                case 8:
                    // U+10FE20-U+10FE2F: the reference marker U+10FE26 and its neighbours.
                    bytes.AddRange(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(random.Next(0x10FE20, 0x10FE30))));
                    break;
                default:
                    bytes.AddRange(new byte[][] { [0xC0, 0x80], [0xED, 0xA0, 0x80], [0xF5, 0x80], [0xF4, 0x90, 0x80, 0x80], [0xEF, 0xBF] }[random.Next(5)]);
                    break;
            }
        }
        return [.. bytes];
    }

    [Fact]
    public void Reader_output_does_not_depend_on_read_sizes()
    {
        var random = new Random(949);
        for (int round = 0; round < 300; round++)
        {
            byte[] bytes = RandomBytes(random);
            string expected = Reference(bytes);
            foreach (int chunk in new[] { 1, 2, 3, 5, 4096 })
            {
                foreach (int chars in new[] { 1, 2, 3, 7, 4096 })
                {
                    Assert.Equal(expected, ReadAll(bytes, chunk, chars));
                }
            }
        }
    }

    [Fact]
    public void Decode_of_what_the_reader_read_is_the_header_rule_around_references()
    {
        // Without an XmlReader the '&' of every marked "&#" stays after its reference marker, where a referenced character
        // would be: it is kept as it is, and the bytes on either side of it are decided together (the header rule when
        // there is no marked "&#"). A reference to an ASCII character stays bytes of the value.
        var random = new Random(1252);
        for (int round = 0; round < 2000; round++)
        {
            byte[] bytes = RandomBytes(random);
            string marked = ReadAll(bytes, 4096, 4096);
            var pieces = new List<byte[]>();
            int start = 0;
            for (int i = 0; i + 1 < bytes.Length; i++)
            {
                if (bytes[i] != (byte)'&' || bytes[i + 1] != (byte)'#' || StartsWithAsciiReference(bytes.AsSpan(i))) continue;
                pieces.Add(bytes[start..i]);
                start = i + 1;
            }
            pieces.Add(bytes[start..]);
            foreach (var fallback in new[] { Cp949, Encoding.Latin1 })
            {
                bool utf8 = pieces.All(p => Utf8.IsValid(p));
                string expected = string.Join("&", pieces.Select(p => utf8 ? Encoding.UTF8.GetString(p) : fallback.GetString(p)));
                Assert.Equal(expected, NzbRawText.Decode(marked, fallback));
                if (pieces.Count == 1) Assert.Equal(HeaderRule(bytes, fallback), expected);
            }
        }
    }

    [Fact]
    public void Decode_leaves_text_without_markers_alone()
    {
        foreach (string text in new[] { "", "plain", "한글 😀", "\uDBFF", "x\uDBFF", "\U0010FC00", "\U0010FE25", "\U0010FE27", "\U0010FE7F", "\U0010FF00" })
        {
            Assert.Same(text, NzbRawText.Decode(text, Cp949));
        }
        // A marker right after a real supplementary character: that character goes back to its UTF-8 bytes.
        Assert.Equal(Encoding.Latin1.GetString([0x41, 0xF0, 0x9F, 0x98, 0x80, 0xE9]),
            NzbRawText.Decode("A😀\U0010FEE9", Encoding.Latin1));
        // Markers whose bytes are valid UTF-8 (how the reader gives the characters that look like markers) decode as
        // UTF-8, like a header.
        Assert.Equal("a\U0010FE80b", NzbRawText.Decode("a\U0010FEF4\U0010FE8F\U0010FEBA\U0010FE80b", Encoding.Latin1));
        Assert.Equal("a\U0010FE26b", NzbRawText.Decode("a\U0010FEF4\U0010FE8F\U0010FEB8\U0010FEA6b", Encoding.Latin1));
        // The character after a reference marker is a referenced one: it stays as it is, also when it looks like a
        // marker or is a lone surrogate, and the bytes on either side of it are decided together; the marker goes.
        Assert.Equal("xé", NzbRawText.Decode("x\U0010FE26é", Cp949));
        Assert.Equal("", NzbRawText.Decode("\U0010FE26", Cp949));
        Assert.Equal("\U0010FE80\U0010FE26", NzbRawText.Decode("\U0010FE26\U0010FE80\U0010FE26\U0010FE26", Cp949));
        Assert.Equal("한é글", NzbRawText.Decode("\U0010FEC7\U0010FED1\U0010FE26é\U0010FEB1\U0010FEDB", Cp949));
        Assert.Equal("\uDBFFé", NzbRawText.Decode("\U0010FE26\uDBFF\U0010FEE9", Encoding.Latin1));
        Assert.Equal("ĸó☃", NzbRawText.Decode("\U0010FEC4\U0010FEB8\U0010FEC3\U0010FEB3\U0010FE26☃", Cp949));
        Assert.Throws<ArgumentNullException>(() => NzbRawText.Decode(null!, Cp949));
    }

    [Fact]
    public void Large_values_with_bytes_that_are_not_utf8_are_decoded()
    {
        // Past the stack buffer of Decode (the pooled path), and as long as a real subject can get.
        string text = string.Concat(Enumerable.Repeat("캡처 화면 ", 20_000));
        byte[] doc = Concat($"<nzb{Ns}><file subject=\"", Cp949.GetBytes(text),
            "\"><segments><segment number=\"1\">a@x</segment></segments></file></nzb>");
        Assert.Equal(text, Assert.Single(Read(doc, Cp949, chunk: 4096).Files).Subject);
    }
}
