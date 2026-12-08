using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

public sealed class HeaderDecoderTests
{
    static HeaderDecoderTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static string B(string charset, byte[] bytes) => $"=?{charset}?B?{Convert.ToBase64String(bytes)}?=";

    private static string Q(string charset, byte[] bytes)
    {
        var sb = new StringBuilder($"=?{charset}?Q?");
        foreach (byte b in bytes)
        {
            if (b == ' ') sb.Append('_');
            else if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9') sb.Append((char)b);
            else sb.Append('=').Append(b.ToString("X2"));
        }
        return sb.Append("?=").ToString();
    }

    [Fact]
    public void NoEncodedWords_ReturnsSameInstance()
    {
        const string plain = "Just a subject [01/15] - \"file.rar\" yEnc (1/50)";
        Assert.Same(plain, HeaderDecoder.DecodeEncodedWords(plain));
        Assert.Equal("", HeaderDecoder.DecodeEncodedWords(""));
    }

    [Fact]
    public void BWord_Utf8()
    {
        Assert.Equal("한국어 subject", HeaderDecoder.DecodeEncodedWords(B("UTF-8", Encoding.UTF8.GetBytes("한국어")) + " subject"));
        Assert.Equal("ünïcödé", HeaderDecoder.DecodeEncodedWords(B("utf-8", Encoding.UTF8.GetBytes("ünïcödé")).Replace("?B?", "?b?")));
    }

    [Fact]
    public void QWord_Iso88591()
    {
        Assert.Equal("André Pirard", HeaderDecoder.DecodeEncodedWords("=?ISO-8859-1?Q?Andr=E9_Pirard?="));
        Assert.Equal("café", HeaderDecoder.DecodeEncodedWords("=?iso-8859-1?q?caf=e9?="));
    }

    [Theory]
    [InlineData("ks_c_5601-1987")]
    [InlineData("EUC-KR")]
    [InlineData("euc-kr")]
    [InlineData("cp949")]
    public void Korean_BAndQ(string charset)
    {
        var bytes = Encoding.GetEncoding(949).GetBytes("안녕하세요 똠방각하");
        Assert.Equal("안녕하세요 똠방각하", HeaderDecoder.DecodeEncodedWords(B(charset, bytes)));
        Assert.Equal("안녕하세요 똠방각하", HeaderDecoder.DecodeEncodedWords(Q(charset, bytes)));
    }

    [Theory]
    [InlineData("Shift_JIS")]
    [InlineData("shift-jis")]
    [InlineData("x-sjis")]
    public void Japanese_ShiftJis(string charset)
    {
        var bytes = Encoding.GetEncoding(932).GetBytes("日本語のテスト");
        Assert.Equal("日本語のテスト", HeaderDecoder.DecodeEncodedWords(B(charset, bytes)));
    }

    [Fact]
    public void AdjacentWords_AreJoined_WhitespaceElsewhereKept()
    {
        Assert.Equal("ab", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?a?= =?UTF-8?Q?b?="));
        Assert.Equal("ab", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?a?=\r\n\t =?UTF-8?Q?b?="));
        Assert.Equal("ab", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?a?==?UTF-8?Q?b?="));
        Assert.Equal("a b", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?a?= b"));
        Assert.Equal("x a", HeaderDecoder.DecodeEncodedWords("x =?UTF-8?Q?a?="));
        Assert.Equal("x a y b z", HeaderDecoder.DecodeEncodedWords("x =?UTF-8?Q?a?= y =?UTF-8?Q?b?= z"));
        Assert.Equal("a b", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?a_?= =?UTF-8?Q?b?="));
    }

    [Fact]
    public void AdjacentWords_WithDifferentCharsets()
    {
        string value = "=?ISO-8859-1?Q?caf=E9?= " + B("UTF-8", Encoding.UTF8.GetBytes(" 한국"));
        Assert.Equal("café 한국", HeaderDecoder.DecodeEncodedWords(value));
    }

    [Fact]
    public void MultiByteCharacterSplitAcrossWords_IsReassembled()
    {
        var bytes = Encoding.UTF8.GetBytes("한글"); // 6 bytes
        string value = B("UTF-8", bytes[..2]) + " " + B("UTF-8", bytes[2..4]) + " " + B("utf-8", bytes[4..]);
        Assert.Equal("한글", HeaderDecoder.DecodeEncodedWords(value));
    }

    [Theory]
    [InlineData("=?UTF-8?X?abc?=")]
    [InlineData("=?UTF-8?Q?abc")]
    [InlineData("=??Q?abc?=")]
    [InlineData("=?utf-8?B?")]
    [InlineData("=?utf-8?Q?abc?")]
    [InlineData("a =? b ?= c")]
    [InlineData("=?=?=?")]
    [InlineData("=?utf 8?Q?abc?=")]
    [InlineData("=?utf-8?Q?aéb?=")]
    public void MalformedWords_AreKept(string value)
    {
        Assert.Equal(value, HeaderDecoder.DecodeEncodedWords(value));
    }

    [Fact]
    public void MalformedWordNextToValidWord()
    {
        Assert.Equal("=?bad x", HeaderDecoder.DecodeEncodedWords("=?bad =?UTF-8?Q?x?="));
        Assert.Equal("x =?UTF-8?X?y?=", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?x?= =?UTF-8?X?y?="));
    }

    [Fact]
    public void LanguageSuffix_UnderscoreAndInvalidQEscapes()
    {
        Assert.Equal("Hello", HeaderDecoder.DecodeEncodedWords("=?UTF-8*en?Q?Hello?="));
        Assert.Equal("a b=ZZc", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?a_b=ZZc?="));
        Assert.Equal("spaces kept", HeaderDecoder.DecodeEncodedWords("=?UTF-8?Q?spaces kept?="));
    }

    [Fact]
    public void Base64_MissingPaddingAndJunk_IsTolerated()
    {
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("tolerant")).TrimEnd('=');
        Assert.Equal("tolerant", HeaderDecoder.DecodeEncodedWords($"=?UTF-8?B?{b64}?="));
        Assert.Equal("tolerant", HeaderDecoder.DecodeEncodedWords($"=?UTF-8?B?{b64.Insert(3, " !")}?="));
    }

    [Fact]
    public void UnknownCharset_UsesFallback()
    {
        // 0xE9 is 'é' in both Latin-1 and Windows-1252.
        Assert.Equal("café", HeaderDecoder.DecodeEncodedWords("=?x-no-such-charset?Q?caf=E9?="));
    }

    [Fact]
    public void UsAsciiLabel_DecodesUtf8WhenValid()
    {
        string utf8 = B("us-ascii", Encoding.UTF8.GetBytes("naïve 한"));
        Assert.Equal("naïve 한", HeaderDecoder.DecodeEncodedWords(utf8));
        Assert.Equal("café", HeaderDecoder.DecodeEncodedWords("=?us-ascii?Q?caf=E9?="));
    }

    [Fact]
    public void DecodeRaw_Utf8VsFallback()
    {
        Assert.Equal("", HeaderDecoder.DecodeRaw(ReadOnlySpan<byte>.Empty));
        Assert.Equal("plain ascii", HeaderDecoder.DecodeRaw("plain ascii"u8));
        Assert.Equal("café 한국", HeaderDecoder.DecodeRaw(Encoding.UTF8.GetBytes("café 한국")));
        Assert.Equal("café", HeaderDecoder.DecodeRaw([(byte)'c', (byte)'a', (byte)'f', 0xE9]));
    }

    [Theory]
    [InlineData("ks_c_5601-1987", 949)]
    [InlineData("KS_C_5601-1987", 949)]
    [InlineData("euc-kr", 949)]
    [InlineData("cp949", 949)]
    [InlineData("x-sjis", 932)]
    [InlineData("shift-jis", 932)]
    [InlineData("Shift_JIS", 932)]
    [InlineData("utf8", 65001)]
    [InlineData("UTF-8", 65001)]
    [InlineData("\"utf-8\"", 65001)]
    [InlineData(" utf-8*en ", 65001)]
    [InlineData("latin1", 28591)]
    [InlineData("iso-8859-1", 28591)]
    [InlineData("windows-1252", 1252)]
    [InlineData("cp1252", 1252)]
    [InlineData("x-cp1250", 1250)]
    [InlineData("iso-8859-2", 28592)]
    [InlineData("koi8-r", 20866)]
    [InlineData("gb2312", 936)]
    [InlineData("big5", 950)]
    [InlineData("windows-1251", 1251)]
    [InlineData("iso-8859-15", 28605)]
    [InlineData("macintosh", 10000)]
    [InlineData("gb18030", 54936)]
    [InlineData("utf-16", 1200)]
    [InlineData("unicodeFFFE", 1201)]
    [InlineData("utf-32", 12000)]
    [InlineData("UTF-32BE", 12001)]
    [InlineData("x-unicode-2-0-utf-8", 65001)]
    public void GetEncoding_Aliases(string name, int codePage)
    {
        Assert.Equal(codePage, HeaderDecoder.GetEncoding(name).CodePage);
    }

    [Fact]
    public void GetEncoding_UnknownNames_DoNotThrowInternally()
    {
        // Hostile headers can carry thousands of distinct bogus charsets; resolving them must stay cheap.
        int thread = Environment.CurrentManagedThreadId;
        int exceptions = 0;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> handler = (_, _) =>
        {
            if (Environment.CurrentManagedThreadId == thread) exceptions++;
        };
        var fallback = Encoding.Latin1;
        var names = Enumerable.Range(0, 2000).Select(i => "x-bogus-" + i)
            .Concat(["utf-7", "cp12345", "cp1", "ibm9", "windows-65000"]).ToArray();
        var notFallback = new List<string>();
        AppDomain.CurrentDomain.FirstChanceException += handler;
        try
        {
            foreach (var name in names)
            {
                if (!ReferenceEquals(fallback, HeaderDecoder.GetEncoding(name, fallback))) notFallback.Add(name);
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= handler;
        }
        Assert.Empty(notFallback);
        Assert.Equal(0, exceptions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("x-no-such-charset")]
    [InlineData("utf-7")]
    [InlineData("cp99999")]
    [InlineData("bogus name with spaces")]
    public void GetEncoding_Unknown_ReturnsFallback(string? name)
    {
        var fallback = Encoding.GetEncoding(28592);
        Assert.Same(fallback, HeaderDecoder.GetEncoding(name, fallback));
    }

    [Fact]
    public void GetEncoding_UsAscii_IsUtf8WhenValidElseFallback()
    {
        var korean = Encoding.GetEncoding(949);
        foreach (var name in new[] { "us-ascii", "US-ASCII", "ascii", "unknown-8bit" })
        {
            var encoding = HeaderDecoder.GetEncoding(name, korean);
            Assert.Equal("é 한", encoding.GetString(Encoding.UTF8.GetBytes("é 한")));
            Assert.Equal("한국", encoding.GetString(korean.GetBytes("한국")));
            Assert.Equal("plain", encoding.GetString("plain"u8.ToArray()));
            Assert.Equal("plain"u8.ToArray(), encoding.GetBytes("plain"));
        }
    }

    [Fact]
    public void GetEncoding_IsThreadSafe()
    {
        string[] names = ["ks_c_5601-1987", "euc-kr", "x-sjis", "utf8", "latin1", "us-ascii", "windows-1250", "nope", "big5"];
        var results = new System.Collections.Concurrent.ConcurrentBag<(string, int)>();
        Parallel.For(0, 2000, i =>
        {
            string name = names[i % names.Length];
            var encoding = HeaderDecoder.GetEncoding(name, Encoding.Latin1);
            results.Add((name, encoding.CodePage));
            Assert.Equal("x", HeaderDecoder.DecodeEncodedWords($"=?{name}?Q?x?="));
        });
        foreach (var group in results.GroupBy(r => r.Item1))
            Assert.Single(group.Select(r => r.Item2).Distinct());
    }

    [Fact]
    public void Fuzz_RandomHeaders_NeverThrow()
    {
        var rng = new Random(77);
        string[] pieces = ["=?", "?=", "?Q?", "?B?", "utf-8", "_", "=E9", "=", "?", " ", "\t", "\r\n ", "abc", "한", "*en", "ks_c_5601-1987", "QUJD", "=?x?q?"];
        for (int i = 0; i < 5000; i++)
        {
            var sb = new StringBuilder();
            int n = rng.Next(1, 20);
            for (int k = 0; k < n; k++) sb.Append(pieces[rng.Next(pieces.Length)]);
            string decoded = HeaderDecoder.DecodeEncodedWords(sb.ToString());
            Assert.NotNull(decoded);
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FallbackEncodingCollection
{
    public const string Name = "HeaderDecoder.FallbackEncoding (global state)";
}

/// <summary>Tests that change the process-wide fallback; they run alone (no parallel tests can observe the change).</summary>
[Collection(FallbackEncodingCollection.Name)]
public sealed class HeaderDecoderFallbackTests
{
    static HeaderDecoderFallbackTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Fact]
    public void FallbackEncoding_IsUsedForInvalidUtf8()
    {
        var saved = HeaderDecoder.FallbackEncoding;
        try
        {
            HeaderDecoder.FallbackEncoding = Encoding.GetEncoding(1252);
            Assert.Equal("€ café", HeaderDecoder.DecodeRaw([0x80, (byte)' ', (byte)'c', (byte)'a', (byte)'f', 0xE9]));

            var korean = Encoding.GetEncoding(949);
            HeaderDecoder.FallbackEncoding = korean;
            Assert.Equal("안녕", HeaderDecoder.DecodeRaw(korean.GetBytes("안녕")));
            Assert.Equal("안녕", HeaderDecoder.DecodeEncodedWords("=?x-unknown-label?B?" + Convert.ToBase64String(korean.GetBytes("안녕")) + "?="));
            Assert.Same(korean, HeaderDecoder.GetEncoding(null));
            Assert.Equal("한글 ok", HeaderDecoder.DecodeRaw(Encoding.UTF8.GetBytes("한글 ok")));
        }
        finally
        {
            HeaderDecoder.FallbackEncoding = saved;
        }
    }

    [Fact]
    public void FallbackEncoding_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => HeaderDecoder.FallbackEncoding = null!);
    }
}
