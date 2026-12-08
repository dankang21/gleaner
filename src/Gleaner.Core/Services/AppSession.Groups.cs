using System.Diagnostics;
using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Storage;

namespace Gleaner.Core.Services;

public sealed partial class AppSession
{
    private const string HeadersSource = "Headers";
    private const int LoadBatchSize = 20_000;
    private const int MaxExpireDays = 100 * 366;
    private const int StateLockStripes = 64;

    /// <summary>
    /// How long Unsubscribe waits for a cancelled load of the group (or a close still saving its state) before deleting
    /// its files anyway.
    /// </summary>
    private static readonly TimeSpan WindDownTimeout = TimeSpan.FromSeconds(5);

    private readonly object _groupsLock = new();

    /// <summary>Groups being loaded or loaded, by <see cref="GroupKey"/>.</summary>
    private readonly Dictionary<string, GroupSlot> _groups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per group key: work that must finish before the group is loaded again (abandoned loads, closes still saving the
    /// state, deletions). These tasks never fault. Under _groupsLock.
    /// </summary>
    private readonly Dictionary<string, Task> _windDowns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Groups removed from <see cref="_groups"/> whose state is being saved (their counts are still current).</summary>
    private readonly Dictionary<string, GroupData> _closing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Serialize the writes of a group's state file with the probe's load-modify-save of it (striped by group key), so a
    /// probe never writes back a state that an open group saved in the meantime. Innermost: only file I/O inside.
    /// </summary>
    private readonly object[] _stateLocks = Enumerable.Range(0, StateLockStripes).Select(static _ => new object()).ToArray();

    // ---- Headers -------------------------------------------------------------------------

    /// <summary>Stored counts for the group tree without loading headers (from GroupState).</summary>
    public (int Total, int Unread) GetGroupCounts(ServerConfig server, string group)
    {
        ArgumentNullException.ThrowIfNull(server);
        string name = CanonicalGroupName(server, NormalizeGroupName(group));
        if ((FindOpenGroup(server.Id, name) ?? FindClosingGroup(server.Id, name)) is { } open) return (open.Count, open.UnreadCount);
        var state = _states.Load(server.Id, name);
        return (state.TotalPosts, Math.Clamp(state.UnreadPosts, 0, state.TotalPosts));
    }

    /// <summary>
    /// Sends GROUP on a priority connection and reports how many articles are new / not cached, without fetching headers.
    /// Updates and saves GroupState.ServerLow/High/Count/LastCheckedUtc (also for groups that are not open). The UI uses
    /// it to decide whether to fetch directly or to ask first (more than AppSettings.HeaderPromptThreshold new articles).
    /// Throws NntpNoSuchGroupException for unknown groups.
    /// </summary>
    public async Task<GroupProbe> ProbeGroupAsync(ServerConfig server, string group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        string name = CanonicalGroupName(server, NormalizeGroupName(group));
        ThrowIfDisposed();
        var marks = Watermarks.From(await OnPriorityConnectionAsync(server, (c, t) => c.GroupAsync(name, t), ct).ConfigureAwait(false));
        string key = GroupKey(server.Id, name);

        for (int attempt = 0; ; attempt++)
        {
            GroupData? open = FindOpenGroup(server.Id, name);
            if (open is null && FindLoadingGroup(server.Id, name) is { } loading)
            {
                try
                {
                    open = await loading.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    open = null; // the load failed or was abandoned: update the stored state instead
                }
            }

            if (open is not null)
            {
                // Watermarks that do not fit the cache: a renumbered group is all new (the fetch drops the old headers).
                // Only checked here, never changed: the probe is read-only for the group's headers.
                int generation;
                lock (open.SyncRoot) generation = open.Generation;
                var numbering = await FindRenumberedArticleAsync(open, marks, generation, ct).ConfigureAwait(false);
                GroupProbe? result = null;
                string? keptAbove = null;
                lock (open.SyncRoot)
                {
                    // Not closed yet: a close that comes later saves a copy taken after this.
                    if (!open.IsClosed)
                    {
                        var openState = open.State;
                        bool current = open.Generation == generation;
                        bool renumbered = current && numbering.Result == NumberingResult.Renumbered;
                        marks.ApplyTo(openState);
                        if (!renumbered && marks.NoteCacheAbove(openState)) keptAbove = CachedSpan(openState);
                        if (current && numbering.Result == NumberingResult.Confirmed) openState.NumberingCheckFrom = null;
                        result = marks.Probe(openState, renumbered);
                    }
                }
                if (result is not null)
                {
                    if (keptAbove is not null) WarnCacheAboveServer(name, marks, keptAbove);
                    TrySaveGroupState(open);
                    return result;
                }
            }

            // Being closed (or deleted): update the state it leaves on disk, not the one it is replacing.
            if (FindWindDown(key) is not { } pending || attempt >= 2) break;
            await pending.WaitAsync(ct).ConfigureAwait(false);
        }

        GroupState state;
        bool above;
        lock (StateLock(key))
        {
            state = _states.Load(server.Id, name);
            marks.ApplyTo(state);
            NoteServerHost(state, server);
            above = marks.NoteCacheAbove(state);
            // A server that is not (or no longer) in the settings gets no files: removing it deleted its folder.
            if (Settings.FindServer(server.Id) is null) return marks.Probe(state);
            try
            {
                NoteServerData(server.Id);
                _states.Save(state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(HeadersSource, $"{name}: saving the group state failed: {ex.Message}");
            }
        }
        if (above) WarnCacheAboveServer(name, marks, CachedSpan(state));
        return marks.Probe(state);
    }

    /// <summary>
    /// Loads (or returns the already loaded) group: cached headers → collector, read and delete marks applied, filter rules
    /// applied, expiry (HeaderExpireDays) performed. Safe to call concurrently for the same group (one load).
    /// </summary>
    public Task<GroupData> OpenGroupAsync(ServerConfig server, string group, IProgress<HeaderProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        string name = CanonicalGroupName(server, NormalizeGroupName(group));
        ThrowIfDisposed();
        if (ct.IsCancellationRequested) return Task.FromCanceled<GroupData>(ct);

        string key = GroupKey(server.Id, name);
        GroupSlot slot;
        lock (_groupsLock)
        {
            ThrowIfDisposed();
            if (_groups.TryGetValue(key, out var existing))
            {
                if (existing.Data is { } loaded)
                {
                    existing.Delivered = true;
                    return Task.FromResult(loaded);
                }
                slot = existing;
            }
            else
            {
                slot = new GroupSlot(key, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
                var options = new LoadOptions(SnapshotRules(), Math.Clamp(Settings.HeaderExpireDays, 0, MaxExpireDays));
                _windDowns.Remove(key, out var previous);
                var token = slot.LoadCts.Token;
                slot.Load = Task.Run(() => LoadGroupAsync(slot, server, name, options, previous, token), CancellationToken.None);
                _groups.Add(key, slot);
            }
            slot.Waiters++;
            if (progress is not null) slot.Listeners.Add(progress);
        }
        return AwaitLoadAsync(slot, progress, ct);
    }

    /// <summary>Releases the in-memory headers of a group (state is saved first).</summary>
    public void CloseGroup(GroupData group)
    {
        ArgumentNullException.ThrowIfNull(group);
        string key = GroupKey(group.Server.Id, group.Name);
        TaskCompletionSource? saved = null;
        lock (_groupsLock)
        {
            if (_groups.TryGetValue(key, out var slot) && ReferenceEquals(slot.Data, group))
            {
                _groups.Remove(key);
                saved = BeginWindDownLocked(key, group); // a new load of the group waits for this save
            }
        }
        try
        {
            CloseGroupCore(group, save: true);
        }
        finally
        {
            if (saved is not null) EndWindDown(key, group, saved);
        }
    }

    /// <summary>
    /// Marks posts read or unread. A read post keeps a mark on every one of its parts (article numbers), so it stays read
    /// when the server expires some of its parts; marking it unread removes the marks of all its parts. Posts that are no
    /// longer in the group (expired or purged meanwhile) are ignored. A deleted post marked unread still does not count as
    /// unread (until it is undeleted).
    /// </summary>
    public void MarkRead(GroupData group, IEnumerable<PostItem> posts, bool read)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(posts);
        bool changed = false;
        lock (group.SyncRoot)
        {
            var numbers = new List<long>();
            int delta = 0;
            foreach (var post in posts)
            {
                if (post is null || !IsMemberLocked(group, post)) continue;
                foreach (var segment in post.Segments) numbers.Add(segment.ArticleNumber);
                if (post.IsRead != read)
                {
                    bool counted = GroupData.CountsAsUnread(post);
                    post.IsRead = read;
                    if (GroupData.CountsAsUnread(post) != counted) delta += counted ? -1 : 1;
                }
                changed = true;
            }
            if (changed)
            {
                if (read) ArticleRangeBulk.AddAll(group.State.Read, numbers);
                else ArticleRangeBulk.RemoveAll(group.State.Read, numbers);
                if (delta != 0) group.AdjustUnreadLocked(delta);
                group.BumpVersion();
            }
        }
        if (!changed) return;
        group.NotifyChanged();
        group.ScheduleSave();
    }

    /// <summary>
    /// Deletes posts (Delete in the list: they are hidden until undeleted) or undeletes them. Deleting marks the posts
    /// read as well and sets <see cref="PostFlags.Deleted"/>; like a read mark, the deletion is stored on every part of the
    /// post (<see cref="GroupState.Deleted"/>), so the post stays deleted across filter rule changes, reloads and restarts,
    /// when the server expires some of its parts, and when later header fetches add parts to it (they are marked too).
    /// Undeleting removes the marks of all its parts; the post stays read. Deleted posts never count as unread. Posts that
    /// are no longer in the group (expired or purged meanwhile) and null entries are ignored. Any number of posts in any
    /// order costs O(n log n) (the marks are merged in bulk); meant for the UI thread.
    /// </summary>
    /// <param name="group">The loaded group the posts belong to.</param>
    /// <param name="posts">The posts to delete or undelete.</param>
    /// <param name="deleted">True to delete (and mark read), false to undelete.</param>
    public void DeletePosts(GroupData group, IReadOnlyList<PostItem> posts, bool deleted)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(posts);
        bool changed = false;
        lock (group.SyncRoot)
        {
            var numbers = new List<long>();
            int delta = 0;
            for (int i = 0; i < posts.Count; i++)
            {
                var post = posts[i];
                if (post is null || !IsMemberLocked(group, post)) continue;
                foreach (var segment in post.Segments) numbers.Add(segment.ArticleNumber);
                bool counted = GroupData.CountsAsUnread(post);
                // One write: readers without the lock (the list's background build) never see half of it.
                post.Flags = deleted ? post.Flags | PostFlags.Deleted | PostFlags.Read : post.Flags & ~PostFlags.Deleted;
                if (GroupData.CountsAsUnread(post) != counted) delta += counted ? -1 : 1;
                changed = true;
            }
            if (changed)
            {
                var state = group.State;
                if (deleted)
                {
                    var ranges = ArticleRangeBulk.ToRanges(numbers);
                    ArticleRangeBulk.UnionWith(state.Deleted, ranges);
                    ArticleRangeBulk.UnionWith(state.Read, ranges);
                }
                else
                {
                    ArticleRangeBulk.RemoveAll(state.Deleted, numbers);
                }
                if (delta != 0) group.AdjustUnreadLocked(delta);
                group.BumpVersion();
            }
        }
        if (!changed) return;
        group.NotifyChanged();
        group.ScheduleSave();
    }

    /// <summary>Marks every post read: the read marks cover all fetched article numbers (and the parts of every post).</summary>
    public void MarkAllRead(GroupData group)
    {
        ArgumentNullException.ThrowIfNull(group);
        lock (group.SyncRoot)
        {
            var state = group.State;
            var fetched = state.Fetched;
            var outside = new List<long>(); // cached outside the recorded ranges
            var items = group.Collector.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                item.IsRead = true;
                foreach (var segment in item.Segments)
                {
                    if (segment.ArticleNumber > 0 && !fetched.Contains(segment.ArticleNumber)) outside.Add(segment.ArticleNumber);
                }
            }
            var marks = outside.Count == 0 ? fetched.Ranges : ArticleRangeBulk.Merge(fetched.Ranges, ArticleRangeBulk.ToRanges(outside));
            ArticleRangeBulk.UnionWith(state.Read, marks);
            group.SetCountsLocked(items.Count, 0);
            group.BumpVersion();
        }
        group.NotifyChanged();
        group.ScheduleSave();
    }

    /// <summary>Deletes cached headers and read state (read and delete marks) for the group and clears it in memory.</summary>
    public void PurgeGroup(GroupData group)
    {
        ArgumentNullException.ThrowIfNull(group);
        group.InterruptWork(); // a cache rewrite under the shared gate (headers read again) stops instead of being waited for
        group.Gate.EnterWriteLock();
        try
        {
            lock (group.SaveLock)
            {
                lock (group.SyncRoot)
                {
                    group.Generation++;
                    group.Collector.Clear();
                    group.Loaded.Clear();
                    group.KnownSegments.Clear();
                    group.State.Fetched.Clear();
                    group.State.Read.Clear();
                    group.State.Deleted.Clear();
                    group.State.PendingNewFrom = null;
                    group.State.HeaderCharset = null;
                    group.State.NumberingCheckFrom = null;
                    group.Recode = null;
                    group.CarriedMarks = null;
                    group.SetCountsLocked(0, 0);
                    group.BumpVersion();
                }
                _cache.Delete(group.Server.Id, group.Name);
                DeleteRecodeJournal(group.Server.Id, group.Name);
                DeleteState(group.Server.Id, group.Name);
            }
        }
        finally
        {
            group.Gate.ExitWriteLock();
        }
        Log.Info(HeadersSource, $"{group.Name}: cached headers, read marks and delete marks deleted.");
        group.NotifyChanged();
    }

    /// <summary>
    /// Re-applies persistent filter rules (after the user edited them). Only the rule flags (Hidden, Highlighted) are
    /// recomputed: posts the user deleted (<see cref="PostFlags.Deleted"/>) stay deleted.
    /// </summary>
    public void ReapplyFilterRules(GroupData group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var engine = new FilterRuleEngine(SnapshotRules(), group.Name);
        var now = DateTime.UtcNow;
        lock (group.SyncRoot)
        {
            var items = group.Collector.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (engine.HasRules)
                {
                    engine.Apply(item, now);
                }
                else
                {
                    item.SetFlag(PostFlags.Hidden, false);
                    item.SetFlag(PostFlags.Highlighted, false);
                }
            }
            group.BumpVersion();
        }
        group.NotifyChanged();
    }

    // ---- Loading -----------------------------------------------------------------------------

    private sealed class GroupSlot
    {
        public GroupSlot(string key, CancellationTokenSource loadCts)
        {
            Key = key;
            LoadCts = loadCts;
        }

        public string Key { get; }
        public CancellationTokenSource LoadCts { get; }
        public Task<GroupData> Load { get; set; } = null!;
        public List<IProgress<HeaderProgress>> Listeners { get; } = new();

        // Guarded by _groupsLock.
        public GroupData? Data { get; set; }
        public int Waiters { get; set; }
        public bool Delivered { get; set; }
        public bool LoadFinished { get; set; }
    }

    private sealed record LoadOptions(FilterRule[] Rules, int ExpireDays);

    private struct LoadStats
    {
        public long Records;
        public long Loaded;
        public long Skipped;
        public bool Complete;
    }

    private static string GroupKey(Guid serverId, string name) => serverId.ToString("N") + "\n" + name;

    private object StateLock(string key) =>
        _stateLocks[(int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % (uint)_stateLocks.Length)];

    /// <summary>Saves a state copy (nobody else may hold it).</summary>
    private void SaveState(GroupState copy)
    {
        NoteServerData(copy.ServerId);
        lock (StateLock(GroupKey(copy.ServerId, copy.Group))) _states.Save(copy);
    }

    private void DeleteState(Guid serverId, string name)
    {
        lock (StateLock(GroupKey(serverId, name))) _states.Delete(serverId, name);
    }

    /// <summary>The post is (still) one of the group's posts: expired and purged posts have no loaded article numbers. Under SyncRoot.</summary>
    private static bool IsMemberLocked(GroupData group, PostItem post) =>
        post.Segments.Count > 0 && group.Loaded.Contains(post.FirstArticleNumber);

    private GroupData? FindOpenGroup(Guid serverId, string name)
    {
        lock (_groupsLock) return _groups.TryGetValue(GroupKey(serverId, name), out var slot) ? slot.Data : null;
    }

    private GroupData? FindClosingGroup(Guid serverId, string name)
    {
        lock (_groupsLock) return _closing.TryGetValue(GroupKey(serverId, name), out var group) ? group : null;
    }

    private Task? FindWindDown(string key)
    {
        lock (_groupsLock) return _windDowns.TryGetValue(key, out var pending) && !pending.IsCompleted ? pending : null;
    }

    /// <summary>Registers work a new load of the group must wait for (never faults). Under _groupsLock.</summary>
    private void AddWindDownLocked(string key, Task task) =>
        _windDowns[key] = _windDowns.TryGetValue(key, out var earlier) && !earlier.IsCompleted ? Task.WhenAll(earlier, task) : task;

    /// <summary>
    /// Starts a close or deletion of a group just removed from <see cref="_groups"/>: until <see cref="EndWindDown"/> a new
    /// load of it waits, and <paramref name="closing"/> still answers <see cref="GetGroupCounts"/>. Under _groupsLock.
    /// </summary>
    private TaskCompletionSource BeginWindDownLocked(string key, GroupData? closing)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AddWindDownLocked(key, done.Task);
        if (closing is not null) _closing[key] = closing;
        return done;
    }

    private void EndWindDown(string key, GroupData? closing, TaskCompletionSource done)
    {
        lock (_groupsLock)
        {
            if (closing is not null && _closing.TryGetValue(key, out var current) && ReferenceEquals(current, closing)) _closing.Remove(key);
            if (_windDowns.TryGetValue(key, out var pending) && ReferenceEquals(pending, done.Task)) _windDowns.Remove(key);
        }
        done.TrySetResult();
    }

    /// <summary>Wraps a load that was given up so that waiting for it never throws.</summary>
    private static Task Settled(Task load) =>
        load.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private Task<GroupData>? FindLoadingGroup(Guid serverId, string name)
    {
        lock (_groupsLock)
        {
            return _groups.TryGetValue(GroupKey(serverId, name), out var slot) && slot.Data is null && !slot.LoadFinished ? slot.Load : null;
        }
    }

    private GroupData[] OpenGroups()
    {
        lock (_groupsLock) return _groups.Values.Select(s => s.Data).OfType<GroupData>().ToArray();
    }

    private async Task<GroupData> AwaitLoadAsync(GroupSlot slot, IProgress<HeaderProgress>? progress, CancellationToken ct)
    {
        bool delivered = false;
        try
        {
            var data = await slot.Load.WaitAsync(ct).ConfigureAwait(false);
            delivered = true;
            return data;
        }
        finally
        {
            ReleaseWaiter(slot, progress, delivered);
        }
    }

    /// <summary>When every caller gave up before receiving the group, the load is abandoned (or its result closed).</summary>
    private void ReleaseWaiter(GroupSlot slot, IProgress<HeaderProgress>? progress, bool delivered)
    {
        GroupData? orphan = null;
        TaskCompletionSource? saved = null;
        lock (_groupsLock)
        {
            slot.Waiters--;
            if (progress is not null) slot.Listeners.Remove(progress);
            if (delivered) slot.Delivered = true;
            if (slot.Waiters > 0 || slot.Delivered) return;
            bool current = _groups.TryGetValue(slot.Key, out var registered) && ReferenceEquals(registered, slot);
            if (current) _groups.Remove(slot.Key);
            if (slot.Data is not null)
            {
                orphan = slot.Data;
                if (current) saved = BeginWindDownLocked(slot.Key, orphan);
            }
            else if (!slot.LoadFinished)
            {
                slot.LoadCts.Cancel();
                AddWindDownLocked(slot.Key, Settled(slot.Load));
            }
        }
        if (orphan is null) return;
        try
        {
            CloseGroupCore(orphan, save: true);
        }
        finally
        {
            if (saved is not null) EndWindDown(slot.Key, orphan, saved);
        }
    }

    private async Task<GroupData> LoadGroupAsync(GroupSlot slot, ServerConfig server, string name, LoadOptions options, Task? previous,
        CancellationToken ct)
    {
        try
        {
            if (previous is not null) await previous.ConfigureAwait(false);
            var data = LoadGroupCore(slot, server, name, options, ct);
            lock (_groupsLock)
            {
                if (!_disposed && _groups.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot))
                {
                    slot.Data = data;
                    return data;
                }
            }
            lock (data.SyncRoot) data.MarkClosedLocked(); // abandoned meanwhile: nobody receives it
            data.ReleaseResources();
            throw new OperationCanceledException(ct);
        }
        catch
        {
            lock (_groupsLock)
            {
                if (_groups.TryGetValue(slot.Key, out var current) && ReferenceEquals(current, slot)) _groups.Remove(slot.Key);
            }
            throw;
        }
        finally
        {
            lock (_groupsLock)
            {
                slot.LoadFinished = true;
                slot.LoadCts.Dispose();
            }
        }
    }

    private GroupData LoadGroupCore(GroupSlot slot, ServerConfig server, string name, LoadOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        var state = _states.Load(server.Id, name);
        var data = new GroupData(this, server, name, state);
        DeleteRecodeJournal(server.Id, name); // headers read again by a session that ended before it put them in place
        ReportLoad(slot, new HeaderProgress(0, 0, "Reading cached headers..."));

        long lastReport = 0;
        var stats = LoadCachedHeaders(data, exclude: null, loaded =>
        {
            if (loaded - lastReport < LoadBatchSize * 5) return;
            lastReport = loaded;
            ReportLoad(slot, new HeaderProgress(loaded, 0, $"{loaded.ToString("N0", CultureInfo.InvariantCulture)} headers"));
        }, ct);

        // The cache is gone (or holds nothing readable) although ranges are recorded as fetched: forget them so the headers
        // can be fetched again. A cache that is empty on purpose (everything expired) is just a file header.
        if (stats.Complete && stats.Records == 0 && !state.Fetched.IsEmpty
            && _cache.GetSize(server.Id, name) != HeaderCache.FileHeaderSize)
        {
            Log.Warn(HeadersSource, $"{name}: the header cache is missing or unreadable; the cached ranges were reset.");
            state.Fetched.Clear();
            state.NumberingCheckFrom = null;
        }

        long expiredRecords = 0;
        int expired = stats.Complete ? Expire(data, options.ExpireDays, out expiredRecords) : 0;
        // Dead records (expired, below the low watermark, duplicates) are skipped at every load: the cache is rewritten
        // once they are a good part of it, not for a few (a rewrite reads and writes the whole file).
        if (stats.Complete && ((expiredRecords > 0 && stats.Skipped + expiredRecords > stats.Records / 10)
                               || stats.Skipped > Math.Max(5_000, stats.Records / 5)))
        {
            Compact(data, ct);
        }

        var context = CreateFlagContext(options.Rules, name);
        lock (data.SyncRoot)
        {
            var items = data.Collector.Items;
            var unmarked = new UnmarkedParts();
            for (int i = 0; i < items.Count; i++) ApplyFlagsLocked(data, items[i], context, unmarked);
            unmarked.AddTo(state);
            data.RebuildKnownSegmentsLocked();
            data.RecountLocked();
            data.BumpVersion();
        }

        string removed = expired > 0 ? $" ({Count(expired, "expired post")} removed)." : ".";
        Log.Info(HeadersSource, string.Create(CultureInfo.InvariantCulture,
            $"{name}: {Count(data.Count, "post")} from {Count(stats.Loaded, "cached header")} in {watch.ElapsedMilliseconds:N0} ms{removed}"));
        ReportLoad(slot, new HeaderProgress(stats.Loaded, stats.Loaded, Count(data.Count, "post")));
        return data;
    }

    /// <summary>
    /// Streams the cache into the (unpublished) group: duplicates, <paramref name="exclude"/>d numbers and headers below
    /// the stored low watermark that are no longer recorded as fetched (a fetch dropped them as expired) are skipped. A
    /// header still recorded as fetched is loaded below it too: a probe stores the watermarks of its GROUP without the
    /// numbering check and trim of a fetch, and a fetch's own GROUP decides whether the header expired. A read error is
    /// logged and leaves what was read.
    /// </summary>
    private LoadStats LoadCachedHeaders(GroupData data, ArticleNumberSet? exclude, Action<long>? progress, CancellationToken ct)
    {
        long low = data.State.ServerLow;
        var fetched = data.State.Fetched;
        var collector = data.Collector;
        var loaded = data.Loaded;
        var batch = new List<ArticleHeader>(LoadBatchSize);
        var stats = new LoadStats();
        try
        {
            _cache.Load(data.Server.Id, data.Name, header =>
            {
                stats.Records++;
                long n = header.Number;
                if (n < 1 || (n < low && !fetched.Contains(n)) || (exclude is not null && exclude.Contains(n)) || !loaded.Add(n))
                {
                    stats.Skipped++;
                    return;
                }
                batch.Add(header);
                stats.Loaded++;
                if (batch.Count < LoadBatchSize) return;
                collector.AddRange(batch);
                batch.Clear();
                progress?.Invoke(stats.Loaded);
            }, ct);
            collector.AddRange(batch);
            stats.Complete = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                collector.AddRange(batch);
            }
            catch (Exception inner) when (inner is not OutOfMemoryException)
            {
                Log.Warn(HeadersSource, $"{data.Name}: {inner.Message}");
            }
            Log.Error(HeadersSource, $"{data.Name}: reading the header cache failed ({ex.Message}); showing what could be read.");
        }
        return stats;
    }

    /// <summary>
    /// Drops posts older than <paramref name="days"/> from memory; returns how many were dropped and, in
    /// <paramref name="expiredRecords"/>, how many cached headers (parts) they had.
    /// </summary>
    private static int Expire(GroupData data, int days, out long expiredRecords)
    {
        expiredRecords = 0;
        if (days <= 0) return 0;
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var collector = data.Collector;
        var items = collector.Items;
        int expired = 0;
        long maxExpired = 0, minKept = long.MaxValue;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            bool old = IsExpired(item, cutoff);
            if (old)
            {
                expired++;
                expiredRecords += item.Segments.Count;
            }
            foreach (var segment in item.Segments)
            {
                if (old) maxExpired = Math.Max(maxExpired, segment.ArticleNumber);
                else minKept = Math.Min(minKept, segment.ArticleNumber);
            }
        }
        if (expired == 0) return 0;

        var loaded = data.Loaded;
        if (maxExpired < minKept)
        {
            // Usual case (old posts have the low numbers): one pass removes exactly the expired posts.
            collector.RemoveBelow(minKept);
            loaded.RemoveBelow(minKept);
        }
        else
        {
            // Old posts among newer ones (numbers interleave): removed in place, the cache is not read again.
            collector.RemoveWhere(item =>
            {
                if (!IsExpired(item, cutoff)) return false;
                foreach (var segment in item.Segments) loaded.Remove(segment.ArticleNumber);
                return true;
            });
        }
        return expired;

        static bool IsExpired(PostItem item, DateTime cutoff) => item.DateUtc != default && item.DateUtc < cutoff;
    }

    /// <summary>Rewrites the cache with exactly the headers that are loaded (expired, stale and duplicate ones dropped).</summary>
    private void Compact(GroupData data, CancellationToken ct)
    {
        var loaded = data.Loaded;
        var written = new ArticleNumberSet();
        try
        {
            int kept = HeaderCacheRewriter.Rewrite(Paths, _cache, data.Server.Id, data.Name,
                header => loaded.Contains(header.Number) && written.Add(header.Number), ct);
            Log.Info(HeadersSource, $"{data.Name}: header cache rewritten ({Count(kept, "header")} kept).");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn(HeadersSource, $"{data.Name}: rewriting the header cache failed ({ex.Message}); it is retried next time.");
        }
    }

    private void ReportLoad(GroupSlot slot, HeaderProgress progress)
    {
        IProgress<HeaderProgress>[] listeners;
        lock (_groupsLock)
        {
            if (slot.Listeners.Count == 0) return;
            listeners = slot.Listeners.ToArray();
        }
        foreach (var listener in listeners)
        {
            try
            {
                listener.Report(progress);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn(HeadersSource, "A progress handler failed: " + ex.Message);
            }
        }
    }

    // ---- Closing -------------------------------------------------------------------------------

    /// <summary>Saves (optionally) and closes: afterwards the instance never writes the cache or the state again.</summary>
    private void CloseGroupCore(GroupData group, bool save)
    {
        try
        {
            group.InterruptWork(); // a cache rewrite under the shared gate (headers read again) stops instead of being waited for
            group.Gate.EnterWriteLock();
            try
            {
                bool recoding;
                lock (group.SaveLock)
                {
                    GroupState? copy = null;
                    lock (group.SyncRoot)
                    {
                        if (group.IsClosed) return;
                        if (save) copy = group.State.Clone();
                        group.MarkClosedLocked();
                        recoding = group.Recode is not null;
                        group.Recode = null;
                    }
                    if (copy is not null) SaveState(copy);
                }
                // Headers read again that were not put in place yet: the cache keeps the old ones, the next fetch reads them again.
                if (recoding) DeleteRecodeJournal(group.Server.Id, group.Name);
            }
            finally
            {
                group.Gate.ExitWriteLock();
            }
        }
        finally
        {
            group.ReleaseResources();
        }
    }

    /// <summary>
    /// Closes the group (without saving) and deletes its cached headers and state. A load of the group that is still
    /// running is cancelled, and it and any close of the group still saving are given a few seconds to finish (a load
    /// may be compacting the cache, a close writes the state); a new load waits until the files are gone. IO errors are
    /// thrown after the cleanup.
    /// </summary>
    private void DeleteGroupFiles(Guid serverId, string name)
    {
        string key = GroupKey(serverId, name);
        GroupData? data = null;
        Task? pending;
        TaskCompletionSource deleted;
        lock (_groupsLock)
        {
            if (_groups.Remove(key, out var slot))
            {
                data = slot.Data;
                if (data is null && !slot.LoadFinished)
                {
                    slot.LoadCts.Cancel();
                    AddWindDownLocked(key, Settled(slot.Load));
                }
            }
            // Abandoned loads and closes of the group that have not finished (never faults).
            _windDowns.TryGetValue(key, out pending);
            deleted = BeginWindDownLocked(key, closing: null);
        }
        try
        {
            if (data is not null) CloseGroupCore(data, save: false);
            if (pending is not null && !pending.Wait(WindDownTimeout))
            {
                Log.Warn(HeadersSource, $"{name}: a load or close of the group did not finish in time; deleting its files anyway.");
            }
            _cache.Delete(serverId, name);
            DeleteRecodeJournal(serverId, name);
            DeleteState(serverId, name);
        }
        finally
        {
            EndWindDown(key, null, deleted);
        }
    }

    private void CloseAllGroups()
    {
        GroupData[] open;
        lock (_groupsLock)
        {
            open = _groups.Values.Select(s => s.Data).OfType<GroupData>().ToArray();
            foreach (var slot in _groups.Values)
            {
                if (slot.Data is null && !slot.LoadFinished) slot.LoadCts.Cancel();
            }
            _groups.Clear();
        }
        foreach (var group in open)
        {
            try
            {
                CloseGroupCore(group, save: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Error(HeadersSource, $"{group.Name}: saving the group state failed: {ex.Message}");
            }
        }
    }

    /// <summary>Saves a copy of the group's state (no-op once closed). Errors are logged.</summary>
    internal bool TrySaveGroupState(GroupData group)
    {
        try
        {
            lock (group.SaveLock)
            {
                GroupState copy;
                lock (group.SyncRoot)
                {
                    if (group.IsClosed) return false;
                    copy = group.State.Clone();
                }
                SaveState(copy);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(HeadersSource, $"{group.Name}: saving the group state failed: {ex.Message}");
            return false;
        }
    }

    // ---- Flags -----------------------------------------------------------------------------------

    /// <summary>What decides a post's flags: read and delete marks (GroupState), download history, queue and filter rules.</summary>
    private sealed class FlagContext
    {
        public FlagContext(FilterRuleEngine engine, DownloadHistory history, IReadOnlyDictionary<string, FileStatus> queue, DateTime nowUtc)
        {
            Engine = engine;
            History = history;
            Queue = queue;
            NowUtc = nowUtc;
        }

        public FilterRuleEngine Engine { get; }
        public DownloadHistory History { get; }
        public IReadOnlyDictionary<string, FileStatus> Queue { get; }
        public DateTime NowUtc { get; }
    }

    private FlagContext CreateFlagContext(FilterRule[] rules, string groupName) =>
        new(new FilterRuleEngine(rules, groupName), Downloads.History, QueueStates(), DateTime.UtcNow);

    private IReadOnlyDictionary<string, FileStatus> QueueStates()
    {
        try
        {
            return Downloads.GetFileStatesByMessageId();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return new Dictionary<string, FileStatus>();
        }
    }

    /// <summary>
    /// Parts of read / deleted posts that carry no read / delete mark yet, collected while flags are applied and then
    /// marked in bulk (<see cref="ArticleRangeBulk"/>). Under SyncRoot.
    /// </summary>
    private sealed class UnmarkedParts
    {
        public List<long> Read { get; } = new();
        public List<long> Deleted { get; } = new();

        public void AddTo(GroupState state)
        {
            ArticleRangeBulk.AddAll(state.Read, Read);
            ArticleRangeBulk.AddAll(state.Deleted, Deleted);
        }
    }

    /// <summary>
    /// Read (any segment marked read, or carrying a mark over a renumbering), deleted (likewise), download state and filter
    /// rules of a new or extended post. The article numbers of a read or deleted post's parts that carry no such mark yet
    /// are added to <paramref name="unmarked"/>: the caller marks them, so the post stays read / deleted when some of its
    /// parts expire (and parts that arrive later join the post's state). Under SyncRoot.
    /// </summary>
    private static void ApplyFlagsLocked(GroupData group, PostItem item, FlagContext context, UnmarkedParts unmarked)
    {
        var segments = item.Segments;
        if (segments.Count == 0) return;
        if (group.CarriedMarks is { } carried && carried.ApplyTo(item) && carried.IsEmpty) group.CarriedMarks = null;
        var state = group.State;
        if (!item.IsRead && AnyPartMarked(segments, state.Read)) item.IsRead = true;
        if (item.IsRead) CollectUnmarked(segments, state.Read, unmarked.Read);
        if (!item.HasFlag(PostFlags.Deleted) && AnyPartMarked(segments, state.Deleted)) item.SetFlag(PostFlags.Deleted, true);
        if (item.HasFlag(PostFlags.Deleted)) CollectUnmarked(segments, state.Deleted, unmarked.Deleted);

        if (FirstMessageId(item) is { } id)
        {
            switch (context.History.GetStatus(id))
            {
                case FileStatus.Completed or FileStatus.Damaged:
                    item.SetFlag(PostFlags.Downloaded, true);
                    break;
                case FileStatus.Failed:
                    item.SetFlag(PostFlags.Failed, true);
                    break;
            }
            if (context.Queue.TryGetValue(id, out var queued) && queued is FileStatus.Queued or FileStatus.Downloading)
            {
                item.SetFlag(PostFlags.Queued, true);
            }
        }
        if (context.Engine.HasRules) context.Engine.Apply(item, context.NowUtc);
    }

    private static bool AnyPartMarked(List<BinarySegment> segments, ArticleRangeSet marks)
    {
        if (marks.IsEmpty) return false;
        foreach (var segment in segments)
        {
            if (marks.Contains(segment.ArticleNumber)) return true;
        }
        return false;
    }

    private static void CollectUnmarked(List<BinarySegment> segments, ArticleRangeSet marks, List<long> unmarked)
    {
        foreach (var segment in segments)
        {
            if (segment.ArticleNumber > 0 && !marks.Contains(segment.ArticleNumber)) unmarked.Add(segment.ArticleNumber);
        }
    }

    private FilterRule[] SnapshotRules()
    {
        var rules = Settings.FilterRules;
        if (rules is null) return [];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return rules.Where(r => r is not null).Select(r => r.Clone()).ToArray();
            }
            catch (InvalidOperationException) when (attempt < 3)
            {
                // Edited concurrently; take it again.
            }
        }
    }

    /// <summary>The probe result for the watermarks stored in a group state (see <see cref="GroupProbe.FromState"/>).</summary>
    internal static GroupProbe ProbeStoredState(GroupState state) =>
        Watermarks.From(new NntpGroupInfo(state.Group ?? "", state.ServerCount, state.ServerLow, state.ServerHigh)).Probe(state);

    /// <summary>Sanitized GROUP watermarks.</summary>
    private readonly record struct Watermarks(long Count, long Low, long High)
    {
        public bool IsEmpty => High < 1 || High < Low;

        public static Watermarks From(NntpGroupInfo info)
        {
            long high = Math.Max(0, info.High);
            long low = Math.Max(0, info.Low);
            long count = Math.Max(0, info.Count);
            if (high >= low && high > 0)
            {
                long span = high - Math.Max(1, low) + 1;
                if (count > span) count = span;
                return new Watermarks(count, low, high);
            }
            // Empty group: "0 high+1 high" (or "0 0 0"). Anything else is inconsistent: low is ignored then, so nothing
            // cached is dropped because of it.
            bool consistentEmpty = count == 0 && (low == 0 || low - 1 == high);
            return new Watermarks(0, consistentEmpty ? low : 0, high);
        }

        public void ApplyTo(GroupState state)
        {
            state.ServerLow = Low;
            state.ServerHigh = High;
            state.ServerCount = Count;
            state.LastCheckedUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// When every cached article lies above the high watermark (a backend lagging behind, or a lower numbering that
        /// nothing showed yet), notes where the numbering check starts once the server's numbering reaches the cache
        /// (<see cref="GroupState.NumberingCheckFrom"/>). True when that is new: the caller logs it
        /// (<see cref="WarnCacheAboveServer"/>).
        /// </summary>
        public bool NoteCacheAbove(GroupState state)
        {
            var fetched = state.Fetched;
            if (IsEmpty || fetched.IsEmpty || fetched.Min <= High || state.NumberingCheckFrom == fetched.Min) return false;
            state.NumberingCheckFrom = fetched.Min;
            return true;
        }

        /// <summary>
        /// New articles: those above the newest cached one the server reports, plus what an unfinished fetch left
        /// missing above the newest one cached before it (<see cref="GroupState.PendingNewFrom"/>); everything when
        /// nothing is cached at or above the low watermark, or the group was <paramref name="renumbered"/>; none when
        /// every cached article lies above the high watermark (a backend lagging behind, or a renumbering not shown yet).
        /// </summary>
        public GroupProbe Probe(GroupState state, bool renumbered = false)
        {
            if (IsEmpty) return new GroupProbe(Low, High, Count, 0, 0);
            var fetched = state.Fetched;
            long low = Math.Max(1, Low);
            long span = High - low + 1;
            if (renumbered) return new GroupProbe(Low, High, Count, Count, span);
            long newest = NewestCachedAtOrBelow(fetched, High);
            long newSince;
            if (newest == 0 && !fetched.IsEmpty)
            {
                newSince = 0; // every cached article lies above the server's numbers: "New" asks for nothing (see FirstNew)
            }
            else if (newest < low)
            {
                newSince = Count;
            }
            else
            {
                long from = SaturatingAdd(newest, 1);
                if (state.PendingNewFrom is long pending && pending <= newest) from = Math.Max(low, pending);
                newSince = Math.Max(0, High - from + 1 - fetched.CountInRange(from, High));
            }
            long uncached = Math.Max(0, span - fetched.CountInRange(low, High));
            return new GroupProbe(Low, High, Count, newSince, uncached);
        }
    }
}
