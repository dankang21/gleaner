using System.Text;
using Gleaner.Core.Common;

namespace Gleaner.Tests.Common;

public sealed class UnicodeTextTests
{
    private static string Nfd(string text) => text.Normalize(NormalizationForm.FormD);

    [Theory]
    [InlineData("드라마 01화.mkv")]
    [InlineData("Amélie Poulain")]
    [InlineData("Ångström ﬁ Œuvre")]
    [InlineData("がぎぐげご パピプペポ")]
    [InlineData("Ελληνικά άέή")]
    public void DecomposedText_BecomesPrecomposed(string precomposed)
    {
        string decomposed = Nfd(precomposed);
        string result = UnicodeText.ToNfc(decomposed);
        Assert.Equal(precomposed.Normalize(NormalizationForm.FormC), result);
        Assert.True(result.IsNormalized(NormalizationForm.FormC));
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain ASCII subject - \"file.part01.rar\" yEnc (1/100)")]
    [InlineData("[한글] 드라마 01화 「완결」 – “1080p”…")]
    [InlineData("中文 日本語のテキスト ｶﾀｶﾅ ＡＢＣ")]
    [InlineData("Ünïcödé Latin-1 ÀÉÎÕÜ ß ø")]
    [InlineData("emoji 😀 and math 𝔸")]
    [InlineData("Ελληνικά, кириллица, עברית")]
    public void PrecomposedText_IsReturnedAsTheSameInstance(string text)
    {
        Assert.Same(text, UnicodeText.ToNfc(text));
    }

    [Fact]
    public void NullStaysNull_AndInvalidUtf16IsKept()
    {
        Assert.Null(UnicodeText.ToNfc(null));
        foreach (string invalid in new[] { "\uD800", "a\uDC00b", "x\uD83D" + Nfd("é"), "\uDFFF\uD800" })
        {
            Assert.Same(invalid, UnicodeText.ToNfc(invalid));
        }
    }

    [Fact]
    public void ConjoiningJamo_AndCombiningMarks_AreNeverTakenForNfcWithoutTheFullCheck()
    {
        // Hangul jamo (L, V, T), combining marks, the kana sound marks, and a syllable followed by a trailing jamo.
        foreach (string text in new[] { "가", "각", "é", "が", "क़", "a⃝", "〮" })
        {
            Assert.False(UnicodeText.IsSurelyNfc(text), $"U+{(int)text[^1]:X4}");
        }
        Assert.Equal("각", UnicodeText.ToNfc("각"));   // 가 + ᆨ = 각
        Assert.Equal("が", UnicodeText.ToNfc("が"));   // か + ゙ = が
    }

    /// <summary>
    /// The fast path may only accept characters that are NFC on their own, do not reorder after a combining mark (canonical
    /// combining class 0) and never combine with a preceding character. Checked against the runtime's own normalization for
    /// every BMP character it accepts.
    /// </summary>
    [Fact]
    public void FastPath_AcceptsOnlyCharactersThatAreStableInNfc()
    {
        string[] starters = ["a", "A", "e", "o", "u", "ᄀ", "ᄒ", "가", "힣", "か", "カ", "う", "क", "େ", "ெ"];
        var failures = new List<string>();
        for (int code = 0; code <= 0xFFFF; code++)
        {
            char c = (char)code;
            if (char.IsSurrogate(c) || !UnicodeText.IsSurelyNfc([c])) continue;
            string single = c.ToString();
            if (!single.IsNormalized(NormalizationForm.FormC)) failures.Add($"U+{code:X4} alone");
            else if (!("ͅ" + single).IsNormalized(NormalizationForm.FormC)) failures.Add($"U+{code:X4} after a combining mark");
            else
            {
                foreach (string starter in starters)
                {
                    if ((starter + single).IsNormalized(NormalizationForm.FormC)) continue;
                    failures.Add($"U+{code:X4} after U+{(int)starter[0]:X4}");
                    break;
                }
            }
            if (failures.Count > 20) break;
        }
        Assert.Empty(failures);
    }

    [Fact]
    public void PrecomposedKoreanText_IsCheckedWithoutAllocating()
    {
        string text = "[한글자막] 드라마 제01화 「완결」 - 1080p.mkv";
        Assert.True(UnicodeText.IsSurelyNfc(text));
        Assert.Same(text, UnicodeText.ToNfc(text));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) UnicodeText.ToNfc(text);
        long afterNfc = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) UnicodeText.IsSurelyNfc(text);
        long afterCheck = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal((0L, 0L), (afterNfc - before, afterCheck - afterNfc));
    }
}
