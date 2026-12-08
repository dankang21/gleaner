using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Gleaner.Core.Decoding;
using Gleaner.DemoServer;

namespace Gleaner.Tests.DemoServer;

/// <summary>gleaner.test.text: charsets, transfer encodings, MIME and threads decode the way the viewer needs them.</summary>
public sealed class DemoTextGroupTests
{
    private static readonly Regex EncodedWord = new(@"=\?[^?\s]+\?[BbQq]\?[^?\s]*\?=", RegexOptions.CultureInvariant);

    [Fact]
    public void AllPostsAreTextPosts()
    {
        var posts = DemoData.Posts(DemoData.Text);
        Assert.Equal(DemoData.Text.Articles.Count, posts.Count);
        Assert.All(posts, p => Assert.False(p.IsBinary, p.Subject));
        Assert.Equal(9, posts.Count);
    }

    [Fact]
    public void WelcomePostIsPlainAsciiWithoutMimeHeaders()
    {
        var welcome = DemoData.Text.Articles[0];
        Assert.Equal("Welcome to gleaner.test.text", welcome.Subject);
        Assert.Empty(welcome.ExtraHeaders);
        Assert.All(welcome.Body, b => Assert.InRange(b, (byte)'\n', (byte)'~'));
        string body = Encoding.ASCII.GetString(welcome.Body);
        Assert.Contains("\r\n. A line that starts with a dot", body);
        Assert.Contains("\r\n..\r\n", body);

        var parsed = ArticleParser.Parse(DemoData.RawArticle(DemoData.Text, welcome));
        Assert.Equal(body.TrimEnd(), parsed.BodyText);
    }

    [Fact]
    public void ThreadIsLinkedByReferences()
    {
        var root = DemoData.BySubject(DemoData.Text, DemoTextGroup.ThreadSubject);
        var replies = DemoData.Text.Articles.Where(a => a.Subject == "Re: " + DemoTextGroup.ThreadSubject).ToList();
        Assert.Equal(2, replies.Count);
        Assert.False(root.ExtraHeaders.ContainsKey("References"));
        Assert.Equal($"<{root.MessageId}>", replies[0].ExtraHeaders["References"]);
        Assert.Equal($"<{root.MessageId}> <{replies[0].MessageId}>", replies[1].ExtraHeaders["References"]);
        Assert.True(root.DateUtc < replies[0].DateUtc && replies[0].DateUtc < replies[1].DateUtc);
    }

    [Fact]
    public void KoreanPostHasAnRfc2047Utf8Subject()
    {
        var korean = DemoData.BySubject(DemoData.Text, DemoTextGroup.KoreanSubject);
        AssertEncodedWords(korean.Subject, "UTF-8", 'B');
        Assert.Equal("text/plain; charset=UTF-8", korean.ExtraHeaders["Content-Type"]);
        Assert.True(Utf8.IsValid(korean.Body));

        var parsed = ArticleParser.Parse(DemoData.RawArticle(DemoData.Text, korean));
        Assert.Equal(DemoTextGroup.KoreanSubject, parsed.Subject);
        Assert.Equal("김민준 <minjun@example.invalid>", parsed.From);
        Assert.Equal(string.Join("\r\n", DemoTextGroup.KoreanLines).TrimEnd(), parsed.BodyText);

        var reply = DemoData.BySubject(DemoData.Text, "Re: " + DemoTextGroup.KoreanSubject);
        Assert.Equal($"<{korean.MessageId}>", reply.ExtraHeaders["References"]);
        Assert.Contains("잘 보입니다", ArticleParser.Parse(DemoData.RawArticle(DemoData.Text, reply)).BodyText);
    }

    [Fact]
    public void EucKrPostDecodesWithItsCharset()
    {
        var post = DemoData.BySubject(DemoData.Text, DemoTextGroup.EucKrSubject);
        AssertEncodedWords(post.Subject, "EUC-KR", 'B');
        Assert.Equal("text/plain; charset=euc-kr", post.ExtraHeaders["Content-Type"]);

        // Two-byte KS X 1001 characters (both bytes 0xA1-0xFE), so the body is not UTF-8.
        Assert.False(Utf8.IsValid(post.Body));
        for (int i = 0; i < post.Body.Length; i++)
        {
            if (post.Body[i] < 0x80) continue;
            Assert.InRange(post.Body[i], (byte)0xA1, (byte)0xFE);
            Assert.InRange(post.Body[++i], (byte)0xA1, (byte)0xFE);
        }
        var eucKr = CodePagesEncodingProvider.Instance.GetEncoding(51949);
        Assert.NotNull(eucKr);
        Assert.Equal(eucKr.GetBytes(string.Concat(DemoTextGroup.EucKrLines.Select(l => l + "\r\n"))), post.Body);

        var parsed = ArticleParser.Parse(DemoData.RawArticle(DemoData.Text, post));
        Assert.Equal(DemoTextGroup.EucKrSubject, parsed.Subject);
        Assert.Equal(string.Join("\r\n", DemoTextGroup.EucKrLines).TrimEnd(), parsed.BodyText);
    }

    [Fact]
    public void QuotedPrintablePostDecodesToLatin1Text()
    {
        var post = DemoData.BySubject(DemoData.Text, DemoTextGroup.QpSubject);
        AssertEncodedWords(post.Subject, "ISO-8859-1", 'Q');
        Assert.Equal("quoted-printable", post.ExtraHeaders["Content-Transfer-Encoding"]);
        Assert.Equal("text/plain; charset=ISO-8859-1", post.ExtraHeaders["Content-Type"]);

        string body = Encoding.ASCII.GetString(post.Body);
        Assert.All(post.Body, b => Assert.InRange(b, (byte)'\n', (byte)'~'));
        Assert.All(body.Split("\r\n"), line => Assert.InRange(line.Length, 0, 76));
        Assert.Contains("=\r\n", body);   // soft line break
        Assert.Contains("=3D", body);     // '='
        Assert.Contains("=20\r\n", body); // blank at the end of a line
        Assert.Contains("Gr=FC=DF Gott!", body);

        var parsed = ArticleParser.Parse(DemoData.RawArticle(DemoData.Text, post));
        Assert.Equal(DemoTextGroup.QpSubject, parsed.Subject);
        Assert.Equal(DemoTextGroup.QuotedPrintableText.TrimEnd(), parsed.BodyText);
    }

    [Fact]
    public void MultipartPostCarriesTheThumbnailAsABase64Attachment()
    {
        var post = DemoData.BySubject(DemoData.Text, DemoTextGroup.MimeSubject);
        Assert.Equal($"multipart/mixed; boundary=\"{DemoTextGroup.MimeBoundary}\"", post.ExtraHeaders["Content-Type"]);
        string body = Encoding.ASCII.GetString(post.Body);
        Assert.All(body.Split("\r\n"), line => Assert.InRange(line.Length, 0, 76));
        Assert.EndsWith($"\r\n--{DemoTextGroup.MimeBoundary}--\r\n", body);

        var parsed = ArticleParser.Parse(DemoData.RawArticle(DemoData.Text, post));
        Assert.Contains("Here is a small thumbnail of tonight's sunset", parsed.BodyText);
        var attachment = Assert.Single(parsed.Attachments);
        Assert.Equal(DemoTextGroup.AttachmentName, attachment.FileName);
        Assert.Equal("image/bmp", attachment.ContentType);
        Assert.Equal(DemoAssets.Shared.Thumbnail, attachment.Data);
        Assert.Equal((64, 48), DemoAssert.Bitmap(attachment.Data, attachment.FileName));
    }

    [Fact]
    public void PostsCoverTheLastWeek()
    {
        var dates = DemoData.Text.Articles.Select(a => a.DateUtc).ToList();
        Assert.InRange(dates.Min(), DemoData.Now - TimeSpan.FromDays(7), DemoData.Now - TimeSpan.FromDays(5));
        Assert.InRange(dates.Max(), DemoData.Now - TimeSpan.FromDays(2), DemoData.Now);
    }

    /// <summary>The subject is ASCII and consists only of RFC 2047 words of this charset and encoding, each at most 75 characters.</summary>
    private static void AssertEncodedWords(string subject, string charset, char encoding)
    {
        Assert.All(subject, c => Assert.InRange(c, ' ', '~'));
        var words = EncodedWord.Matches(subject);
        Assert.NotEmpty(words);
        Assert.All(words, w =>
        {
            Assert.InRange(w.Length, 1, 75);
            Assert.StartsWith($"=?{charset}?{encoding}?", w.Value, StringComparison.Ordinal);
        });
        Assert.Equal("", EncodedWord.Replace(subject, "").Replace(" ", "", StringComparison.Ordinal).Replace("Re:", "", StringComparison.Ordinal));
    }
}
