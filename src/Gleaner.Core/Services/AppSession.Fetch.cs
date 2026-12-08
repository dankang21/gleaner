using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;

namespace Gleaner.Core.Services;

public sealed partial class AppSession
{
    private static readonly TimeSpan FetchSaveInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// GROUP + parallel chunked XOVER for the ranges the mode requires that are not yet cached
    /// (GroupState.Fetched.Gaps), newest chunks first, using up to min(HeaderConnections, server.Connections) connections.
    /// Each completed chunk is appended to the header cache, added to the collector (RFC 2047 subjects decoded) and
    /// recorded in GroupState.Fetched, so a cancelled fetch keeps what it got. Expired articles below the server's low
    /// watermark are dropped from Fetched/Read/Deleted.
    /// </summary>
    /// <remarks>
    /// Cancellation (the token, closing or purging the group, disposing the session) never throws: the result says
    /// <see cref="HeaderFetchResult.Cancelled"/>. A chunk that fails twice (the retry uses another connection) ends the
    /// fetch with that exception; the chunks finished before are kept. What such a fetch (or a cancelled one) did not get
    /// of what a "New" fetch asks for (above the newest article cached before it; the newest DefaultHeaderCount on an
    /// empty cache) is remembered (<see cref="GroupState.PendingNewFrom"/>): the next "New" fetch and
    /// <see cref="ProbeGroupAsync"/> include it. A server that reports a high watermark below cached numbers, or a low
    /// watermark above cached articles, is checked for a renumbered group before anything is dropped (see
    /// <see cref="FindRenumberedArticleAsync"/>). After the fallback charset changed, the cached
    /// headers decoded with the old one are read again first (see <see cref="RecodeCachedHeadersAsync"/>).
    /// </remarks>
    public async Task<HeaderFetchResult> FetchHeadersAsync(GroupData group, HeaderFetchMode mode, long count,
        IProgress<HeaderProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!ReferenceEquals(group.Session, this)) throw new ArgumentException("The group belongs to another session.", nameof(group));
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        ThrowIfDisposed();

        var settings = Settings;
        var options = new FetchOptions(
            ChunkSize: Math.Clamp(settings.HeaderChunkSize, 1, 1_000_000),
            Connections: Math.Max(1, Math.Min(Math.Clamp(settings.HeaderConnections, 1, 16), group.Server.Connections)),
            DefaultCount: Math.Max(1, settings.DefaultHeaderCount),
            Rules: SnapshotRules());
        if (mode == HeaderFetchMode.Last && count <= 0) count = options.DefaultCount;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token, group.Lifetime);
        bool locked = false;
        try
        {
            await group.FetchLock.WaitAsync(cts.Token).ConfigureAwait(false);
            locked = true;
            return await FetchCoreAsync(group, mode, count, options, progress, cts).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            long low, high;
            lock (group.SyncRoot)
            {
                low = group.State.ServerLow;
                high = group.State.ServerHigh;
            }
            return new HeaderFetchResult(0, low, high, Cancelled: true);
        }
        finally
        {
            if (locked) group.FetchLock.Release();
        }
    }

    private async Task<HeaderFetchResult> FetchCoreAsync(GroupData group, HeaderFetchMode mode, long count, FetchOptions options,
        IProgress<HeaderProgress>? progress, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var server = group.Server;
        var watch = Stopwatch.StartNew();
        int generation;
        lock (group.SyncRoot) generation = group.Generation;

        Report(progress, new HeaderProgress(0, 0, $"Selecting {group.Name}..."));
        var marks = Watermarks.From(await OnPriorityConnectionAsync(server, (c, t) => c.GroupAsync(group.Name, t), token)
            .ConfigureAwait(false));

        // Cached numbers above the server's high watermark: a server lagging behind, or a renumbered group.
        var numbering = await FindRenumberedArticleAsync(group, marks, generation, token).ConfigureAwait(false);
        if (numbering.Result == NumberingResult.Gone) return new HeaderFetchResult(0, marks.Low, marks.High, Cancelled: true); // closed or purged
        if (numbering.Result == NumberingResult.Renumbered)
        {
            if (DropRenumberedHeaders(group, generation, numbering.Reason ?? "") is not int current)
            {
                return new HeaderFetchResult(0, marks.Low, marks.High, Cancelled: true);
            }
            generation = current;
        }

        List<ArticleRange> gaps;
        long total, covered;
        bool trimmed = false;
        int carried = 0;
        string? keptAbove = null;
        group.Gate.EnterReadLock();
        try
        {
            lock (group.SyncRoot)
            {
                if (group.IsClosed || group.Generation != generation) return new HeaderFetchResult(0, marks.Low, marks.High, true);
                var state = group.State;
                marks.ApplyTo(state);
                if (numbering.Result == NumberingResult.Confirmed) state.NumberingCheckFrom = null;
                if (marks.Low > 1 && HasDataBelowLocked(group, marks.Low))
                {
                    // Unless the server showed cached articles under their numbers, the posts dropped may be on it under
                    // higher numbers (the numbering moved up, or the server entry now points at another provider).
                    if (!numbering.NumberingShown) carried = CarryMarksLocked(group, below: marks.Low);
                    TrimBelowLocked(group, marks.Low);
                    trimmed = true;
                }
                if (marks.NoteCacheAbove(state)) keptAbove = CachedSpan(state);
                NormalizePendingNew(state);
                var (from, to) = FetchWindow(mode, count, marks, state, options.DefaultCount);
                gaps = from <= to ? state.Fetched.Gaps(from, to) : new List<ArticleRange>();
                total = from <= to ? to - from + 1 : 0;
                long missing = 0;
                foreach (var gap in gaps) missing = SaturatingAdd(missing, gap.Count);
                covered = Math.Max(0, total - missing);
                if (gaps.Count > 0)
                {
                    // Until the chunks are in, the part of the window that a "New" fetch would have asked for (above the
                    // newest cached article; the newest DefaultHeaderCount on an empty cache) is pending: a fetch that ends
                    // early (Esc, another group, a lost connection, the app closing; chunks go newest first) leaves a gap
                    // there that the next "New" fetch and the probe's new count must still see. Older articles that an
                    // "All" or "Last" fetch did not get are left to those modes, as before.
                    long candidate = FirstNew(state.Fetched, to, options.DefaultCount) is long first ? Math.Max(from, first) : SaturatingAdd(to, 1);
                    if (candidate <= to && (state.PendingNewFrom is not long pending || candidate < pending)) state.PendingNewFrom = candidate;
                }
            }
        }
        finally
        {
            group.Gate.ExitReadLock();
        }
        if (keptAbove is not null) WarnCacheAboveServer(group.Name, marks, keptAbove);
        if (trimmed)
        {
            string marksGo = carried == 0
                ? "."
                : string.Create(CultureInfo.InvariantCulture,
                    $"; the read and delete marks of {carried:N0} post{(carried == 1 ? "" : "s")} go to their articles if the server has them under other numbers and they are fetched again while the group is open.");
            Log.Info(HeadersSource, $"{group.Name}: articles below {marks.Low.ToString(CultureInfo.InvariantCulture)} expired on the server and were dropped{marksGo}");
            group.NotifyChanged();
        }

        // Cached headers decoded with another fallback charset are read again first, so that they decode like the new ones.
        if (!await RecodeCachedHeadersAsync(group, marks, generation, options, progress, token).ConfigureAwait(false))
        {
            return new HeaderFetchResult(0, marks.Low, marks.High, Cancelled: true); // closed or purged
        }

        if (gaps.Count == 0)
        {
            TrySaveGroupState(group);
            Report(progress, new HeaderProgress(total, total, "No new headers."));
            return new HeaderFetchResult(0, marks.Low, marks.High, Cancelled: false);
        }

        var chunks = new ChunkQueue(gaps, options.ChunkSize);
        var run = new FetchRun(this, group, generation, CreateFlagContext(options.Rules, group.Name), progress, covered, total, cts);
        int workers = (int)Math.Min(options.Connections, chunks.Count);
        var pool = Pools.GetPool(server);
        var tasks = new Task[workers];
        for (int i = 0; i < workers; i++) tasks[i] = Task.Run(() => FetchWorkerAsync(run, pool, chunks), CancellationToken.None);
        await Task.WhenAll(tasks).ConfigureAwait(false);

        lock (group.SyncRoot)
        {
            if (!group.IsClosed && group.Generation == generation) NormalizePendingNew(group.State);
        }
        TrySaveGroupState(group);
        int fresh = run.NewHeaders;
        bool cancelled = run.Failure is null && (token.IsCancellationRequested || run.Aborted || !chunks.IsEmpty);
        Log.Info(HeadersSource, string.Create(CultureInfo.InvariantCulture,
            $"{group.Name}: {fresh:N0} new header{(fresh == 1 ? "" : "s")} in {watch.ElapsedMilliseconds:N0} ms ({mode}{(cancelled ? ", cancelled" : "")})."));
        if (run.Failure is { } failure)
        {
            Log.Error(HeadersSource, $"{group.Name}: fetching headers failed: {Describe(failure)}");
            ExceptionDispatchInfo.Throw(failure);
        }
        Report(progress, new HeaderProgress(run.Done, total,
            $"{fresh.ToString("N0", CultureInfo.InvariantCulture)} new header{(fresh == 1 ? "" : "s")}."));
        return new HeaderFetchResult(fresh, marks.Low, marks.High, cancelled);
    }

    /// <summary>The article window a fetch mode asks for (empty when low &gt; high).</summary>
    private static (long Low, long High) FetchWindow(HeaderFetchMode mode, long count, Watermarks marks, GroupState state,
        long defaultCount)
    {
        if (marks.IsEmpty) return (1, 0);
        long high = marks.High;
        long low = Math.Max(1, marks.Low);
        long from = mode switch
        {
            HeaderFetchMode.New => NewFrom(state, high, defaultCount),
            HeaderFetchMode.All => low,
            _ => LastN(high, count),
        };
        return (Math.Max(low, from), high);
    }

    /// <summary>
    /// First article a "New" fetch asks for: the one above the newest cached article the server reports (the newest
    /// <paramref name="defaultCount"/> when nothing is cached), or the pending start of an earlier fetch that did not
    /// finish (<see cref="GroupState.PendingNewFrom"/>) when that is lower. None (high + 1) while every cached article
    /// lies above the server's numbers (see <see cref="GroupState.NumberingCheckFrom"/>).
    /// </summary>
    private static long NewFrom(GroupState state, long high, long defaultCount)
    {
        if (FirstNew(state.Fetched, high, defaultCount) is not long from) return SaturatingAdd(high, 1);
        if (state.PendingNewFrom is long pending && pending <= high) from = Math.Min(from, Math.Max(1, pending));
        return from;
    }

    /// <summary>
    /// The first article above the newest cached one the server reports; the newest <paramref name="defaultCount"/> when
    /// nothing is cached; null when every cached article lies above <paramref name="high"/>: a backend lagging behind
    /// cannot be told from a lower numbering of the group then, and nothing is asked for until the numbering check
    /// settles it (see <see cref="FindRenumberedArticleAsync"/>).
    /// </summary>
    private static long? FirstNew(ArticleRangeSet fetched, long high, long defaultCount)
    {
        long newest = NewestCachedAtOrBelow(fetched, high);
        if (newest != 0) return SaturatingAdd(newest, 1);
        return fetched.IsEmpty ? LastN(high, defaultCount) : null;
    }

    private static long LastN(long high, long n) => n <= 0 ? SaturatingAdd(high, 1) : n >= high ? 1 : high - n + 1;

    private static long SaturatingAdd(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;

    /// <summary>
    /// The newest cached article number not above <paramref name="high"/> (0 when none). Normally <c>fetched.Max</c>;
    /// lower when the server reports a lower high watermark than numbers already cached (a lagging server, or a renumbered
    /// group whose old numbers are kept because nothing tells them apart from the new ones).
    /// </summary>
    private static long NewestCachedAtOrBelow(ArticleRangeSet fetched, long high)
    {
        if (fetched.IsEmpty || high < 1) return 0;
        if (fetched.Max <= high) return fetched.Max;
        var ranges = fetched.Ranges;
        int lo = 0, hi = ranges.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (ranges[mid].Start <= high)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return found < 0 ? 0 : Math.Min(ranges[found].End, high);
    }

    /// <summary>The first article number at or above <paramref name="from"/> that is not cached.</summary>
    private static long FirstUncachedAtOrAbove(ArticleRangeSet fetched, long from)
    {
        var ranges = fetched.Ranges;
        int lo = 0, hi = ranges.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            var range = ranges[mid];
            if (range.End < from) lo = mid + 1;
            else if (range.Start > from) hi = mid - 1;
            else return SaturatingAdd(range.End, 1); // ranges are merged: the number after one is never cached
        }
        return from;
    }

    /// <summary>
    /// Moves <see cref="GroupState.PendingNewFrom"/> up to the first article that is still missing below the newest
    /// cached one, or clears it when nothing is missing there (a "New" fetch from above the newest one gets the rest).
    /// Under SyncRoot.
    /// </summary>
    private static void NormalizePendingNew(GroupState state)
    {
        if (state.PendingNewFrom is not long pending) return;
        var fetched = state.Fetched;
        long start = Math.Max(Math.Max(1, pending), state.ServerLow);
        long missing = fetched.IsEmpty ? start : FirstUncachedAtOrAbove(fetched, start);
        state.PendingNewFrom = !fetched.IsEmpty && missing < fetched.Max ? missing : null;
    }

    // ---- Renumbered groups -------------------------------------------------------------------------------------------

    /// <summary>How many of the newest cached articles the server still reports are compared with its articles.</summary>
    private const int NumberingCheckSize = 5;

    /// <summary>The articles compared are at most this many numbers apart (one short XOVER).</summary>
    private const long NumberingCheckSpan = 4096;

    /// <summary>What <see cref="FindRenumberedArticleAsync"/> found.</summary>
    private enum NumberingResult
    {
        /// <summary>Nothing contradicts the cached numbering.</summary>
        Same,

        /// <summary>
        /// The check pending from <see cref="GroupState.NumberingCheckFrom"/> is done: the cached articles from there on are
        /// the server's ones (it showed some of them under their cached numbers and none changed), or none of them can be
        /// compared (8-bit message-ids only). While the server shows none of the compared ones, the check stays pending.
        /// </summary>
        Confirmed,

        /// <summary>
        /// The server has only articles below every cached one and none of its newest is a cached one under another number:
        /// a backend lagging behind cannot be told from a lower numbering yet (see <see cref="GroupState.NumberingCheckFrom"/>).
        /// </summary>
        BelowCache,

        /// <summary>The group was renumbered (<see cref="NumberingCheck.Reason"/> says why, for the log).</summary>
        Renumbered,

        /// <summary>The group was closed or purged meanwhile.</summary>
        Gone,
    }

    /// <param name="Result">What was found.</param>
    /// <param name="Reason">Why the group counts as renumbered, for the log.</param>
    /// <param name="NumberingShown">
    /// The server showed compared cached articles under their cached numbers (none changed): articles below its low
    /// watermark expired. Otherwise a fetch that drops them carries their posts' marks (see <see cref="CarryMarksLocked"/>).
    /// </param>
    private readonly record struct NumberingCheck(NumberingResult Result, string? Reason = null, bool NumberingShown = false);

    /// <summary>
    /// The server reports watermarks that do not fit the cache: a high watermark below cached article numbers (it lags
    /// behind, e.g. load-balanced backends a few articles apart, or the group was renumbered lower), or a low watermark
    /// above cached articles (they expired, or the group was renumbered higher: every article moved up). The group may
    /// have been renumbered by the provider, or the server entry now points at another provider. The newest cached
    /// articles the server still reports are compared with what the server has at those numbers: another article at the
    /// same number means the numbering changed. When the server reports no cached number at all (its high watermark is
    /// below every cached article), its newest articles are looked at instead (<see cref="FindCachedArticleBelowAsync"/>):
    /// a cached article under another number means the numbering changed; otherwise nothing tells a backend lagging
    /// behind from a lower numbering, and the cache is kept until the server's numbering reaches it
    /// (<see cref="GroupState.NumberingCheckFrom"/>: then the cached articles from there on are compared, also when the
    /// watermarks fit the cache by then). When nothing can be compared otherwise (only 8-bit message-ids, or the cache
    /// lies below the low watermark), the cache is kept, expired articles are dropped, and "New" asks for the articles
    /// above the newest cached number the server reports; the posts dropped then carry their marks
    /// (<see cref="NumberingCheck.NumberingShown"/>). Only message-ids of plain ASCII are compared: an 8-bit one was
    /// decoded with the fallback charset of its time. Headers cached from another host than the server entry names now
    /// are compared like a pending check from the first cached article (see <see cref="NoteServerHost"/>).
    /// </summary>
    private async Task<NumberingCheck> FindRenumberedArticleAsync(GroupData group, Watermarks marks, int generation, CancellationToken token)
    {
        if (marks.IsEmpty) return new(NumberingResult.Same);
        long cachedMin, cachedMax;
        bool pending = false, pendingCompared = false;
        Dictionary<long, string>? cached = null;
        group.Gate.EnterReadLock();
        try
        {
            lock (group.SyncRoot)
            {
                if (group.IsClosed || group.Generation != generation) return new(NumberingResult.Gone);
                var state = group.State;
                NoteServerHost(state, group.Server);
                var fetched = state.Fetched;
                if (fetched.IsEmpty) return new(NumberingResult.Same);
                cachedMin = fetched.Min;
                cachedMax = fetched.Max;
                if (cachedMin <= marks.High)
                {
                    long low = Math.Max(1, marks.Low);
                    if (state.NumberingCheckFrom is long checkFrom && marks.High >= checkFrom)
                    {
                        // The server's numbering reached a cache that lay above it: compare from there on, also when the
                        // watermarks fit the cache by now.
                        pending = true;
                        cached = NewestCachedIdsLocked(group, Math.Max(low, checkFrom), marks.High);
                        pendingCompared = cached.Count > 0;
                    }
                    if (cached is not { Count: > 0 })
                    {
                        bool belowCache = cachedMax > marks.High;
                        // Checked before expired articles are dropped (see FetchCoreAsync): a group renumbered higher would
                        // lose the posts that are still on the server under their new numbers.
                        bool aboveCache = marks.Low > 1 && HasDataBelowLocked(group, marks.Low);
                        if (!belowCache && !aboveCache) return new(pending ? NumberingResult.Confirmed : NumberingResult.Same);
                        cached = NewestCachedIdsLocked(group, low, marks.High);
                    }
                }
            }
        }
        finally
        {
            group.Gate.ExitReadLock();
        }
        if (cached is null) return await FindCachedArticleBelowAsync(group, marks, generation, cachedMin, cachedMax, token).ConfigureAwait(false);
        if (cached.Count == 0) return new(pending ? NumberingResult.Confirmed : NumberingResult.Same);
        long from = cached.Keys.Min();
        long to = cached.Keys.Max();

        long changed = 0, shown = 0;
        await OnPriorityConnectionAsync(group.Server, async (client, t) =>
        {
            if (!string.Equals(client.CurrentGroup, group.Name, StringComparison.Ordinal))
            {
                await client.GroupAsync(group.Name, t).ConfigureAwait(false);
            }
            return await client.OverviewAsync(from, to, header =>
            {
                if (!cached.TryGetValue(header.Number, out string? id)) return;
                // A line without a message-id (or with one too long to keep) shows nothing about the numbering.
                if (string.IsNullOrEmpty(header.MessageId)) return;
                shown++;
                if (changed == 0 && !string.Equals(id, header.MessageId ?? "", StringComparison.Ordinal)) changed = header.Number;
            }, t).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        if (changed != 0)
        {
            return new(NumberingResult.Renumbered, string.Create(CultureInfo.InvariantCulture, $"article {changed} is another article now"));
        }
        // The pending check ends only on evidence: the server showed a compared article under its cached number. When it
        // showed none of them (its overview a moment behind its high watermark, or the articles taken down), it stays for
        // the next fetch: settled now, the old numbers would stand for the server's articles there for good.
        if (pending && pendingCompared && shown == 0) return new(NumberingResult.Same);
        return new(pending ? NumberingResult.Confirmed : NumberingResult.Same, NumberingShown: shown > 0);
    }

    /// <summary>
    /// The server has only articles below every cached one: one XOVER over its newest articles (at most
    /// <see cref="NumberingCheckSpan"/> numbers) looks for a cached article (plain ASCII message-id) under another number.
    /// Found, the group was renumbered; else a backend lagging behind cannot be told from a lower numbering
    /// (<see cref="NumberingResult.BelowCache"/>).
    /// </summary>
    private async Task<NumberingCheck> FindCachedArticleBelowAsync(GroupData group, Watermarks marks, int generation, long cachedMin,
        long cachedMax, CancellationToken token)
    {
        long to = marks.High;
        long from = Math.Max(Math.Max(1, marks.Low), to - NumberingCheckSpan + 1);
        var served = new Dictionary<string, long>(StringComparer.Ordinal);
        await OnPriorityConnectionAsync(group.Server, async (client, t) =>
        {
            if (!string.Equals(client.CurrentGroup, group.Name, StringComparison.Ordinal))
            {
                await client.GroupAsync(group.Name, t).ConfigureAwait(false);
            }
            return await client.OverviewAsync(from, to, header =>
            {
                if (header.Number >= from && header.Number <= to && header.MessageId is { Length: > 0 } id && Ascii.IsValid(id))
                {
                    served.TryAdd(id, header.Number);
                }
            }, t).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        if (served.Count == 0) return new(NumberingResult.BelowCache);

        lock (group.SyncRoot)
        {
            if (group.IsClosed || group.Generation != generation) return new(NumberingResult.Gone);
            var items = group.Collector.Items;
            for (int i = 0; i < items.Count; i++)
            {
                foreach (var segment in items[i].Segments)
                {
                    if (served.TryGetValue(segment.MessageId, out long now))
                    {
                        return new(NumberingResult.Renumbered, string.Create(CultureInfo.InvariantCulture,
                            $"it has articles up to {to} only, below every cached one ({cachedMin}-{cachedMax}), and cached article {segment.ArticleNumber} is its article {now}"));
                    }
                }
            }
        }
        return new(NumberingResult.BelowCache);
    }

    /// <summary>
    /// Message-ids of the newest <see cref="NumberingCheckSize"/> loaded headers numbered within [low, high] whose id is
    /// plain ASCII, at most <see cref="NumberingCheckSpan"/> numbers below the newest of them. Under SyncRoot.
    /// </summary>
    private static Dictionary<long, string> NewestCachedIdsLocked(GroupData group, long low, long high)
    {
        // The newest ones found so far, ascending by number.
        var newest = new List<(long Number, string Id)>(NumberingCheckSize + 1);
        var items = group.Collector.Items;
        for (int i = 0; i < items.Count; i++)
        {
            foreach (var segment in items[i].Segments)
            {
                long n = segment.ArticleNumber;
                if (n < low || n > high || (newest.Count == NumberingCheckSize && n <= newest[0].Number)) continue;
                string id = segment.MessageId;
                if (id.Length == 0 || !Ascii.IsValid(id)) continue;
                int at = 0;
                while (at < newest.Count && newest[at].Number < n) at++;
                if (at < newest.Count && newest[at].Number == n) continue;
                newest.Insert(at, (n, id));
                if (newest.Count > NumberingCheckSize) newest.RemoveAt(0);
            }
        }
        var ids = new Dictionary<long, string>(newest.Count);
        if (newest.Count == 0) return ids;
        long top = newest[^1].Number;
        foreach (var (number, id) in newest)
        {
            if (top - number < NumberingCheckSpan) ids.Add(number, id);
        }
        return ids;
    }

    /// <summary>
    /// Notes the host of the server entry in the group's state (<see cref="GroupState.ServerHost"/>). Headers cached from
    /// another host (the user pointed the entry at another provider, or at another name of the same one) start the
    /// numbering check of every cached article (<see cref="GroupState.NumberingCheckFrom"/>): a fetch compares the newest
    /// of them with the server's articles at the same numbers, and the cache is kept or fetched afresh as for a renumbered
    /// group. Another port alone (e.g. for TLS) is taken for the same provider. Under the lock that guards the state.
    /// </summary>
    private static void NoteServerHost(GroupState state, ServerConfig server)
    {
        string host = (server.Host ?? "").Trim();
        if (state.ServerHost is { } cachedFrom && !string.Equals(cachedFrom, host, StringComparison.OrdinalIgnoreCase)
            && !state.Fetched.IsEmpty)
        {
            state.NumberingCheckFrom = 1;
        }
        state.ServerHost = host;
    }

    /// <summary>The cached article numbers, for the log ("min-max"). Under SyncRoot.</summary>
    private static string CachedSpan(GroupState state) =>
        string.Create(CultureInfo.InvariantCulture, $"{state.Fetched.Min}-{state.Fetched.Max}");

    /// <summary>
    /// Logs that the server reported only articles below every cached one (<paramref name="cached"/>), the first time it
    /// was seen (see <see cref="Watermarks.NoteCacheAbove"/>).
    /// </summary>
    private void WarnCacheAboveServer(string group, Watermarks marks, string cached) =>
        Log.Warn(HeadersSource, string.Create(CultureInfo.InvariantCulture,
            $"{group}: the server has articles up to {marks.High} only, below every cached one ({cached}): a backend lagging behind, or the group was renumbered. The cached headers and their marks are kept and compared with the server's articles once its numbering reaches them; \"New\" finds nothing until then. Purge the group's headers to fetch it afresh now."));

    /// <summary>
    /// The group was renumbered (<paramref name="reason"/> is logged): its cached headers, read and delete marks (all
    /// article numbers of the old numbering) are dropped, in memory and on disk, so that it is fetched afresh. The marks
    /// go with the articles instead (<see cref="GroupData.CarriedMarks"/>): a post fetched again under its new number while
    /// the group is open gets them back. Returns the generation to continue with, or null when the group was closed or
    /// purged meanwhile.
    /// </summary>
    private int? DropRenumberedHeaders(GroupData group, int generation, string reason)
    {
        int current, carried;
        group.Gate.EnterWriteLock();
        try
        {
            lock (group.SaveLock)
            {
                GroupState copy;
                lock (group.SyncRoot)
                {
                    if (group.IsClosed || group.Generation != generation) return null;
                    current = ++group.Generation;
                    carried = CarryMarksLocked(group);
                    group.Collector.Clear();
                    group.Loaded.Clear();
                    group.KnownSegments.Clear();
                    var state = group.State;
                    state.Fetched.Clear();
                    state.Read.Clear();
                    state.Deleted.Clear();
                    state.PendingNewFrom = null;
                    state.HeaderCharset = null;
                    state.NumberingCheckFrom = null;
                    group.Recode = null;
                    group.SetCountsLocked(0, 0);
                    group.BumpVersion();
                    copy = state.Clone();
                }
                try
                {
                    _cache.Delete(group.Server.Id, group.Name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn(HeadersSource, $"{group.Name}: deleting the old header cache failed: {ex.Message}");
                }
                DeleteRecodeJournal(group.Server.Id, group.Name);
                try
                {
                    SaveState(copy);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn(HeadersSource, $"{group.Name}: saving the group state failed: {ex.Message}");
                }
            }
        }
        finally
        {
            group.Gate.ExitWriteLock();
        }
        string marks = carried == 0
            ? ""
            : string.Create(CultureInfo.InvariantCulture,
                $" The read and delete marks of {carried:N0} post{(carried == 1 ? "" : "s")} go to their articles fetched again while the group is open.");
        Log.Warn(HeadersSource, $"{group.Name}: the server renumbered the group ({reason}); the cached headers, read and delete marks were dropped.{marks}");
        group.NotifyChanged();
        return current;
    }

    /// <summary>
    /// Adds the read and delete marks of the group's posts whose parts all lie below <paramref name="below"/> (every post
    /// by default) to <see cref="GroupData.CarriedMarks"/> by the message-ids of their parts, before the posts are dropped
    /// with their numbering; returns how many posts had any. Under SyncRoot.
    /// </summary>
    private static int CarryMarksLocked(GroupData group, long below = long.MaxValue)
    {
        var carried = group.CarriedMarks ?? new CarriedMarks();
        int posts = 0;
        var items = group.Collector.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            bool read = item.IsRead, deleted = item.HasFlag(PostFlags.Deleted);
            if ((!read && !deleted) || !LiesBelow(item, below)) continue;
            posts++;
            carried.Add(item, read, deleted);
        }
        group.CarriedMarks = carried.IsEmpty ? null : carried;
        return posts;

        static bool LiesBelow(PostItem item, long below)
        {
            foreach (var segment in item.Segments)
            {
                if (segment.ArticleNumber >= below) return false;
            }
            return true;
        }
    }

    private static bool HasDataBelowLocked(GroupData group, long low)
    {
        var state = group.State;
        return (state.Fetched.Min > 0 && state.Fetched.Min < low)
               || (state.Read.Min > 0 && state.Read.Min < low)
               || (state.Deleted.Min > 0 && state.Deleted.Min < low)
               || group.Loaded.HasBelow(low);
    }

    /// <summary>The server expired everything below <paramref name="low"/>: forget it (memory and state). Under SyncRoot.</summary>
    private static void TrimBelowLocked(GroupData group, long low)
    {
        group.State.Fetched.TrimBelow(low);
        group.State.Read.TrimBelow(low);
        group.State.Deleted.TrimBelow(low);
        group.Loaded.RemoveBelow(low);
        group.Collector.RemoveBelow(low);
        group.RebuildKnownSegmentsLocked();
        group.RecountLocked();
        group.BumpVersion();
    }

    private async Task FetchWorkerAsync(FetchRun run, NntpConnectionPool pool, ChunkQueue chunks)
    {
        var token = run.Token;
        while (!token.IsCancellationRequested && chunks.TryTake(out var chunk))
        {
            List<ArticleHeader> headers;
            try
            {
                headers = await FetchChunkAsync(run.Group, pool, chunk, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                chunks.Return(chunk);
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                chunks.Return(chunk);
                run.Fail(ex);
                return;
            }

            try
            {
                // A finished chunk is applied even when cancellation arrived meanwhile: it is complete.
                if (!ApplyChunk(run, chunk, headers))
                {
                    run.Abort();
                    return;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                chunks.Return(chunk);
                run.Fail(ex);
                return;
            }
        }
    }

    /// <summary>XOVER of one chunk on a priority connection; retried once on another connection.</summary>
    private async Task<List<ArticleHeader>> FetchChunkAsync(GroupData group, NntpConnectionPool pool, ArticleRange chunk,
        CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            NntpLease? lease = null;
            try
            {
                // Inside the try: a connection that cannot be opened (or logged in) is retried like a failing command.
                lease = await pool.AcquireAsync(priority: true, token).ConfigureAwait(false);
                var client = lease.Client;
                if (!string.Equals(client.CurrentGroup, group.Name, StringComparison.Ordinal))
                {
                    await client.GroupAsync(group.Name, token).ConfigureAwait(false);
                }
                var headers = new List<ArticleHeader>((int)Math.Min(chunk.Count, 32_768));
                long limit = chunk.Count;
                await client.OverviewAsync(chunk.Start, chunk.End, header =>
                {
                    // Lines outside the requested range (or more lines than numbers in it) come from a broken server.
                    if (header.Number < chunk.Start || header.Number > chunk.End || headers.Count >= limit) return;
                    string subject = header.Subject ?? "";
                    if (subject.Contains("=?", StringComparison.Ordinal)) subject = HeaderDecoder.DecodeEncodedWords(subject);
                    header.Subject = subject;
                    string from = header.From ?? "";
                    if (from.Contains("=?", StringComparison.Ordinal)) from = HeaderDecoder.DecodeEncodedWords(from);
                    header.From = group.InternPoster(from);
                    header.MessageId ??= "";
                    headers.Add(header);
                }, token).ConfigureAwait(false);
                return headers;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                lease?.MarkBroken(); // the command was abandoned midway
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (ex is not (NntpArticleNotFoundException or NntpNoSuchGroupException)) lease?.MarkBroken();
                if (attempt >= 2) throw;
                Log.Warn(HeadersSource, string.Create(CultureInfo.InvariantCulture,
                    $"{group.Name}: XOVER {chunk.Start}-{chunk.End} failed ({Describe(ex)}); retrying on another connection."));
            }
            finally
            {
                lease?.Dispose();
            }
        }
    }

    /// <summary>
    /// Appends a finished chunk to the cache and applies it to the group. False when the group was closed or purged
    /// meanwhile (the chunk is dropped).
    /// </summary>
    private bool ApplyChunk(FetchRun run, ArticleRange chunk, List<ArticleHeader> headers)
    {
        var group = run.Group;
        List<ArticleHeader> fresh;
        group.Gate.EnterReadLock();
        try
        {
            lock (group.SyncRoot)
            {
                if (group.IsClosed || group.Generation != run.Generation) return false;
                fresh = new List<ArticleHeader>(headers.Count);
                foreach (var header in headers)
                {
                    if (group.Loaded.Add(header.Number)) fresh.Add(header); // drops duplicates and crash leftovers
                }
            }

            if (fresh.Count > 0)
            {
                try
                {
                    NoteServerData(group.Server.Id);
                    _cache.Append(group.Server.Id, group.Name, fresh);
                }
                catch
                {
                    lock (group.SyncRoot)
                    {
                        foreach (var header in fresh) group.Loaded.Remove(header.Number);
                    }
                    throw;
                }
            }

            lock (group.SyncRoot)
            {
                AddHeadersLocked(group, fresh, run.Context);
                group.State.Fetched.AddRange(chunk.Start, chunk.End);
                group.BumpVersion();
            }
        }
        finally
        {
            group.Gate.ExitReadLock();
        }
        group.NotifyChanged();
        run.Completed(chunk.Count, fresh.Count);
        return true;
    }

    /// <summary>
    /// Adds headers to the collector and sets the flags of new and extended posts (new parts of a read post are marked
    /// read too, new parts of a deleted post deleted). Under SyncRoot.
    /// </summary>
    private static void AddHeadersLocked(GroupData group, List<ArticleHeader> headers, FlagContext context)
    {
        var collector = group.Collector;
        var known = group.KnownSegments;
        int before = collector.Count;
        if (headers.Count > 0) collector.AddRange(headers);

        var items = collector.Items;
        var unmarked = new UnmarkedParts();
        int unread = 0;
        for (int i = 0; i < before; i++)
        {
            var item = items[i];
            if (headers.Count > 0 && item.Kind == PostKind.Binary)
            {
                int segments = item.Segments.Count;
                if (segments != known[i])
                {
                    known[i] = segments;
                    ApplyFlagsLocked(group, item, context, unmarked);
                }
            }
            if (GroupData.CountsAsUnread(item)) unread++;
        }
        for (int i = before; i < items.Count; i++)
        {
            var item = items[i];
            known.Add(item.Segments.Count);
            ApplyFlagsLocked(group, item, context, unmarked);
            if (GroupData.CountsAsUnread(item)) unread++;
        }
        unmarked.AddTo(group.State);
        group.SetCountsLocked(items.Count, unread);
    }

    private static void Report(IProgress<HeaderProgress>? progress, HeaderProgress value)
    {
        if (progress is null) return;
        try
        {
            progress.Report(value);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failing progress handler must not break the operation.
        }
    }

    private sealed record FetchOptions(int ChunkSize, int Connections, long DefaultCount, FilterRule[] Rules);

    /// <summary>Chunks of the gaps, newest first; chunks given back by cancelled workers keep it from looking empty.</summary>
    private sealed class ChunkQueue
    {
        private readonly object _lock = new();
        private readonly List<ArticleRange> _gaps;
        private readonly long _size;
        private int _gap;
        private long _nextHigh;
        private int _returned;

        public ChunkQueue(List<ArticleRange> gaps, int size)
        {
            _gaps = gaps;
            _size = size;
            _gap = gaps.Count - 1;
            _nextHigh = _gap >= 0 ? gaps[_gap].End : 0;
            long count = 0;
            foreach (var g in gaps) count = SaturatingAdd(count, g.Count / size + (g.Count % size == 0 ? 0 : 1)); // no overflow near long.MaxValue
            Count = count;
        }

        /// <summary>Number of chunks at the start.</summary>
        public long Count { get; }

        /// <summary>True when every chunk was taken and none was given back.</summary>
        public bool IsEmpty
        {
            get
            {
                lock (_lock) return _gap < 0 && _returned == 0;
            }
        }

        public bool TryTake(out ArticleRange chunk)
        {
            lock (_lock)
            {
                while (_gap >= 0)
                {
                    var gap = _gaps[_gap];
                    if (_nextHigh >= gap.Start)
                    {
                        long high = _nextHigh;
                        long low = high - _size + 1;
                        if (low < gap.Start) low = gap.Start;
                        chunk = new ArticleRange(low, high);
                        _nextHigh = low - 1;
                        return true;
                    }
                    _gap--;
                    if (_gap >= 0) _nextHigh = _gaps[_gap].End;
                }
                chunk = default;
                return false;
            }
        }

        /// <summary>Records that a taken chunk was not completed (the fetch is incomplete).</summary>
        public void Return(ArticleRange chunk)
        {
            lock (_lock) _returned++;
        }
    }

    /// <summary>Shared state of one header fetch.</summary>
    private sealed class FetchRun
    {
        private readonly AppSession _session;
        private readonly IProgress<HeaderProgress>? _progress;
        private readonly CancellationTokenSource _cts;
        private readonly Stopwatch _sinceSave = Stopwatch.StartNew();
        private readonly long _total;
        private long _done;
        private int _newHeaders;
        private int _saving;
        private volatile bool _aborted;
        private Exception? _failure;

        public FetchRun(AppSession session, GroupData group, int generation, FlagContext context, IProgress<HeaderProgress>? progress,
            long covered, long total, CancellationTokenSource cts)
        {
            _session = session;
            Group = group;
            Generation = generation;
            Context = context;
            _progress = progress;
            _done = covered;
            _total = total;
            _cts = cts;
        }

        public GroupData Group { get; }
        public int Generation { get; }
        public FlagContext Context { get; }
        public CancellationToken Token => _cts.Token;
        public long Done => Interlocked.Read(ref _done);
        public int NewHeaders => Volatile.Read(ref _newHeaders);
        public bool Aborted => _aborted;
        public Exception? Failure => Volatile.Read(ref _failure);

        public void Completed(long articles, int fresh)
        {
            long done = Interlocked.Add(ref _done, articles);
            int total = Interlocked.Add(ref _newHeaders, fresh);
            if (total < 0) Volatile.Write(ref _newHeaders, int.MaxValue);
            Report(_progress, new HeaderProgress(Math.Min(done, _total), _total,
                $"{Math.Max(0, total).ToString("N0", CultureInfo.InvariantCulture)} new header{(total == 1 ? "" : "s")}"));
            if (_sinceSave.Elapsed < FetchSaveInterval || Interlocked.Exchange(ref _saving, 1) != 0) return;
            try
            {
                _session.TrySaveGroupState(Group);
                _sinceSave.Restart();
            }
            finally
            {
                Volatile.Write(ref _saving, 0);
            }
        }

        /// <summary>The group was closed or purged: stop.</summary>
        public void Abort()
        {
            _aborted = true;
            Cancel();
        }

        public void Fail(Exception ex)
        {
            Interlocked.CompareExchange(ref _failure, ex, null);
            Cancel();
        }

        private void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}

/// <summary>
/// The read and delete marks of posts dropped with an old numbering of their group, by the message-ids of their parts
/// (see <see cref="GroupData.CarriedMarks"/>). A dropped post's marks go to the first post fetched again with any of its
/// parts, and are then forgotten for all its parts: its other parts fetched later join that post's state like any new
/// part (marked while the post is read or deleted), so a mark the user changed meanwhile does not come back. Under the
/// group's SyncRoot.
/// </summary>
internal sealed class CarriedMarks
{
    private readonly Dictionary<string, PostMarks> _byId = new(StringComparer.Ordinal);

    public bool IsEmpty => _byId.Count == 0;

    /// <summary>Carries the marks of a dropped post by the message-ids of its parts.</summary>
    public void Add(PostItem item, bool read, bool deleted)
    {
        if (!read && !deleted) return;
        int count = 0;
        foreach (var segment in item.Segments)
        {
            if (segment.MessageId.Length > 0) count++;
        }
        if (count == 0) return;
        var ids = new string[count];
        count = 0;
        foreach (var segment in item.Segments)
        {
            if (segment.MessageId.Length > 0) ids[count++] = segment.MessageId;
        }
        var marks = new PostMarks(read, deleted, ids);
        foreach (string id in ids) _byId[id] = marks;
    }

    /// <summary>
    /// Marks <paramref name="item"/> read or deleted when one of its parts carries such a mark, and forgets the marks of
    /// every part of the dropped posts they came from (they are on the item's article numbers now). True when the item had
    /// any.
    /// </summary>
    public bool ApplyTo(PostItem item)
    {
        bool any = false, read = false, deleted = false;
        foreach (var segment in item.Segments)
        {
            if (!_byId.TryGetValue(segment.MessageId, out var marks)) continue;
            any = true;
            read |= marks.Read;
            deleted |= marks.Deleted;
            foreach (string id in marks.Ids)
            {
                if (_byId.TryGetValue(id, out var current) && ReferenceEquals(current, marks)) _byId.Remove(id);
            }
        }
        if (!any) return false;
        if (read) item.IsRead = true;
        if (deleted) item.SetFlag(PostFlags.Deleted, true);
        return true;
    }

    /// <summary>The marks of one dropped post and the message-ids of its parts.</summary>
    private sealed class PostMarks(bool read, bool deleted, string[] ids)
    {
        public bool Read { get; } = read;

        public bool Deleted { get; } = deleted;

        public string[] Ids { get; } = ids;
    }
}
