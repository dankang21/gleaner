using System.Numerics;

namespace Gleaner.Core.Services;

/// <summary>
/// Compact set of article numbers: a sparse paged bitmap (4,096 numbers per 512-byte page). Used to recognise headers
/// that are already loaded (crash leftovers in the cache, duplicate overview lines) without keeping the headers.
/// Only positive numbers can be members. Not thread-safe; while nobody changes it, any number of threads may read it.
/// </summary>
internal sealed class ArticleNumberSet
{
    private const int PageShift = 12;
    private const long PageMask = (1L << PageShift) - 1;
    private const int WordsPerPage = (1 << PageShift) / 64;

    private readonly Dictionary<long, ulong[]> _pages = new();

    /// <summary>The page looked up last, with its key in one object: readers on other threads never see a torn pair.</summary>
    private CachedPage? _cached;

    public long Count { get; private set; }

    public bool Contains(long number)
    {
        if (number <= 0) return false;
        var page = Find(number >> PageShift);
        if (page is null) return false;
        int bit = (int)(number & PageMask);
        return (page[bit >> 6] & (1UL << (bit & 63))) != 0;
    }

    /// <summary>Adds <paramref name="number"/>; false when it is present already or not positive.</summary>
    public bool Add(long number)
    {
        if (number <= 0) return false;
        long key = number >> PageShift;
        var page = Find(key);
        if (page is null)
        {
            page = new ulong[WordsPerPage];
            _pages.Add(key, page);
            _cached = new CachedPage(key, page);
        }
        int bit = (int)(number & PageMask);
        ulong mask = 1UL << (bit & 63);
        ref ulong word = ref page[bit >> 6];
        if ((word & mask) != 0) return false;
        word |= mask;
        Count++;
        return true;
    }

    public bool Remove(long number)
    {
        if (number <= 0) return false;
        var page = Find(number >> PageShift);
        if (page is null) return false;
        int bit = (int)(number & PageMask);
        ulong mask = 1UL << (bit & 63);
        ref ulong word = ref page[bit >> 6];
        if ((word & mask) == 0) return false;
        word &= ~mask;
        Count--;
        return true;
    }

    /// <summary>True when a member is smaller than <paramref name="low"/>.</summary>
    public bool HasBelow(long low)
    {
        if (low <= 1 || Count == 0) return false;
        long lowKey = low >> PageShift;
        int limit = (int)(low & PageMask);
        foreach (var (key, page) in _pages)
        {
            if (key > lowKey) continue;
            if (key < lowKey)
            {
                if (Array.Exists(page, static w => w != 0)) return true;
                continue;
            }
            for (int w = 0; w < WordsPerPage && w * 64 < limit; w++)
            {
                if ((page[w] & BelowMask(limit - (w * 64))) != 0) return true;
            }
        }
        return false;
    }

    /// <summary>Removes every member smaller than <paramref name="low"/>.</summary>
    public void RemoveBelow(long low)
    {
        if (low <= 1 || Count == 0) return;
        long lowKey = low >> PageShift;
        int limit = (int)(low & PageMask);
        List<long>? empty = null;
        foreach (var (key, page) in _pages)
        {
            if (key > lowKey) continue;
            if (key < lowKey)
            {
                Count -= PopCount(page);
                (empty ??= new List<long>()).Add(key);
                continue;
            }
            for (int w = 0; w < WordsPerPage && w * 64 < limit; w++)
            {
                ulong drop = page[w] & BelowMask(limit - (w * 64));
                if (drop == 0) continue;
                Count -= BitOperations.PopCount(drop);
                page[w] &= ~drop;
            }
        }
        if (empty is not null)
        {
            foreach (long key in empty) _pages.Remove(key);
        }
        _cached = null;
    }

    public void Clear()
    {
        _pages.Clear();
        _cached = null;
        Count = 0;
    }

    /// <summary>Mask of the lowest <paramref name="bits"/> bits (all bits from 64 on).</summary>
    private static ulong BelowMask(int bits) => bits >= 64 ? ulong.MaxValue : (1UL << bits) - 1;

    private static long PopCount(ulong[] page)
    {
        long n = 0;
        foreach (ulong w in page) n += BitOperations.PopCount(w);
        return n;
    }

    private ulong[]? Find(long key)
    {
        var cached = _cached;
        if (cached is not null && cached.Key == key) return cached.Page;
        if (!_pages.TryGetValue(key, out var page)) return null;
        _cached = new CachedPage(key, page);
        return page;
    }

    private sealed record CachedPage(long Key, ulong[] Page);
}
