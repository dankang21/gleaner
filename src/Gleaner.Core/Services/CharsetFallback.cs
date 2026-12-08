using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Core.Services;

/// <summary>Resolves <c>AppSettings.FallbackCharset</c> into the encoding used for raw 8-bit headers.</summary>
internal static partial class CharsetFallback
{
    /// <summary>Unique instance passed as "fallback" to recognise names HeaderDecoder does not know.</summary>
    private static readonly Encoding Unknown = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// ASCII text a fallback must decode unchanged: every printable character, and sequences that UTF-7 ("+...-") and
    /// HZ ("~{...~}") read as shifts.
    /// </summary>
    private static readonly string[] AsciiProbes =
    [
        string.Create(95, 0, static (span, _) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = (char)(' ' + i);
        }),
        "a+AGE-b",
        "x~{AB~}y",
    ];

    /// <summary>
    /// Empty → the system ANSI code page; otherwise the named charset. Labels that say nothing about 8-bit text
    /// ("us-ascii", "unknown-8bit", ...) mean "UTF-8, else the system code page", and the header decoders try strict UTF-8
    /// first anyway: they give the system ANSI code page. An unknown name, or a charset that cannot decode 8-bit header
    /// bytes (UTF-16/32 such as "unicode", UTF-7, EBCDIC, ... anything that does not read ASCII as ASCII), gives the
    /// system ANSI code page and a <paramref name="warning"/> for the log.
    /// </summary>
    public static Encoding Resolve(string? charset, out string? warning)
    {
        warning = null;
        var system = SystemAnsi();
        if (string.IsNullOrWhiteSpace(charset)) return system;

        string name = charset.Trim();
        if (ReferenceEquals(HeaderDecoder.GetEncoding(name, Unknown), Unknown))
        {
            warning = $"Unknown fallback charset \"{name}\"; using the system code page ({system.WebName}).";
            return system;
        }
        // What reaches the fallback is never valid UTF-8, so "UTF-8 up to the first invalid byte, then the system code
        // page" would only garble the start of legacy text that happens to look like UTF-8.
        var encoding = HeaderDecoder.GetEncoding(name, system);
        if (encoding is Utf8OrFallbackEncoding) return system;
        if (!IsAsciiCompatible(encoding))
        {
            warning = $"The fallback charset \"{name}\" ({encoding.WebName}) cannot decode 8-bit headers; using the system code page ({system.WebName}).";
            return system;
        }
        return encoding;
    }

    /// <summary>
    /// True when <paramref name="encoding"/> decodes ASCII bytes as the same ASCII text, as every charset that 8-bit
    /// headers come in does (single-byte code pages, EUC, Shift_JIS, GBK, Big5, UTF-8). False for UTF-16/32, UTF-7, HZ,
    /// EBCDIC and the like: with such a fallback every subject with one 8-bit byte would turn into garbage.
    /// </summary>
    public static bool IsAsciiCompatible(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        if (encoding.CodePage is 1200 or 1201 or 12000 or 12001 or 65000) return false;
        try
        {
            foreach (string probe in AsciiProbes)
            {
                if (!string.Equals(encoding.GetString(Encoding.ASCII.GetBytes(probe)), probe, StringComparison.Ordinal)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The Windows code page for non-Unicode programs (GetACP, set by the system locale; what the Options dialog names),
    /// not the regional format's: Korean Windows with an English (US) format still decodes as code page 949. When that
    /// code page is Unicode (the "Beta: Use Unicode UTF-8" option) the regional format's ANSI code page is used, and
    /// Windows-1252 when neither can decode 8-bit headers.
    /// </summary>
    public static Encoding SystemAnsi()
    {
        foreach (int codePage in SystemCodePages())
        {
            if (codePage <= 0 || codePage is 1200 or 1201 or 12000 or 12001 or 65000 or 65001) continue;
            string digits = codePage.ToString(CultureInfo.InvariantCulture);
            var encoding = HeaderDecoder.GetEncoding("windows-" + digits, Unknown);
            if (ReferenceEquals(encoding, Unknown)) encoding = HeaderDecoder.GetEncoding("cp" + digits, Unknown);
            if (!ReferenceEquals(encoding, Unknown) && IsAsciiCompatible(encoding)) return encoding;
        }
        var western = HeaderDecoder.GetEncoding("windows-1252", Unknown);
        return ReferenceEquals(western, Unknown) ? Encoding.Latin1 : western;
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

    [LibraryImport("kernel32.dll")]
    private static partial uint GetACP();
}
