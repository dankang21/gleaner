using Gleaner.Core.Binaries;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Binaries;

/// <summary>
/// How the posts of BinaryCollector and SubjectParser form sets (poster plus SetKey) and what the sets are named
/// (SubjectParser.GetTitle and StripExtensions), checked through the test helper <see cref="PostSetBuilder"/>.
/// </summary>
public sealed class PostSetBuilderTests
{
    private static readonly DateTime T0 = new(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private static List<PostItem> Collect(params (string Subject, string From, int Parts, int Present, DateTime Date)[] posts)
    {
        var c = new BinaryCollector();
        long n = 1;
        foreach (var p in posts)
        {
            for (int part = 1; part <= p.Present; part++)
            {
                c.Add(new ArticleHeader
                {
                    Number = n++,
                    Subject = p.Subject.Replace("{p}", part.ToString()).Replace("{t}", p.Parts.ToString()),
                    From = p.From,
                    Bytes = 1000,
                    DateUtc = p.Date,
                    MessageId = $"{n}@x",
                });
            }
        }
        return c.Items.ToList();
    }

    [Fact]
    public void FilesOfASet_AreGroupedOrderedAndSummarized()
    {
        var items = Collect(
            ("My.Release [03/04] - \"my.release.part3.rar\" yEnc ({p}/{t})", "a@x", 3, 3, T0.AddHours(3)),
            ("Unrelated post", "c@x", 1, 1, T0),
            ("My.Release [01/04] - \"my.release.part1.rar\" yEnc ({p}/{t})", "a@x", 5, 4, T0.AddHours(1)),
            ("My.Release [04/04] - \"my.release.par2\" yEnc ({p}/{t})", "a@x", 1, 1, T0.AddHours(4)),
            ("My.Release [02/04] - \"my.release.part2.rar\" yEnc ({p}/{t})", "a@x", 5, 5, T0.AddHours(2)),
            ("My.Release [01/04] - \"my.release.part1.rar\" yEnc ({p}/{t})", "b@x", 2, 2, T0.AddHours(9)));

        var sets = PostSetBuilder.Build(items);
        Assert.Equal(3, sets.Count);

        var release = sets[0];
        Assert.Equal("a@x", release.From);
        Assert.Equal("My.Release", release.Name);
        Assert.Equal("a@x\nMy.Release [*/4] - \"*\" yEnc", release.Key);
        Assert.Equal(new[] { 1, 2, 3, 4 }, release.Files.Select(f => f.FileIndex));
        Assert.Equal(4, release.ExpectedFiles);
        Assert.Equal(3, release.CompleteFiles);   // part1 has 4 of 5 parts
        Assert.True(release.HasPar2);
        Assert.Equal((3 + 4 + 1 + 5) * 1000L, release.TotalBytes);
        Assert.Equal(T0.AddHours(1), release.DateUtc);

        Assert.Equal("Unrelated post", sets[1].Name);
        Assert.Single(sets[1].Files);
        Assert.Equal(PostKind.Text, sets[1].Files[0].Kind);

        var otherPoster = sets[2];
        Assert.Equal("b@x", otherPoster.From);
        Assert.Single(otherPoster.Files);
        Assert.False(otherPoster.HasPar2);
        Assert.NotEqual(release.Key, otherPoster.Key);
    }

    [Fact]
    public void ItemsWithoutSetKey_AreSingletonSets()
    {
        var items = Collect(
            ("\"one.mkv\" yEnc ({p}/{t})", "a@x", 2, 2, T0),
            ("\"two.mkv\" yEnc ({p}/{t})", "a@x", 2, 1, T0),
            ("Re: hello", "b@x", 1, 1, T0));
        var sets = PostSetBuilder.Build(items);
        Assert.Equal(3, sets.Count);
        Assert.All(sets, s => Assert.Single(s.Files));
        Assert.Equal("one", sets[0].Name);
        Assert.Equal(1, sets[0].CompleteFiles);
        Assert.Equal(0, sets[1].CompleteFiles);
        Assert.Equal(0, sets[1].ExpectedFiles);
        Assert.Equal("Re: hello", sets[2].Name);
        Assert.Equal(3, sets.Select(s => s.Key).Distinct().Count());
    }

    [Fact]
    public void ObfuscatedSet_GetsAFileNameBasedOrEmptyTitleFallback()
    {
        var items = Collect(
            ("[01/02] - \"a8f7d6e5c4.part1.rar\" yEnc ({p}/{t})", "a@x", 1, 1, T0),
            ("[02/02] - \"a8f7d6e5c4.part2.rar\" yEnc ({p}/{t})", "a@x", 1, 1, T0));
        var set = Assert.Single(PostSetBuilder.Build(items));
        Assert.Equal("a8f7d6e5c4", set.Name);
        Assert.Equal(2, set.Files.Count);
    }

    /// <summary>
    /// Two different releases of one poster (2 and 3 files, obfuscated names, file counter after the part counter) stay
    /// two post sets. One merged set of 5 files would make QueueDownload put both releases into one job and folder
    /// (SourceKey = group + poster + SetKey) and add the other set's PAR2 files.
    /// </summary>
    [Fact]
    public void PostSets_WithTheFileCounterAfterThePartCounter_AreNotMergedAcrossReleases()
    {
        var c = new BinaryCollector();
        long n = 1;
        c.Add(BinaryCollectorTests.H(n++, "\"a8f7d6e5c4.part1.rar\" yEnc (1/1) [1/2]"));
        c.Add(BinaryCollectorTests.H(n++, "\"a8f7d6e5c4.part2.rar\" yEnc (1/1) [2/2]"));
        c.Add(BinaryCollectorTests.H(n++, "\"0d9c8b7a6f.part1.rar\" yEnc (1/1) [1/3]"));
        c.Add(BinaryCollectorTests.H(n++, "\"0d9c8b7a6f.part2.rar\" yEnc (1/1) [2/3]"));
        c.Add(BinaryCollectorTests.H(n++, "\"0d9c8b7a6f.part3.rar\" yEnc (1/1) [3/3]"));
        Assert.Equal(5, c.Count);

        var sets = PostSetBuilder.Build(c.Items);

        Assert.Equal(2, sets.Count);
        Assert.Equal(new[] { 2, 3 }, sets.Select(s => s.Files.Count));
        Assert.Equal(new[] { 2, 3 }, sets.Select(s => s.ExpectedFiles));
        Assert.All(sets, s => Assert.True(s.CompleteFiles <= s.ExpectedFiles, $"{s.CompleteFiles} complete of {s.ExpectedFiles}"));
    }
}
