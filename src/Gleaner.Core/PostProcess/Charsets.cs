using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Gleaner.Core.Decoding;

namespace Gleaner.Core.PostProcess;

/// <summary>
/// Character sets of text written by other programs. Names stored in PAR2 files and zip archives are decoded as DESIGN
/// ("Charsets") prescribes for file-name bytes: strict UTF-8, then the configured fallback charset
/// (AppSettings.FallbackCharset; empty = the system ANSI code page), then Windows-1252. Console tools write to a pipe in
/// the OEM code page of their (hidden) console.
/// </summary>
internal static partial class Charsets
{
    private static readonly Lazy<Encoding> s_systemDefault = new(CreateSystemDefault);
    private static readonly Lazy<Encoding> s_lastResort = new(() => Create(1252, strict: false) ?? Encoding.Latin1);
    private static readonly Lazy<Encoding> s_console = new(CreateConsoleEncoding);

    static Charsets() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>UTF-8 that throws on invalid bytes.</summary>
    public static Encoding StrictUtf8 { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The system ANSI code page (strict), or Windows-1252 when it cannot be used.</summary>
    public static Encoding SystemDefault => s_systemDefault.Value;

    /// <summary>Windows-1252 with replacement characters: decodes any byte sequence.</summary>
    public static Encoding LastResort => s_lastResort.Value;

    /// <summary>Encoding of console programs' redirected output (the system OEM code page; UTF-8 when that is 65001).</summary>
    public static Encoding ConsoleOutput => s_console.Value;

    /// <summary>
    /// The fallback encoding for an AppSettings.FallbackCharset value, strict (throws on bytes it cannot decode). Empty,
    /// unknown or unsuitable (UTF-16/32) names give <see cref="SystemDefault"/>, and so do the labels that say nothing
    /// about 8-bit bytes ("us-ascii", "ascii", "unknown-8bit", ...: the ones HeaderDecoder reads as "UTF-8, else the
    /// fallback"), as they do for headers, yEnc and UU names (CharsetFallback.Resolve): a name in a PAR2 file or an archive
    /// decodes as the same name in the post's subject. The Korean names ("euc-kr", "ks_c_5601-1987", "cp949", "uhc", ...)
    /// map to code page 949, a superset of EUC-KR.
    /// </summary>
    public static Encoding Resolve(string? charset)
    {
        string key = (charset ?? "").Trim().Trim('"', '\'').Trim().ToLowerInvariant();
        if (key.Length == 0 || key.Length > 64) return SystemDefault;
        if (HeaderDecoder.TryGetEncoding(key) is Utf8OrFallbackEncoding) return SystemDefault;
        int codePage = CodePageOf(key);
        Encoding? encoding = codePage > 0 ? Create(codePage, strict: true) : CreateByName(key);
        return encoding ?? SystemDefault;
    }

    /// <summary>A strict copy of <paramref name="fallback"/> for the decoding chain; null or unsuitable gives <see cref="SystemDefault"/>.</summary>
    public static Encoding Strict(Encoding? fallback)
    {
        if (fallback is null || !IsUsableFallback(fallback.CodePage)) return SystemDefault;
        if (fallback.DecoderFallback is DecoderExceptionFallback) return fallback;
        var copy = (Encoding)fallback.Clone();
        copy.DecoderFallback = DecoderFallback.ExceptionFallback;
        return copy;
    }

    /// <summary>
    /// Decodes name bytes: as UTF-8 when they are valid UTF-8, else with <paramref name="strictFallback"/> (see
    /// <see cref="Strict"/>) when it can decode them, else as Windows-1252.
    /// </summary>
    public static string DecodeName(ReadOnlySpan<byte> bytes, Encoding strictFallback)
    {
        if (bytes.IsEmpty) return "";
        if (Utf8.IsValid(bytes)) return Encoding.UTF8.GetString(bytes);
        try
        {
            return strictFallback.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return LastResort.GetString(bytes);
        }
    }

    /// <summary>The encodings tried in turn for a set of names: strict UTF-8, the strict fallback, Windows-1252.</summary>
    public static Encoding[] Chain(Encoding strictFallback) =>
        strictFallback.CodePage == Encoding.UTF8.CodePage ? [StrictUtf8, LastResort] : [StrictUtf8, strictFallback, LastResort];

    private static bool IsUsableFallback(int codePage) => codePage is not (1200 or 1201 or 12000 or 12001 or 65000);

    /// <summary>
    /// The code page for non-Unicode programs (GetACP, set by the system locale): what headers fall back to when no charset
    /// is configured and what the Options dialog names, not the regional format's (Korean Windows with an English (US)
    /// format still decodes names as code page 949). When that code page is UTF-8 (the "Beta: Use Unicode UTF-8" option)
    /// the regional format's ANSI code page is used, and Windows-1252 when neither can be used.
    /// </summary>
    internal static Encoding CreateSystemDefault()
    {
        foreach (int codePage in SystemCodePages())
        {
            if (codePage != 65001 && Create(codePage, strict: true) is { } encoding) return encoding;
        }
        return Create(1252, strict: true) ?? Encoding.Latin1;
    }

    private static IEnumerable<int> SystemCodePages()
    {
        int acp = 0;
        try
        {
            acp = (int)GetACP();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not Windows: the regional format decides.
        }
        yield return acp;

        int format;
        try
        {
            format = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            format = 1252;
        }
        if (format != acp) yield return format;
    }

    private static Encoding? Create(int codePage, bool strict)
    {
        if (codePage <= 0 || !IsUsableFallback(codePage)) return null;
        try
        {
            return strict
                ? Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ExceptionFallback)
                : Encoding.GetEncoding(codePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static Encoding? CreateByName(string name)
    {
        try
        {
            Encoding encoding = Encoding.GetEncoding(name, EncoderFallback.ReplacementFallback, DecoderFallback.ExceptionFallback);
            return IsUsableFallback(encoding.CodePage) ? encoding : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Code page of a charset alias that .NET does not resolve as DESIGN wants; 0 = let .NET resolve the name.</summary>
    private static int CodePageOf(string key) => key switch
    {
        "ks_c_5601-1987" or "ks_c_5601-1989" or "ks_c_5601" or "ks_c_5601_1987" or "ksc5601" or "ksc_5601" or "csksc56011987"
            or "iso-ir-149" or "korean" or "euc-kr" or "euckr" or "cseuckr" or "x-euc-kr" or "cp949" or "ms949" or "windows-949"
            or "x-windows-949" or "uhc" => 949,
        "x-sjis" or "shift-jis" or "shift_jis" or "sjis" or "x-shift-jis" or "x-shift_jis" or "ms_kanji" or "csshiftjis" or "cp932"
            or "ms932" or "windows-31j" or "windows-932" or "x-ms-cp932" => 932,
        "gbk" or "x-gbk" or "cp936" or "ms936" or "windows-936" or "gb2312" or "x-gb2312" or "csgb2312" or "euc-cn" or "x-euc-cn" => 936,
        "big5" or "big-5" or "x-big5" or "cn-big5" or "x-x-big5" or "csbig5" or "cp950" => 950,
        "utf8" or "utf-8" or "x-utf8" or "x-utf-8" => 65001,
        "latin1" or "latin-1" or "l1" or "iso-8859-1" or "iso8859-1" or "iso_8859-1" or "cp819" or "ibm819" => 28591,
        _ => NumberedCodePage(key),
    };

    /// <summary>"1252", "cp1252", "windows-1251", "ibm850", "x-cp1250" → code page; 0 when not of that form.</summary>
    private static int NumberedCodePage(string key)
    {
        ReadOnlySpan<char> s = key.AsSpan();
        if (s.StartsWith("x-", StringComparison.Ordinal)) s = s[2..];
        ReadOnlySpan<string> prefixes = ["windows-", "win-", "cp-", "cp", "ibm-", "ibm", "ms-", ""];
        foreach (string prefix in prefixes)
        {
            if (s.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(s[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int codePage)
                && codePage is > 0 and < 65536)
            {
                return codePage;
            }
        }
        return 0;
    }

    private static Encoding CreateConsoleEncoding()
    {
        try
        {
            int codePage = (int)GetOEMCP();
            if (codePage is 0 or 65001) return new UTF8Encoding(false);
            return Encoding.GetEncoding(codePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new UTF8Encoding(false);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetOEMCP();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetACP();
}
