using System.Text;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using static Gleaner.Tests.Filtering.QuickFilterTests;

namespace Gleaner.Tests.Filtering;

/// <summary>
/// Text posted from a Mac arrives decomposed (NFD: Hangul as conjoining jamo, accents as combining marks); the Korean IME
/// and Windows keyboards type precomposed text (NFC). The quick filter and the rules must find the one with the other.
/// </summary>
public sealed class DecomposedTextFilterTests
{
    private const string Drama = "드라마";            // as the IME types it (NFC)
    private const string Amelie = "Amélie";           // precomposed é

    private static string Nfd(string text) => text.Normalize(NormalizationForm.FormD);

    private static PostItem MacPost() =>
        Post("\"" + Nfd(Drama + " 01화.mkv") + "\" yEnc (1/1)", from: Nfd("김철수 <kim@example.com>"),
            fileName: Nfd(Drama + " 01화.mkv"));

    [Fact]
    public void QuickFilter_TypedHangul_FindsPostsWhoseTextArrivedDecomposed()
    {
        var post = MacPost();
        Assert.NotEqual(Drama, Nfd(Drama));

        Assert.True(new QuickFilter(Drama).Matches(post, Now));
        Assert.True(new QuickFilter("\"" + Drama + " 01화\"").Matches(post, Now));
        Assert.True(new QuickFilter("김철수").Matches(post, Now));
        Assert.True(new QuickFilter("/" + Drama + @"\s+01화/").Matches(post, Now));
        Assert.False(new QuickFilter("-" + Drama).Matches(post, Now));

        // Text pasted from a Mac (decomposed) finds it too, and finds precomposed posts.
        Assert.True(new QuickFilter(Nfd(Drama)).Matches(post, Now));
        Assert.True(new QuickFilter(Nfd(Drama)).Matches(Post(Drama + " 02화 yEnc (1/1)"), Now));
        Assert.Equal(Nfd(Drama), new QuickFilter(Nfd(Drama)).Text);   // the text itself is kept as typed
    }

    [Fact]
    public void Rules_InEitherForm_MatchTextInEitherForm()
    {
        var mac = MacPost();
        var windows = Post("\"" + Drama + " 02화.mkv\" yEnc (1/1)", fileName: Drama + " 02화.mkv");
        foreach (string pattern in new[] { "*" + Drama + "*", "*" + Nfd(Drama) + "*", "/" + Drama + "/", "/" + Nfd(Drama) + "/" })
        {
            var subject = new FilterRuleEngine(new[] { new FilterRule { Field = FilterField.Subject, Pattern = pattern, Action = FilterAction.Highlight } },
                "alt.binaries.korean");
            var fileName = new FilterRuleEngine(new[] { new FilterRule { Field = FilterField.FileName, Pattern = pattern, Action = FilterAction.Hide } },
                "alt.binaries.korean");
            foreach (var post in new[] { mac, windows })
            {
                subject.Apply(post, Now);
                Assert.True(post.HasFlag(PostFlags.Highlighted), $"{pattern} / {post.Subject}");
                fileName.Apply(post, Now);
                Assert.True(post.HasFlag(PostFlags.Hidden), $"{pattern} / {post.FileName}");
            }
        }

        var from = new FilterRuleEngine(new[] { new FilterRule { Field = FilterField.From, Pattern = "김철수*", Action = FilterAction.Hide } }, "a.b");
        from.Apply(mac, Now);
        Assert.True(mac.HasFlag(PostFlags.Hidden));
    }

    [Fact]
    public void AccentedLatin_InEitherForm_MatchesTheOther()
    {
        var mac = Post(Nfd(Amelie) + " (2001) yEnc (1/1)");
        Assert.True(new QuickFilter(Amelie.ToLowerInvariant()).Matches(mac, Now));
        Assert.True(new QuickFilter(Nfd(Amelie)).Matches(Post(Amelie + " (2001) yEnc (1/1)"), Now));

        var rule = new FilterRuleEngine(new[] { new FilterRule { Field = FilterField.Subject, Pattern = Nfd(Amelie) + "*", Action = FilterAction.Hide } }, "a.b");
        var windows = Post(Amelie + " (2001) yEnc (1/1)");
        rule.Apply(windows, Now);
        rule.Apply(mac, Now);
        Assert.True(windows.HasFlag(PostFlags.Hidden) && mac.HasFlag(PostFlags.Hidden));
    }

    [Fact]
    public void GroupPatterns_InEitherForm_MatchTheGroupName()
    {
        var rule = new FilterRule { Field = FilterField.Subject, Pattern = "*", GroupPattern = Nfd("alt.한국.*"), Action = FilterAction.Hide };
        Assert.True(new FilterRuleEngine(new[] { rule }, "alt.한국.binaries").HasRules);
        Assert.True(new FilterRuleEngine(new[] { rule }, Nfd("alt.한국.binaries")).HasRules);
        Assert.False(new FilterRuleEngine(new[] { rule }, "alt.binaries").HasRules);
    }
}
