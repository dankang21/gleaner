using System.Diagnostics;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Filtering;

public sealed class QuickFilterTests
{
    internal static readonly DateTime Now = new(2025, 1, 31, 12, 0, 0, DateTimeKind.Utc);

    internal static PostItem Post(string subject, string from = "Poster <poster@example.com>", string? fileName = null,
        PostKind kind = PostKind.Binary, long bytes = 10_000_000, int totalParts = 1, int presentParts = 1,
        DateTime? date = null, PostFlags flags = PostFlags.None)
    {
        var item = new PostItem
        {
            Kind = kind,
            Subject = subject,
            From = from,
            FileName = fileName,
            TotalBytes = bytes,
            TotalParts = kind == PostKind.Binary ? totalParts : 0,
            DateUtc = date ?? Now.AddDays(-1),
            Flags = flags,
        };
        for (int p = 1; p <= presentParts; p++) item.Segments.Add(new BinarySegment(p, p, $"{p}@x", 100));
        return item;
    }

    [Fact]
    public void EmptyText_MatchesEverything()
    {
        foreach (var text in new[] { null, "", "   " })
        {
            var f = new QuickFilter(text) { ShowHidden = true };
            Assert.True(f.IsEmpty);
            Assert.Null(f.Error);
            Assert.Equal(text ?? "", f.Text);
            Assert.True(f.Matches(Post("anything"), Now));
            Assert.True(f.Matches(Post("text", kind: PostKind.Text), Now));
        }
    }

    [Fact]
    public void IsEmpty_IsFalseWhenAnyOptionFilters()
    {
        Assert.False(new QuickFilter().IsEmpty);   // hidden items are hidden by default
        Assert.False(new QuickFilter("x") { ShowHidden = true }.IsEmpty);
        Assert.False(new QuickFilter { ShowHidden = true, HideRead = true }.IsEmpty);
        Assert.False(new QuickFilter { ShowHidden = true, HideIncomplete = true }.IsEmpty);
        Assert.False(new QuickFilter { ShowHidden = true, BinariesOnly = true }.IsEmpty);
        Assert.False(new QuickFilter { ShowHidden = true, MinBytes = 1 }.IsEmpty);
        Assert.False(new QuickFilter { ShowHidden = true, MaxAgeDays = 1 }.IsEmpty);
        Assert.False(new QuickFilter("/[/") { ShowHidden = true }.IsEmpty);
    }

    [Fact]
    public void Words_AreAndedCaseInsensitiveAcrossSubjectFromAndFileName()
    {
        var item = Post("My.Show.S01E01.1080p [01/20] - \"show.part01.rar\" yEnc (1/100)", from: "Uploader <up@nowhere.example>",
            fileName: "show.part01.rar");
        Assert.True(new QuickFilter("show 1080P").Matches(item, Now));
        Assert.True(new QuickFilter("uploader S01E01").Matches(item, Now));      // From + Subject
        Assert.True(new QuickFilter("PART01.RAR nowhere").Matches(item, Now));   // FileName + From
        Assert.False(new QuickFilter("show 720p").Matches(item, Now));
        Assert.False(new QuickFilter("missing").Matches(item, Now));
    }

    [Fact]
    public void FileNameIsSearchedEvenWhenTheSubjectDiffers()
    {
        var item = Post("obfuscated subject", fileName: "Real.Name.mkv");
        Assert.True(new QuickFilter("real.name").Matches(item, Now));
        Assert.False(new QuickFilter("real.name").Matches(Post("obfuscated subject"), Now));
    }

    [Fact]
    public void MinusExcludes()
    {
        var hd = Post("Movie 1080p x264");
        var sd = Post("Movie 480p xvid");
        var f = new QuickFilter("movie -480p");
        Assert.True(f.Matches(hd, Now));
        Assert.False(f.Matches(sd, Now));
        Assert.False(new QuickFilter("-movie").Matches(hd, Now));
        Assert.True(new QuickFilter("-documentary").Matches(hd, Now));
        // A lone dash (while typing) and a dash inside a word are not exclusions.
        Assert.True(new QuickFilter("movie -").Matches(hd, Now));
        Assert.True(new QuickFilter("x-men").Matches(Post("X-Men 2000"), Now));
    }

    [Fact]
    public void QuotedPhrase_MatchesLiterally()
    {
        var item = Post("The Big Movie (2020) [01/10]");
        Assert.True(new QuickFilter("\"big movie\"").Matches(item, Now));
        Assert.False(new QuickFilter("\"movie big\"").Matches(item, Now));
        Assert.True(new QuickFilter("\"movie (2020)\" big").Matches(item, Now));
        Assert.False(new QuickFilter("-\"big movie\"").Matches(item, Now));
        Assert.True(new QuickFilter("\"big mov").Matches(item, Now));        // unclosed quote runs to the end
        Assert.True(new QuickFilter("\"\" big").Matches(item, Now));          // empty phrase ignored
    }

    [Fact]
    public void Regex_IsCaseInsensitiveAndUsesAllFields()
    {
        var item = Post("Show.S02E05.720p.HDTV", from: "someone@example.com", fileName: "show.s02e05.mkv");
        Assert.True(new QuickFilter("/s0[0-9]e0[1-5]/").Matches(item, Now));
        Assert.True(new QuickFilter("/^SHOW\\./").Matches(item, Now));
        Assert.True(new QuickFilter("/@example\\.com$/").Matches(item, Now));
        Assert.True(new QuickFilter("/\\.mkv$/").Matches(item, Now));
        Assert.False(new QuickFilter("/1080p/").Matches(item, Now));
        Assert.True(new QuickFilter("  /720p/  ").Matches(item, Now));
        // Lookarounds need the backtracking engine; still supported.
        Assert.True(new QuickFilter("/show(?=\\.s02)/").Matches(item, Now));
        Assert.Null(new QuickFilter("/show(?=\\.s02)/").Error);
    }

    [Fact]
    public void InvalidRegex_SetsErrorAndMatchesNothing()
    {
        foreach (var text in new[] { "/[unclosed/", "/(/", "/a{2,1}/", "/" + new string('a', 5000) + "/" })
        {
            var f = new QuickFilter(text) { ShowHidden = true };
            Assert.NotNull(f.Error);
            Assert.False(f.IsEmpty);
            Assert.False(f.Matches(Post("[unclosed ( a"), Now));
        }
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void RegexThatTimesOut_IsNoMatchAndGetsDisabled()
    {
        // Catastrophic backtracking (lookahead forces the backtracking engine).
        var f = new QuickFilter("/^(a+)+(?=b)/");
        var evil = Post(new string('a', 40) + "c", from: new string('a', 40) + "c", fileName: new string('a', 40) + "c");
        var sw = Stopwatch.StartNew();
        Assert.False(f.Matches(evil, Now));
        Assert.False(f.Matches(evil, Now));
        Assert.NotNull(f.Error);
        Assert.False(f.Matches(Post("aab"), Now));                      // disabled: matches nothing
        Assert.True(sw.Elapsed < TestTiming.Limit(5_000), $"took {sw.Elapsed}");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void LinearEngineRegex_DoesNotTimeOutOnPathologicalPattern()
    {
        var f = new QuickFilter("/^(a+)+$/");
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 200; i++) Assert.False(f.Matches(Post(new string('a', 5000) + "!"), Now));
        Assert.Null(f.Error);
        Assert.True(f.Matches(Post("aaaa"), Now));
        Assert.True(sw.Elapsed < TestTiming.Limit(5_000), $"took {sw.Elapsed}");
    }

    [Fact]
    public void EmptyRegex_MatchesEverything()
    {
        var f = new QuickFilter("//");
        Assert.Null(f.Error);
        Assert.True(f.Matches(Post("x"), Now));
    }

    [Fact]
    public void Options_ReadIncompleteBinariesSizeAgeHidden()
    {
        var read = Post("read", flags: PostFlags.Read);
        var incomplete = Post("incomplete", totalParts: 10, presentParts: 7);
        var text = Post("text", kind: PostKind.Text, bytes: 500);
        var small = Post("small", bytes: 1000);
        var old = Post("old", date: Now.AddDays(-31));
        var unknownDate = Post("unknown date", date: DateTime.MinValue);
        var hidden = Post("hidden", flags: PostFlags.Hidden);
        var normal = Post("normal");

        var all = new QuickFilter { ShowHidden = true };
        Assert.All(new[] { read, incomplete, text, small, old, unknownDate, hidden, normal }, p => Assert.True(all.Matches(p, Now)));

        Assert.False(new QuickFilter { HideRead = true }.Matches(read, Now));
        Assert.True(new QuickFilter { HideRead = true }.Matches(normal, Now));
        Assert.False(new QuickFilter { HideIncomplete = true }.Matches(incomplete, Now));
        Assert.True(new QuickFilter { HideIncomplete = true }.Matches(text, Now));
        Assert.False(new QuickFilter { BinariesOnly = true }.Matches(text, Now));
        Assert.True(new QuickFilter { BinariesOnly = true }.Matches(normal, Now));
        Assert.False(new QuickFilter { MinBytes = 5000 }.Matches(small, Now));
        Assert.True(new QuickFilter { MinBytes = 5000 }.Matches(normal, Now));
        Assert.False(new QuickFilter { MaxAgeDays = 30 }.Matches(old, Now));
        Assert.True(new QuickFilter { MaxAgeDays = 30 }.Matches(normal, Now));
        Assert.True(new QuickFilter { MaxAgeDays = 30 }.Matches(unknownDate, Now));
        Assert.False(new QuickFilter().Matches(hidden, Now));
        Assert.True(new QuickFilter { ShowHidden = true }.Matches(hidden, Now));

        // Options and text combine.
        var combined = new QuickFilter("normal") { HideRead = true, MinBytes = 5000 };
        Assert.True(combined.Matches(normal, Now));
        Assert.False(combined.Matches(small, Now));
    }

    [Fact]
    public void NullItem_DoesNotMatch() => Assert.False(new QuickFilter().Matches(null!, Now));

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void MatchingAMillionItems_IsFast()
    {
        var items = Enumerable.Range(0, 1000).Select(i => Post($"Release.{i} [01/20] - \"release.{i}.part01.rar\" yEnc (1/50)",
            fileName: $"release.{i}.part01.rar")).ToArray();
        var words = new QuickFilter("release part01 -sample");
        var regex = new QuickFilter("/release\\.\\d+\\.part0[1-3]/");
        int hits = 0;
        var sw = Stopwatch.StartNew();
        for (int round = 0; round < 500; round++)
        {
            foreach (var item in items)
            {
                if (words.Matches(item, Now)) hits++;
                if (regex.Matches(item, Now)) hits++;
            }
        }
        Assert.Equal(1_000_000, hits);
        Assert.True(sw.Elapsed < TestTiming.Limit(10_000), $"took {sw.Elapsed}");
    }
}
