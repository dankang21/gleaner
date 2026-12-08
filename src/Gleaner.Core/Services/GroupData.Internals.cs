using System.Collections.Concurrent;
using Gleaner.Core.Binaries;
using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.Services;

/// <summary>
/// Session-side state of a loaded group. Lock order: <see cref="Gate"/> → <see cref="SaveLock"/> → <see cref="SyncRoot"/>.
/// <see cref="Gate"/> is held (shared) by header workers while they append to the cache and apply a chunk, and by the
/// rewrite of the cache with headers read again (which purge and close interrupt first, see <see cref="InterruptWork"/>),
/// and (exclusive) by purge/close, so neither ever overlaps a half-applied chunk. No code awaits while holding any of them.
/// </summary>
public sealed partial class GroupData
{
    private const int ChangedIntervalMs = 250;
    private const int SaveDelayMs = 2000;
    private const int MaxInternedPosters = 200_000;

    private readonly object _timerLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _interruptLock = new();
    private CancellationTokenSource _interrupt = new();
    private readonly ConcurrentDictionary<string, string> _posters = new(StringComparer.Ordinal);
    private int _version;
    private int _count;
    private int _unread;
    private int _changedPending;
    private long _lastChangedTicks;
    private Timer? _changedTimer;
    private Timer? _saveTimer;
    private volatile bool _closed;

    internal AppSession Session { get; }

    /// <summary>
    /// The combined post list. Mutated under <see cref="SyncRoot"/> only. A post's subject is its lowest part's: header
    /// chunks arrive newest first, and the cache keeps that order.
    /// </summary>
    internal BinaryCollector Collector { get; } = new() { SubjectFromLowestPart = true };

    /// <summary>Article numbers present in <see cref="Collector"/> (duplicate filter). Under <see cref="SyncRoot"/>.</summary>
    internal ArticleNumberSet Loaded { get; } = new();

    /// <summary>Segment count per collector item at the last check (finds binary items a chunk extended). Under SyncRoot.</summary>
    internal List<int> KnownSegments { get; } = new();

    internal ReaderWriterLockSlim Gate { get; } = new(LockRecursionPolicy.NoRecursion);

    /// <summary>Orders state saves (a later clone is never overwritten by an earlier one).</summary>
    internal object SaveLock { get; } = new();

    /// <summary>Serializes header fetches of this group.</summary>
    internal SemaphoreSlim FetchLock { get; } = new(1, 1);

    /// <summary>Incremented by purge (under the exclusive gate); chunks fetched for an older generation are dropped.</summary>
    internal int Generation { get; set; }

    internal bool IsClosed => _closed;

    /// <summary>Cancelled when the group is closed.</summary>
    internal CancellationToken Lifetime => _lifetime.Token;

    /// <summary>
    /// Reading the cached headers again after a fallback charset change, while it is not finished (see
    /// AppSession.RecodeCachedHeadersAsync). Under <see cref="SyncRoot"/>.
    /// </summary>
    internal HeaderRecode? Recode { get; set; }

    /// <summary>
    /// The read and delete marks of the posts dropped with an old numbering of the group, or below a low watermark that the
    /// server did not show to mean expiry, by message-id: the posts fetched again under their new numbers get them (see
    /// AppSession.DropRenumberedHeaders and AppSession.FetchCoreAsync). Kept while the group is open. Under
    /// <see cref="SyncRoot"/>.
    /// </summary>
    internal CarriedMarks? CarriedMarks { get; set; }

    /// <summary>
    /// The token that <see cref="InterruptWork"/> cancels. Long cache work under the shared <see cref="Gate"/> (the header
    /// cache rewritten with headers read again) passes it on, so that a purge or close does not wait for it.
    /// </summary>
    internal CancellationToken InterruptToken
    {
        get
        {
            lock (_interruptLock) return _interrupt.Token;
        }
    }

    /// <summary>
    /// Stops the cache work that holds the shared <see cref="Gate"/> (see <see cref="InterruptToken"/>); called right before
    /// the exclusive gate is taken. Work started later gets a fresh token.
    /// </summary>
    internal void InterruptWork()
    {
        CancellationTokenSource interrupted;
        lock (_interruptLock)
        {
            interrupted = _interrupt;
            _interrupt = new CancellationTokenSource();
        }
        try
        {
            interrupted.Cancel(); // not disposed: work may still hold its token
        }
        catch (AggregateException ex)
        {
            Session.Log.Warn("Headers", $"{Name}: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    internal void BumpVersion() => Interlocked.Increment(ref _version);

    /// <summary>Publishes the counts (and keeps the stored ones for the group tree current). Under SyncRoot.</summary>
    internal void SetCountsLocked(int count, int unread)
    {
        unread = Math.Clamp(unread, 0, Math.Max(0, count));
        Volatile.Write(ref _count, count);
        Volatile.Write(ref _unread, unread);
        State.TotalPosts = count;
        State.UnreadPosts = unread;
    }

    internal void AdjustUnreadLocked(int delta) => SetCountsLocked(Collector.Count, Volatile.Read(ref _unread) + delta);

    /// <summary>Whether the post counts as unread: neither read nor deleted (deleted posts never count, also when unread).</summary>
    internal static bool CountsAsUnread(PostItem post) => (post.Flags & (PostFlags.Read | PostFlags.Deleted)) == 0;

    /// <summary>Recounts posts and unread posts. Under SyncRoot.</summary>
    internal void RecountLocked()
    {
        var items = Collector.Items;
        int unread = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (CountsAsUnread(items[i])) unread++;
        }
        SetCountsLocked(items.Count, unread);
    }

    /// <summary>Re-aligns <see cref="KnownSegments"/> with the collector (after removals). Under SyncRoot.</summary>
    internal void RebuildKnownSegmentsLocked()
    {
        var items = Collector.Items;
        KnownSegments.Clear();
        if (KnownSegments.Capacity < items.Count) KnownSegments.Capacity = items.Count;
        for (int i = 0; i < items.Count; i++) KnownSegments.Add(items[i].Segments.Count);
    }

    /// <summary>One string instance per poster (overview lines allocate a new one for every header).</summary>
    internal string InternPoster(string from)
    {
        if (_posters.TryGetValue(from, out var known)) return known;
        if (_posters.Count >= MaxInternedPosters) _posters.Clear();
        return _posters.GetOrAdd(from, from);
    }

    /// <summary>Raises <see cref="Changed"/> on a pool thread, at most about four times per second.</summary>
    internal void NotifyChanged()
    {
        if (_closed || Changed is null) return;
        if (Interlocked.Exchange(ref _changedPending, 1) != 0) return;
        long wait = Volatile.Read(ref _lastChangedTicks) + ChangedIntervalMs - Environment.TickCount64;
        lock (_timerLock)
        {
            if (_closed)
            {
                Volatile.Write(ref _changedPending, 0);
                return;
            }
            _changedTimer ??= new Timer(static s => ((GroupData)s!).RaiseChanged(), this, Timeout.Infinite, Timeout.Infinite);
            _changedTimer.Change(Math.Clamp(wait, 0, ChangedIntervalMs), Timeout.Infinite);
        }
    }

    /// <summary>Saves the state a little later (coalesces bursts of read marks).</summary>
    internal void ScheduleSave()
    {
        lock (_timerLock)
        {
            if (_closed) return;
            _saveTimer ??= new Timer(static s => ((GroupData)s!).SaveFromTimer(), this, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(SaveDelayMs, Timeout.Infinite);
        }
    }

    /// <summary>Marks the group closed: no more saves, events or applied chunks. Under SyncRoot.</summary>
    internal void MarkClosedLocked() => _closed = true;

    /// <summary>After <see cref="MarkClosedLocked"/>, outside all locks: stops running work and timers.</summary>
    internal void ReleaseResources()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch (AggregateException ex)
        {
            Session.Log.Warn("Headers", $"{Name}: {ex.InnerException?.Message ?? ex.Message}");
        }
        lock (_timerLock)
        {
            _changedTimer?.Dispose();
            _changedTimer = null;
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }

    private void RaiseChanged()
    {
        Volatile.Write(ref _changedPending, 0);
        Volatile.Write(ref _lastChangedTicks, Environment.TickCount64);
        if (_closed) return;
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Session.Log.Warn("Headers", $"{Name}: a Changed handler failed: {ex.Message}");
        }
    }

    private void SaveFromTimer()
    {
        if (_closed) return;
        Session.TrySaveGroupState(this);
    }
}
