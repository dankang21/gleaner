using System.Globalization;
using Gleaner.Core.Model;
using Gleaner.Core.Services;

namespace Gleaner.Tests.Services;

/// <summary>The bulk read-mark updates must give exactly what one number at a time gives.</summary>
public sealed class ArticleRangeBulkTests
{
    [Fact]
    public void ToRanges_sorts_coalesces_and_ignores_numbers_below_one()
    {
        var numbers = new List<long> { 9, 5, 3, 4, 4, 10, 0, -7, 12, long.MaxValue, long.MaxValue - 1 };

        var ranges = ArticleRangeBulk.ToRanges(numbers);

        Assert.Equal(new ArticleRange[] { new(3, 5), new(9, 10), new(12, 12), new(long.MaxValue - 1, long.MaxValue) }, ranges);
        Assert.Empty(ArticleRangeBulk.ToRanges(new List<long>()));
        Assert.Empty(ArticleRangeBulk.ToRanges(new List<long> { 0, -1 }));
    }

    [Fact]
    public void Merge_joins_overlapping_and_adjacent_ranges_up_to_the_largest_number()
    {
        var a = new ArticleRange[] { new(1, 3), new(10, 12), new(long.MaxValue - 1, long.MaxValue) };
        var b = new ArticleRange[] { new(4, 5), new(8, 9), new(11, 20), new(long.MaxValue - 3, long.MaxValue - 2) };

        var merged = ArticleRangeBulk.Merge(a, b);

        Assert.Equal(new ArticleRange[] { new(1, 5), new(8, 20), new(long.MaxValue - 3, long.MaxValue) }, merged);
        Assert.Equal(a, ArticleRangeBulk.Merge(a, Array.Empty<ArticleRange>()));
        Assert.Equal(b, ArticleRangeBulk.Merge(Array.Empty<ArticleRange>(), b));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Bulk_updates_match_one_number_at_a_time(int seed)
    {
        var random = new Random(seed);
        var set = new ArticleRangeSet();
        var model = new SortedSet<long>();
        // Below and above the size up to which ranges are applied one by one.
        int[] sizes = [0, 1, 2, 7, 16, 17, 40, 150, 600];
        for (int step = 0; step < 500; step++)
        {
            int size = sizes[random.Next(sizes.Length)];
            // A narrow range of numbers makes overlaps, adjacent ranges and splits common.
            int universe = random.Next(3) == 0 ? 5_000 : 400;
            switch (random.Next(4))
            {
                case 0:
                {
                    var numbers = RandomNumbers(random, size, universe);
                    ArticleRangeBulk.AddAll(set, new List<long>(numbers));
                    foreach (long n in numbers.Where(n => n >= 1)) model.Add(n);
                    break;
                }
                case 1:
                {
                    var numbers = RandomNumbers(random, size, universe);
                    ArticleRangeBulk.RemoveAll(set, new List<long>(numbers));
                    foreach (long n in numbers) model.Remove(n);
                    break;
                }
                case 2:
                {
                    var ranges = RandomRanges(random, size, universe);
                    ArticleRangeBulk.UnionWith(set, ranges);
                    foreach (var r in ranges) ForEach(r, n => model.Add(n));
                    break;
                }
                default:
                {
                    var ranges = RandomRanges(random, size, universe);
                    ArticleRangeBulk.ExceptWith(set, ranges);
                    foreach (var r in ranges) ForEach(r, n => model.Remove(n));
                    break;
                }
            }
            AssertSame(model, set, step);
        }
    }

    [Fact]
    public void Bulk_updates_work_at_the_largest_article_number()
    {
        const long Max = long.MaxValue;
        var set = new ArticleRangeSet();
        set.AddRange(Max - 100, Max);
        var model = new SortedSet<long>();
        ForEach(new ArticleRange(Max - 100, Max), n => model.Add(n));

        // More cuts than a small batch (the linear pass runs); the last one ends at the largest number.
        var cuts = Enumerable.Range(0, 20).Select(i => new ArticleRange(Max - 100 + 5L * i, Max - 99 + 5L * i)).ToList();
        cuts.Add(new ArticleRange(Max - 1, Max));
        ArticleRangeBulk.ExceptWith(set, cuts);
        foreach (var r in cuts) ForEach(r, n => model.Remove(n));
        AssertSame(model, set, 0);

        var numbers = Enumerable.Range(0, 30).Select(i => Max - 3L * i).ToList();
        ArticleRangeBulk.AddAll(set, new List<long>(numbers));
        foreach (long n in numbers) model.Add(n);
        AssertSame(model, set, 1);

        var ranges = Enumerable.Range(0, 20).Select(i => new ArticleRange(Max - 200 + 10L * i, Max - 195 + 10L * i)).ToList();
        ranges.Add(new ArticleRange(Max - 2, Max));
        ArticleRangeBulk.UnionWith(set, ranges);
        foreach (var r in ranges) ForEach(r, n => model.Add(n));
        AssertSame(model, set, 2);
    }

    [Fact]
    public void A_cut_may_span_several_stored_ranges()
    {
        var set = ArticleRangeSet.Parse("1-3,5-7,9-11,13-15,17-19,21-23,25-27,29-31,33-35,37-39,41-43,45-47,49-51,53-55,55-57,60-70,80");
        var cuts = new List<ArticleRange> { new(2, 10), new(14, 30), new(36, 36) };
        for (long n = 61; n <= 79; n += 1) cuts.Add(new ArticleRange(n, n)); // 22 cuts: the linear pass

        ArticleRangeBulk.ExceptWith(set, cuts);

        Assert.Equal("1,11,13,31,33-35,37-39,41-43,45-47,49-51,53-57,60,80", set.ToString());
    }

    private static List<long> RandomNumbers(Random random, int count, int universe)
    {
        var numbers = new List<long>(count);
        for (int i = 0; i < count; i++) numbers.Add(random.Next(-2, universe));
        return numbers;
    }

    /// <summary>Ascending, non-overlapping ranges; neighbours are sometimes adjacent.</summary>
    private static List<ArticleRange> RandomRanges(Random random, int count, int universe)
    {
        var ranges = new List<ArticleRange>(count);
        long next = 1 + random.Next(3);
        int spread = Math.Max(2, universe / Math.Max(1, count));
        for (int i = 0; i < count; i++)
        {
            long start = next + random.Next(spread);
            long end = start + random.Next(random.Next(4) == 0 ? 40 : 4);
            ranges.Add(new ArticleRange(start, end));
            next = end + 1;
        }
        return ranges;
    }

    private static void ForEach(ArticleRange range, Action<long> action)
    {
        for (long n = range.Start; ; n++)
        {
            action(n);
            if (n == range.End) break;
        }
    }

    private static void AssertSame(SortedSet<long> model, ArticleRangeSet set, int step)
    {
        var expected = new List<ArticleRange>();
        foreach (long n in model)
        {
            if (expected.Count > 0 && expected[^1].End == n - 1) expected[^1] = expected[^1] with { End = n };
            else expected.Add(new ArticleRange(n, n));
        }
        if (!expected.SequenceEqual(set.Ranges))
        {
            Assert.Fail(string.Create(CultureInfo.InvariantCulture,
                $"step {step}: expected {string.Join(",", expected)}, got {set}"));
        }
        Assert.Equal(model.Count, set.Count);
    }
}
