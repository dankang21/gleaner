using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using static Gleaner.Tests.Filtering.QuickFilterTests;

namespace Gleaner.Tests.Filtering;

public sealed class FilterRuleEngineTests
{
    private const string Group = "alt.binaries.example";

    private static FilterRule Rule(FilterField field, string pattern, FilterAction action = FilterAction.Hide,
        string group = "*", string? color = null, bool enabled = true) => new()
    {
        Field = field,
        Pattern = pattern,
        Action = action,
        GroupPattern = group,
        Color = color,
        Enabled = enabled,
    };

    private static bool Hidden(FilterRuleEngine engine, PostItem item)
    {
        engine.Apply(item, Now);
        return item.HasFlag(PostFlags.Hidden);
    }

    [Fact]
    public void WildcardPatterns_AreAnchoredAndCaseInsensitive()
    {
        var engine = new FilterRuleEngine(new[] { Rule(FilterField.Subject, "*PASSWORD*") }, Group);
        Assert.True(engine.HasRules);
        Assert.True(Hidden(engine, Post("Movie - password protected - yEnc (1/2)")));
        Assert.False(Hidden(engine, Post("Movie yEnc (1/2)")));

        var exact = new FilterRuleEngine(new[] { Rule(FilterField.Subject, "spam") }, Group);
        Assert.True(Hidden(exact, Post("SPAM")));
        Assert.False(Hidden(exact, Post("more spam here")));

        var question = new FilterRuleEngine(new[] { Rule(FilterField.FileName, "file?.r??") }, Group);
        Assert.True(Hidden(question, Post("x", fileName: "File1.R01")));
        Assert.False(Hidden(question, Post("x", fileName: "file12.r01")));

        // Regex metacharacters in a wildcard are literal.
        var literal = new FilterRuleEngine(new[] { Rule(FilterField.Subject, "a.b (1+1)*") }, Group);
        Assert.True(Hidden(literal, Post("a.b (1+1) yEnc")));
        Assert.False(Hidden(literal, Post("aXb (11) yEnc")));
    }

    [Fact]
    public void RegexPatterns_Work()
    {
        var engine = new FilterRuleEngine(new[] { Rule(FilterField.From, "/@(spam|junk)\\.example$/") }, Group);
        Assert.True(Hidden(engine, Post("x", from: "Bot <bot@SPAM.example>".TrimEnd('>'))));
        Assert.False(Hidden(engine, Post("x", from: "friend@good.example")));
        var unanchored = new FilterRuleEngine(new[] { Rule(FilterField.Subject, "/x26[45]/") }, Group);
        Assert.True(Hidden(unanchored, Post("Movie.1080p.x265-GRP")));
    }

    [Fact]
    public void FileNameRule_DoesNotMatchItemsWithoutFileName()
    {
        var engine = new FilterRuleEngine(new[] { Rule(FilterField.FileName, "*") }, Group);
        Assert.True(Hidden(engine, Post("x", fileName: "a.exe")));
        Assert.False(Hidden(engine, Post("text", kind: PostKind.Text)));
    }

    [Theory]
    [InlineData(">100", 150.0, true)]
    [InlineData(">100", 100.0, false)]
    [InlineData(">=100", 100.0, true)]
    [InlineData("<5", 4.9, true)]
    [InlineData("<5", 5.0, false)]
    [InlineData("<=5", 5.0, true)]
    [InlineData("=0", 0.0, true)]
    [InlineData("== 0", 0.5, false)]
    [InlineData("!=0", 0.5, true)]
    [InlineData("10-20", 15.0, true)]
    [InlineData("10-20", 20.0, true)]
    [InlineData("20-10", 10.0, true)]
    [InlineData("10 - 20", 21.0, false)]
    [InlineData(" > 1.5 GB", 2000.0, true)]
    [InlineData(">1.5GB", 1000.0, false)]
    [InlineData("<512kb", 0.25, true)]
    [InlineData("1-2GB", 1500.0, true)]
    [InlineData("42", 42.0, true)]
    public void SizeMB_Comparisons(string pattern, double sizeMb, bool hidden)
    {
        var engine = new FilterRuleEngine(new[] { Rule(FilterField.SizeMB, pattern) }, Group);
        Assert.True(engine.HasRules);
        var item = Post("x", bytes: (long)(sizeMb * 1024 * 1024));
        Assert.Equal(hidden, Hidden(engine, item));
    }

    [Fact]
    public void CompletePercent_AndAgeDays()
    {
        var incomplete = new FilterRuleEngine(new[] { Rule(FilterField.CompletePercent, "<100%") }, Group);
        Assert.True(Hidden(incomplete, Post("x", totalParts: 10, presentParts: 9)));
        Assert.False(Hidden(incomplete, Post("x", totalParts: 10, presentParts: 10)));
        Assert.False(Hidden(incomplete, Post("text", kind: PostKind.Text)));

        var old = new FilterRuleEngine(new[] { Rule(FilterField.AgeDays, ">30") }, Group);
        Assert.True(Hidden(old, Post("x", date: Now.AddDays(-31))));
        Assert.False(Hidden(old, Post("x", date: Now.AddDays(-30.5))));   // 30 whole days, as displayed
        Assert.False(Hidden(old, Post("x", date: Now.AddDays(-1))));
        Assert.False(Hidden(old, Post("x", date: DateTime.MinValue)));     // unknown date never matches
        Assert.False(Hidden(old, Post("x", date: Now.AddDays(3))));       // clock skew: age 0

        var today = new FilterRuleEngine(new[] { Rule(FilterField.AgeDays, "=0d") }, Group);
        Assert.True(Hidden(today, Post("x", date: Now.AddHours(-5))));
    }

    [Fact]
    public void GroupScoping()
    {
        var rules = new[]
        {
            Rule(FilterField.Subject, "*a*", group: "alt.binaries.*"),
            Rule(FilterField.Subject, "*b*", group: "ALT.BINARIES.EXAMPLE"),
            Rule(FilterField.Subject, "*c*", group: "alt.binaries.other"),
            Rule(FilterField.Subject, "*d*", group: "/^alt\\.binaries\\.(ex|in)ample$/"),
            Rule(FilterField.Subject, "*e*", group: ""),
        };
        var engine = new FilterRuleEngine(rules, Group);
        Assert.True(Hidden(engine, Post("a")));
        Assert.True(Hidden(engine, Post("b")));
        Assert.False(Hidden(engine, Post("c")));
        Assert.True(Hidden(engine, Post("d")));
        Assert.True(Hidden(engine, Post("e")));

        var other = new FilterRuleEngine(rules, "comp.lang.c");
        Assert.True(other.HasRules);   // the "" group rule applies everywhere
        Assert.False(Hidden(other, Post("a")));
        Assert.True(Hidden(other, Post("e")));

        Assert.False(new FilterRuleEngine(new[] { Rule(FilterField.Subject, "*", group: "alt.binaries.other") }, Group).HasRules);
    }

    [Fact]
    public void HideAndHighlight_SetBothFlagsAndTheFirstHighlightColorWins()
    {
        var rules = new[]
        {
            Rule(FilterField.Subject, "*sample*", FilterAction.Hide),
            Rule(FilterField.Subject, "*1080p*", FilterAction.Highlight, color: "#00A000"),
            Rule(FilterField.Subject, "*x264*", FilterAction.Highlight, color: "#C00000"),
            Rule(FilterField.Subject, "*remux*", FilterAction.Highlight),
        };
        var engine = new FilterRuleEngine(rules, Group);

        var both = Post("Movie 1080p x264 sample");
        engine.Apply(both, Now);
        Assert.True(both.HasFlag(PostFlags.Hidden));
        Assert.True(both.HasFlag(PostFlags.Highlighted));
        Assert.Equal("#00A000", engine.GetHighlightColor(both));

        var second = Post("Movie 720p x264");
        engine.Apply(second, Now);
        Assert.False(second.HasFlag(PostFlags.Hidden));
        Assert.Equal("#C00000", engine.GetHighlightColor(second));

        var defaultColor = Post("Movie REMUX");
        engine.Apply(defaultColor, Now);
        Assert.True(defaultColor.HasFlag(PostFlags.Highlighted));
        Assert.Null(engine.GetHighlightColor(defaultColor));

        // Re-applying after the item changed clears flags and the stored color.
        both.Subject = "Movie 720p";
        engine.Apply(both, Now);
        Assert.False(both.HasFlag(PostFlags.Hidden));
        Assert.False(both.HasFlag(PostFlags.Highlighted));
        Assert.Null(engine.GetHighlightColor(both));

        // Other flags are preserved.
        var read = Post("Movie 1080p", flags: PostFlags.Read | PostFlags.Queued);
        engine.Apply(read, Now);
        Assert.True(read.IsRead);
        Assert.True(read.HasFlag(PostFlags.Queued));
    }

    [Fact]
    public void NoRules_ClearsFlags()
    {
        var engine = new FilterRuleEngine(Array.Empty<FilterRule>(), Group);
        Assert.False(engine.HasRules);
        var item = Post("x", flags: PostFlags.Hidden | PostFlags.Highlighted | PostFlags.Read);
        engine.Apply(item, Now);
        Assert.Equal(PostFlags.Read, item.Flags);
        Assert.Null(engine.GetHighlightColor(item));
        Assert.False(new FilterRuleEngine(null!, null!).HasRules);
    }

    [Fact]
    public void DisabledAndInvalidRules_AreSkippedWithoutThrowing()
    {
        var rules = new FilterRule[]
        {
            Rule(FilterField.Subject, "*", enabled: false),
            Rule(FilterField.Subject, "/[unclosed/"),
            Rule(FilterField.Subject, ""),
            Rule(FilterField.Subject, "   "),
            Rule(FilterField.SizeMB, "big"),
            Rule(FilterField.SizeMB, ">"),
            Rule(FilterField.SizeMB, ">1.5PB"),
            Rule(FilterField.CompletePercent, "<100MB"),
            Rule(FilterField.AgeDays, "NaN"),
            Rule(FilterField.AgeDays, ">1e5"),
            Rule(FilterField.Subject, "*", group: "/[bad/"),
            Rule((FilterField)99, "*"),
            new FilterRule { Field = FilterField.Subject, Pattern = "*", Action = (FilterAction)42 },
            new FilterRule { Field = FilterField.Subject, Pattern = null!, GroupPattern = null! },
            null!,
        };
        var engine = new FilterRuleEngine(rules, Group);
        Assert.False(engine.HasRules);
        var item = Post("anything");
        engine.Apply(item, Now);
        Assert.Equal(PostFlags.None, item.Flags);
    }

    [Fact]
    public void RulesAreSnapshottedAtConstruction()
    {
        var rule = Rule(FilterField.Subject, "*spam*");
        var engine = new FilterRuleEngine(new[] { rule }, Group);
        rule.Pattern = "*nothing*";
        rule.Enabled = false;
        Assert.True(Hidden(engine, Post("spam spam")));
    }

    [Fact]
    public void SlowRegexRule_TimesOutAsNoMatchAndIsDisabled()
    {
        var engine = new FilterRuleEngine(new[] { Rule(FilterField.Subject, "/^(a+)+(?=b)/") }, Group);
        Assert.True(engine.HasRules);
        var evil = Post(new string('a', 40) + "c");
        for (int i = 0; i < 5; i++) Assert.False(Hidden(engine, evil));
        Assert.False(Hidden(engine, Post("aaab")));   // disabled after repeated timeouts
    }

    [Fact]
    public void GetHighlightColor_IsEvaluatedOnDemand_AndChangesNoFlags()
    {
        var engine = new FilterRuleEngine(new[]
        {
            Rule(FilterField.Subject, "*sample*", FilterAction.Hide),
            Rule(FilterField.AgeDays, ">30", FilterAction.Highlight, color: "#808080"),
            Rule(FilterField.Subject, "*1080p*", FilterAction.Highlight, color: "#00A000"),
            Rule(FilterField.Subject, "*remux*", FilterAction.Highlight),
        }, Group);

        // Never applied: the color follows from the rules alone, and the post's flags stay as they are.
        var post = Post("Movie 1080p sample", date: Now.AddDays(-2));
        Assert.Equal("#00A000", engine.GetHighlightColor(post, Now));
        Assert.Equal(PostFlags.None, post.Flags);

        // The first matching highlight rule decides, at the given time (the same rule Apply would pick).
        Assert.Equal("#808080", engine.GetHighlightColor(post, Now.AddDays(40)));
        engine.Apply(post, Now.AddDays(40));
        Assert.True(post.HasFlag(PostFlags.Highlighted) && post.HasFlag(PostFlags.Hidden));

        // It reflects the post as it is now, not as it was when it was last applied.
        post.Subject = "Movie REMUX";
        Assert.Null(engine.GetHighlightColor(post, Now));     // highlighted with the default color
        post.Subject = "Movie 720p";
        Assert.Null(engine.GetHighlightColor(post, Now));     // not highlighted at all
        Assert.Null(engine.GetHighlightColor(null!, Now));
    }

    [Fact]
    public void ColoredHighlightRules_KeepNoStatePerPost()
    {
        const int Posts = 50_000;
        var engine = new FilterRuleEngine(new[] { Rule(FilterField.SizeMB, ">100", FilterAction.Highlight, color: "#FFE0E0") }, Group);
        var items = new PostItem[Posts];
        for (int i = 0; i < items.Length; i++) items[i] = new PostItem { Subject = "big", TotalBytes = 200L << 20 };
        engine.Apply(new PostItem { TotalBytes = 200L << 20 }, Now);

        int wrongColors = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var item in items) engine.Apply(item, Now);
        foreach (var item in items)
        {
            if (!string.Equals(engine.GetHighlightColor(item, Now), "#FFE0E0", StringComparison.Ordinal)) wrongColors++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, wrongColors);
        Assert.All(items, item => Assert.True(item.HasFlag(PostFlags.Highlighted)));
        Assert.True(allocated < 64 * 1024, $"applying a colored rule to {Posts:N0} posts allocated {allocated:N0} bytes");
    }

    [Fact]
    public void Apply_IsSafeFromSeveralThreads()
    {
        var engine = new FilterRuleEngine(new[]
        {
            Rule(FilterField.Subject, "*even*", FilterAction.Highlight, color: "#111111"),
            Rule(FilterField.Subject, "*odd*", FilterAction.Hide),
        }, Group);
        var items = Enumerable.Range(0, 20_000).Select(i => Post(i % 2 == 0 ? $"even {i}" : $"odd {i}")).ToArray();
        Parallel.ForEach(items, item => engine.Apply(item, Now));
        for (int i = 0; i < items.Length; i++)
        {
            bool even = i % 2 == 0;
            Assert.Equal(even, items[i].HasFlag(PostFlags.Highlighted));
            Assert.Equal(!even, items[i].HasFlag(PostFlags.Hidden));
            Assert.Equal(even ? "#111111" : null, engine.GetHighlightColor(items[i]));
        }
    }
}
