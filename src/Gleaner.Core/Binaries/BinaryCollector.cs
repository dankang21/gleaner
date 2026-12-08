using System.Buffers;
using System.Runtime.InteropServices;
using Gleaner.Core.Model;

namespace Gleaner.Core.Binaries;

/// <summary>
/// Combines overview headers into <see cref="PostItem"/>s (collapsed multipart posts).
/// Headers whose subject has a part counter (or yEnc marker) and the same (From, SubjectInfo.Key) are merged
/// into one Binary item: segments kept sorted by part number, duplicate part numbers ignored (first wins),
/// TotalBytes/DateUtc (earliest)/TotalParts maintained. Everything else becomes a Text item with one segment.
/// Single-part yEnc posts ("(1/1)" or yEnc without counter) are Binary items with TotalParts 1.
/// Not thread-safe (the owner locks). Must handle millions of headers: O(1) amortized per Add,
/// minimal allocations per header (do not keep the ArticleHeader objects).
/// </summary>
/// <remarks>
/// <para>Binary rule: <see cref="SubjectInfo.IsBinary"/> (a part counter AND (yEnc OR a file name)). The grouping key is
/// From + "\n" + <see cref="SubjectInfo.Key"/> (ordinal). FileName, SetKey, FileIndex and FileCount come from the first
/// header of an item. Text items have one segment with Part 1 and Lines/Bytes from the header.</para>
/// <para>Part 0 ("pic.jpg (00/12)"): without a yEnc marker this is the old descriptive text part of a UU post and becomes
/// a separate Text item; with yEnc it is merged as segment 0 (yEnc data carries its own offsets; some posters count
/// from 0). Such a post is taken as numbered 0..y-1 (y parts) until part y shows up too; then it is numbered 0..y and
/// TotalParts becomes y + 1, so a missing middle part ("0, 2, 3 of 3") is never reported as complete. The only
/// ambiguous case left is a 0..y post that lacks exactly its last part.</para>
/// <para>Cost: parts that arrive in ascending order are appended in O(1) and the lookup of an existing item allocates
/// nothing. A part that arrives before already present higher parts is inserted in place, which moves the tail of the
/// segment list. When headers are loaded in large out-of-order batches (e.g. newest chunk first), use
/// <see cref="AddRange"/>, which merges such parts once per item at the end of the batch.</para>
/// </remarks>
public sealed class BinaryCollector
{
    private const int InitialSegmentCapacity = 8;
    private const int MaxRetainedKeyBuffer = 4096;

    private readonly Dictionary<string, PostItem> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PostItem>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    private readonly List<PostItem> _items = new();
    private char[] _keyBuffer = new char[256];

    // AddRange state: out-of-order parts per item, merged when the batch ends.
    private readonly Dictionary<PostItem, List<PendingSegment>> _pending = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<List<PendingSegment>> _pendingListPool = new();
    private bool _batching;
    private int _pendingSequence;

    public BinaryCollector() => _lookup = _byKey.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>
    /// When set, a binary item's <see cref="PostItem.Subject"/> is the subject of its lowest part seen so far instead of
    /// the first one added, so it does not depend on the order the parts arrive in (header chunks are fetched newest
    /// first). Default false: the subject of the first part seen.
    /// </summary>
    public bool SubjectFromLowestPart { get; init; }

    /// <summary>Adds a header; returns the item it was added to (new or existing).</summary>
    public PostItem Add(ArticleHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return AddCore(header);
    }

    /// <summary>
    /// Adds many headers. The result is identical to calling <see cref="Add"/> for each header in order, but parts that
    /// arrive out of order are merged once per item at the end, so any arrival order costs O(n log n) overall.
    /// </summary>
    public void AddRange(IEnumerable<ArticleHeader> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        if (_batching) throw new InvalidOperationException("AddRange is not reentrant.");
        _batching = true;
        try
        {
            foreach (var header in headers)
            {
                ArgumentNullException.ThrowIfNull(header, nameof(headers));
                AddCore(header);
            }
        }
        finally
        {
            _batching = false;
            FlushPending();
        }
    }

    /// <summary>All items in order of first appearance.</summary>
    public IReadOnlyList<PostItem> Items => _items;

    /// <summary>
    /// The binary item that a header with this subject and poster belongs to (the same grouping key), or null when there
    /// is none or such a header makes a text item. Only reads: it may run alongside other readers.
    /// </summary>
    public PostItem? FindBinary(string? subject, string? from)
    {
        subject ??= string.Empty;
        from ??= string.Empty;
        var scan = SubjectParser.Scan(subject);
        if (MakesText(in scan)) return null;
        int keyLength = from.Length + 1 + SubjectParser.GetKeyLength(subject.Length, in scan);
        char[] buffer = ArrayPool<char>.Shared.Rent(keyLength);
        try
        {
            var key = buffer.AsSpan(0, keyLength);
            WriteKey(key, subject, from, in scan);
            return _lookup.TryGetValue(key, out var item) ? item : null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    public int Count => _items.Count;

    public void Clear()
    {
        _byKey.Clear();
        _items.Clear();
        _pending.Clear();
        _pendingSequence = 0;
    }

    /// <summary>
    /// Removes segments with ArticleNumber &lt; <paramref name="minArticleNumber"/> (expiry), drops items left
    /// without segments, recomputes sizes. Returns the number of items removed.
    /// </summary>
    public int RemoveBelow(long minArticleNumber)
    {
        FlushPending();   // only non-empty when called from inside an AddRange enumeration
        int removed = 0, write = 0;
        for (int read = 0; read < _items.Count; read++)
        {
            var item = _items[read];
            var segments = item.Segments;
            var span = CollectionsMarshal.AsSpan(segments);
            int kept = 0;
            long bytes = 0;
            for (int i = 0; i < span.Length; i++)
            {
                if (span[i].ArticleNumber < minArticleNumber) continue;
                bytes += span[i].Bytes;
                span[kept++] = span[i];
            }
            if (kept != span.Length)
            {
                segments.RemoveRange(kept, span.Length - kept);
                item.TotalBytes = bytes;
            }
            if (kept == 0)
            {
                removed++;
                if (item.Kind == PostKind.Binary
                    && _byKey.TryGetValue(item.GroupingKey, out var mapped) && ReferenceEquals(mapped, item))
                {
                    _byKey.Remove(item.GroupingKey);
                }
                continue;
            }
            _items[write++] = item;
        }
        if (write < _items.Count) _items.RemoveRange(write, _items.Count - write);
        return removed;
    }

    /// <summary>
    /// Removes the segments whose article number <paramref name="match"/> selects (e.g. headers about to be replaced by
    /// ones read again), drops items left without segments and recomputes the sizes of the others; their subject, date
    /// and part count stay (a part added again later updates them as usual). Returns the number of items removed.
    /// </summary>
    public int RemoveArticles(Predicate<long> match)
    {
        ArgumentNullException.ThrowIfNull(match);
        FlushPending();   // only non-empty when called from inside an AddRange enumeration
        int removed = 0, write = 0;
        for (int read = 0; read < _items.Count; read++)
        {
            var item = _items[read];
            var segments = item.Segments;
            var span = CollectionsMarshal.AsSpan(segments);
            int kept = 0;
            long bytes = 0;
            for (int i = 0; i < span.Length; i++)
            {
                if (match(span[i].ArticleNumber)) continue;
                bytes += span[i].Bytes;
                span[kept++] = span[i];
            }
            if (kept != span.Length)
            {
                segments.RemoveRange(kept, span.Length - kept);
                item.TotalBytes = bytes;
            }
            if (kept == 0)
            {
                removed++;
                if (item.Kind == PostKind.Binary && item.GroupingKey is { } key
                    && _byKey.TryGetValue(key, out var mapped) && ReferenceEquals(mapped, item))
                {
                    _byKey.Remove(key);
                }
                continue;
            }
            _items[write++] = item;
        }
        if (write < _items.Count) _items.RemoveRange(write, _items.Count - write);
        return removed;
    }

    /// <summary>
    /// Removes the items <paramref name="match"/> selects (e.g. expired posts whose article numbers interleave with
    /// newer ones, which <see cref="RemoveBelow"/> cannot remove). One pass over the items; the order of the others is
    /// kept. Returns the number of items removed.
    /// </summary>
    public int RemoveWhere(Predicate<PostItem> match)
    {
        ArgumentNullException.ThrowIfNull(match);
        FlushPending();   // only non-empty when called from inside an AddRange enumeration
        int write = 0;
        for (int read = 0; read < _items.Count; read++)
        {
            var item = _items[read];
            if (!match(item))
            {
                _items[write++] = item;
                continue;
            }
            if (item.Kind == PostKind.Binary && item.GroupingKey is { } key
                && _byKey.TryGetValue(key, out var mapped) && ReferenceEquals(mapped, item))
            {
                _byKey.Remove(key);
            }
        }
        int removed = _items.Count - write;
        if (removed > 0) _items.RemoveRange(write, removed);
        return removed;
    }

    // ---- Core ----------------------------------------------------------------------------------------------

    private PostItem AddCore(ArticleHeader header)
    {
        string subject = header.Subject ?? string.Empty;
        string from = header.From ?? string.Empty;
        var scan = SubjectParser.Scan(subject);
        if (MakesText(in scan)) return AddText(header, subject, from);

        int keyLength = from.Length + 1 + SubjectParser.GetKeyLength(subject.Length, in scan);
        char[]? rented = null;
        Span<char> key;
        if (keyLength <= _keyBuffer.Length)
        {
            key = _keyBuffer.AsSpan(0, keyLength);
        }
        else if (keyLength <= MaxRetainedKeyBuffer)
        {
            _keyBuffer = new char[Math.Min(MaxRetainedKeyBuffer, Math.Max(keyLength, _keyBuffer.Length * 2))];
            key = _keyBuffer.AsSpan(0, keyLength);
        }
        else
        {
            rented = ArrayPool<char>.Shared.Rent(keyLength);
            key = rented.AsSpan(0, keyLength);
        }

        try
        {
            WriteKey(key, subject, from, in scan);

            var segment = new BinarySegment(scan.Part, header.Number, header.MessageId ?? string.Empty, Math.Max(0, header.Bytes));
            if (_lookup.TryGetValue(key, out var item))
            {
                if (scan.TotalParts > item.TotalParts) item.TotalParts = scan.TotalParts;
                AddSegment(item, segment, header.DateUtc, SubjectFromLowestPart ? subject : null);
                AdjustZeroBasedTotal(item);
                return item;
            }

            string keyString = new(key);
            SubjectParser.GetDetails(subject, in scan, out var fileName, out int fileIndex, out int fileCount, out var setKey);
            item = new PostItem
            {
                Kind = PostKind.Binary,
                Subject = subject,
                From = from,
                DateUtc = header.DateUtc,
                FileName = fileName,
                SetKey = setKey,
                FileIndex = fileIndex,
                FileCount = fileCount,
                TotalParts = scan.TotalParts,
                TotalBytes = segment.Bytes,
                GroupingKey = keyString,
            };
            item.Segments.Capacity = Math.Clamp(scan.TotalParts, 1, InitialSegmentCapacity);
            item.Segments.Add(segment);
            _byKey.Add(keyString, item);
            _items.Add(item);
            return item;
        }
        finally
        {
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>Text items: no part counter (or neither yEnc nor a file name), or the descriptive part 0 of a UU post.</summary>
    private static bool MakesText(in SubjectScan scan) => !scan.IsBinary || (scan.Part == 0 && !scan.IsYEnc);

    /// <summary>The grouping key: From + "\n" + the subject's key.</summary>
    private static void WriteKey(Span<char> key, string subject, string from, in SubjectScan scan)
    {
        from.CopyTo(key);
        key[from.Length] = '\n';
        SubjectParser.WriteKey(key[(from.Length + 1)..], subject, in scan);
    }

    private PostItem AddText(ArticleHeader header, string subject, string from)
    {
        int bytes = Math.Max(0, header.Bytes);
        var item = new PostItem
        {
            Kind = PostKind.Text,
            Subject = subject,
            From = from,
            DateUtc = header.DateUtc,
            TotalBytes = bytes,
            Lines = Math.Max(0, header.Lines),
        };
        item.Segments.Capacity = 1;
        item.Segments.Add(new BinarySegment(1, header.Number, header.MessageId ?? string.Empty, bytes));
        _items.Add(item);
        return item;
    }

    /// <param name="subject">The part's subject when <see cref="SubjectFromLowestPart"/> is set (else null).</param>
    private void AddSegment(PostItem item, BinarySegment segment, DateTime dateUtc, string? subject)
    {
        var segments = item.Segments;
        int count = segments.Count;
        if (count == 0 || segments[count - 1].Part < segment.Part)
        {
            segments.Add(segment);
            Account(item, segment.Bytes, dateUtc);
            if (count == 0 && subject is not null) item.Subject = subject;
            return;
        }
        if (segments[count - 1].Part == segment.Part) return;

        int index = FindPart(CollectionsMarshal.AsSpan(segments), segment.Part);
        if (index >= 0) return;

        if (_batching)
        {
            if (!_pending.TryGetValue(item, out var list))
            {
                list = _pendingListPool.Count > 0 ? _pendingListPool.Pop() : new List<PendingSegment>();
                _pending.Add(item, list);
            }
            list.Add(new PendingSegment(segment, dateUtc, _pendingSequence++, subject));
            return;
        }

        segments.Insert(~index, segment);
        Account(item, segment.Bytes, dateUtc);
        if (~index == 0 && subject is not null) item.Subject = subject;
    }

    private static void Account(PostItem item, int bytes, DateTime dateUtc)
    {
        item.TotalBytes += bytes;
        if (dateUtc != default && (item.DateUtc == default || dateUtc < item.DateUtc)) item.DateUtc = dateUtc;
    }

    /// <summary>
    /// Part 0 and part y of "(x/y)" both present: the post is numbered 0..y, i.e. y + 1 parts. Every part of an item has
    /// the same y (it is part of the key) and parts never exceed y, so the total is raised at most once.
    /// </summary>
    private static void AdjustZeroBasedTotal(PostItem item)
    {
        var segments = item.Segments;
        if (segments.Count > 1 && segments[0].Part == 0 && segments[^1].Part == item.TotalParts && item.TotalParts < int.MaxValue)
            item.TotalParts++;
    }

    /// <summary>Binary search by part number: index when found, else the bitwise complement of the insert position.</summary>
    private static int FindPart(ReadOnlySpan<BinarySegment> segments, int part)
    {
        int lo = 0, hi = segments.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            int p = segments[mid].Part;
            if (p == part) return mid;
            if (p < part) lo = mid + 1;
            else hi = mid - 1;
        }
        return ~lo;
    }

    private void FlushPending()
    {
        if (_pending.Count == 0) return;
        foreach (var (item, list) in _pending)
        {
            MergePending(item, list);
            list.Clear();
            if (_pendingListPool.Count < 64) _pendingListPool.Push(list);
        }
        _pending.Clear();
        _pendingSequence = 0;
    }

    /// <summary>Merges the batch's out-of-order parts of one item: sort, drop duplicates (first seen wins), merge in place.</summary>
    private static void MergePending(PostItem item, List<PendingSegment> list)
    {
        list.Sort(static (a, b) => a.Segment.Part != b.Segment.Part
            ? a.Segment.Part.CompareTo(b.Segment.Part)
            : a.Sequence.CompareTo(b.Sequence));

        var segments = item.Segments;
        var existing = CollectionsMarshal.AsSpan(segments);
        var pending = CollectionsMarshal.AsSpan(list);
        int unique = 0, j = 0, lastPart = -1;
        for (int i = 0; i < pending.Length; i++)
        {
            int part = pending[i].Segment.Part;
            if (part == lastPart) continue;
            lastPart = part;
            while (j < existing.Length && existing[j].Part < part) j++;
            if (j < existing.Length && existing[j].Part == part) continue;
            pending[unique++] = pending[i];
        }
        if (unique == 0) return;

        int oldCount = existing.Length;
        // A part below every present one: with SubjectFromLowestPart its subject becomes the item's.
        if (pending[0].Subject is { } lowest && (oldCount == 0 || pending[0].Segment.Part < existing[0].Part)) item.Subject = lowest;
        CollectionsMarshal.SetCount(segments, oldCount + unique);
        var all = CollectionsMarshal.AsSpan(segments);
        int a = oldCount - 1, b = unique - 1, k = oldCount + unique - 1;
        while (b >= 0)
        {
            if (a >= 0 && all[a].Part > pending[b].Segment.Part) all[k--] = all[a--];
            else all[k--] = pending[b--].Segment;
        }
        for (int i = 0; i < unique; i++) Account(item, pending[i].Segment.Bytes, pending[i].DateUtc);
        AdjustZeroBasedTotal(item);
    }

    /// <summary>An out-of-order part waiting for the end of the batch; Subject only with SubjectFromLowestPart.</summary>
    private readonly record struct PendingSegment(BinarySegment Segment, DateTime DateUtc, int Sequence, string? Subject);
}
