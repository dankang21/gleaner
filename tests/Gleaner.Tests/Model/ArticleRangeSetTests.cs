using System.Text.Json;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Model;

public sealed class ArticleRangeSetTests
{
    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 12).Select(seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomOperations_MatchSortedSetOracle_NearZero(int seed) =>
        RunRandomOperations(seed, offset: 0, universe: 300, steps: 2500);

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomOperations_MatchSortedSetOracle_NearLongMaxValue(int seed) =>
        RunRandomOperations(seed, offset: long.MaxValue - 299, universe: 300, steps: 1500);

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomOperations_MatchSortedSetOracle_LargeArticleNumbers(int seed) =>
        RunRandomOperations(seed, offset: 4_000_000_000, universe: 2000, steps: 1500);

    [Fact]
    public void Empty_HasNeutralValues()
    {
        var set = new ArticleRangeSet();
        Assert.True(set.IsEmpty);
        Assert.Equal(0, set.Count);
        Assert.Equal(0, set.RangeCount);
        Assert.Equal(0, set.Min);
        Assert.Equal(0, set.Max);
        Assert.False(set.Contains(0));
        Assert.Equal("", set.ToString());
        Assert.Equal(0, set.CountInRange(0, long.MaxValue));
        Assert.Equal(new[] { new ArticleRange(0, 10) }, set.Gaps(0, 10));
        set.Remove(5);
        set.RemoveRange(0, long.MaxValue);
        set.TrimBelow(100);
        Assert.True(set.IsEmpty);
    }

    [Fact]
    public void AdjacentAndOverlappingRangesMerge()
    {
        var set = new ArticleRangeSet();
        set.AddRange(10, 20);
        set.AddRange(21, 30);
        set.AddRange(5, 9);
        set.Add(31);
        set.AddRange(40, 50);
        set.AddRange(35, 45);
        Assert.Equal("5-31,35-50", set.ToString());
        set.AddRange(0, 100);
        Assert.Equal("0-100", set.ToString());
        Assert.Equal(1, set.RangeCount);
    }

    [Fact]
    public void RemoveSplitsAndTrims()
    {
        var set = ArticleRangeSet.Parse("1-100");
        set.Remove(50);
        set.RemoveRange(10, 19);
        set.RemoveRange(95, 200);
        set.TrimBelow(5);
        Assert.Equal("5-9,20-49,51-94", set.ToString());
        Assert.Equal(5 + 30 + 44, set.Count);
        Assert.Equal(3, set.RangeCount);
    }

    [Fact]
    public void NegativeNumbers_AreRejectedByAdd_AndHarmlessElsewhere()
    {
        var set = ArticleRangeSet.Parse("0-5");
        Assert.Throws<ArgumentOutOfRangeException>(() => set.Add(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => set.AddRange(-5, 3));
        set.AddRange(-1, -5); // empty range: ignored
        set.RemoveRange(-10, -1);
        set.TrimBelow(-3);
        Assert.False(set.Contains(-1));
        Assert.Equal(3, set.CountInRange(-100, 2));
        Assert.Equal(new[] { new ArticleRange(-3, -1), new ArticleRange(6, 8) }, set.Gaps(-3, 8));
        Assert.Equal("0-5", set.ToString());
    }

    [Fact]
    public void QueriesWithReversedBounds_AreEmpty()
    {
        var set = ArticleRangeSet.Parse("1-10");
        Assert.Equal(0, set.CountInRange(8, 2));
        Assert.Empty(set.Gaps(8, 2));
        set.RemoveRange(8, 2);
        set.AddRange(30, 20);
        Assert.Equal("1-10", set.ToString());
    }

    [Fact]
    public void BoundaryAtLongMaxValue()
    {
        var set = new ArticleRangeSet();
        set.Add(long.MaxValue);
        set.AddRange(long.MaxValue - 10, long.MaxValue - 1);
        Assert.Equal(1, set.RangeCount);
        Assert.Equal(11, set.Count);
        Assert.True(set.Contains(long.MaxValue));
        Assert.Empty(set.Gaps(long.MaxValue - 10, long.MaxValue));
        Assert.Equal(new[] { new ArticleRange(long.MaxValue - 12, long.MaxValue - 11) }, set.Gaps(long.MaxValue - 12, long.MaxValue));
        set.RemoveRange(long.MaxValue - 1, long.MaxValue);
        Assert.Equal(long.MaxValue - 2, set.Max);
        Assert.Equal(ArticleRangeSet.Parse(set.ToString()).ToString(), set.ToString());
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    [InlineData("5", "5")]
    [InlineData("1-3,5", "1-3,5")]
    [InlineData("  1-3 , 5,, 7-6, x, -4, 9-, 3-x, 1-2-3 ", "1-3,5-7")]
    [InlineData("10,9,8,7", "7-10")]
    [InlineData("99999999999999999999,1", "1")]
    [InlineData("+5,0x10,1e3,٣", "")]
    [InlineData("0-0,0", "0")]
    public void Parse_IsLenientAndIgnoresInvalidPieces(string? text, string expected)
    {
        Assert.Equal(expected, ArticleRangeSet.Parse(text).ToString());
    }

    [Fact]
    public void ArticleRange_CountAndToString()
    {
        Assert.Equal(1, new ArticleRange(5, 5).Count);
        Assert.Equal(11, new ArticleRange(0, 10).Count);
        Assert.Equal("5", new ArticleRange(5, 5).ToString());
        Assert.Equal("1-9", new ArticleRange(1, 9).ToString());
    }

    [Fact]
    public void ConstructorFromRanges_NormalizesUnsortedOverlappingInput()
    {
        var set = new ArticleRangeSet([new ArticleRange(20, 20), new ArticleRange(5, 10), new ArticleRange(1, 4), new ArticleRange(8, 12)]);
        Assert.Equal("1-12,20", set.ToString());
    }

    [Fact]
    public void Clone_IsIndependent()
    {
        var set = ArticleRangeSet.Parse("1-10");
        var clone = set.Clone();
        clone.Add(20);
        clone.Remove(5);
        Assert.Equal("1-10", set.ToString());
        Assert.Equal("1-4,6-10,20", clone.ToString());
    }

    [Fact]
    public void Json_RoundtripsAsNewsrcString()
    {
        var set = ArticleRangeSet.Parse("1-500,502,510-600");
        string json = JsonSerializer.Serialize(set);
        Assert.Equal("\"1-500,502,510-600\"", json);
        Assert.Equal(set.ToString(), JsonSerializer.Deserialize<ArticleRangeSet>(json)!.ToString());

        var state = new GroupState { Fetched = set, Read = ArticleRangeSet.Parse("7") };
        var back = JsonSerializer.Deserialize<GroupState>(JsonSerializer.Serialize(state))!;
        Assert.Equal("1-500,502,510-600", back.Fetched.ToString());
        Assert.Equal("7", back.Read.ToString());
        Assert.True(JsonSerializer.Deserialize<GroupState>("{\"Fetched\":\"\"}")!.Fetched.IsEmpty);
        Assert.Equal("3-4", JsonSerializer.Deserialize<GroupState>("{\"Fetched\":\"4,3,junk\"}")!.Fetched.ToString());
    }

    [Fact]
    public void Json_NullBecomesEmptySet()
    {
        var state = JsonSerializer.Deserialize<GroupState>("{\"Fetched\":null,\"Read\":null}")!;
        Assert.NotNull(state.Fetched);
        Assert.NotNull(state.Read);
        Assert.True(state.Fetched.IsEmpty);
    }

    private static void RunRandomOperations(int seed, long offset, int universe, int steps)
    {
        var random = new Random(seed);
        var set = new ArticleRangeSet();
        var oracle = new SortedSet<long>();
        long last = offset + (universe - 1);

        long Pick() => offset + random.Next(universe);

        (long Low, long High) PickRange(int maxLength)
        {
            long low = Pick();
            int length = random.Next(-3, maxLength);
            long high = length < 0 ? low + length : low + Math.Min(length, last - low);
            return (low, high);
        }

        for (int step = 0; step < steps; step++)
        {
            int op = random.Next(100);
            string description;
            if (op < 25)
            {
                long n = Pick();
                set.Add(n);
                oracle.Add(n);
                description = $"Add({n})";
            }
            else if (op < 45)
            {
                var (low, high) = PickRange(40);
                set.AddRange(low, high);
                for (long i = 0; i <= high - low; i++) oracle.Add(low + i);
                description = $"AddRange({low}, {high})";
            }
            else if (op < 55)
            {
                long n = Pick();
                set.Remove(n);
                oracle.Remove(n);
                description = $"Remove({n})";
            }
            else if (op < 68)
            {
                var (low, high) = PickRange(60);
                set.RemoveRange(low, high);
                if (low <= high) oracle.RemoveWhere(x => x >= low && x <= high);
                description = $"RemoveRange({low}, {high})";
            }
            else if (op < 71)
            {
                long n = Pick();
                set.TrimBelow(n);
                oracle.RemoveWhere(x => x < n);
                description = $"TrimBelow({n})";
            }
            else if (op < 72)
            {
                set.Clear();
                oracle.Clear();
                description = "Clear()";
            }
            else if (op < 80)
            {
                for (int k = 0; k < 10; k++)
                {
                    long n = Pick();
                    Assert.Equal(oracle.Contains(n), set.Contains(n));
                }
                Assert.False(offset > 0 && set.Contains(offset - 1));
                description = "Contains";
            }
            else if (op < 88)
            {
                var (low, high) = PickRange(universe);
                long expected = low <= high ? oracle.GetViewBetween(low, high).Count : 0;
                Assert.Equal(expected, set.CountInRange(low, high));
                description = $"CountInRange({low}, {high})";
            }
            else if (op < 95)
            {
                var (low, high) = PickRange(universe);
                Assert.Equal(OracleGaps(oracle, low, high), set.Gaps(low, high));
                description = $"Gaps({low}, {high})";
            }
            else
            {
                Assert.Equal(set.Ranges, ArticleRangeSet.Parse(set.ToString()).Ranges);
                Assert.Equal(set.Ranges, set.Clone().Ranges);
                var json = JsonSerializer.Serialize(set);
                Assert.Equal(set.Ranges, JsonSerializer.Deserialize<ArticleRangeSet>(json)!.Ranges);
                description = "Roundtrip";
            }

            AssertMatchesOracle(set, oracle, $"seed {seed}, step {step}: {description}");
        }
    }

    private static void AssertMatchesOracle(ArticleRangeSet set, SortedSet<long> oracle, string context)
    {
        Assert.True(oracle.Count == set.Count, $"{context}: Count {set.Count}, expected {oracle.Count}");
        Assert.Equal(oracle.Count == 0, set.IsEmpty);
        Assert.Equal(oracle.Count == 0 ? 0 : oracle.Min, set.Min);
        Assert.Equal(oracle.Count == 0 ? 0 : oracle.Max, set.Max);

        int runs = 0;
        long? previous = null;
        foreach (long n in oracle)
        {
            if (previous is null || n != previous + 1) runs++;
            previous = n;
        }
        Assert.True(runs == set.RangeCount, $"{context}: {set.RangeCount} ranges, expected {runs}");

        using var expected = oracle.GetEnumerator();
        ArticleRange? before = null;
        foreach (var range in set)
        {
            Assert.True(range.Start <= range.End, $"{context}: inverted range {range}");
            if (before is { } b) Assert.True(b.End < range.Start - 1, $"{context}: {b} and {range} overlap or touch");
            before = range;
            for (long i = 0; i <= range.End - range.Start; i++)
            {
                if (!expected.MoveNext() || expected.Current != range.Start + i)
                {
                    Assert.Fail($"{context}: member {range.Start + i} of {range} is not in the oracle");
                }
            }
        }
        Assert.False(expected.MoveNext(), $"{context}: member missing");
    }

    private static List<ArticleRange> OracleGaps(SortedSet<long> oracle, long low, long high)
    {
        var gaps = new List<ArticleRange>();
        long? gapStart = null;
        for (long i = 0; low <= high && i <= high - low; i++)
        {
            long n = low + i;
            if (!oracle.Contains(n))
            {
                gapStart ??= n;
            }
            else if (gapStart is { } start)
            {
                gaps.Add(new ArticleRange(start, n - 1));
                gapStart = null;
            }
        }
        if (gapStart is { } open) gaps.Add(new ArticleRange(open, high));
        return gaps;
    }
}
