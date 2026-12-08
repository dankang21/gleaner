using System.Text;
using System.Text.RegularExpressions;
using Gleaner.Core.Decoding;
using Gleaner.DemoServer;

namespace Gleaner.Tests.DemoServer;

/// <summary>The encoders behind the demo content round-trip through Gleaner's decoders.</summary>
public sealed class DemoHelpersTests
{
    private static readonly Regex EncodedWord = new(@"=\?[^?\s]+\?[BbQq]\?[^?\s]*\?=", RegexOptions.CultureInvariant);

    public static TheoryData<string> HeaderTexts =>
    [
        "plain ascii",
        "한글 테스트: 유니코드(UTF-8)로 쓴 아주 긴 제목입니다. 인코딩된 단어는 일흔다섯 글자를 넘으면 안 됩니다.",
        "Emoji 😀 split across words? 🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉🎉",
        "Question? Equals = underscore_ and \"quotes\"",
        "  two leading and two trailing blanks  ",
    ];

    [Theory]
    [MemberData(nameof(HeaderTexts))]
    public void EncodedWordsDecodeToTheText(string text)
    {
        foreach (string encoded in new[] { DemoMime.EncodeWordsB(text, Encoding.UTF8, "UTF-8"), DemoMime.EncodeWordsQ(text, Encoding.UTF8, "UTF-8") })
        {
            Assert.All(encoded, c => Assert.InRange(c, ' ', '~'));
            Assert.All(EncodedWord.Matches(encoded), w => Assert.InRange(w.Length, 1, 75));
            Assert.Equal("", EncodedWord.Replace(encoded, "").Trim());
            Assert.Equal(text, HeaderDecoder.DecodeEncodedWords(encoded));
        }
    }

    [Fact]
    public void LongTextIsSplitIntoSeveralWords()
    {
        string text = new('가', 60);
        string encoded = DemoMime.EncodeWordsB(text, Encoding.UTF8, "UTF-8");
        Assert.True(EncodedWord.Matches(encoded).Count > 1, encoded);
        Assert.Equal(text, HeaderDecoder.DecodeEncodedWords(encoded));
    }

    public static TheoryData<string> QuotedPrintableTexts =>
    [
        new string('a', 76) + "\r\n" + new string('b', 77) + "\r\n",
        new string('c', 74) + "=\r\n" + new string('d', 75) + "=\r\n",
        "tab at the end\t\r\nblank at the end \r\n\r\n\r\nafter empty lines\r\n",
        new string('é', 100) + "\r\n" + string.Concat(Enumerable.Repeat("x=", 60)) + "\r\n",
        "no line break at the end",
        "Grüße, ½ €",
    ];

    [Theory]
    [MemberData(nameof(QuotedPrintableTexts))]
    public void QuotedPrintableDecodesToTheText(string text)
    {
        var encoding = Encoding.Latin1;
        byte[] body = DemoMime.QuotedPrintable(text, encoding);
        string encoded = Encoding.ASCII.GetString(body);
        Assert.All(body, b => Assert.InRange(b, (byte)'\n', (byte)'~'));
        Assert.EndsWith("\r\n", encoded);
        foreach (string line in encoded[..^2].Split("\r\n"))
        {
            Assert.InRange(line.Length, 0, 76);
            Assert.False(line.EndsWith(' ') || line.EndsWith('\t'), $"Line ends with a blank: \"{line}\"");
        }

        byte[] raw =
        [
            .. "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=ISO-8859-1\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n"u8,
            .. body,
        ];
        // Characters outside Latin-1 cannot be encoded: they come back as '?', as the encoding writes them.
        string expected = encoding.GetString(encoding.GetBytes(text)).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        string actual = ArticleParser.Parse(raw).BodyText.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void IdsAreUniqueLowercaseTokens()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int group in new[] { 1, 2, 3, 255 })
        {
            for (long item = 0; item < 5_000; item++)
            {
                string token = DemoIds.Token(DemoIds.Key(group, item));
                Assert.Matches("^[0-9a-z]{13}$", token);
                Assert.True(ids.Add(token), $"Duplicate token {token}.");
            }
        }
        Assert.True(ids.Add(DemoIds.Token(DemoIds.Key(1, DemoIds.MaxItem))));
        Assert.Equal(DemoIds.Token(DemoIds.Key(2, 7)) + ".3@gleaner.test", DemoIds.ForPart(DemoIds.Key(2, 7), 3));
        Assert.Equal(DemoIds.Token(DemoIds.Key(2, 7)) + "@gleaner.test", DemoIds.ForPost(DemoIds.Key(2, 7)));
    }

    [Theory]
    [InlineData(0, 0L)]
    [InlineData(256, 0L)]
    [InlineData(1, -1L)]
    [InlineData(1, DemoIds.MaxItem + 1)]
    public void KeysOutOfRangeAreRejected(int group, long item) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => DemoIds.Key(group, item));

    [Fact]
    public void GroupBuilderNumbersByDateAndSkipsUnlistedArticles()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var b = new DemoGroupBuilder();
        b.Add("c@x", "c", "p@x", start.AddMinutes(2), [(byte)'c', (byte)'\r', (byte)'\n']);
        b.Add("a@x", "a", "p@x", start, [(byte)'a', (byte)'\r', (byte)'\n']);
        b.Add("lost@x", "lost", "p@x", start.AddMinutes(1), [], listed: false);
        b.Add("b@x", "b", "p@x", start.AddMinutes(1), [(byte)'b', (byte)'\r', (byte)'\n']);
        var group = b.Build("test.group", "Test");
        string[] ids = ["a@x", "b@x", "c@x"];
        long[] numbers = [1, 3, 4];
        Assert.Equal(ids, group.Articles.Select(a => a.MessageId));
        Assert.Equal(numbers, group.Articles.Select(a => a.Number));
    }
}
