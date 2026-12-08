using System.Diagnostics;
using System.Globalization;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Storage;

namespace Gleaner.Core.Services;

/// <summary>
/// Reading a group's cached headers again with another fallback charset, while it is not finished (one per open group,
/// see <see cref="GroupData.Recode"/>; changed under its SyncRoot). The headers read so far wait in a journal (a header
/// cache file in the ".recode" folder below the cache folder) until all are in; a fetch that is cancelled or fails goes on
/// where it stopped at the next fetch. The journal goes with the group: it is deleted when the group is closed, purged
/// or loaded.
/// </summary>
internal sealed class HeaderRecode
{
    public HeaderRecode(string charset, string previous, int generation)
    {
        Charset = charset;
        Previous = previous;
        Generation = generation;
    }

    /// <summary>The charset the headers are read again with.</summary>
    public string Charset { get; }

    /// <summary>The charset the cache was decoded with.</summary>
    public string Previous { get; }

    /// <summary>The group's generation it belongs to (a purge or a renumbering starts afresh).</summary>
    public int Generation { get; }

    /// <summary>Article numbers read again: their copy in the journal replaces the cached one (none: gone from the server).</summary>
    public ArticleNumberSet Done { get; } = new();

    /// <summary>The numbers of every batch read again (sorted), in journal order.</summary>
    public List<long[]> Batches { get; } = new();

    /// <summary>How many headers the journal holds.</summary>
    public long Found { get; set; }

    /// <summary>
    /// The post that each extra copy of a part read again is a copy of (see AppSession.FindExtraCopiesToReadAgain): the
    /// copy takes the post's read and delete marks, so that it keeps them when the copy makes the post anew (its own
    /// parts gone from the server).
    /// </summary>
    public Dictionary<long, PostItem> CopyOf { get; } = new();

    public Stopwatch Watch { get; } = Stopwatch.StartNew();
}

// Cached headers decoded with another fallback charset are read again (GroupState.HeaderCharset).
public sealed partial class AppSession
{
    /// <summary>Most cached headers read again per pass (they are held in memory until written to the journal).</summary>
    private const int RecodeBatchSize = 200_000;

    /// <summary>Headers to read again that are at most this many articles apart are read with one XOVER.</summary>
    private const long RecodeMergeGap = 64;

    /// <summary>Folder (below the cache folder) of the journals of headers read again.</summary>
    internal const string RecodeFolderName = ".recode";

    private HeaderCache? _recodeJournal;

    /// <summary>The journals of headers read again (one header cache file per group, see <see cref="HeaderRecode"/>).</summary>
    private HeaderCache RecodeJournal => LazyInitializer.EnsureInitialized(ref _recodeJournal,
        () => new HeaderCache(new AppPaths(Path.Combine(Paths.CacheDir, RecodeFolderName))));

    /// <summary>The name of the charset that raw 8-bit headers are decoded with now (see GroupState.HeaderCharset).</summary>
    private static string CurrentHeaderCharset() => OverviewParser.FallbackEncoding.WebName;

    /// <summary>
    /// Raw 8-bit headers that are not UTF-8 are decoded with the fallback charset when they are fetched, and cached
    /// decoded. When the setting names another charset than the one the group's cache was decoded with
    /// (<see cref="GroupState.HeaderCharset"/>), the cached headers of the posts whose subject or poster is not plain
    /// ASCII are read from the server again (whole posts, a batch at a time, kept in a journal), so that they decode like
    /// the headers fetched from now on: the parts of a post fetched before and after the change would be different posts
    /// otherwise, and the old ones would stay garbled. Then the cached extra copies of parts that no post shows (see
    /// <see cref="FindExtraCopiesToReadAgain"/>) are read again too: one of them takes over when its post's copy is gone.
    /// Once all are read, the cache is rewritten once and the posts are replaced in memory (see
    /// <see cref="FinishRecode"/>). Read and delete marks stay (they go by article number; an extra copy takes those of
    /// the post it copies, see <see cref="HeaderRecode.CopyOf"/>). Cached headers the server no longer has (or has another
    /// article at their number) are dropped: they can be neither decoded again nor downloaded from it. Returns false when
    /// the group was closed or purged meanwhile. A failure is logged and leaves the rest for the next fetch (the recorded
    /// charset changes only when everything was read again and the cache rewritten).
    /// </summary>
    private async Task<bool> RecodeCachedHeadersAsync(GroupData group, Watermarks marks, int generation, FetchOptions options,
        IProgress<HeaderProgress>? progress, CancellationToken token)
    {
        if (marks.IsEmpty) return true; // nothing to read them from now
        string charset = CurrentHeaderCharset();
        HeaderRecode? recode = null;
        bool discard;
        lock (group.SyncRoot)
        {
            if (group.IsClosed || group.Generation != generation) return false;
            var state = group.State;
            var pending = group.Recode;
            if (state.HeaderCharset is null || string.Equals(state.HeaderCharset, charset, StringComparison.OrdinalIgnoreCase))
            {
                // Decoded with the current charset; or the first fetch, or a cache from before the charset was recorded
                // (taken as it is). Headers read again with another charset meanwhile are of no use.
                state.HeaderCharset ??= charset;
                group.Recode = null;
                discard = pending is not null;
            }
            else if (pending is not null && pending.Generation == generation && string.Equals(pending.Charset, charset, StringComparison.Ordinal))
            {
                recode = pending; // goes on where an earlier fetch stopped
                discard = false;
            }
            else
            {
                group.Recode = recode = new HeaderRecode(charset, state.HeaderCharset, generation);
                discard = true; // whatever an earlier pass (another charset) left in the journal
            }
        }
        if (discard) DeleteRecodeJournal(group.Server.Id, group.Name);
        if (recode is null) return true;

        bool waiting = false;
        Dictionary<long, string>? extras = null; // the extra copies of parts left to read, once the posts are done
        while (true)
        {
            Dictionary<long, string> batch;
            group.Gate.EnterReadLock();
            try
            {
                lock (group.SyncRoot)
                {
                    if (!IsCurrentRecodeLocked(group, generation, recode)) return false;
                    batch = extras is null ? PickRecodeBatchLocked(group, recode.Done, marks.High, out waiting) : TakeRecodeBatch(extras);
                }
            }
            finally
            {
                group.Gate.ExitReadLock();
            }
            if (batch.Count == 0)
            {
                if (waiting || extras is not null) break;
                try
                {
                    extras = FindExtraCopiesToReadAgain(group, generation, recode, marks.High, out waiting, token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn(HeadersSource, $"{group.Name}: reading the header cache for the extra copies of parts failed ({ex.Message}); it is retried at the next fetch.");
                    return true;
                }
                if (extras is null) return false; // closed or purged
                continue;
            }

            Report(progress, new HeaderProgress(0, 0, $"Reading {Count(batch.Count, "cached header")} again (the fallback charset changed)..."));
            Dictionary<long, ArticleHeader> found;
            try
            {
                found = await ReadHeadersAgainAsync(group, batch, options, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn(HeadersSource, $"{group.Name}: reading the cached headers again with the fallback charset {charset} failed ({Describe(ex)}); it is retried at the next fetch.");
                return true;
            }

            switch (AddToRecodeJournal(group, generation, recode, batch, found))
            {
                case null:
                    return false; // closed or purged
                case false:
                    return true; // logged; the next fetch tries again
            }
        }

        // Headers above the high watermark wait for a server that lags behind; a setting changed again meanwhile means some
        // were read with yet another charset: either way the next fetch goes on.
        if (waiting || !string.Equals(CurrentHeaderCharset(), charset, StringComparison.Ordinal)) return true;
        return FinishRecode(group, generation, recode, options, token);
    }

    /// <summary>
    /// The next cached headers to read again, as article number → cached message-id: the parts not read again yet
    /// (<paramref name="done"/>) of the posts whose subject or poster is not plain ASCII, whole posts until about
    /// <see cref="RecodeBatchSize"/> parts. Posts with parts above <paramref name="high"/> are left for later (a server
    /// lagging behind would not return those): <paramref name="waiting"/> says whether there were any. Under SyncRoot.
    /// </summary>
    private static Dictionary<long, string> PickRecodeBatchLocked(GroupData group, ArticleNumberSet done, long high, out bool waiting)
    {
        var batch = new Dictionary<long, string>();
        waiting = false;
        var items = group.Collector.Items;
        for (int i = 0; i < items.Count && batch.Count < RecodeBatchSize; i++)
        {
            var item = items[i];
            if (Ascii.IsValid(item.Subject) && Ascii.IsValid(item.From)) continue;
            bool pending = false, above = false;
            foreach (var segment in item.Segments)
            {
                if (!done.Contains(segment.ArticleNumber)) pending = true;
                if (segment.ArticleNumber > high) above = true;
            }
            if (!pending) continue;
            if (above)
            {
                waiting = true;
                continue;
            }
            foreach (var segment in item.Segments)
            {
                if (!done.Contains(segment.ArticleNumber)) batch.TryAdd(segment.ArticleNumber, segment.MessageId);
            }
        }
        return batch;
    }

    /// <summary>
    /// The cached extra copies of parts to read again, as article number → cached message-id: loaded headers that are no
    /// part of a post (a fill or repost of a part: the first copy of a part number makes the post, the others are only in
    /// the cache), whose subject or poster is not plain ASCII and that were not read again yet. The post each one copies is
    /// noted (<see cref="HeaderRecode.CopyOf"/>). The cache is read for them (the shared gate held; a purge or close
    /// interrupts), unless every loaded header is a part of a post. Copies above <paramref name="high"/> are left for
    /// later: <paramref name="waiting"/>. Null when the group was closed or purged.
    /// </summary>
    private Dictionary<long, string>? FindExtraCopiesToReadAgain(GroupData group, int generation, HeaderRecode recode, long high,
        out bool waiting, CancellationToken token)
    {
        waiting = false;
        var extras = new Dictionary<long, string>();
        var interrupt = group.InterruptToken; // taken before the gate: a purge or close interrupts from now on
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token, interrupt);
        group.Gate.EnterReadLock();
        try
        {
            ArticleNumberSet parts;
            lock (group.SyncRoot)
            {
                if (!IsCurrentRecodeLocked(group, generation, recode)) return null;
                parts = PartNumbersLocked(group, out bool others);
                if (!others) return extras;
            }

            // Nothing else changes the cache or Loaded meanwhile (see FinishRecode).
            var loaded = group.Loaded;
            var done = recode.Done;
            var seen = new ArticleNumberSet();
            bool above = false;
            try
            {
                _cache.Load(group.Server.Id, group.Name, header =>
                {
                    long n = header.Number;
                    // Like a load, the first record of a number counts.
                    if (!loaded.Contains(n) || !seen.Add(n) || parts.Contains(n) || done.Contains(n)) return;
                    if (Ascii.IsValid(header.Subject) && Ascii.IsValid(header.From)) return;
                    if (n > high)
                    {
                        above = true;
                        return;
                    }
                    extras.Add(n, header.MessageId);
                    lock (group.SyncRoot)
                    {
                        if (group.Collector.FindBinary(header.Subject, header.From) is { } post) recode.CopyOf[n] = post;
                    }
                }, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (token.IsCancellationRequested) throw;
                return null; // purged or closed
            }
            waiting = above;
            return extras;
        }
        finally
        {
            group.Gate.ExitReadLock();
        }
    }

    /// <summary>Takes up to <see cref="RecodeBatchSize"/> of the extra copies left to read again.</summary>
    private static Dictionary<long, string> TakeRecodeBatch(Dictionary<long, string> rest)
    {
        var batch = new Dictionary<long, string>(Math.Min(rest.Count, RecodeBatchSize));
        foreach (var (number, id) in rest)
        {
            if (batch.Count == RecodeBatchSize) break;
            batch.Add(number, id);
        }
        foreach (long number in batch.Keys) rest.Remove(number);
        return batch;
    }

    /// <summary>
    /// XOVER of the <paramref name="wanted"/> articles (close ones merged into one range, split into chunks of the fetch
    /// chunk size) on up to the fetch's number of connections. Returns the headers that are still the cached article
    /// (see <see cref="SameMessageId"/>).
    /// </summary>
    private async Task<Dictionary<long, ArticleHeader>> ReadHeadersAgainAsync(GroupData group, Dictionary<long, string> wanted,
        FetchOptions options, CancellationToken token)
    {
        long[] numbers = wanted.Keys.ToArray();
        Array.Sort(numbers);
        var chunks = new List<ArticleRange>();
        long size = Math.Max(1, options.ChunkSize);
        long start = numbers[0], end = numbers[0];
        for (int i = 1; i <= numbers.Length; i++)
        {
            if (i < numbers.Length && numbers[i] - end <= RecodeMergeGap)
            {
                end = numbers[i];
                continue;
            }
            for (long from = start; ; )
            {
                long to = end - from >= size - 1 ? from + size - 1 : end;
                chunks.Add(new ArticleRange(from, to));
                if (to >= end) break;
                from = to + 1;
            }
            if (i < numbers.Length) start = end = numbers[i];
        }

        var found = new Dictionary<long, ArticleHeader>(wanted.Count);
        var pool = Pools.GetPool(group.Server);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Connections), CancellationToken = token };
        await Parallel.ForEachAsync(chunks, parallel, async (chunk, t) =>
        {
            var headers = await FetchChunkAsync(group, pool, chunk, t).ConfigureAwait(false);
            lock (found)
            {
                foreach (var header in headers)
                {
                    if (!wanted.TryGetValue(header.Number, out string? id)) continue;
                    // A line without a message-id (or with one too long to keep) tells nothing about the article: the
                    // number vouches for it, and it keeps the cached message-id (dropped, the post would never come back).
                    if (string.IsNullOrEmpty(header.MessageId)) header.MessageId = id;
                    if (SameMessageId(id, header.MessageId)) found.TryAdd(header.Number, header);
                }
            }
        }).ConfigureAwait(false);
        return found;
    }

    /// <summary>
    /// Whether a header read again is the cached article: the same message-id. A message-id with 8-bit characters (not
    /// allowed, but seen) was decoded with the charset of its time like the subject, so two of them cannot be compared:
    /// the article number vouches for it then.
    /// </summary>
    private static bool SameMessageId(string cached, string? fresh)
    {
        fresh ??= "";
        return string.Equals(cached, fresh, StringComparison.Ordinal) || (!Ascii.IsValid(cached) && !Ascii.IsValid(fresh));
    }

    /// <summary>
    /// Appends the headers read again to the group's journal and records the batch as done. Null when the group was closed
    /// or purged meanwhile, false when the journal could not be written (logged; the batch is read again next time).
    /// </summary>
    private bool? AddToRecodeJournal(GroupData group, int generation, HeaderRecode recode, Dictionary<long, string> batch,
        Dictionary<long, ArticleHeader> found)
    {
        var fresh = found.Values.ToList();
        fresh.Sort(static (a, b) => a.Number.CompareTo(b.Number));
        long[] numbers = batch.Keys.ToArray();
        Array.Sort(numbers);

        // Purges and closes delete the journal under the exclusive gate.
        group.Gate.EnterReadLock();
        try
        {
            lock (group.SyncRoot)
            {
                if (!IsCurrentRecodeLocked(group, generation, recode)) return null;
            }
            try
            {
                RecodeJournal.Append(group.Server.Id, group.Name, fresh);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(HeadersSource, $"{group.Name}: keeping the headers read again failed ({ex.Message}); they are read again at the next fetch.");
                return false;
            }
            lock (group.SyncRoot)
            {
                foreach (long n in numbers) recode.Done.Add(n);
                recode.Batches.Add(numbers);
                recode.Found += fresh.Count;
            }
            return true;
        }
        finally
        {
            group.Gate.ExitReadLock();
        }
    }

    /// <summary>
    /// Every cached header that needed it was read again: the cache is rewritten once (the cached headers that were not
    /// read again as they are, then the journal's; headers gone from the server are dropped), the charset is recorded, and
    /// then the headers read again are replaced in memory. The rewrite holds the shared gate and stops when the fetch is
    /// cancelled or the group purged or closed (the next fetch tries again); memory changes only after it succeeded, so
    /// the posts always show what the cache holds. False when the group was closed or purged meanwhile.
    /// </summary>
    private bool FinishRecode(GroupData group, int generation, HeaderRecode recode, FetchOptions options, CancellationToken token)
    {
        var context = CreateFlagContext(options.Rules, group.Name);
        var interrupt = group.InterruptToken; // taken before the gate: a purge or close interrupts from now on
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token, interrupt);
        group.Gate.EnterReadLock();
        try
        {
            lock (group.SyncRoot)
            {
                if (!IsCurrentRecodeLocked(group, generation, recode)) return false;
            }

            if (recode.Done.Count > 0)
            {
                // Nothing else changes the cache or Loaded meanwhile: appends come from this fetch only (FetchLock), and
                // purges, closes and renumberings wait for the shared gate.
                var loaded = group.Loaded;
                var done = recode.Done;
                var seen = new ArticleNumberSet();
                try
                {
                    NoteServerData(group.Server.Id);
                    // Read again (its copy follows from the journal) or gone; like a load, the first record of a number counts.
                    HeaderCacheRewriter.RewriteMerged(Paths, _cache, group.Server.Id, group.Name,
                        header => loaded.Contains(header.Number) && !done.Contains(header.Number) && seen.Add(header.Number) ? header : null,
                        RecodeJournal, header => loaded.Contains(header.Number) && seen.Add(header.Number) ? header : null, cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    if (token.IsCancellationRequested) throw;
                    return false; // purged or closed
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Warn(HeadersSource, $"{group.Name}: rewriting the header cache with the headers read again failed ({ex.Message}); it is retried at the next fetch.");
                    return true;
                }
            }

            lock (group.SyncRoot)
            {
                if (!IsCurrentRecodeLocked(group, generation, recode)) return false;
                group.State.HeaderCharset = recode.Charset;
                group.Recode = null;
                group.BumpVersion();
            }
            if (recode.Done.Count > 0) ApplyRecodeJournal(group, recode, context, interrupt);
        }
        finally
        {
            group.Gate.ExitReadLock();
        }
        DeleteRecodeJournal(group.Server.Id, group.Name);

        long dropped = recode.Done.Count - recode.Found;
        if (recode.Done.Count > 0)
        {
            string gone = dropped > 0 ? string.Create(CultureInfo.InvariantCulture, $"; {dropped:N0} that the server no longer has {(dropped == 1 ? "was" : "were")} dropped") : "";
            Log.Info(HeadersSource, string.Create(CultureInfo.InvariantCulture,
                $"{group.Name}: {Count(recode.Found, "cached header")} read again with the fallback charset {recode.Charset} ({(recode.Found == 1 ? "it was" : "they were")} decoded with {recode.Previous}) in {recode.Watch.ElapsedMilliseconds:N0} ms{gone}."));
        }
        group.NotifyChanged();
        TrySaveGroupState(group);
        return true;
    }

    /// <summary>
    /// Puts the headers of the journal in place of the cached ones in memory, a batch at a time (each under SyncRoot, the
    /// shared gate held): the parts of the batch leave their posts (posts left without parts go), then the copies read
    /// again are added with flags as for new headers (an extra copy of a part joins its post when the post lacks that
    /// part, or makes the post anew when the post's parts are gone; it carries the post's marks either way). Headers the
    /// server no longer has stay away. Stops when the group is purged or closed (its posts go anyway).
    /// </summary>
    private void ApplyRecodeJournal(GroupData group, HeaderRecode recode, FlagContext context, CancellationToken interrupt)
    {
        var batches = recode.Batches;
        int index = 0;
        var pending = new List<ArticleHeader>();
        try
        {
            RecodeJournal.Load(group.Server.Id, group.Name, header =>
            {
                if (!recode.Done.Contains(header.Number)) return; // not of this pass (cannot happen: the journal is deleted with it)
                // The journal holds the batches in order: a header of a later batch ends the current one.
                while (index < batches.Count && Array.BinarySearch(batches[index], header.Number) < 0)
                {
                    ApplyRecodedBatch(group, recode, batches[index++], pending, context);
                    pending.Clear();
                    interrupt.ThrowIfCancellationRequested();
                }
                if (index < batches.Count) pending.Add(header);
            }, interrupt);
        }
        catch (OperationCanceledException) when (interrupt.IsCancellationRequested)
        {
            return; // purged or closed: the posts go anyway
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The cache is right; the posts of the batches not applied keep their old text until the group is opened again.
            Log.Error(HeadersSource, $"{group.Name}: reading the headers read again back failed ({ex.Message}); open the group again to see all of them decoded with the new charset.");
            return;
        }
        while (index < batches.Count)
        {
            ApplyRecodedBatch(group, recode, batches[index++], pending, context);
            pending.Clear();
        }
    }

    /// <summary>
    /// Replaces the headers numbered <paramref name="numbers"/> (sorted) with <paramref name="fresh"/> in memory. The marks
    /// go by article number; an extra copy of a part takes those of the post it copies (<see cref="HeaderRecode.CopyOf"/>).
    /// </summary>
    private static void ApplyRecodedBatch(GroupData group, HeaderRecode recode, long[] numbers, List<ArticleHeader> fresh,
        FlagContext context)
    {
        lock (group.SyncRoot)
        {
            if (group.IsClosed) return;
            var loaded = group.Loaded;
            var present = new HashSet<long>(); // the headers of the batch still in the group (none trimmed meanwhile)
            foreach (long n in numbers)
            {
                if (loaded.Remove(n)) present.Add(n);
            }
            group.Collector.RemoveArticles(n => Array.BinarySearch(numbers, n) >= 0);
            group.RebuildKnownSegmentsLocked();
            var add = new List<ArticleHeader>(fresh.Count);
            var state = group.State;
            foreach (var header in fresh)
            {
                if (!present.Contains(header.Number) || !loaded.Add(header.Number)) continue;
                add.Add(header);
                if (recode.CopyOf.TryGetValue(header.Number, out var post))
                {
                    SetMark(state.Read, header.Number, post.IsRead);
                    SetMark(state.Deleted, header.Number, post.HasFlag(PostFlags.Deleted));
                }
            }
            add.Sort(static (a, b) => a.Number.CompareTo(b.Number));
            AddHeadersLocked(group, add, context);
            group.BumpVersion();
        }
    }

    private static void SetMark(ArticleRangeSet marks, long number, bool on)
    {
        if (on) marks.Add(number);
        else marks.Remove(number);
    }

    private static bool IsCurrentRecodeLocked(GroupData group, int generation, HeaderRecode recode) =>
        !group.IsClosed && group.Generation == generation && ReferenceEquals(group.Recode, recode);

    /// <summary>
    /// The article numbers of every part of every post; <paramref name="others"/> says whether other headers are loaded
    /// (extra copies of parts). Under SyncRoot.
    /// </summary>
    private static ArticleNumberSet PartNumbersLocked(GroupData group, out bool others)
    {
        var parts = new ArticleNumberSet();
        var loaded = group.Loaded;
        long loadedParts = 0;
        var items = group.Collector.Items;
        for (int i = 0; i < items.Count; i++)
        {
            foreach (var segment in items[i].Segments)
            {
                if (parts.Add(segment.ArticleNumber) && loaded.Contains(segment.ArticleNumber)) loadedParts++;
            }
        }
        others = loaded.Count > loadedParts;
        return parts;
    }

    /// <summary>Deletes the journal of headers read again of a group (missing is fine; a failure is logged).</summary>
    private void DeleteRecodeJournal(Guid serverId, string name)
    {
        try
        {
            RecodeJournal.Delete(serverId, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(HeadersSource, $"{name}: deleting the headers read again failed: {ex.Message}");
        }
    }
}
