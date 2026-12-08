using System.Collections.Concurrent;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Core.Services;

/// <summary>
/// Filters a group's header cache in place (expiry, compaction, headers read again) without holding all headers in
/// memory: the kept headers are streamed into a temporary cache file first, then <see cref="HeaderCache.Rewrite"/>
/// replaces the cache atomically from that copy. A failure (or cancellation) at any point leaves the original cache
/// untouched. The caller keeps other writers of the cache out meanwhile.
/// </summary>
internal static class HeaderCacheRewriter
{
    private const int BatchSize = 20_000;
    private const int QueueCapacity = 16_384;

    /// <summary>Folder (below the cache folder) holding the temporary copies.</summary>
    public const string TempFolderName = ".rewrite";

    /// <summary>
    /// Keeps the headers for which <paramref name="keep"/> returns true (called once per cached header, in file order,
    /// while the cache file is locked). Returns the number of headers kept.
    /// </summary>
    public static int Rewrite(AppPaths paths, HeaderCache cache, Guid serverId, string group, Func<ArticleHeader, bool> keep,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keep);
        return RewriteMapped(paths, cache, serverId, group, header => keep(header) ? header : null, ct);
    }

    /// <summary>
    /// Writes what <paramref name="map"/> returns for each cached header (called once per cached header, in file order,
    /// while the cache file is locked): the header itself, another one in its place, or null to drop it. Returns the
    /// number of headers written.
    /// </summary>
    public static int RewriteMapped(AppPaths paths, HeaderCache cache, Guid serverId, string group,
        Func<ArticleHeader, ArticleHeader?> map, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);
        return RewriteCore(paths, cache, serverId, group, map, null, null, ct);
    }

    /// <summary>
    /// <see cref="RewriteMapped"/>, followed by what <paramref name="extraMap"/> returns for each header of the same group
    /// in <paramref name="extra"/> (another cache folder, e.g. headers read again), in its file order: one rewrite for both.
    /// Returns the number of headers written.
    /// </summary>
    public static int RewriteMerged(AppPaths paths, HeaderCache cache, Guid serverId, string group,
        Func<ArticleHeader, ArticleHeader?> map, HeaderCache extra, Func<ArticleHeader, ArticleHeader?> extraMap, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(extra);
        ArgumentNullException.ThrowIfNull(extraMap);
        return RewriteCore(paths, cache, serverId, group, map, extra, extraMap, ct);
    }

    private static int RewriteCore(AppPaths paths, HeaderCache cache, Guid serverId, string group,
        Func<ArticleHeader, ArticleHeader?> map, HeaderCache? extra, Func<ArticleHeader, ArticleHeader?>? extraMap, CancellationToken ct)
    {
        var temp = new HeaderCache(new AppPaths(Path.Combine(paths.CacheDir, TempFolderName)));
        temp.Delete(serverId, group); // leftover of an interrupted run
        try
        {
            int kept = 0;
            var batch = new List<ArticleHeader>(BatchSize);
            Action<ArticleHeader> Copy(Func<ArticleHeader, ArticleHeader?> mapper) => header =>
            {
                if (mapper(header) is not { } mapped) return;
                batch.Add(mapped);
                kept++;
                if (batch.Count < BatchSize) return;
                ct.ThrowIfCancellationRequested();
                temp.Append(serverId, group, batch); // another file: allowed while the cache is locked
                batch.Clear();
            };
            cache.Load(serverId, group, Copy(map), ct);
            if (extra is not null && extraMap is not null) extra.Load(serverId, group, Copy(extraMap), ct);
            if (batch.Count > 0) temp.Append(serverId, group, batch);
            batch.Clear();
            ct.ThrowIfCancellationRequested();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var queue = new BlockingCollection<ArticleHeader>(QueueCapacity);
            var producer = Task.Run(() =>
            {
                try
                {
                    temp.Load(serverId, group, header => queue.Add(header, cts.Token), cts.Token);
                }
                finally
                {
                    queue.CompleteAdding();
                }
            }, CancellationToken.None);
            try
            {
                cache.Rewrite(serverId, group, Drain(queue, producer, kept, cts.Token));
            }
            finally
            {
                cts.Cancel();
                try
                {
                    producer.Wait(CancellationToken.None);
                }
                catch (AggregateException)
                {
                    // Already reported through Drain, or irrelevant after a failed rewrite.
                }
            }
            return kept;
        }
        finally
        {
            try
            {
                temp.Delete(serverId, group);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Removed by the next rewrite of this group.
            }
        }
    }

    /// <summary>Hands the copied headers to Rewrite; a producer failure or a short copy aborts the rewrite.</summary>
    private static IEnumerable<ArticleHeader> Drain(BlockingCollection<ArticleHeader> queue, Task producer, int expected,
        CancellationToken ct)
    {
        int count = 0;
        foreach (var header in queue.GetConsumingEnumerable(ct))
        {
            count++;
            yield return header;
        }
        producer.GetAwaiter().GetResult();
        if (count != expected) throw new IOException("The temporary copy of the header cache is incomplete.");
    }
}
