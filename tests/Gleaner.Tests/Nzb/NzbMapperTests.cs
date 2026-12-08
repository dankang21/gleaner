using System.Text;
using Gleaner.Core.Binaries;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;

namespace Gleaner.Tests.Nzb;

public sealed class NzbMapperTests
{
    private static readonly DateTime T0 = new(2024, 3, 10, 8, 30, 15, DateTimeKind.Utc);

    private static ArticleHeader H(long number, string subject, string from = "Poster <p@example.com>", int bytes = 1000) => new()
    {
        Number = number,
        Subject = subject,
        From = from,
        Bytes = bytes,
        DateUtc = T0.AddSeconds(number),
        MessageId = $"msg{number}@news.example.com",
        Lines = 7,
    };

    private static NzbFile File(string subject, long date = 0, params (int Number, long Bytes, string Id)[] segments)
    {
        var f = new NzbFile { Subject = subject, Poster = "p@x", Date = date };
        f.Groups.Add("alt.binaries.test");
        foreach (var s in segments) f.Segments.Add(new NzbSegment(s.Number, s.Bytes, s.Id));
        return f;
    }

    [Fact]
    public void FromPosts_BuildsOneFilePerPost()
    {
        var c = new BinaryCollector();
        c.Add(H(12, "Rel [01/02] - \"rel.part1.rar\" yEnc (2/2)", bytes: 222));
        c.Add(H(11, "Rel [01/02] - \"rel.part1.rar\" yEnc (1/2)", bytes: 111));
        c.Add(H(13, "Re: a text post"));
        c.Add(H(14, "Rel [02/02] - \"rel.part2.rar\" yEnc (1/1)", bytes: 50));

        var doc = NzbMapper.FromPosts(c.Items, "alt.binaries.test");
        Assert.Empty(doc.Meta);
        Assert.Equal(3, doc.Files.Count);

        var first = doc.Files[0];
        Assert.Equal("Poster <p@example.com>", first.Poster);
        Assert.Equal("Rel [01/02] - \"rel.part1.rar\" yEnc (2/2)", first.Subject);
        Assert.Equal(new DateTimeOffset(T0.AddSeconds(11)).ToUnixTimeSeconds(), first.Date);
        Assert.Equal(new[] { "alt.binaries.test" }, first.Groups);
        Assert.Equal(new[]
        {
            new NzbSegment(1, 111, "msg11@news.example.com"),
            new NzbSegment(2, 222, "msg12@news.example.com"),
        }, first.Segments);

        var text = doc.Files[1];
        Assert.Equal(new NzbSegment(1, 1000, "msg13@news.example.com"), Assert.Single(text.Segments));

        // Survives a write/read roundtrip.
        var ms = new MemoryStream();
        NzbSerializer.Write(doc, ms);
        ms.Position = 0;
        NzbSerializerTests.AssertEqual(doc, NzbSerializer.Read(ms));
    }

    [Fact]
    public void FromPosts_RenumbersZeroBasedPartsAndSkipsEmptyPosts()
    {
        var c = new BinaryCollector();
        c.Add(H(1, "\"zero.bin\" yEnc (1/2)"));
        c.Add(H(2, "\"zero.bin\" yEnc (0/2)"));
        c.Add(H(3, "\"zero.bin\" yEnc (2/2)"));
        var empty = new PostItem { Kind = PostKind.Binary, Subject = "empty" };
        var doc = NzbMapper.FromPosts(c.Items.Append(empty).Append(null!), "  ");
        var file = Assert.Single(doc.Files);
        Assert.Empty(file.Groups);
        Assert.Equal(new[] { (1, "msg2@news.example.com"), (2, "msg1@news.example.com"), (3, "msg3@news.example.com") },
            file.Segments.Select(s => (s.Number, s.MessageId)));
        Assert.Equal(new DateTimeOffset(T0.AddSeconds(1)).ToUnixTimeSeconds(), file.Date);
    }

    [Fact]
    public void SegmentNumbers_ShiftZeroBasedPostsAndKeepGaps()
    {
        static PostItem Post(params int[] parts)
        {
            var post = new PostItem { Kind = PostKind.Binary, Subject = "\"x.bin\" yEnc (1/9)", FileName = "x.bin" };
            for (int i = 0; i < parts.Length; i++) post.Segments.Add(new BinarySegment(parts[i], 100 + i, $"id{parts[i]}-{i}@x", 10));
            return post;
        }

        var cases = new (PostItem Post, int[] Expected)[]
        {
            (Post(0, 1, 2), new[] { 1, 2, 3 }),
            (Post(0, 2, 5), new[] { 1, 3, 6 }),
            (Post(1, 2, 4), new[] { 1, 2, 4 }),       // 1-based: numbers are the part numbers, gap kept
            (Post(-3, 0, 1), new[] { 1, 2 }),         // negative parts (hand-made items only) are dropped
            (Post(3, 1, 1, 2), new[] { 1, 2, 3 }),    // unsorted, duplicate part: the first one wins
        };
        foreach (var (post, expected) in cases)
        {
            var nzb = Assert.Single(NzbMapper.FromPosts(new[] { post }, "alt.binaries.test").Files);
            Assert.Equal(expected, nzb.Segments.Select(s => s.Number));
            var download = Assert.Single(NzbMapper.FromPostsToDownloadFiles(new[] { post }, "alt.binaries.test"));
            Assert.Equal(expected, download.Segments.Select(s => s.Number));
        }

        var dup = Assert.Single(NzbMapper.FromPosts(new[] { Post(3, 1, 1, 2) }, "g").Files);
        Assert.Equal(new[] { "id1-1@x", "id2-3@x", "id3-0@x" }, dup.Segments.Select(s => s.MessageId));

        var onlyNegative = Post(-1);
        Assert.Empty(NzbMapper.FromPosts(new[] { onlyNegative }, "g").Files);
        Assert.Empty(NzbMapper.FromPostsToDownloadFiles(new[] { onlyNegative }, "g"));

        var huge = Post(0, int.MaxValue);
        Assert.Equal(new[] { 1 }, Assert.Single(NzbMapper.FromPosts(new[] { huge }, "g").Files).Segments.Select(s => s.Number));
    }

    /// <summary>
    /// NZB segment number = 1-based index of the part (the x of "(x/y)"); gaps tell a downloader that the file is
    /// incomplete before it starts. Posts counting from 0 are shifted (part + 1), not renumbered by rank, so parts 0, 2, 3
    /// become segments 1, 3, 4 and the exported NZB (and the DownloadFile handed to the DownloadManager) keeps the gap.
    /// </summary>
    [Fact]
    public void ZeroBasedPostWithAGap_KeepsTheGapInSegmentNumbers()
    {
        var c = new BinaryCollector();
        c.Add(H(1, "\"zero.bin\" yEnc (0/3)"));
        c.Add(H(3, "\"zero.bin\" yEnc (2/3)"));
        c.Add(H(4, "\"zero.bin\" yEnc (3/3)"));

        var file = Assert.Single(NzbMapper.FromPosts(c.Items, "alt.binaries.test").Files);
        Assert.Equal(new[] { "msg1@news.example.com", "msg3@news.example.com", "msg4@news.example.com" },
            file.Segments.Select(s => s.MessageId));
        Assert.Equal(new[] { 1, 3, 4 }, file.Segments.Select(s => s.Number));

        var download = Assert.Single(NzbMapper.FromPostsToDownloadFiles(c.Items, "alt.binaries.test"));
        Assert.Equal(new[] { 1, 3, 4 }, download.Segments.Select(s => s.Number));
    }

    [Fact]
    public void ToDownloadFiles_CapsGroupsPerFile()
    {
        var doc = new NzbDocument();
        var file = File("\"a.bin\" yEnc (1/1)", 0, (1, 1, "a@x"));
        file.Groups.Clear();
        for (int i = 0; i < 20_000; i++) file.Groups.Add("alt.binaries.g" + (i % 15_000));
        doc.Files.Add(file);

        var download = Assert.Single(NzbMapper.ToDownloadFiles(doc));
        Assert.Equal(100, download.Groups.Count);
        Assert.Equal(download.Groups.Count, download.Groups.Distinct().Count());
        Assert.Equal("alt.binaries.g0", download.Groups[0]);
    }

    [Fact]
    public void ToDownloadFiles_FromTheCanonicalExample()
    {
        var doc = NzbSerializerTests.ReadString(NzbSerializerTests.CanonicalExample, Encoding.Latin1);
        var file = Assert.Single(NzbMapper.ToDownloadFiles(doc));
        Assert.Equal("abc-mr2a.r01", file.FileName);
        Assert.Equal("Here's your file!  abc-mr2a.r01 (1/2)", file.Subject);
        Assert.Equal("Joe Bloggs <bloggs@nowhere.example>", file.Poster);
        Assert.Equal(new DateTime(2003, 12, 17, 15, 28, 2, DateTimeKind.Utc), file.PostedUtc);
        Assert.Equal(DateTimeKind.Utc, file.PostedUtc.Kind);
        Assert.Equal(new[] { "alt.binaries.newzbin", "alt.binaries.mojo" }, file.Groups);
        Assert.Equal(new[] { (1, 102394L, "123456789abcdef@news.newzbin.com"), (2, 4501L, "987654321fedbca@news.newzbin.com") },
            file.Segments.Select(s => (s.Number, s.Bytes, s.MessageId)));
        Assert.All(file.Segments, s => Assert.Equal(SegmentState.Pending, s.State));
        Assert.All(file.Segments, s => Assert.Equal(-1, s.DecodedOffset));
        Assert.Equal(FileStatus.Queued, file.Status);
        Assert.Equal(106895, file.TotalBytes);
    }

    [Fact]
    public void ToDownloadFiles_FileNameFallbacksOrderAndSanitizing()
    {
        var doc = new NzbDocument();
        doc.Files.Add(File("Set [01/03] - \"set.part1.rar\" yEnc (1/2)", 1_700_000_000, (2, 20, "b@x"), (1, 10, "<a@x>"), (2, 99, "dup@x")));
        doc.Files.Add(File("No file name here (1/2)", 0, (1, 5, "c@x")));
        doc.Files.Add(File("", 0, (1, 5, "d@x")));
        doc.Files.Add(File("\"..\\..\\Windows\\evil.exe\" yEnc (1/1)", 0, (1, 5, "e@x")));
        doc.Files.Add(File("Lumen/Drift - live (1/2)", 0, (1, 5, "f@x")));
        doc.Files.Add(File("only bad ids", 0, (1, 5, "bad id@x")));
        doc.Files.Add(File("\"CON.txt\" yEnc (1/1)", 0, (1, 5, "g@x")));
        doc.Files.Add(File("\"" + new string('n', 300) + ".mkv\" yEnc (1/1)", 0, (1, 5, "h@x")));

        var files = NzbMapper.ToDownloadFiles(doc);
        Assert.Equal(new[]
        {
            "set.part1.rar",
            "No file name here (1_2)",
            "file3",
            "evil.exe",
            "Lumen_Drift - live (1_2)",
            "_CON.txt",
        }, files.Take(6).Select(f => f.FileName));
        Assert.Equal(7, files.Count);   // "only bad ids" has no usable segment
        Assert.EndsWith(".mkv", files[6].FileName);
        Assert.True(files[6].FileName.Length <= 200);

        Assert.Equal(new[] { (1, 10L, "a@x"), (2, 20L, "b@x") }, files[0].Segments.Select(s => (s.Number, s.Bytes, s.MessageId)));
        Assert.Equal(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc), files[0].PostedUtc);
        Assert.Equal(default, files[1].PostedUtc);
        Assert.All(files, f => Assert.Equal(new[] { "alt.binaries.test" }, f.Groups));
        Assert.Equal(files.Count, files.Select(f => f.Id).Distinct().Count());
    }

    [Fact]
    public void FromPostsToDownloadFiles_UsesPostFileNameAndPartOrder()
    {
        var c = new BinaryCollector();
        c.Add(H(3, "Show [01/02] - \"show.part1.rar\" yEnc (3/3)", bytes: 30));
        c.Add(H(1, "Show [01/02] - \"show.part1.rar\" yEnc (1/3)", bytes: 10));
        c.Add(H(2, "Show [01/02] - \"show.part1.rar\" yEnc (2/3)", bytes: 20));
        c.Add(H(4, "Just some text"));
        c.Add(H(5, "Some Title yEnc (1/1)"));

        var files = NzbMapper.FromPostsToDownloadFiles(c.Items, "alt.binaries.example");
        Assert.Equal(3, files.Count);
        var rar = files[0];
        Assert.Equal("show.part1.rar", rar.FileName);
        Assert.Equal("Poster <p@example.com>", rar.Poster);
        Assert.Equal(T0.AddSeconds(1), rar.PostedUtc);
        Assert.Equal(new[] { "alt.binaries.example" }, rar.Groups);
        Assert.Equal(new[] { (1, 10L), (2, 20L), (3, 30L) }, rar.Segments.Select(s => (s.Number, s.Bytes)));
        Assert.Equal(60, rar.TotalBytes);

        Assert.Equal("Just some text", files[1].FileName);
        Assert.Single(files[1].Segments);
        Assert.Equal("Some Title yEnc (1_1)", files[2].FileName);

        var custom = new PostItem { Kind = PostKind.Binary, Subject = "s", FileName = "..\\x/../name.bin" };
        custom.Segments.Add(new BinarySegment(1, 1, "<z@x>", 1));
        var single = Assert.Single(NzbMapper.FromPostsToDownloadFiles(new[] { custom }, "g"));
        Assert.Equal("name.bin", single.FileName);
        Assert.Equal("z@x", single.Segments[0].MessageId);
    }

    [Fact]
    public void SuggestJobName_Precedence()
    {
        var doc = new NzbDocument();
        doc.Files.Add(File("My.Release.2024 [01/03] - \"my.release.2024.part1.rar\" yEnc (1/50)", 0, (1, 1, "a@x")));
        doc.Files.Add(File("My.Release.2024 [02/03] - \"my.release.2024.part2.rar\" yEnc (1/50)", 0, (1, 1, "b@x")));
        doc.Files.Add(File("My.Release.2024 [03/03] - \"my.release.2024.par2\" yEnc (1/1)", 0, (1, 1, "c@x")));

        Assert.Equal("My.Release.2024", NzbMapper.SuggestJobName(doc));
        Assert.Equal("From.File.Name", NzbMapper.SuggestJobName(doc, @"C:\nzbs\From.File.Name.nzb.gz"));
        Assert.Equal("Other", NzbMapper.SuggestJobName(doc, "Other.NZB"));
        Assert.Equal("My.Release.2024", NzbMapper.SuggestJobName(doc, "   "));

        doc.Meta["title"] = "Lumen/Drift: Live <1991>";
        Assert.Equal("Lumen_Drift_ Live _1991_", NzbMapper.SuggestJobName(doc, "ignored.nzb"));
        doc.Meta["title"] = "   ";
        Assert.Equal("My.Release.2024", NzbMapper.SuggestJobName(doc));
    }

    [Fact]
    public void SuggestJobName_FallsBackToFileNamesAndDefault()
    {
        var obfuscated = new NzbDocument();
        obfuscated.Files.Add(File("[01/02] - \"a8f7d6e5c4b3.part01.rar\" yEnc (1/5)", 0, (1, 1, "a@x")));
        obfuscated.Files.Add(File("[02/02] - \"a8f7d6e5c4b3.part02.rar\" yEnc (1/5)", 0, (1, 1, "b@x")));
        Assert.Equal("a8f7d6e5c4b3", NzbMapper.SuggestJobName(obfuscated));

        var episodes = new NzbDocument();
        episodes.Files.Add(File("Show S01E01 - \"a.mkv\" yEnc (1/2)", 0, (1, 1, "a@x")));
        episodes.Files.Add(File("Show S01E02 - \"b.mkv\" yEnc (1/2)", 0, (1, 1, "b@x")));
        Assert.Equal("Show", NzbMapper.SuggestJobName(episodes));

        var mixed = new NzbDocument();
        mixed.Files.Add(File("Alpha - \"x.mkv\" yEnc (1/2)", 0, (1, 1, "a@x")));
        mixed.Files.Add(File("Beta - \"y.mkv\" yEnc (1/2)", 0, (1, 1, "b@x")));
        Assert.Equal("x", NzbMapper.SuggestJobName(mixed));

        var majority = new NzbDocument();
        majority.Files.Add(File("Zed - \"x.part1.rar\" yEnc (1/2)", 0, (1, 1, "a@x")));
        majority.Files.Add(File("Zed - \"x.part2.rar\" yEnc (1/2)", 0, (1, 1, "b@x")));
        majority.Files.Add(File("Q - \"x.nfo\" yEnc (1/1)", 0, (1, 1, "c@x")));
        Assert.Equal("Zed", NzbMapper.SuggestJobName(majority));

        Assert.Equal("download", NzbMapper.SuggestJobName(new NzbDocument()));
        var nothing = new NzbDocument();
        nothing.Files.Add(File("", 0, (1, 1, "a@x")));
        Assert.Equal("download", NzbMapper.SuggestJobName(nothing));
    }

    [Fact]
    public void UnixDateConversions()
    {
        Assert.Equal(0, NzbMapper.ToUnixSeconds(default));
        Assert.Equal(0, NzbMapper.ToUnixSeconds(new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(1_700_000_000, NzbMapper.ToUnixSeconds(DateTime.UnixEpoch.AddSeconds(1_700_000_000)));
        Assert.Equal(default, NzbMapper.FromUnixSeconds(0));
        Assert.Equal(default, NzbMapper.FromUnixSeconds(-1));
        Assert.Equal(default, NzbMapper.FromUnixSeconds(long.MaxValue));
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1_700_000_000), NzbMapper.FromUnixSeconds(1_700_000_000));
    }

    [Fact]
    public void ArgumentChecks()
    {
        Assert.Throws<ArgumentNullException>(() => NzbMapper.FromPosts(null!, "g"));
        Assert.Throws<ArgumentNullException>(() => NzbMapper.ToDownloadFiles(null!));
        Assert.Throws<ArgumentNullException>(() => NzbMapper.FromPostsToDownloadFiles(null!, "g"));
        Assert.Throws<ArgumentNullException>(() => NzbMapper.SuggestJobName(null!));
    }
}
