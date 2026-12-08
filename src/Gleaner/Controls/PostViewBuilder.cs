using Gleaner.Core.Filtering;
using Gleaner.Core.Model;

namespace Gleaner.Controls;

/// <summary>Column keys of the article list (also the keys of <see cref="WindowLayout.ColumnWidths"/>).</summary>
internal static class PostColumns
{
    public const string Subject = "subject";
    public const string Parts = "parts";
    public const string Size = "size";
    public const string From = "from";
    public const string Date = "date";
    public const string Age = "age";

    public static bool IsKnown(string? key) =>
        key is Subject or Parts or Size or From or Date or Age;

    /// <summary>Direction used when a column is first clicked.</summary>
    public static bool DefaultDescending(string key) => key is Parts or Size or Date;
}

/// <summary>What a list view shows: filter, sort and grouping (immutable; built on the UI thread, used on a worker).</summary>
/// <param name="Filter">The quick filter (text + toggles); hidden posts are excluded by it.</param>
/// <param name="StickyFilter">Same text without "hide read": selected posts that only fail "hide read" stay visible.</param>
/// <param name="ShowDeleted">
/// Deleted posts (<see cref="PostFlags.Deleted"/>) are listed instead of left out; like the selection they skip "hide read"
/// (deleting marks them read), the rest of the filter still applies.
/// </param>
internal sealed record PostViewSpec(QuickFilter Filter, QuickFilter? StickyFilter, string SortColumn, bool Descending, bool GroupBySet,
    bool ShowDeleted = false);

/// <summary>A built view: the posts to show, in display order, and the sort order of the whole snapshot (for the next build).</summary>
internal sealed record PostViewResult(PostItem[] View, PostOrder Order);

/// <summary>
/// The sort order of every post of a snapshot, with the sort keys it was computed from. The keys are read from the posts
/// once per build, so a comparison never reads a live post: the header fetch changes sizes, parts and dates under the
/// group lock while a worker sorts, and comparisons over changing values are inconsistent (Array.Sort may throw, or the
/// order comes out wrong). Immutable; the next build of the same group reuses it.
/// </summary>
internal sealed class PostOrder
{
    internal PostOrder(PostItem[] snapshot, string column, bool descending, SortKeys keys, int[] indices)
    {
        Snapshot = snapshot;
        Column = column;
        Descending = descending;
        Keys = keys;
        Indices = indices;
    }

    /// <summary>The snapshot (GroupData.GetPostsSnapshot) the order belongs to.</summary>
    public PostItem[] Snapshot { get; }

    public string Column { get; }

    public bool Descending { get; }

    internal SortKeys Keys { get; }

    /// <summary>Indices into <see cref="Snapshot"/> in display order (every post, before filtering).</summary>
    internal int[] Indices { get; }
}

/// <summary>
/// The sort keys of the posts of a snapshot by snapshot index: the date (always, it breaks ties), plus the size, the parts
/// or the subject / poster for those columns.
/// </summary>
internal sealed class SortKeys
{
    private const int CancelCheckMask = 0x3FFF;

    private readonly long[] _dates;
    private readonly long[]? _numbers;
    private readonly int[]? _present;
    private readonly string?[]? _texts;

    private SortKeys(long[] dates, long[]? numbers, int[]? present, string?[]? texts)
    {
        _dates = dates;
        _numbers = numbers;
        _present = present;
        _texts = texts;
    }

    public int Count => _dates.Length;

    public static SortKeys Read(PostItem?[] posts, string column, CancellationToken ct)
    {
        int n = posts.Length;
        var dates = new long[n];
        long[]? numbers = column is PostColumns.Size or PostColumns.Parts ? new long[n] : null;
        int[]? present = column == PostColumns.Parts ? new int[n] : null;
        string?[]? texts = column is PostColumns.Subject or PostColumns.From ? new string?[n] : null;
        for (int i = 0; i < n; i++)
        {
            if ((i & CancelCheckMask) == 0) ct.ThrowIfCancellationRequested();
            var post = posts[i];
            if (post is null) continue;
            dates[i] = post.DateUtc.Ticks;
            switch (column)
            {
                case PostColumns.Size:
                    numbers![i] = post.TotalBytes;
                    break;
                case PostColumns.Parts:
                    int presentParts = post.PresentParts;
                    numbers![i] = post.IsBinary ? (post.TotalParts is > 0 and var total ? total : presentParts) : post.Lines;
                    present![i] = presentParts;
                    break;
                case PostColumns.Subject:
                    texts![i] = post.Subject;
                    break;
                case PostColumns.From:
                    texts![i] = post.From;
                    break;
            }
        }
        return new SortKeys(dates, numbers, present, texts);
    }

    /// <summary>True when post <paramref name="index"/> has the same keys here and in <paramref name="other"/> (same column).</summary>
    public bool SameKeys(int index, SortKeys other)
    {
        if (_dates[index] != other._dates[index]) return false;
        if (_numbers is not null && (other._numbers is null || _numbers[index] != other._numbers[index])) return false;
        if (_present is not null && (other._present is null || _present[index] != other._present[index])) return false;
        if (_texts is not null && (other._texts is null || !string.Equals(_texts[index], other._texts[index], StringComparison.Ordinal)))
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// Compares snapshot indices: the column (subject and poster case-insensitive), then the date for the other columns,
    /// then the snapshot order (always ascending, so equal posts keep the order in which they arrived). A total order.
    /// </summary>
    public Comparison<int> CreateComparison(string column, bool descending)
    {
        int sign = descending ? -1 : 1;
        var dates = _dates;
        switch (column)
        {
            case PostColumns.Subject or PostColumns.From:
            {
                var texts = _texts!;
                return (a, b) =>
                {
                    int c = Math.Sign(string.Compare(texts[a], texts[b], StringComparison.OrdinalIgnoreCase)) * sign;
                    if (c != 0) return c;
                    c = dates[a].CompareTo(dates[b]) * sign;
                    return c != 0 ? c : a.CompareTo(b);
                };
            }
            case PostColumns.Size:
            {
                var numbers = _numbers!;
                return (a, b) =>
                {
                    int c = numbers[a].CompareTo(numbers[b]) * sign;
                    if (c != 0) return c;
                    c = dates[a].CompareTo(dates[b]) * sign;
                    return c != 0 ? c : a.CompareTo(b);
                };
            }
            case PostColumns.Parts:
            {
                var numbers = _numbers!;
                var present = _present!;
                return (a, b) =>
                {
                    int c = numbers[a].CompareTo(numbers[b]);
                    if (c == 0) c = present[a].CompareTo(present[b]);
                    c *= sign;
                    if (c != 0) return c;
                    c = dates[a].CompareTo(dates[b]) * sign;
                    return c != 0 ? c : a.CompareTo(b);
                };
            }
            case PostColumns.Age:
                // A small age is a recent date: ascending age = newest first.
                return (a, b) =>
                {
                    int c = dates[b].CompareTo(dates[a]) * sign;
                    return c != 0 ? c : a.CompareTo(b);
                };
            default:
                return (a, b) =>
                {
                    int c = dates[a].CompareTo(dates[b]) * sign;
                    return c != 0 ? c : a.CompareTo(b);
                };
        }
    }
}

/// <summary>
/// Filters and sorts a post snapshot for the article list. Pure: it reads the posts (without the group lock) but never
/// changes them or shares state, so it runs on the UI thread or on a worker. The sort works on keys read once per build
/// (<see cref="SortKeys"/>), never on the live posts.
/// </summary>
/// <remarks>
/// The whole snapshot is sorted, then filtered in sorted order, and the order is handed back (<see cref="PostOrder"/>).
/// The next build of the same group passes it in: when the new snapshot still starts with the same posts (the collector
/// only appends, until posts expire or are purged), only the new posts and those whose keys changed are sorted and merged
/// into it. A rebuild because flags changed (read, queued, downloaded, deleted, rule-hidden) or the filter changed then
/// costs O(n) instead of a full sort, and a header chunk O(n + k log k) for k new or changed posts.
/// </remarks>
internal static class PostViewBuilder
{
    private const int CancelCheckMask = 0x3FFF;

    public static PostItem[] Build(PostItem[] snapshot, PostViewSpec spec, IReadOnlySet<PostItem>? sticky, DateTime nowUtc,
        CancellationToken ct) => Build(snapshot, spec, sticky, null, nowUtc, ct).View;

    /// <param name="snapshot">The group's posts (GroupData.GetPostsSnapshot).</param>
    /// <param name="spec">Filter, sort and grouping.</param>
    /// <param name="sticky">Selected posts: they only need to match <see cref="PostViewSpec.StickyFilter"/>.</param>
    /// <param name="previous">The order of the previous build of this group, or null.</param>
    /// <param name="nowUtc">The time for age filters.</param>
    /// <param name="ct">Cancels the build.</param>
    public static PostViewResult Build(PostItem[] snapshot, PostViewSpec spec, IReadOnlySet<PostItem>? sticky, PostOrder? previous,
        DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(spec);

        var order = Sort(snapshot, spec.SortColumn, spec.Descending, previous, ct);
        var indices = order.Indices;
        var filtered = new List<PostItem>(Math.Min(snapshot.Length, 1024));
        for (int i = 0; i < indices.Length; i++)
        {
            if ((i & CancelCheckMask) == 0) ct.ThrowIfCancellationRequested();
            var post = snapshot[indices[i]];
            if (post is null) continue;
            bool deleted = post.HasFlag(PostFlags.Deleted);
            if (deleted && !spec.ShowDeleted) continue;
            if (spec.Filter.Matches(post, nowUtc)
                || (spec.StickyFilter is not null && (deleted || (sticky is not null && sticky.Contains(post)))
                    && spec.StickyFilter.Matches(post, nowUtc)))
            {
                filtered.Add(post);
            }
        }

        var items = filtered.ToArray();
        ct.ThrowIfCancellationRequested();
        return new PostViewResult(spec.GroupBySet ? GroupSets(items) : items, order);
    }

    /// <summary>
    /// Stable sort of the whole snapshot by the column; date is the tie-breaker, then the snapshot order. Reuses
    /// <paramref name="previous"/> when it can (see the class remarks).
    /// </summary>
    private static PostOrder Sort(PostItem[] snapshot, string column, bool descending, PostOrder? previous, CancellationToken ct)
    {
        if (!PostColumns.IsKnown(column)) column = PostColumns.Date;
        var keys = SortKeys.Read(snapshot, column, ct);
        var compare = keys.CreateComparison(column, descending);
        if (previous is not null && previous.Column == column && previous.Descending == descending
            && Update(previous, snapshot, keys, compare, ct) is { } updated)
        {
            return new PostOrder(snapshot, column, descending, keys, updated);
        }

        var indices = new int[snapshot.Length];
        for (int i = 0; i < indices.Length; i++) indices[i] = i;
        ct.ThrowIfCancellationRequested();
        Array.Sort(indices, compare);
        return new PostOrder(snapshot, column, descending, keys, indices);
    }

    /// <summary>
    /// The previous order with the new posts and the posts whose keys changed sorted in; null when the snapshot does not
    /// start with the previous snapshot's posts (posts expired or were purged) or so much changed that a full sort is as
    /// fast. The result is exactly the order a full sort gives: the posts that kept their keys keep their relative order.
    /// </summary>
    private static int[]? Update(PostOrder previous, PostItem[] snapshot, SortKeys keys, Comparison<int> compare, CancellationToken ct)
    {
        var old = previous.Snapshot;
        int n0 = old.Length, n = snapshot.Length;
        if (n < n0 || previous.Keys.Count != n0 || previous.Indices.Length != n0) return null;

        bool[]? changed = null;
        int dirtyCount = n - n0;
        for (int i = 0; i < n0; i++)
        {
            if ((i & CancelCheckMask) == 0) ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(old[i], snapshot[i])) return null;
            if (keys.SameKeys(i, previous.Keys)) continue;
            (changed ??= new bool[n0])[i] = true;
            dirtyCount++;
        }
        if (dirtyCount == 0) return previous.Indices;
        if (dirtyCount > n / 4) return null;

        var dirty = new int[dirtyCount];
        int d = 0;
        if (changed is not null)
        {
            for (int i = 0; i < n0; i++)
            {
                if (changed[i]) dirty[d++] = i;
            }
        }
        for (int i = n0; i < n; i++) dirty[d++] = i;
        ct.ThrowIfCancellationRequested();
        Array.Sort(dirty, compare);

        var result = new int[n];
        int r = 0, j = 0;
        var clean = previous.Indices;
        for (int k = 0; k < clean.Length; k++)
        {
            if ((k & CancelCheckMask) == 0) ct.ThrowIfCancellationRequested();
            int index = clean[k];
            if (changed is not null && changed[index]) continue;
            while (j < dirty.Length && compare(dirty[j], index) < 0) result[r++] = dirty[j++];
            result[r++] = index;
        }
        while (j < dirty.Length) result[r++] = dirty[j++];
        return r == n ? result : null;
    }

    /// <summary>
    /// Keeps the files of a post set (same poster + SetKey) together: a set appears where its first file is in the
    /// sorted order, its files ordered by FileIndex then subject.
    /// </summary>
    private static PostItem[] GroupSets(PostItem[] sorted)
    {
        var sets = new Dictionary<(string From, string SetKey), List<PostItem>>();
        foreach (var post in sorted)
        {
            if (post.Kind != PostKind.Binary || post.SetKey is null) continue;
            var key = (post.From ?? "", post.SetKey);
            if (!sets.TryGetValue(key, out var files))
            {
                files = new List<PostItem>(2);
                sets.Add(key, files);
            }
            files.Add(post);
        }
        if (sets.Count == 0) return sorted;

        var result = new PostItem[sorted.Length];
        int n = 0;
        var emitted = new HashSet<(string, string)>();
        foreach (var post in sorted)
        {
            if (post.Kind != PostKind.Binary || post.SetKey is null)
            {
                result[n++] = post;
                continue;
            }
            var key = (post.From ?? "", post.SetKey);
            if (!emitted.Add(key)) continue;
            var files = sets[key];
            if (files.Count == 1)
            {
                result[n++] = files[0];
                continue;
            }
            foreach (var file in files.OrderBy(f => f.FileIndex).ThenBy(f => f.Subject, StringComparer.OrdinalIgnoreCase))
            {
                result[n++] = file;
            }
        }
        return result;
    }
}
