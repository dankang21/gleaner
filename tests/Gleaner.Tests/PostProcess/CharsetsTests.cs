using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class CharsetsTests
{
    static CharsetsTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    private static readonly byte[] Western = [0x63, 0x61, 0x66, 0xE9, 0x2E, 0x74, 0x78, 0x74]; // "café.txt" in Windows-1252

    [Theory]
    [InlineData("ks_c_5601-1987", 949)]
    [InlineData("KS_C_5601-1987", 949)]
    [InlineData("euc-kr", 949)]
    [InlineData(" \"cp949\" ", 949)]
    [InlineData("uhc", 949)]
    [InlineData("windows-949", 949)]
    [InlineData("windows-1252", 1252)]
    [InlineData("cp1251", 1251)]
    [InlineData("x-cp1250", 1250)]
    [InlineData("shift_jis", 932)]
    [InlineData("utf-8", 65001)]
    [InlineData("iso-8859-2", 28592)]
    public void FallbackCharsetNames_AreResolved(string charset, int codePage) =>
        Assert.Equal(codePage, Charsets.Resolve(charset).CodePage);

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("no-such-charset")]
    [InlineData("utf-16")]
    [InlineData("utf-32")]
    [InlineData("utf-7")]
    public void EmptyUnknownOrUnsuitableNames_GiveTheSystemCodePage(string? charset) =>
        Assert.Same(Charsets.SystemDefault, Charsets.Resolve(charset));

    /// <summary>
    /// Labels that say nothing about 8-bit bytes mean the system code page here too, as they do for headers, yEnc and UU
    /// names (CharsetFallback.Resolve), not strict US-ASCII, which fails on every 8-bit byte and leaves PAR2 and zip names
    /// to Windows-1252 while the subject of the same post decodes with the system code page.
    /// </summary>
    [Theory]
    [InlineData("us-ascii")]
    [InlineData("ASCII")]
    [InlineData("\"us-ascii\"")]
    [InlineData("unknown-8bit")]
    [InlineData("x-user-defined")]
    [InlineData("646")]
    public void LabelsThatSayNothingAbout8BitBytes_GiveTheSystemCodePage(string charset) =>
        Assert.Same(Charsets.SystemDefault, Charsets.Resolve(charset));

    [Fact]
    public void ResolvedEncodings_AreStrict()
    {
        Assert.Throws<DecoderFallbackException>(() => Charsets.Resolve("euc-kr").GetString(Western));
        Assert.Throws<DecoderFallbackException>(() => Charsets.Strict(Encoding.GetEncoding(949)).GetString(Western));
        Assert.Same(Charsets.SystemDefault, Charsets.Strict(null));
        Assert.Same(Charsets.SystemDefault, Charsets.Strict(Encoding.Unicode));
    }

    [Fact]
    public void Names_AreDecodedAsUtf8_ThenTheFallback_ThenWindows1252()
    {
        Encoding korean = Charsets.Resolve("euc-kr");
        Assert.Equal("한글.txt", Charsets.DecodeName(Encoding.UTF8.GetBytes("한글.txt"), korean));
        Assert.Equal("한글.txt", Charsets.DecodeName(Encoding.GetEncoding(949).GetBytes("한글.txt"), korean));
        Assert.Equal("café.txt", Charsets.DecodeName(Western, korean));
        Assert.Equal("Don’t", Charsets.DecodeName(Encoding.GetEncoding(1252).GetBytes("Don’t"), Charsets.Resolve("windows-1252")));
        Assert.Equal("", Charsets.DecodeName([], korean));
    }

    [Fact]
    public void Chain_ListsStrictUtf8_TheFallback_AndWindows1252()
    {
        Encoding korean = Charsets.Resolve("euc-kr");
        Assert.Equal(new[] { 65001, 949, 1252 }, Charsets.Chain(korean).Select(e => e.CodePage));
        Assert.Equal(new[] { 65001, 1252 }, Charsets.Chain(Charsets.Resolve("utf-8")).Select(e => e.CodePage));
        Assert.Throws<DecoderFallbackException>(() => Charsets.Chain(korean)[0].GetString(Western));
        Assert.Equal("café.txt", Charsets.Chain(korean)[^1].GetString(Western));
    }

    [Fact]
    public void ConsoleOutput_DecodesAscii() =>
        Assert.Equal("Everything is Ok", Charsets.ConsoleOutput.GetString("Everything is Ok"u8));

    /// <summary>
    /// File names in PAR2 files and zip archives fall back to the same code page as headers (the code page for non-Unicode
    /// programs, which the Options dialog names), also when the regional format's ANSI code page differs from it.
    /// </summary>
    [Fact]
    public void SystemDefault_IsTheCodePageForNonUnicodePrograms_NotTheRegionalFormats()
    {
        int acp = (int)GetACP();
        // A regional format whose ANSI code page differs from the system locale's (e.g. Korean Windows, format English (US)).
        var culture = new CultureInfo(acp == 1252 ? "ko-KR" : "en-US");
        int expected = acp == 65001 ? culture.TextInfo.ANSICodePage : acp; // "Beta: Use Unicode UTF-8": the format's
        var saved = CultureInfo.CurrentCulture;
        Encoding encoding;
        try
        {
            CultureInfo.CurrentCulture = culture;
            encoding = Charsets.CreateSystemDefault();
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }

        Assert.Equal(expected, encoding.CodePage);
        Assert.IsType<DecoderExceptionFallback>(encoding.DecoderFallback); // strict, like every fallback of the chain
    }
}
