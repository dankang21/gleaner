using Gleaner.Core.Model;

namespace Gleaner.Core.Services;

/// <summary>
/// Bulk updates of an <see cref="ArticleRangeSet"/> (read marks of large selections). One number at a time costs a
/// List insert or remove per number, which moves every later range: O(n²) for a selection in an unlucky order. These
/// helpers sort the numbers, merge them with the existing ranges in one linear pass and refill the set in ascending order
/// (every refill step appends), so any selection costs O((n + r) log(n + r)). Callers hold the set's lock.
/// </summary>
internal static class ArticleRangeBulk
{
    /// <summary>Up to this many ranges are applied one by one (cheaper than rebuilding a big set).</summary>
    private const int SmallBatch = 16;

    /// <summary>
    /// Ascending, coalesced ranges of the positive numbers in <paramref name="numbers"/> (sorted in place; duplicates and
    /// numbers below 1 are ignored).
    /// </summary>
    public static List<ArticleRange> ToRanges(List<long> numbers)
    {
        var ranges = new List<ArticleRange>();
        if (numbers.Count == 0) return ranges;
        numbers.Sort();
        bool open = false;
        long start = 0, end = 0;
        foreach (long n in numbers)
        {
            if (n < 1) continue;
            if (open && (end == long.MaxValue || n <= end + 1))
            {
                if (n > end) end = n;
                continue;
            }
            if (open) ranges.Add(new ArticleRange(start, end));
            start = end = n;
            open = true;
        }
        if (open) ranges.Add(new ArticleRange(start, end));
        return ranges;
    }

    /// <summary>Adds <paramref name="numbers"/> (any order; sorted in place).</summary>
    public static void AddAll(ArticleRangeSet set, List<long> numbers)
    {
        if (numbers.Count > 0) UnionWith(set, ToRanges(numbers));
    }

    /// <summary>Removes <paramref name="numbers"/> (any order; sorted in place).</summary>
    public static void RemoveAll(ArticleRangeSet set, List<long> numbers)
    {
        if (numbers.Count > 0) ExceptWith(set, ToRanges(numbers));
    }

    /// <summary>Adds <paramref name="ranges"/> (ascending, non-overlapping).</summary>
    public static void UnionWith(ArticleRangeSet set, IReadOnlyList<ArticleRange> ranges)
    {
        if (ranges.Count == 0) return;
        if (ranges.Count <= SmallBatch || set.IsEmpty)
        {
            // An empty set fills by appending anyway.
            foreach (var r in ranges) set.AddRange(r.Start, r.End);
            return;
        }
        var merged = Merge(set.Ranges, ranges);
        if (!SameRanges(merged, set.Ranges)) Refill(set, merged);
    }

    /// <summary>Removes <paramref name="ranges"/> (ascending, non-overlapping).</summary>
    public static void ExceptWith(ArticleRangeSet set, IReadOnlyList<ArticleRange> ranges)
    {
        if (ranges.Count == 0 || set.IsEmpty) return;
        if (ranges.Count <= SmallBatch)
        {
            foreach (var r in ranges) set.RemoveRange(r.Start, r.End);
            return;
        }

        var existing = set.Ranges;
        var kept = new List<ArticleRange>(existing.Count + 1);
        bool changed = false;
        int j = 0;
        for (int i = 0; i < existing.Count; i++)
        {
            var r = existing[i];
            long start = r.Start;
            bool consumed = false;
            while (j < ranges.Count && ranges[j].End < start) j++;
            int k = j;
            while (k < ranges.Count && ranges[k].Start <= r.End)
            {
                var cut = ranges[k];
                changed = true;
                if (cut.Start > start) kept.Add(new ArticleRange(start, cut.Start - 1));
                if (cut.End >= r.End)
                {
                    consumed = true; // the cut may reach into the next range: it stays current
                    break;
                }
                start = cut.End + 1;
                k++;
            }
            if (!consumed) kept.Add(new ArticleRange(start, r.End));
            j = k;
        }
        if (changed) Refill(set, kept);
    }

    /// <summary>Union of two ascending lists of non-overlapping ranges, coalesced (adjacent ranges join).</summary>
    public static List<ArticleRange> Merge(IReadOnlyList<ArticleRange> a, IReadOnlyList<ArticleRange> b)
    {
        var merged = new List<ArticleRange>(a.Count + b.Count);
        int i = 0, j = 0;
        while (i < a.Count || j < b.Count)
        {
            var next = j >= b.Count || (i < a.Count && a[i].Start <= b[j].Start) ? a[i++] : b[j++];
            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (last.End == long.MaxValue || next.Start <= last.End + 1)
                {
                    if (next.End > last.End) merged[^1] = new ArticleRange(last.Start, next.End);
                    continue;
                }
            }
            merged.Add(next);
        }
        return merged;
    }

    private static bool SameRanges(List<ArticleRange> a, IReadOnlyList<ArticleRange> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    /// <summary>Replaces the content with <paramref name="ranges"/> (ascending, disjoint, not adjacent): every add appends.</summary>
    private static void Refill(ArticleRangeSet set, List<ArticleRange> ranges)
    {
        set.Clear();
        foreach (var r in ranges) set.AddRange(r.Start, r.End);
    }
}
