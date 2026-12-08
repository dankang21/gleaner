using System.Diagnostics;
using Gleaner.Core.Binaries;
using Gleaner.Core.Model;
using Xunit.Abstractions;

namespace Gleaner.Tests.Binaries;

public sealed class BinaryCollectorTests
{
    private static readonly DateTime T0 = new(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly ITestOutputHelper _output;

    public BinaryCollectorTests(ITestOutputHelper output) => _output = output;

    internal static ArticleHeader H(long number, string subject, string from = "poster <p@example.com>", int bytes = 1000,
        DateTime? date = null, string? id = null, int lines = 10) => new()
    {
        Number = number,
        Subject = subject,
        From = from,
        Bytes = bytes,
        Lines = lines,
        DateUtc = date ?? T0.AddMinutes(number),
        MessageId = id ?? $"part{number}@news.example.com",
    };

    private static string Part(int part, int total = 5) => $"Title [01/03] - \"file.part01.rar\" yEnc ({part}/{total})";

    [Fact]
    public void PartsInOrder_AreCombinedIntoOneBinaryItem()
    {
        var c = new BinaryCollector();
        PostItem? first = null;
        for (int p = 1; p <= 5; p++)
        {
            var item = c.Add(H(100 + p, Part(p), bytes: 1000 + p));
            first ??= item;
            Assert.Same(first, item);
        }

        var post = Assert.Single(c.Items);
        Assert.Equal(1, c.Count);
        Assert.Equal(PostKind.Binary, post.Kind);
        Assert.Equal(Part(1), post.Subject);
        Assert.Equal("file.part01.rar", post.FileName);
        Assert.Equal(1, post.FileIndex);
        Assert.Equal(3, post.FileCount);
        Assert.Equal("Title [*/3] - \"*\" yEnc", post.SetKey);
        Assert.Equal(5, post.TotalParts);
        Assert.Equal(5, post.PresentParts);
        Assert.True(post.IsComplete);
        Assert.Equal(100, post.CompletePercent);
        Assert.Equal(5015, post.TotalBytes);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, post.Segments.Select(s => s.Part));
        Assert.Equal(101, post.FirstArticleNumber);
        Assert.Equal("poster <p@example.com>\n" + SubjectParser.Parse(Part(1)).Key, post.GroupingKey);
    }

    [Fact]
    public void PartsOutOfOrder_AreSorted()
    {
        var c = new BinaryCollector();
        foreach (int p in new[] { 4, 2, 5, 1, 3 }) c.Add(H(200 + p, Part(p)));
        var post = Assert.Single(c.Items);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, post.Segments.Select(s => s.Part));
        Assert.Equal(new long[] { 201, 202, 203, 204, 205 }, post.Segments.Select(s => s.ArticleNumber));
        Assert.Equal(5000, post.TotalBytes);
        Assert.Equal(Part(4), post.Subject);
    }

    [Fact]
    public void DuplicateParts_KeepTheFirst()
    {
        var c = new BinaryCollector();
        c.Add(H(1, Part(1), id: "first-1@x"));
        c.Add(H(2, Part(2), id: "first-2@x"));
        c.Add(H(3, Part(2), id: "second-2@x", bytes: 99999));
        c.Add(H(4, Part(1), id: "second-1@x", bytes: 99999));
        var post = Assert.Single(c.Items);
        Assert.Equal(new[] { "first-1@x", "first-2@x" }, post.Segments.Select(s => s.MessageId));
        Assert.Equal(2000, post.TotalBytes);
        Assert.Equal(2, post.PresentParts);
        Assert.False(post.IsComplete);
        Assert.Equal(40, post.CompletePercent);
    }

    [Fact]
    public void SameSubjectDifferentPosters_AreSeparateItems()
    {
        var c = new BinaryCollector();
        c.Add(H(1, Part(1), from: "alice@example.com"));
        c.Add(H(2, Part(1), from: "bob@example.com"));
        c.Add(H(3, Part(2), from: "alice@example.com"));
        Assert.Equal(2, c.Count);
        Assert.Equal("alice@example.com", c.Items[0].From);
        Assert.Equal(2, c.Items[0].PresentParts);
        Assert.Equal("bob@example.com", c.Items[1].From);
        Assert.Equal(1, c.Items[1].PresentParts);
    }

    [Fact]
    public void DifferentFilesOfASet_AreSeparateItemsWithTheSameSetKey()
    {
        var c = new BinaryCollector();
        c.Add(H(1, "Rel [01/02] - \"rel.part1.rar\" yEnc (1/2)"));
        c.Add(H(2, "Rel [02/02] - \"rel.part2.rar\" yEnc (1/1)"));
        c.Add(H(3, "Rel [01/02] - \"rel.part1.rar\" yEnc (2/2)"));
        Assert.Equal(2, c.Count);
        Assert.Equal(c.Items[0].SetKey, c.Items[1].SetKey);
        Assert.True(c.Items[0].IsComplete);
        Assert.True(c.Items[1].IsComplete);
        Assert.Equal(1, c.Items[0].FileIndex);
        Assert.Equal(2, c.Items[1].FileIndex);
    }

    [Fact]
    public void TextPosts_AreSingleSegmentTextItemsAndNeverMerged()
    {
        var c = new BinaryCollector();
        var a = c.Add(H(10, "Re: question about (1/2) things", bytes: 2345, lines: 42));
        var b = c.Add(H(11, "Re: question about (1/2) things", bytes: 100, lines: 3));
        Assert.NotSame(a, b);
        Assert.Equal(2, c.Count);
        Assert.Equal(PostKind.Text, a.Kind);
        Assert.Null(a.FileName);
        Assert.Equal(0, a.TotalParts);
        Assert.Equal(42, a.Lines);
        Assert.Equal(2345, a.TotalBytes);
        var segment = Assert.Single(a.Segments);
        Assert.Equal(new BinarySegment(1, 10, "part10@news.example.com", 2345), segment);
        Assert.True(a.IsComplete);
        Assert.Equal(100, a.CompletePercent);
    }

    [Fact]
    public void SinglePartYEncWithoutCounter_IsBinaryWithOnePart()
    {
        var c = new BinaryCollector();
        var item = c.Add(H(5, "\"picture.jpg\" yEnc", bytes: 5000));
        Assert.Equal(PostKind.Binary, item.Kind);
        Assert.Equal(1, item.TotalParts);
        Assert.Equal(1, Assert.Single(item.Segments).Part);
        Assert.Equal("picture.jpg", item.FileName);

        // A repost with the same subject from the same poster is the same file: the duplicate part is ignored.
        Assert.Same(item, c.Add(H(6, "\"picture.jpg\" yEnc", bytes: 5000)));
        Assert.Single(item.Segments);
        Assert.Equal(5000, item.TotalBytes);
    }

    [Fact]
    public void UnquotedAndSquareBracketParts_AreCombined()
    {
        var c = new BinaryCollector();
        c.Add(H(1, "Holiday pics - IMG_0001.JPG (1/2)"));
        c.Add(H(2, "Holiday pics - IMG_0001.JPG (2/2)"));
        c.Add(H(3, "file.rar [2/2]"));
        c.Add(H(4, "file.rar [1/2]"));
        Assert.Equal(2, c.Count);
        Assert.All(c.Items, i => Assert.Equal(PostKind.Binary, i.Kind));
        Assert.All(c.Items, i => Assert.True(i.IsComplete));
        Assert.Equal(new[] { 1, 2 }, c.Items[1].Segments.Select(s => s.Part));
    }

    [Fact]
    public void PartZero_WithoutYEncIsADescriptionTextItem_WithYEncASegment()
    {
        var c = new BinaryCollector();
        var description = c.Add(H(1, "pic.jpg (0/2)"));
        var p1 = c.Add(H(2, "pic.jpg (1/2)"));
        var p2 = c.Add(H(3, "pic.jpg (2/2)"));
        Assert.Equal(PostKind.Text, description.Kind);
        Assert.Same(p1, p2);
        Assert.Equal(PostKind.Binary, p1.Kind);
        Assert.True(p1.IsComplete);
        Assert.Equal(2, c.Count);

        var y0 = c.Add(H(4, "\"zero.bin\" yEnc (0/1)"));
        var y1 = c.Add(H(5, "\"zero.bin\" yEnc (1/1)"));
        Assert.Same(y0, y1);
        Assert.Equal(new[] { 0, 1 }, y0.Segments.Select(s => s.Part));
    }

    public static TheoryData<int[], int, bool> YEncPartZeroCases() => new()
    {
        // parts present of "(x/3)", expected TotalParts, expected complete
        { new[] { 0, 1, 2 }, 3, true },      // numbered 0..2
        { new[] { 0, 1, 2, 3 }, 4, true },   // numbered 0..3
        { new[] { 0, 2, 3 }, 4, false },     // part 1 missing in every numbering
        { new[] { 0, 1, 3 }, 4, false },     // part 3 exists, so 0..3: part 2 missing
        { new[] { 0, 2 }, 3, false },
        { new[] { 0, 3 }, 4, false },
        { new[] { 1, 2, 3 }, 3, true },      // ordinary 1-based post
        { new[] { 0 }, 3, false },
    };

    [Theory]
    [MemberData(nameof(YEncPartZeroCases))]
    public void YEncPartZero_IsCountedSoThatMissingPartsAreNeverHidden(int[] parts, int expectedTotal, bool expectedComplete)
    {
        // Every arrival order, both through Add and through AddRange, gives the same result.
        foreach (var order in Permutations(parts))
        {
            var single = new BinaryCollector();
            foreach (int p in order) single.Add(H(10 + p, $"\"zero.bin\" yEnc ({p}/3)", bytes: 100));
            var batched = new BinaryCollector();
            batched.AddRange(order.Select(p => H(10 + p, $"\"zero.bin\" yEnc ({p}/3)", bytes: 100)));

            foreach (var c in new[] { single, batched })
            {
                var item = Assert.Single(c.Items);
                Assert.Equal(parts, item.Segments.Select(s => s.Part));
                Assert.Equal(expectedTotal, item.TotalParts);
                Assert.Equal(expectedComplete, item.IsComplete);
                Assert.Equal(expectedComplete, item.CompletePercent == 100);
                Assert.Equal(100L * parts.Length, item.TotalBytes);
            }
        }
    }

    [Fact]
    public void YEncPartZero_ExpiringAPartKeepsTheRaisedTotal()
    {
        var c = new BinaryCollector();
        foreach (int p in new[] { 0, 1, 2, 3 }) c.Add(H(10 + p, $"\"zero.bin\" yEnc ({p}/3)"));
        var item = Assert.Single(c.Items);
        Assert.True(item.IsComplete);

        Assert.Equal(0, c.RemoveBelow(11));   // part 0 expires
        Assert.Equal(new[] { 1, 2, 3 }, item.Segments.Select(s => s.Part));
        Assert.Equal(4, item.TotalParts);
        Assert.False(item.IsComplete);
    }

    private static IEnumerable<int[]> Permutations(int[] values)
    {
        if (values.Length <= 1)
        {
            yield return values;
            yield break;
        }
        for (int i = 0; i < values.Length; i++)
        {
            var rest = values.Where((_, j) => j != i).ToArray();
            foreach (var tail in Permutations(rest)) yield return [values[i], .. tail];
        }
    }

    [Fact]
    public void Dates_AreTheEarliestKnown_AndTotalPartsTheMaximum()
    {
        var c = new BinaryCollector();
        var item = c.Add(H(1, Part(3), date: T0.AddHours(2)));
        c.Add(H(2, Part(1), date: T0.AddHours(5)));
        c.Add(H(3, Part(2), date: T0));
        c.Add(H(4, Part(4), date: DateTime.MinValue));
        Assert.Equal(T0, item.DateUtc);

        var unknownFirst = c.Add(H(5, "\"x.bin\" yEnc (1/2)", date: DateTime.MinValue));
        c.Add(H(6, "\"x.bin\" yEnc (2/2)", date: T0.AddDays(1)));
        Assert.Equal(T0.AddDays(1), unknownFirst.DateUtc);
        Assert.Equal(5, item.TotalParts);
    }

    [Fact]
    public void HostileHeaders_DoNotBreakTheCollector()
    {
        var c = new BinaryCollector();
        Assert.Throws<ArgumentNullException>(() => c.Add(null!));
        var weird = new ArticleHeader { Number = -5, Subject = null!, From = null!, MessageId = null!, Bytes = -100, Lines = -1 };
        var text = c.Add(weird);
        Assert.Equal(PostKind.Text, text.Kind);
        Assert.Equal(0, text.TotalBytes);
        Assert.Equal(0, text.Lines);

        var negative = c.Add(H(1, Part(1), bytes: -1));
        Assert.Equal(0, negative.TotalBytes);

        string huge = new string('x', 100_000) + " \"big.rar\" yEnc (1/2)";
        var big1 = c.Add(H(2, huge, from: new string('f', 10_000)));
        var big2 = c.Add(H(3, huge.Replace("(1/2)", "(2/2)"), from: new string('f', 10_000)));
        Assert.Same(big1, big2);
        Assert.True(big1.IsComplete);
    }

    [Fact]
    public void RemoveBelow_ExpiresSegmentsDropsEmptyItemsAndRecomputesSizes()
    {
        var c = new BinaryCollector();
        for (int p = 1; p <= 5; p++) c.Add(H(100 + p, Part(p), bytes: 100));         // 101..105
        c.Add(H(50, "Re: old text"));                                                  // 50
        for (int p = 1; p <= 2; p++) c.Add(H(10 + p, $"\"old.bin\" yEnc ({p}/2)"));    // 11..12
        c.Add(H(200, "new text"));                                                     // 200
        Assert.Equal(4, c.Count);

        int removed = c.RemoveBelow(103);
        Assert.Equal(2, removed);
        Assert.Equal(2, c.Count);
        var binary = c.Items[0];
        Assert.Equal(new[] { 3, 4, 5 }, binary.Segments.Select(s => s.Part));
        Assert.Equal(300, binary.TotalBytes);
        Assert.False(binary.IsComplete);
        Assert.Equal("new text", c.Items[1].Subject);

        // The removed binary's key is gone: a re-fetched part creates a new item.
        var again = c.Add(H(300, "\"old.bin\" yEnc (1/2)"));
        Assert.Equal(3, c.Count);
        Assert.Single(again.Segments);
        // The surviving binary still collects its parts.
        Assert.Same(binary, c.Add(H(301, Part(1), bytes: 100)));
        Assert.Equal(400, binary.TotalBytes);

        Assert.Equal(0, c.RemoveBelow(0));
        Assert.Equal(3, c.RemoveBelow(long.MaxValue));
        Assert.Equal(0, c.Count);
    }

    [Fact]
    public void RemoveBelow_FromInsideAnAddRangeEnumeration_AlsoExpiresPendingParts()
    {
        var c = new BinaryCollector();
        IEnumerable<ArticleHeader> Headers()
        {
            yield return H(105, Part(5), bytes: 100);
            yield return H(104, Part(4), bytes: 100);   // out of order: pending until the batch ends
            yield return H(103, Part(3), bytes: 100);
            Assert.Equal(0, c.RemoveBelow(104));
            yield return H(102, Part(2), bytes: 100);
        }

        c.AddRange(Headers());
        var item = Assert.Single(c.Items);
        Assert.Equal(new[] { 2, 4, 5 }, item.Segments.Select(s => s.Part));
        Assert.Equal(300, item.TotalBytes);
    }

    [Fact]
    public void Clear_RemovesEverything()
    {
        var c = new BinaryCollector();
        var first = c.Add(H(1, Part(1)));
        c.Add(H(2, "text"));
        c.Clear();
        Assert.Equal(0, c.Count);
        Assert.Empty(c.Items);
        Assert.NotSame(first, c.Add(H(3, Part(2))));
    }

    [Fact]
    public void ItemsAreInOrderOfFirstAppearance()
    {
        var c = new BinaryCollector();
        c.Add(H(1, "\"b.bin\" yEnc (2/2)"));
        c.Add(H(2, "text one"));
        c.Add(H(3, "\"a.bin\" yEnc (1/2)"));
        c.Add(H(4, "\"b.bin\" yEnc (1/2)"));
        Assert.Equal(new[] { "b.bin", null, "a.bin" }, c.Items.Select(i => i.FileName));
    }

    [Fact]
    public void AddRange_IsEquivalentToAddInAnyOrderWithDuplicates()
    {
        var random = new Random(4711);
        var headers = new List<ArticleHeader>();
        long number = 1;
        for (int file = 0; file < 40; file++)
        {
            int total = random.Next(1, 60);
            string from = file % 3 == 0 ? "a@x" : "b@x";
            for (int p = 1; p <= total; p++)
            {
                if (random.Next(10) == 0) continue; // missing part
                var subject = $"Set [{file % 7 + 1:00}/07] - \"file{file}.rar\" yEnc ({p}/{total})";
                headers.Add(H(number, subject, from, bytes: random.Next(1, 5000), date: T0.AddSeconds(random.Next(100000)), id: $"{number}@x"));
                if (random.Next(8) == 0) headers.Add(H(number + 100000, subject, from, bytes: 7, id: $"dup{number}@x"));
                number++;
            }
            headers.Add(H(number++, $"Text post {file}"));
        }
        // Shuffle in chunks, newest chunk first, like a parallel header fetch.
        var chunks = headers.Chunk(97).Reverse().SelectMany(ch => ch.OrderBy(_ => random.Next())).ToList();

        var single = new BinaryCollector();
        foreach (var h in chunks) single.Add(h);
        var batched = new BinaryCollector();
        batched.AddRange(chunks.Take(500));
        batched.AddRange(chunks.Skip(500));

        Assert.Equal(single.Count, batched.Count);
        for (int i = 0; i < single.Count; i++)
        {
            var x = single.Items[i];
            var y = batched.Items[i];
            Assert.Equal(x.GroupingKey, y.GroupingKey);
            Assert.Equal(x.Kind, y.Kind);
            Assert.Equal(x.Subject, y.Subject);
            Assert.Equal(x.TotalBytes, y.TotalBytes);
            Assert.Equal(x.DateUtc, y.DateUtc);
            Assert.Equal(x.TotalParts, y.TotalParts);
            Assert.Equal(x.Segments, y.Segments);
            Assert.True(x.Segments.Zip(x.Segments.Skip(1)).All(p => p.First.Part < p.Second.Part));
        }
    }

    [Fact]
    public void AddRange_RejectsNullAndKeepsWhatWasAdded()
    {
        var c = new BinaryCollector();
        Assert.Throws<ArgumentNullException>(() => c.AddRange(null!));
        Assert.Throws<ArgumentNullException>(() => c.AddRange(new[] { H(2, Part(2)), H(1, Part(1)), null! }));
        var post = Assert.Single(c.Items);
        Assert.Equal(new[] { 1, 2 }, post.Segments.Select(s => s.Part));
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void AddRange_HugeFileArrivingNewestChunkFirst_IsFast()
    {
        const int parts = 60_000;
        var headers = new ArticleHeader[parts];
        for (int p = 1; p <= parts; p++) headers[p - 1] = H(p, $"\"huge.mkv\" yEnc ({p}/{parts})", bytes: 700_000, id: $"{p}@x");
        var arrival = headers.Chunk(2_000).Reverse().SelectMany(c => c).ToList();

        var sw = Stopwatch.StartNew();
        var collector = new BinaryCollector();
        collector.AddRange(arrival);
        sw.Stop();
        _output.WriteLine($"60k parts newest chunk first via AddRange: {sw.ElapsedMilliseconds} ms");

        var post = Assert.Single(collector.Items);
        Assert.Equal(parts, post.PresentParts);
        Assert.True(post.IsComplete);
        Assert.Equal(1, post.Segments[0].Part);
        Assert.Equal(parts, post.Segments[^1].Part);
        Assert.Equal(700_000L * parts, post.TotalBytes);
        Assert.True(sw.Elapsed < TestTiming.Limit(3_000), $"took {sw.Elapsed}");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void TwoHundredThousandHeaders_SanityAndSpeed()
    {
        const int files = 2_000, partsPerFile = 100;
        var headers = new List<ArticleHeader>(files * partsPerFile);
        long number = 1_000_000;
        for (int f = 0; f < files; f++)
        {
            string poster = "poster" + (f / 20 % 13) + "@example.com";
            for (int p = 1; p <= partsPerFile; p++)
            {
                headers.Add(H(number++,
                    $"Release.{f / 20} [{f % 20 + 1:00}/20] - \"release.{f / 20}.part{f % 20 + 1:00}.rar\" yEnc ({p}/{partsPerFile})",
                    poster, bytes: 750_000, id: $"{number}@example.com"));
            }
        }
        var random = new Random(99);
        var shuffled = headers.OrderBy(_ => random.Next()).ToList();

        var sw = Stopwatch.StartNew();
        var c = new BinaryCollector();
        foreach (var h in shuffled) c.Add(h);
        sw.Stop();
        _output.WriteLine($"200k shuffled headers via Add: {sw.ElapsedMilliseconds} ms");

        Assert.Equal(files, c.Count);
        foreach (var item in c.Items)
        {
            Assert.Equal(PostKind.Binary, item.Kind);
            Assert.Equal(partsPerFile, item.PresentParts);
            Assert.True(item.IsComplete);
            Assert.Equal(750_000L * partsPerFile, item.TotalBytes);
            for (int i = 1; i < item.Segments.Count; i++) Assert.True(item.Segments[i - 1].Part < item.Segments[i].Part);
            Assert.Equal(20, item.FileCount);
            Assert.NotNull(item.SetKey);
        }
        var sets = PostSetBuilder.Build(c.Items);
        Assert.Equal(files / 20, sets.Count);
        Assert.All(sets, s => Assert.Equal(20, s.Files.Count));
        Assert.True(sw.Elapsed < TestTiming.Limit(10_000), $"took {sw.Elapsed}");
    }
}
