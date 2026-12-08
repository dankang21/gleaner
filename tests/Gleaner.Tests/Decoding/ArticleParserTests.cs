using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

public sealed class ArticleParserTests
{
    static ArticleParserTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static ParsedArticle Parse(byte[] raw) => ArticleParser.ParseStrict(raw);

    [Fact]
    public void PlainArticle_HeadersAndBody()
    {
        var raw = Utf8(
            "Path: news.example!not-for-mail\r\n" +
            "From: Some One <someone@example.com>\r\n" +
            "Newsgroups: alt.test,alt.binaries.test\r\n" +
            "Subject: =?UTF-8?B?" + Convert.ToBase64String(Utf8("한국어")) + "?=\r\n" +
            " =?UTF-8?Q?_and_more?=\r\n" +
            "Date: Mon, 01 Dec 2026 10:00:00 +0000\r\n" +
            "Message-ID: <abc.123@example.com>\r\n" +
            "X-Folded: first\r\n\tsecond\r\n" +
            "\r\n" +
            "Hello world.\r\n" +
            "Second line.\r\n");

        var article = Parse(raw);

        Assert.Equal("Some One <someone@example.com>", article.From);
        Assert.Equal("alt.test,alt.binaries.test", article.Newsgroups);
        Assert.Equal("한국어 and more", article.Subject);
        Assert.Equal("Mon, 01 Dec 2026 10:00:00 +0000", article.Date);
        Assert.Equal("abc.123@example.com", article.MessageId);
        Assert.Equal("first\tsecond", article.GetHeader("x-folded"));
        Assert.Equal("<abc.123@example.com>", article.GetHeader("Message-ID"));
        Assert.Equal(["Path", "From", "Newsgroups", "Subject", "Date", "Message-ID", "X-Folded"], article.Headers.Select(h => h.Key));
        Assert.Equal("Hello world.\r\nSecond line.", article.BodyText);
        Assert.Empty(article.Attachments);
    }

    [Fact]
    public void RawEightBitHeaders_Utf8AndFallback()
    {
        var raw = TestData.Concat(
            TestData.Bytes("Subject: "), Utf8("한국어 제목"), TestData.Bytes("\r\n"),
            TestData.Bytes("From: André <a@b.c>\r\n\r\nbody\r\n"));

        var article = Parse(raw);

        Assert.Equal("한국어 제목", article.Subject);
        Assert.Equal("André <a@b.c>", article.From);
    }

    [Fact]
    public void LfOnlyArticle()
    {
        var article = Parse(TestData.Bytes("Subject: lf\n\nline 1\nline 2\n"));
        Assert.Equal("lf", article.Subject);
        Assert.Equal("line 1\r\nline 2", article.BodyText);
    }

    [Fact]
    public void QuotedPrintableBody()
    {
        var raw = TestData.Bytes(
            "Subject: qp\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: text/plain; charset=\"iso-8859-1\"\r\n" +
            "Content-Transfer-Encoding: quoted-printable\r\n\r\n" +
            "Caf=E9 au lait, a long line that is soft=\r\n" +
            " broken here.\r\n" +
            "Invalid =ZZ stays, =3D is an equals sign, trailing =  \r\n" +
            "next line\r\n");

        var article = Parse(raw);

        Assert.Equal("Café au lait, a long line that is soft broken here.\r\nInvalid =ZZ stays, = is an equals sign, trailing next line", article.BodyText);
    }

    [Fact]
    public void Base64TextBody_WithCharset()
    {
        var korean = Encoding.GetEncoding(949);
        var raw = TestData.Concat(TestData.Bytes(
            "Subject: b64\r\nContent-Type: text/plain; charset=ks_c_5601-1987\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
            Convert.ToBase64String(korean.GetBytes("안녕하세요\r\n반갑습니다"), Base64FormattingOptions.InsertLineBreaks) + "\r\n"));

        Assert.Equal("안녕하세요\r\n반갑습니다", Parse(raw).BodyText);
    }

    [Fact]
    public void EightBitBody_DeclaredCharset_AndMislabelledUsAscii()
    {
        var korean = Encoding.GetEncoding(949);
        var euckr = TestData.Concat(TestData.Bytes("Content-Type: text/plain; charset=euc-kr\r\nContent-Transfer-Encoding: 8bit\r\n\r\n"), korean.GetBytes("한글 본문"));
        Assert.Equal("한글 본문", Parse(euckr).BodyText);

        var mislabelled = TestData.Concat(TestData.Bytes("Content-Type: text/plain; charset=us-ascii\r\n\r\n"), Utf8("naïve UTF-8 ✓"));
        Assert.Equal("naïve UTF-8 ✓", Parse(mislabelled).BodyText);

        var noMime = TestData.Concat(TestData.Bytes("Subject: x\r\n\r\n"), Utf8("plain UTF-8 ü"));
        Assert.Equal("plain UTF-8 ü", Parse(noMime).BodyText);
    }

    [Fact]
    public void MultipartMixed_WithBase64Attachment()
    {
        var png = TestData.Random(5000, seed: 1);
        var raw = TestData.Bytes(
            "Subject: pic\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed;\r\n boundary=\"----=_Part_0_123.456\"\r\n\r\n" +
            "This is a multi-part message in MIME format.\r\n" +
            "------=_Part_0_123.456\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n\r\n" +
            "See the picture.\r\n\r\n" +
            "------=_Part_0_123.456\r\n" +
            "Content-Type: image/png; name=\"wrong.png\"\r\n" +
            "Content-Transfer-Encoding: base64\r\n" +
            "Content-Disposition: attachment; filename=\"picture one.png\"\r\n\r\n" +
            Convert.ToBase64String(png, Base64FormattingOptions.InsertLineBreaks) + "\r\n" +
            "------=_Part_0_123.456--\r\n" +
            "epilogue is ignored\r\n");

        var article = Parse(raw);

        Assert.Equal("See the picture.", article.BodyText);
        var attachment = Assert.Single(article.Attachments);
        Assert.Equal("picture one.png", attachment.FileName);
        Assert.Equal("image/png", attachment.ContentType);
        Assert.Equal(png, attachment.Data);
    }

    [Fact]
    public void NestedAlternative_PrefersPlainText_AndKeepsAttachments()
    {
        var zip = TestData.Random(300, seed: 2);
        var raw = TestData.Bytes(
            "Subject: nested\r\nContent-Type: multipart/mixed; boundary=outer\r\n\r\n" +
            "--outer\r\n" +
            "Content-Type: multipart/alternative; boundary=\"inner\"\r\n\r\n" +
            "--inner\r\nContent-Type: text/plain; charset=us-ascii\r\n\r\nPlain version.\r\n" +
            "--inner\r\nContent-Type: text/html\r\n\r\n<html><body><p>HTML version</p></body></html>\r\n" +
            "--inner--\r\n" +
            "--outer\r\n" +
            "Content-Type: application/zip; name=data.zip\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
            Convert.ToBase64String(zip) + "\r\n" +
            "--outer--\r\n");

        var article = Parse(raw);

        Assert.Equal("Plain version.", article.BodyText);
        var attachment = Assert.Single(article.Attachments);
        Assert.Equal("data.zip", attachment.FileName);
        Assert.Equal(zip, attachment.Data);
    }

    [Fact]
    public void HtmlOnly_IsConvertedToRoughText()
    {
        var raw = TestData.Bytes(
            "Content-Type: text/html; charset=utf-8\r\n\r\n" +
            "<html><head><title>T</title><style>p { color: red; }</style><script>var x = '<p>';</script></head>" +
            "<body><p>Hello <b>World</b></p>Line&nbsp;two &amp; more<br>third<!-- hidden --><ul><li>one</li><li>two</li></ul></body></html>");

        string text = Parse(raw).BodyText;

        Assert.Contains("Hello World", text);
        Assert.Contains("Line two & more\r\nthird", text);
        Assert.Contains("- one\r\n- two", text);
        Assert.DoesNotContain("<", text);
        Assert.DoesNotContain("color", text);
        Assert.DoesNotContain("var x", text);
        Assert.DoesNotContain("hidden", text);
    }

    [Fact]
    public void HtmlIsIgnored_WhenPlainTextExists()
    {
        var raw = TestData.Bytes(
            "Content-Type: multipart/mixed; boundary=b\r\n\r\n" +
            "--b\r\nContent-Type: text/html\r\n\r\n<p>html</p>\r\n" +
            "--b\r\nContent-Type: text/plain\r\n\r\nplain\r\n" +
            "--b--\r\n");
        Assert.Equal("plain", Parse(raw).BodyText);
    }

    [Fact]
    public void InlineYEnc_BecomesAttachmentAndPlaceholder()
    {
        var jpg = TestData.Random(150_000, seed: 3);
        var raw = TestData.Concat(
            TestData.Bytes("From: poster@example.com\r\nSubject: pic.jpg yEnc (1/1)\r\n\r\nHere is a file:\r\n"),
            YEnc.Encode(jpg, "pic.jpg", jpg.Length, 1, 1, 0),
            TestData.Bytes("-- \r\nsignature\r\n"));

        var article = Parse(raw);

        var attachment = Assert.Single(article.Attachments);
        Assert.Equal("pic.jpg", attachment.FileName);
        Assert.Equal("image/jpeg", attachment.ContentType);
        Assert.Equal(jpg, attachment.Data);
        Assert.Equal("Here is a file:\r\n[yEnc attachment: pic.jpg, 146 KB]\r\n-- \r\nsignature", article.BodyText);
    }

    [Fact]
    public void InlineYEnc_MultipartPiece_AndTwoBlocks()
    {
        var a = TestData.Random(1000, seed: 4);
        var b = TestData.Random(2000, seed: 5);
        var raw = TestData.Concat(
            TestData.Bytes("Subject: two\r\n\r\n"),
            YEnc.Encode(a, "a.bin", 3000, 1, 3, 0),
            TestData.Bytes("between\r\n"),
            YEnc.Encode(b, "b.rar", b.Length, 1, 1, 0));

        var article = Parse(raw);

        Assert.Equal(2, article.Attachments.Count);
        Assert.Equal(a, article.Attachments[0].Data);
        Assert.Equal(b, article.Attachments[1].Data);
        Assert.Equal("[yEnc attachment: a.bin, part 1/3, 1000 B]\r\nbetween\r\n[yEnc attachment: b.rar, 1.95 KB]", article.BodyText);
    }

    [Fact]
    public void InlineUU_BecomesAttachmentAndPlaceholder()
    {
        var data = TestData.Random(1234, seed: 6);
        var raw = TestData.Concat(
            TestData.Bytes("Subject: uu\r\n\r\nbefore\r\n"),
            UUEncoding.Encode(data, "old school.zip"),
            TestData.Bytes("after\r\n"));

        var article = Parse(raw);

        var attachment = Assert.Single(article.Attachments);
        Assert.Equal("old school.zip", attachment.FileName);
        Assert.Equal(data, attachment.Data);
        Assert.Equal("before\r\n[UU attachment: old school.zip, 1.21 KB]\r\nafter", article.BodyText);
    }

    [Fact]
    public void InlineUU_BlankLinesInsideData_DoNotTruncateIt()
    {
        var data = TestData.Random(1000, seed: 12);
        var lines = TestData.Lines(UUEncoding.Encode(data, "spaced.bin")).ToList();
        lines.Insert(10, "");
        lines.Insert(5, "");
        var raw = TestData.Concat(
            TestData.Bytes("Subject: uu\r\n\r\nbefore\r\n"),
            TestData.Bytes(string.Join("\r\n", lines)),
            TestData.Bytes("after\r\n"));

        var article = Parse(raw);

        Assert.Equal(data, Assert.Single(article.Attachments).Data);
        Assert.Equal("before\r\n[UU attachment: spaced.bin, 1000 B]\r\nafter", article.BodyText);
    }

    [Fact]
    public void InlineUU_MissingEnd_TextAfterBlankLineIsKept()
    {
        var data = TestData.Random(450, seed: 13);
        string uu = TestData.Text(UUEncoding.Encode(data, "cut.bin"));
        uu = uu.Substring(0, uu.IndexOf("`\r\nend", StringComparison.Ordinal));

        var article = Parse(TestData.Bytes("Subject: uu\r\n\r\nbefore\r\n" + uu + "\r\nThanks, bye\r\n"));

        Assert.Equal(data, Assert.Single(article.Attachments).Data);
        Assert.Equal("before\r\n[UU attachment: cut.bin, 450 B, incomplete]\r\n\r\nThanks, bye", article.BodyText);
    }

    [Fact]
    public void UuencodeTransferEncoding_PlainTextIsNotDecoded()
    {
        // A part labelled x-uuencode that holds ordinary text (a separator line is a valid UU line) stays text.
        var raw = TestData.Bytes(
            "Content-Type: text/plain\r\nContent-Transfer-Encoding: x-uuencode\r\n\r\n" +
            "Hello everyone,\r\n--------------------\r\n \r\nThanks for reading.\r\n");

        var article = Parse(raw);

        Assert.Empty(article.Attachments);
        Assert.Equal("Hello everyone,\r\n--------------------\r\n \r\nThanks for reading.", article.BodyText);
    }

    [Fact]
    public void BrokenYEnc_PlaceholderShowsProblems()
    {
        var data = TestData.Random(500, seed: 7);
        var text = TestData.Text(YEnc.Encode(data, "broken.bin", data.Length, 1, 1, 0));
        var raw = TestData.Bytes("Subject: x\r\n\r\n" + text.Substring(0, text.IndexOf("=yend", StringComparison.Ordinal)));

        var article = Parse(raw);

        Assert.Equal("[yEnc attachment: broken.bin, 500 B, incomplete]", article.BodyText);
    }

    [Fact]
    public void Rfc2231AndRfc2047FileNames()
    {
        var raw = TestData.Bytes(
            "Content-Type: multipart/mixed; boundary=X\r\n\r\n" +
            "--X\r\nContent-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename*0*=UTF-8''%ED%95%9C; filename*1*=%EA%B5%AD; filename*2=.txt\r\n\r\nA\r\n" +
            "--X\r\nContent-Type: application/octet-stream\r\n" +
            "Content-Disposition: attachment; filename*=iso-8859-1'en'caf%E9.bin; filename=\"ignored.bin\"\r\n\r\nB\r\n" +
            "--X\r\nContent-Type: application/octet-stream; name=\"=?UTF-8?B?" + Convert.ToBase64String(Utf8("사진.jpg")) + "?=\"\r\n\r\nC\r\n" +
            "--X\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=unquoted name.dat\r\n\r\nD\r\n" +
            "--X--\r\n");

        var names = Parse(raw).Attachments.Select(a => a.FileName).ToArray();

        Assert.Equal(["한국.txt", "café.bin", "사진.jpg", "unquoted name.dat"], names);
    }

    [Fact]
    public void AttachmentNames_AreSanitized()
    {
        var raw = TestData.Bytes(
            "Content-Type: multipart/mixed; boundary=X\r\n\r\n" +
            "--X\r\nContent-Type: application/octet-stream; name=\"../../evil.exe\"\r\n\r\nA\r\n" +
            "--X\r\nContent-Type: image/gif\r\nContent-Disposition: attachment\r\n\r\nB\r\n" +
            "--X\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=C:\\Windows\\evil2.dll\r\n\r\nC\r\n" +
            "--X\r\nContent-Type: application/octet-stream; name=\"CON\"\r\n\r\nD\r\n" +
            "--X--\r\n");

        var attachments = Parse(raw).Attachments;

        Assert.Equal("evil.exe", attachments[0].FileName);
        Assert.Equal("attachment2.gif", attachments[1].FileName);
        Assert.Equal("evil2.dll", attachments[2].FileName);
        Assert.Equal("_CON", attachments[3].FileName);
    }

    [Fact]
    public void TextPlainWithFileName_IsAnAttachment_UnlessInline()
    {
        var raw = TestData.Bytes(
            "Content-Type: multipart/mixed; boundary=X\r\n\r\n" +
            "--X\r\nContent-Type: text/plain\r\n\r\nbody\r\n" +
            "--X\r\nContent-Type: text/plain; name=notes.txt\r\n\r\nnotes\r\n" +
            "--X\r\nContent-Type: text/plain\r\nContent-Disposition: inline; filename=shown.txt\r\n\r\nshown\r\n" +
            "--X--\r\n");

        var article = Parse(raw);

        Assert.Equal("body\r\n\r\nshown", article.BodyText);
        var attachment = Assert.Single(article.Attachments);
        Assert.Equal("notes.txt", attachment.FileName);
        Assert.Equal("notes"u8.ToArray(), attachment.Data);
    }

    [Fact]
    public void MalformedMime_MissingClosingBoundary()
    {
        var raw = TestData.Bytes(
            "Content-Type: multipart/mixed; boundary=\"zz\"\r\n\r\n" +
            "--zz\r\nContent-Type: text/plain\r\n\r\nfirst\r\n" +
            "--zz\r\nContent-Type: application/pdf; name=a.pdf\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD");

        var article = Parse(raw);

        Assert.Equal("first", article.BodyText);
        Assert.Equal("ABC"u8.ToArray(), Assert.Single(article.Attachments).Data);
    }

    [Theory]
    [InlineData("Content-Type: multipart/mixed; boundary=nowhere\r\n\r\njust text\r\n", "just text")]
    [InlineData("Content-Type: multipart/mixed\r\n\r\nno boundary parameter\r\n", "no boundary parameter")]
    [InlineData("Content-Type: text/plain; charset=\"unterminated\r\n\r\nbody\r\n", "body")]
    [InlineData("Content-Type: ;;;==;\"\r\n\r\nbody\r\n", "body")]
    [InlineData("Content-Type: garbage\r\n\r\nbody\r\n", "body")]
    [InlineData("Content-Transfer-Encoding: base64\r\n\r\n!!!!\r\n", "")]
    [InlineData("No header block at all\r\nsecond line\r\n", "No header block at all\r\nsecond line")]
    [InlineData("Subject: only headers\r\n", "")]
    [InlineData("", "")]
    public void MalformedInput_DoesNotThrow(string raw, string body)
    {
        Assert.Equal(body, Parse(TestData.Bytes(raw)).BodyText);
        Assert.Equal(body, ArticleParser.Parse(TestData.Bytes(raw)).BodyText);
    }

    [Fact]
    public void DeeplyNestedMultipart_DoesNotOverflow()
    {
        var sb = new StringBuilder("Content-Type: multipart/mixed; boundary=b0\r\n\r\n");
        const int depth = 500;
        for (int i = 1; i <= depth; i++) sb.Append($"--b{i - 1}\r\nContent-Type: multipart/mixed; boundary=b{i}\r\n\r\n");
        sb.Append($"--b{depth}\r\nContent-Type: text/plain\r\n\r\ndeep\r\n");
        for (int i = depth; i >= 0; i--) sb.Append($"--b{i}--\r\n");

        var article = Parse(TestData.Bytes(sb.ToString()));

        Assert.NotNull(article.BodyText);
    }

    [Fact]
    public void ManyParts_AreBounded()
    {
        var sb = new StringBuilder("Content-Type: multipart/mixed; boundary=p\r\n\r\n");
        for (int i = 0; i < 20_000; i++) sb.Append("--p\r\nContent-Type: application/octet-stream\r\n\r\nx\r\n");
        sb.Append("--p--\r\n");

        var article = Parse(TestData.Bytes(sb.ToString()));

        Assert.InRange(article.Attachments.Count, 1, 2000);
    }

    [Fact]
    public void ParseHeaders_StopsAtEmptyLine()
    {
        var headers = ArticleParser.ParseHeaders(TestData.Bytes(
            "Subject: =?ISO-8859-1?Q?caf=E9?=\r\n" +
            "From: x@y\r\n" +
            "X-Long: part one\r\n  part two\r\n" +
            "\r\n" +
            "Body: not a header\r\n"));

        Assert.Equal(3, headers.Count);
        Assert.Equal(new KeyValuePair<string, string>("Subject", "café"), headers[0]);
        Assert.Equal("part one  part two", headers[2].Value);
    }

    [Fact]
    public void ParseHeaders_WithoutEmptyLine_AndGarbage()
    {
        var headers = ArticleParser.ParseHeaders(TestData.Bytes("A: 1\r\nB : 2\r\n\tcontinued\r\nnot a header line\r\nC: 3\r\n"));
        Assert.Equal(["A", "B"], headers.Select(h => h.Key));
        Assert.Equal("2\tcontinued", headers[1].Value);
        Assert.Empty(ArticleParser.ParseHeaders(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void UuencodeTransferEncoding()
    {
        var data = TestData.Random(700, seed: 8);
        var raw = TestData.Concat(
            TestData.Bytes("Content-Type: application/octet-stream; name=\"x.dat\"\r\nContent-Transfer-Encoding: x-uuencode\r\n\r\n"),
            UUEncoding.Encode(data, "inner.dat"));

        var attachment = Assert.Single(Parse(raw).Attachments);

        Assert.Equal("x.dat", attachment.FileName);
        Assert.Equal(data, attachment.Data);
    }

    [Fact]
    public void Fuzz_MutatedArticles_NeverThrow()
    {
        var rng = new Random(9);
        var samples = new List<byte[]>
        {
            TestData.Bytes("Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\nq=E9=\r\n\r\n--b\r\nContent-Type: image/png; name*0*=utf-8''a%20; name*1=b.png\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJDRA==\r\n--b--\r\n"),
            TestData.Concat(TestData.Bytes("Subject: =?utf-8?B?7ZWc?=\r\n\r\ntext\r\n"), YEnc.Encode(TestData.Random(300, 10), "f.bin", 300, 1, 1, 0), UUEncoding.Encode(TestData.Random(100, 11), "g.bin")),
            TestData.Bytes("Content-Type: text/html\r\n\r\n<p>a<b>b</b><!-- c --><script>d</script>&amp;&#x41;&bogus;<br>"),
        };
        string[] inserts = ["\r\n", "\r\n\r\n", "--b\r\n", "--b--", "=ybegin ", "begin 644 x\r\n", "=?", "?=", "\"", ";", "*0*=", "%", "=", "<", ">", "Content-Type: multipart/mixed; boundary=b\r\n"];
        for (int iteration = 0; iteration < 3000; iteration++)
        {
            var bytes = new List<byte>(samples[iteration % samples.Count]);
            int edits = rng.Next(1, 10);
            for (int e = 0; e < edits && bytes.Count > 0; e++)
            {
                int at = rng.Next(bytes.Count);
                switch (rng.Next(4))
                {
                    case 0: bytes[at] = (byte)rng.Next(256); break;
                    case 1: bytes.RemoveRange(at, Math.Min(rng.Next(1, 30), bytes.Count - at)); break;
                    case 2: bytes.InsertRange(at, TestData.Bytes(inserts[rng.Next(inserts.Length)])); break;
                    default: bytes.RemoveRange(at, bytes.Count - at); break;
                }
            }
            var article = ArticleParser.ParseStrict(bytes.ToArray());
            Assert.NotNull(article.BodyText);
        }
        for (int i = 0; i < 300; i++)
        {
            Assert.NotNull(ArticleParser.ParseStrict(TestData.Random(rng.Next(0, 3000), seed: 500 + i)).BodyText);
        }
    }
}
