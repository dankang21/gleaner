using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gleaner.Core.Model;

/// <summary>Inclusive range of article numbers.</summary>
public readonly record struct ArticleRange(long Start, long End)
{
    public long Count => End - Start + 1;
    public override string ToString() => Start == End
        ? Start.ToString(CultureInfo.InvariantCulture)
        : $"{Start.ToString(CultureInfo.InvariantCulture)}-{End.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// A set of article numbers stored as sorted, non-overlapping, non-adjacent inclusive ranges
/// (newsrc style, e.g. "1-500,502,510-600"). Serialized to JSON as that string.
/// Article numbers must be &gt;= 0. Not thread-safe.
/// </summary>
[JsonConverter(typeof(ArticleRangeSetJsonConverter))]
public sealed class ArticleRangeSet : IEnumerable<ArticleRange>
{
    private readonly List<ArticleRange> _ranges = new();

    public ArticleRangeSet() { }

    public ArticleRangeSet(IEnumerable<ArticleRange> ranges)
    {
        foreach (var r in ranges) AddRange(r.Start, r.End);
    }

    /// <summary>Number of stored ranges.</summary>
    public int RangeCount => _ranges.Count;

    public bool IsEmpty => _ranges.Count == 0;

    /// <summary>Total amount of numbers in the set.</summary>
    public long Count
    {
        get
        {
            long n = 0;
            foreach (var r in _ranges) n += r.Count;
            return n;
        }
    }

    /// <summary>Smallest member, or 0 when empty.</summary>
    public long Min => _ranges.Count == 0 ? 0 : _ranges[0].Start;

    /// <summary>Largest member, or 0 when empty.</summary>
    public long Max => _ranges.Count == 0 ? 0 : _ranges[^1].End;

    public IReadOnlyList<ArticleRange> Ranges => _ranges;

    public bool Contains(long n)
    {
        int i = FirstWithEndAtLeast(n);
        return i < _ranges.Count && _ranges[i].Start <= n;
    }

    public void Add(long n) => AddRange(n, n);

    public void AddRange(long start, long end)
    {
        if (end < start) return;
        if (start < 0) throw new ArgumentOutOfRangeException(nameof(start), "Article numbers must be >= 0.");

        long touchLow = start == 0 ? 0 : start - 1;           // adjacent ranges merge
        long touchHigh = end == long.MaxValue ? end : end + 1;

        int i = FirstWithEndAtLeast(touchLow);
        if (i == _ranges.Count || _ranges[i].Start > touchHigh)
        {
            _ranges.Insert(i, new ArticleRange(start, end));
            return;
        }

        long newStart = Math.Min(start, _ranges[i].Start);
        long newEnd = end;
        int j = i;
        while (j < _ranges.Count && _ranges[j].Start <= touchHigh)
        {
            newEnd = Math.Max(newEnd, _ranges[j].End);
            j++;
        }
        _ranges[i] = new ArticleRange(newStart, newEnd);
        if (j - i - 1 > 0) _ranges.RemoveRange(i + 1, j - i - 1);
    }

    public void Remove(long n) => RemoveRange(n, n);

    public void RemoveRange(long start, long end)
    {
        if (end < start) return;
        int i = FirstWithEndAtLeast(start);
        while (i < _ranges.Count && _ranges[i].Start <= end)
        {
            var r = _ranges[i];
            if (r.Start < start && r.End > end)
            {
                _ranges[i] = new ArticleRange(r.Start, start - 1);
                _ranges.Insert(i + 1, new ArticleRange(end + 1, r.End));
                return;
            }
            if (r.Start < start)
            {
                _ranges[i] = new ArticleRange(r.Start, start - 1);
                i++;
                continue;
            }
            if (r.End > end)
            {
                _ranges[i] = new ArticleRange(end + 1, r.End);
                return;
            }
            _ranges.RemoveAt(i);
        }
    }

    /// <summary>Removes every number below <paramref name="low"/>.</summary>
    public void TrimBelow(long low)
    {
        if (low <= 0) return;
        RemoveRange(0, low - 1);
    }

    public void Clear() => _ranges.Clear();

    /// <summary>How many members fall inside [low, high].</summary>
    public long CountInRange(long low, long high)
    {
        if (high < low) return 0;
        long n = 0;
        for (int i = FirstWithEndAtLeast(low); i < _ranges.Count && _ranges[i].Start <= high; i++)
        {
            var r = _ranges[i];
            n += Math.Min(r.End, high) - Math.Max(r.Start, low) + 1;
        }
        return n;
    }

    /// <summary>The sub-ranges of [low, high] that are NOT in the set, in ascending order.</summary>
    public List<ArticleRange> Gaps(long low, long high)
    {
        var gaps = new List<ArticleRange>();
        if (high < low) return gaps;
        long cursor = low;
        for (int i = FirstWithEndAtLeast(low); i < _ranges.Count && _ranges[i].Start <= high; i++)
        {
            var r = _ranges[i];
            if (r.Start > cursor) gaps.Add(new ArticleRange(cursor, r.Start - 1));
            if (r.End >= high) return gaps;
            cursor = r.End + 1;
        }
        if (cursor <= high) gaps.Add(new ArticleRange(cursor, high));
        return gaps;
    }

    public ArticleRangeSet Clone() => new(_ranges);

    public IEnumerator<ArticleRange> GetEnumerator() => _ranges.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString()
    {
        var sb = new StringBuilder();
        foreach (var r in _ranges)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(r.ToString());
        }
        return sb.ToString();
    }

    /// <summary>Parses "1-5,7,9-12". Invalid pieces are ignored.</summary>
    public static ArticleRangeSet Parse(string? text)
    {
        var set = new ArticleRangeSet();
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (var raw in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = raw.IndexOf('-', 1 < raw.Length ? 1 : 0);
            if (dash > 0)
            {
                if (long.TryParse(raw.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var a)
                    && long.TryParse(raw.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var b))
                    set.AddRange(Math.Min(a, b), Math.Max(a, b));
            }
            else if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                set.Add(n);
            }
        }
        return set;
    }

    /// <summary>Index of the first range whose End is &gt;= value (binary search).</summary>
    private int FirstWithEndAtLeast(long value)
    {
        int lo = 0, hi = _ranges.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_ranges[mid].End < value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}

public sealed class ArticleRangeSetJsonConverter : JsonConverter<ArticleRangeSet>
{
    /// <summary>Lets <see cref="Read"/> turn a JSON null into an empty set (otherwise null would be assigned).</summary>
    public override bool HandleNull => true;

    public override ArticleRangeSet Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? new ArticleRangeSet() : ArticleRangeSet.Parse(reader.GetString());

    public override void Write(Utf8JsonWriter writer, ArticleRangeSet? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value?.ToString() ?? "");
}
