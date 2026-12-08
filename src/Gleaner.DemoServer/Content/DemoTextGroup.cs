using System.Text;

namespace Gleaner.DemoServer;

/// <summary>
/// <see cref="DemoContent.TextGroup"/>: a plain ASCII post without MIME headers, a reply thread, UTF-8 Korean posts
/// with RFC 2047 "B" subjects, a Korean post in EUC-KR, a quoted-printable ISO-8859-1 post with a "Q" subject and a
/// multipart/mixed post with a base64 BMP attachment, posted over the last week.
/// </summary>
internal static class DemoTextGroup
{
    public const int GroupNumber = 3;
    public const string Description = "Gleaner text and charset tests";

    public const string KoreanSubject = "한글 테스트: 유니코드(UTF-8)로 쓴 글입니다";
    public const string EucKrSubject = "EUC-KR 인코딩으로 쓴 글입니다";
    public const string QpSubject = "Quoted-printable test: café, naïve, Größe";
    public const string ThreadSubject = "Which newsreader do you use for binaries?";
    public const string MimeSubject = "Thumbnail of tonight's sunset (MIME attachment)";
    public const string AttachmentName = "sunset-thumb.bmp";
    public const string MimeBoundary = "=_gleaner_demo_7f3a9c";

    /// <summary>Text of the EUC-KR post (only KS X 1001 syllables, so EUC-KR and code page 949 bytes are the same).</summary>
    public static readonly string[] EucKrLines =
    [
        "안녕하세요.",
        "",
        "이 글은 EUC-KR(완성형) 문자 집합으로 인코딩되어 있습니다.",
        "옛날 뉴스그룹에서는 이런 글을 흔히 볼 수 있었습니다.",
        "글자가 깨지지 않고 잘 보이면 문자 집합 처리가 올바른 것입니다.",
        "",
        "박지우 드림",
    ];

    public static readonly string[] KoreanLines =
    [
        "안녕하세요, 여러분!",
        "",
        "이 글은 UTF-8로 작성되었고, 제목은 RFC 2047 방식(=?UTF-8?B?...?=)으로",
        "인코딩되어 있습니다. 목록과 본문에서 한글이 제대로 보이는지 확인해 주세요.",
        "",
        "- 김민준",
    ];

    private const string DemoPoster = "Gleaner Demo <demo@gleaner.invalid>";
    private const string Alice = "Alice Moreau <alice@example.invalid>";
    private const string Bob = "bob@example.invalid (Bob Lindqvist)";
    private const string Minjun = "김민준 <minjun@example.invalid>";
    private const string Seojun = "Seojun Lee <seojun@example.invalid>";
    private const string Jiwoo = "Park Jiwoo <jiwoo.park@example.invalid>";
    private const string Joerg = "Jörg Müller <joerg@example.invalid>";
    private const string SunsetPoster = "Sunset Fan <sunsets@gleaner.invalid>";

    public static DemoGroup Create(DateTime now, DemoAssets assets)
    {
        var b = new DemoGroupBuilder();

        Post(b, 1, DemoPoster, now - TimeSpan.FromDays(6), "Welcome to gleaner.test.text", null, null,
            DemoMime.Body(
                "Welcome!",
                "",
                "This group holds the text posts of the Gleaner demo server. They cover the",
                "cases a newsreader has to get right before it shows a single binary:",
                "",
                "  - plain ASCII without MIME headers (this post),",
                "  - a thread of replies tied together by References,",
                "  - UTF-8 with an RFC 2047 encoded subject, and an EUC-KR post,",
                "  - quoted-printable ISO-8859-1 text,",
                "  - a multipart/mixed post with a base64 picture attachment.",
                "",
                ". A line that starts with a dot, and another one:",
                "..",
                "Both must survive NNTP dot-stuffing unchanged.",
                "",
                "-- ",
                "Gleaner Demo"));

        string root = Post(b, 2, Alice, now - TimeSpan.FromHours(121), ThreadSubject, null, null,
            DemoMime.Body(
                "Hi everyone,",
                "",
                "which newsreader do you use for binaries these days? I want something that",
                "collapses multipart posts, repairs with PAR2 and does not need a browser.",
                "",
                "Alice"));
        string reply = Post(b, 3, Bob, now - TimeSpan.FromHours(119), "Re: " + ThreadSubject, [root], null,
            DemoMime.Body(
                "Alice Moreau wrote:",
                "> which newsreader do you use for binaries these days? I want something that",
                "> collapses multipart posts, repairs with PAR2 and does not need a browser.",
                "",
                "A classic three-pane reader with a good header cache. Being able to queue",
                "a whole set with one key press matters more to me than anything else.",
                "",
                "-- ",
                "Bob"));
        Post(b, 4, Alice, now - TimeSpan.FromHours(98), "Re: " + ThreadSubject, [root, reply], null,
            DemoMime.Body(
                "Bob Lindqvist wrote:",
                "> Being able to queue a whole set with one key press matters more to me",
                "> than anything else.",
                "",
                "Agreed, thanks! Space to queue it is.",
                "",
                "Alice"));

        var utf8Text = new Dictionary<string, string>
        {
            ["MIME-Version"] = "1.0",
            ["Content-Type"] = "text/plain; charset=UTF-8",
            ["Content-Transfer-Encoding"] = "8bit",
        };
        string korean = Post(b, 5, Minjun, now - TimeSpan.FromHours(75), EncodeUtf8(KoreanSubject), null, utf8Text,
            DemoMime.Body(KoreanLines));
        Post(b, 6, Seojun, now - TimeSpan.FromHours(73), "Re: " + EncodeUtf8(KoreanSubject), [korean], utf8Text,
            DemoMime.Body(
                "김민준 님이 쓴 글:",
                "> 목록과 본문에서 한글이 제대로 보이는지 확인해 주세요.",
                "",
                "네, 제목과 본문 모두 잘 보입니다. 감사합니다!",
                "",
                "이서준"));

        Encoding eucKr = CodePagesEncodingProvider.Instance.GetEncoding(949)
                         ?? throw new NotSupportedException("Code page 949 is not available.");
        Post(b, 7, Jiwoo, now - TimeSpan.FromHours(50), DemoMime.EncodeWordsB(EucKrSubject, eucKr, "EUC-KR"), null,
            new Dictionary<string, string>
            {
                ["MIME-Version"] = "1.0",
                ["Content-Type"] = "text/plain; charset=euc-kr",
                ["Content-Transfer-Encoding"] = "8bit",
            },
            DemoMime.Body(eucKr, EucKrLines));

        Encoding latin1 = Encoding.Latin1;
        Post(b, 8, Joerg, now - TimeSpan.FromHours(36), DemoMime.EncodeWordsQ(QpSubject, latin1, "ISO-8859-1"), null,
            new Dictionary<string, string>
            {
                ["MIME-Version"] = "1.0",
                ["Content-Type"] = "text/plain; charset=ISO-8859-1",
                ["Content-Transfer-Encoding"] = "quoted-printable",
            },
            DemoMime.QuotedPrintable(QuotedPrintableText, latin1));

        Post(b, 9, SunsetPoster, now - TimeSpan.FromHours(23), MimeSubject, null,
            new Dictionary<string, string>
            {
                ["MIME-Version"] = "1.0",
                ["Content-Type"] = "multipart/mixed; boundary=\"" + MimeBoundary + "\"",
            },
            Encoding.ASCII.GetBytes(MultipartBody(assets.Thumbnail)));

        return b.Build(DemoContent.TextGroup, Description);
    }

    /// <summary>
    /// ISO-8859-1 text with a long line (soft line breaks), '=' signs and a trailing blank: all three need
    /// quoted-printable escapes.
    /// </summary>
    public const string QuotedPrintableText =
        "Grüß Gott!\r\n" +
        "\r\n" +
        "Dieser Text ist quoted-printable kodiert (ISO-8859-1). Umlaute wie ä, ö, ü und das ß werden als =XX geschrieben, Zeilen über 76 Zeichen bekommen weiche Umbrüche.\r\n" +
        "\r\n" +
        "Formel: E = m·c², Preis: 12,50 EUR (das Euro-Zeichen gibt es in Latin-1 nicht).\r\n" +
        "Français : café, crème brûlée, naïve, déjà vu. \r\n" +
        "\r\n" +
        "Jörg\r\n";

    private static string EncodeUtf8(string text) => DemoMime.EncodeWordsB(text, Encoding.UTF8, "UTF-8");

    private static string MultipartBody(byte[] image) =>
        DemoMime.Join(
            "This is a multi-part message in MIME format.",
            "",
            "--" + MimeBoundary,
            "Content-Type: text/plain; charset=UTF-8",
            "Content-Transfer-Encoding: 7bit",
            "",
            "Here is a small thumbnail of tonight's sunset as an attachment.",
            "The full-size pictures are in alt.binaries.gleaner.demo (\"Sunset Photos\").",
            "",
            "--" + MimeBoundary,
            "Content-Type: image/bmp; name=\"" + AttachmentName + "\"",
            "Content-Transfer-Encoding: base64",
            "Content-Disposition: attachment; filename=\"" + AttachmentName + "\"",
            "")
        + DemoMime.Base64Lines(image)
        + "--" + MimeBoundary + "--\r\n";

    private static string Post(DemoGroupBuilder b, int item, string from, DateTime date, string subject, string[]? references,
        Dictionary<string, string>? headers, byte[] body)
    {
        string id = DemoIds.ForPost(DemoIds.Key(GroupNumber, item));
        var article = b.Add(id, subject, from, date, body);
        if (headers is not null)
        {
            foreach (var (name, value) in headers) article.ExtraHeaders[name] = value;
        }
        if (references is { Length: > 0 }) article.ExtraHeaders["References"] = string.Join(' ', references.Select(r => "<" + r + ">"));
        return id;
    }
}
