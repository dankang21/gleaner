using System.Text;
using System.Text.Unicode;
using Gleaner.Core.Services;
using static Gleaner.Tests.Services.TestContent;
using PostProcessCharsets = Gleaner.Core.PostProcess.Charsets;

namespace Gleaner.Tests.Services;

/// <summary>
/// The fallback charset for 8-bit text: which encodings can decode 8-bit headers, labels that say nothing about 8-bit
/// text, and "us-ascii" decoding subjects, PAR2 names and zip names like the system code page.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class FallbackCharsetTests
{
    static FallbackCharsetTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static Encoding Cp949 => Encoding.GetEncoding(949);

    [Theory]
    [InlineData(1252, true)]
    [InlineData(949, true)]
    [InlineData(51949, true)]
    [InlineData(1200, false)]
    [InlineData(1201, false)]
    [InlineData(12000, false)]
    [InlineData(12001, false)]
    public void Only_encodings_that_read_ascii_as_ascii_can_decode_8bit_headers(int codePage, bool compatible)
    {
        Assert.Equal(compatible, CharsetFallback.IsAsciiCompatible(Encoding.GetEncoding(codePage)));
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    [InlineData("utf-32")]
    public void A_fallback_charset_that_cannot_decode_8bit_headers_is_replaced_with_a_warning(string name)
    {
        var resolved = CharsetFallback.Resolve(name, out string? warning);
        Assert.NotNull(warning);
        Assert.True(CharsetFallback.IsAsciiCompatible(resolved), resolved.WebName);
    }

    [Theory]
    [InlineData("us-ascii")]
    [InlineData("ASCII")]
    [InlineData("unknown-8bit")]
    [InlineData("x-unknown")]
    [InlineData("8bit")]
    public void A_fallback_label_that_says_nothing_about_8bit_text_decodes_like_the_system_code_page(string label)
    {
        // "[1회] 드라마": the first syllable is a valid UTF-8 pair, the rest is not.
        byte[] legacy = Cp949.GetBytes("[1회] 드라마");
        var system = CharsetFallback.SystemAnsi();

        var resolved = CharsetFallback.Resolve(label, out string? warning);

        Assert.Null(warning);
        Assert.Equal(system.WebName, resolved.WebName);
        Assert.Equal(system.GetString(legacy), resolved.GetString(legacy));
    }

    /// <summary>
    /// "us-ascii" typed as the fallback charset means "UTF-8, else the system code page" (CharsetFallback.Resolve). A
    /// legacy CP949 subject that is not valid UTF-8 decodes exactly as with the system code page, also when its first
    /// syllable happens to be a valid UTF-8 pair ("회" = C8 B8 = "ȸ").
    /// </summary>
    [Fact]
    public async Task A_us_ascii_fallback_decodes_a_legacy_subject_like_the_system_code_page()
    {
        const string name = "alt.test.usascii";
        await using var env = new SessionTestEnv();
        var cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        byte[] subject = cp949.GetBytes("[1회] 드라마 모음");
        Assert.False(Utf8.IsValid(subject));
        var raw = new MutableOverviewServer(name,
            OverviewLine(1, subject, "poster@example.com", BaseDate, "ascii1@test"), "211 1 1 1 " + name);
        env.Track(raw);

        var session = env.CreateSession(s => s.FallbackCharset = "us-ascii");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        string expected = CharsetFallback.SystemAnsi().GetString(subject);
        var post = Assert.Single(group.GetPostsSnapshot());
        Assert.True(string.Equals(expected, post.Subject, StringComparison.Ordinal),
            $"With FallbackCharset \"us-ascii\" the CP949 subject reads \"{post.Subject}\"; the system code page "
            + $"({CharsetFallback.SystemAnsi().WebName}) reads \"{expected}\".");
    }

    /// <summary>
    /// "us-ascii" (and "ascii") as the fallback charset mean the system code page for headers, yEnc and UU names,
    /// article bodies and NZB values (CharsetFallback.Resolve). Post-processing resolves the same setting on its own
    /// (Charsets.Resolve) and gets the same code page, so names in PAR2 files and zip archives read like the names in
    /// the headers and PAR2 verification finds the file under its name.
    /// </summary>
    [Theory]
    [InlineData("us-ascii")]
    [InlineData("ascii")]
    public void A_us_ascii_fallback_decodes_par2_and_zip_names_with_the_code_page_that_headers_use(string label)
    {
        byte[] name = Cp949.GetBytes("한글영화.rar");
        var headers = CharsetFallback.Resolve(label, out _);
        var names = PostProcessCharsets.Resolve(label);
        string fromHeader = headers.GetString(name);
        string fromPar2 = PostProcessCharsets.DecodeName(name, PostProcessCharsets.Strict(names));

        Assert.True(headers.CodePage == names.CodePage && string.Equals(fromHeader, fromPar2, StringComparison.Ordinal),
            $"FallbackCharset \"{label}\": headers and yEnc names use code page {headers.CodePage} ({headers.WebName}) and read the CP949 "
            + $"bytes as \"{fromHeader}\"; PAR2 and zip names use code page {names.CodePage} ({names.WebName}) and read them as \"{fromPar2}\".");
    }
}
