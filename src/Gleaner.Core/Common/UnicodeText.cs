using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Gleaner.Core.Common;

/// <summary>
/// Unicode normalization of text that is shown, searched and filtered. Text from the network keeps the form its poster's
/// system wrote: macOS writes Hangul as conjoining jamo and accented letters as base letter plus combining mark (NFD),
/// while Windows and its IMEs type precomposed characters (NFC). Ordinal comparisons and regular expressions see the two
/// forms as different text, so what a user types would never find a name posted from a Mac; such text is therefore kept
/// and compared in NFC.
/// </summary>
public static class UnicodeText
{
    /// <summary>
    /// U+0000-U+02FF: ASCII, Latin-1 and the other precomposed Latin letters and modifiers, up to the combining marks.
    /// A <see cref="SearchValues{T}"/> rather than <c>IndexOfAnyExceptInRange&lt;char&gt;</c>, whose unoptimized (tier-0)
    /// code boxes its arguments on every call: this check runs for the subject, sender and file name of every header.
    /// </summary>
    private static readonly SearchValues<char> BelowCombiningMarks = SearchValues.Create(CharRange('\u0000', '\u02FF'));

    /// <summary>
    /// The NFC (canonical composition) form of <paramref name="text"/>: the same instance when it already is NFC (the usual
    /// case, recognized without allocating), else a normalized copy. Null stays null. Text that cannot be normalized
    /// (invalid UTF-16 such as a lone surrogate) is returned unchanged.
    /// </summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? ToNfc(string? text)
    {
        if (string.IsNullOrEmpty(text) || IsSurelyNfc(text)) return text;
        try
        {
            return text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Invalid code points (lone surrogates) cannot be normalized; such text is kept and compared as it is.
            return text;
        }
    }

    /// <summary>
    /// True when every character is one that is NFC on its own and never combines with what precedes it
    /// (NFC_Quick_Check=Yes, canonical combining class 0), which makes the whole text NFC: everything below U+0300
    /// (ASCII, Latin-1 and the other precomposed Latin letters; combining marks start at U+0300), Hangul syllables and
    /// compatibility jamo, CJK ideographs, kana, fullwidth forms and common punctuation. False means "not known": combining
    /// marks, conjoining jamo, surrogates and everything else are left to the full check.
    /// </summary>
    internal static bool IsSurelyNfc(ReadOnlySpan<char> text)
    {
        int i = text.IndexOfAnyExcept(BelowCombiningMarks);
        if (i < 0) return true;
        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= '\u0300' && !IsStableStarter(c)) return false;
        }
        return true;
    }

    private static bool IsStableStarter(char c) =>
        c is (>= '\uAC00' and <= '\uD7A3')    // Hangul syllables
            or (>= '\u4E00' and <= '\u9FFF')  // CJK unified ideographs
            or (>= '\u3400' and <= '\u4DBF')  // CJK unified ideographs extension A
            or (>= '\u3131' and <= '\u318E')  // Hangul compatibility jamo
            or (>= '\u3041' and <= '\u3096')  // Hiragana (not the combining sound marks U+3099, U+309A)
            or (>= '\u30A1' and <= '\u30FA')  // Katakana
            or (>= '\u3000' and <= '\u3029')  // CJK symbols and punctuation (not the tone marks U+302A-U+302F)
            or (>= '\uFF01' and <= '\uFFEE')  // Halfwidth and fullwidth forms
            or (>= '\u2010' and <= '\u2027'); // Dashes, quotation marks, bullets, ellipsis (not U+2000, U+2001)

    private static string CharRange(char first, char last) =>
        string.Create(last - first + 1, first, static (chars, start) =>
        {
            for (int i = 0; i < chars.Length; i++) chars[i] = (char)(start + i);
        });
}
