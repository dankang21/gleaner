using System.Globalization;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Content builders and checks of the journey tests: the stored queue of a job of several files as it is when the app
/// ended in the middle of a pass (any file of it finished before the queue saved some or all of its parts), NZB files
/// of several files and posters, a zip of an exact size, file times set back, a server entry pointed at another
/// provider the way the Servers dialog does it, and bounded waits for states that raise no event.
/// </summary>
internal static class UnsavedProgressKit
{
    public const string Poster = RecoveryKit.Poster;

    /// <summary>A second poster (a repost, another upload of the same name).</summary>
    public const string OtherPoster = "Other Poster <other.poster@example.invalid>";

    // ---- The stored queue ------------------------------------------------------------------------------------------------

    /// <summary>Loads the stored queue, edits the job and stores it again (what the next start begins with).</summary>
    public static void EditStoredJob(AppPaths paths, Guid jobId, Action<DownloadJob> edit)
    {
        var store = new QueueStore(paths);
        var stored = store.Load();
        edit(stored.Single(j => j.Id == jobId));
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    /// <summary>The job as stored while it was downloading (not finished, not post-processed).</summary>
    public static void Downloading(DownloadJob job)
    {
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
    }

    /// <summary>The stored file named <paramref name="fileName"/> of the job.</summary>
    public static DownloadFile FileOf(DownloadJob job, string fileName) => job.Files.Single(f => f.FileName == fileName);

    /// <summary>
    /// The file as stored by the last queue save before the app ended: no output, the segments at
    /// <paramref name="pendingIndexes"/> (in part order) pending. With every segment pending the save came before any of its
    /// parts was in: nothing was learned from them (declared size and CRC unknown). With the last part pending its trailer's
    /// whole-file CRC is unknown.
    /// </summary>
    public static void Unrecorded(DownloadFile file, IReadOnlyCollection<int> pendingIndexes)
    {
        var ordered = file.Segments.OrderBy(s => s.Number).ToList();
        Assert.All(ordered, s => Assert.Equal(SegmentState.Done, s.State));
        bool nothing = pendingIndexes.Count >= ordered.Count;
        file.Status = nothing ? FileStatus.Queued : FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        if (nothing) file.FileSize = 0;
        if (nothing || pendingIndexes.Contains(ordered.Count - 1)) file.FileCrc = null;
        foreach (int index in pendingIndexes)
        {
            var segment = ordered[index];
            segment.State = SegmentState.Pending;
            segment.Attempts = 0;
            segment.MissingOn = null;
            segment.DecodedOffset = -1;
            segment.DecodedSize = 0;
            segment.DecodedCrc = 0;
        }
    }

    // ---- Files -----------------------------------------------------------------------------------------------------------

    /// <summary>Sets the creation and last-write time of the file <paramref name="by"/> back (a file saved that long ago).</summary>
    public static void SetBack(string path, TimeSpan by)
    {
        var (created, written) = InPlaceKit.StampsOf(path);
        File.SetCreationTimeUtc(path, created - by);
        File.SetLastWriteTimeUtc(path, written - by);
    }

    /// <summary>Bytes and time stamps of each file (to tell that none was changed, replaced or deleted).</summary>
    public static Dictionary<string, (byte[] Data, (DateTime Created, DateTime Written) Stamps)> Keep(IEnumerable<string> paths) =>
        paths.ToDictionary(p => p, p => (File.ReadAllBytes(p), InPlaceKit.StampsOf(p)), StringComparer.OrdinalIgnoreCase);

    /// <summary>What happened to the kept files since (empty when every one is there unchanged, with its stamps).</summary>
    public static List<string> ChangesOf(Dictionary<string, (byte[] Data, (DateTime Created, DateTime Written) Stamps)> kept)
    {
        var changes = new List<string>();
        foreach (var (path, (data, stamps)) in kept)
        {
            if (!File.Exists(path)) changes.Add($"{Path.GetFileName(path)} is gone");
            else if (!JourneyKit.SameBytes(path, data)) changes.Add($"{Path.GetFileName(path)} changed");
            else if (InPlaceKit.StampsOf(path) != stamps) changes.Add($"{Path.GetFileName(path)} was replaced (stamps {stamps} -> {InPlaceKit.StampsOf(path)})");
        }
        return changes;
    }

    /// <summary>
    /// A zip (stored, one entry) of exactly <paramref name="size"/> bytes; returns it and its entry's data.
    /// </summary>
    public static (byte[] Zip, byte[] Entry) ZipOfSize(string entryName, int size, int seed)
    {
        int length = size - 200;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            byte[] entry = RecoveryKit.RandomBytes(length, seed);
            byte[] zip = RemovalKit.Zip((entryName, entry));
            if (zip.Length == size) return (zip, entry);
            length += size - zip.Length;
        }
        throw new InvalidOperationException($"No zip of {size} bytes could be made.");
    }

    // ---- Articles and NZB files ------------------------------------------------------------------------------------------

    /// <summary>
    /// The yEnc articles of a file with the CRC of the whole file taken off the last part's =yend line (many posters give
    /// only the CRC of each part): nothing vouches for the whole file but its parts.
    /// </summary>
    public static List<DemoArticle> WithoutFileCrc(List<DemoArticle> articles)
    {
        var last = articles[^1];
        byte[] body = last.Body;
        int trailer = body.AsSpan().LastIndexOf("=yend "u8);
        int crc = trailer < 0 ? -1 : body.AsSpan(trailer).IndexOf(" crc32="u8);
        if (crc < 0) throw new InvalidOperationException("The last part gives no CRC of the whole file.");
        crc += trailer;
        int lineEnd = crc + body.AsSpan(crc).IndexOf("\r\n"u8);
        var stripped = new byte[body.Length - (lineEnd - crc)];
        body.AsSpan(0, crc).CopyTo(stripped);
        body.AsSpan(lineEnd).CopyTo(stripped.AsSpan(crc));
        last.Body = stripped;
        return articles;
    }

    /// <summary>The articles of PAR2 files posted by <paramref name="from"/> as files <paramref name="firstIndex"/>.. of a set of <paramref name="count"/>.</summary>
    public static List<DemoArticle> Par2ArticlesBy(IReadOnlyList<(string Name, byte[] Data)> par2, string title, int firstIndex, int count, string idPrefix,
        DateTime date, string from)
    {
        var result = new List<DemoArticle>();
        for (int i = 0; i < par2.Count; i++)
        {
            result.AddRange(JourneyKit.FileArticles(par2[i].Name, par2[i].Data, 64 * 1024, from, string.Create(CultureInfo.InvariantCulture, $"{idPrefix}-{i}"),
                RemovalKit.SetPrefix(title, firstIndex + i, count), date.AddMinutes(i + 1)));
        }
        return result;
    }

    /// <summary>An NZB of several files (each its articles in part order and its poster), titled <paramref name="title"/>.</summary>
    public static byte[] Nzb(string title, string group, IEnumerable<(IReadOnlyList<DemoArticle> Articles, string Poster)> files)
    {
        var document = new NzbDocument();
        document.Meta["title"] = title;
        foreach (var (articles, poster) in files)
        {
            var file = new NzbFile { Poster = poster, Subject = articles[0].Subject, Date = 1_780_000_000 };
            file.Groups.Add(group);
            for (int i = 0; i < articles.Count; i++) file.Segments.Add(new NzbSegment(i + 1, articles[i].Body.Length, articles[i].MessageId));
            document.Files.Add(file);
        }
        using var stream = new MemoryStream();
        NzbSerializer.Write(document, stream);
        return stream.ToArray();
    }

    // ---- Server entries --------------------------------------------------------------------------------------------------

    /// <summary>
    /// What the Servers dialog does when the user points the entry at another provider: the edited host and port are
    /// copied into the live entry (open groups and pools keep references to it), the list is set again and applied.
    /// "127.1" and "127.0.0.1" are other host names of the same loopback address (the demo servers listen there).
    /// </summary>
    public static void PointAt(AppSession session, ServerConfig server, int port)
    {
        var live = session.Settings.FindServer(server.Id) ?? throw new InvalidOperationException("The server entry is gone.");
        live.Host = string.Equals(live.Host, "127.1", StringComparison.Ordinal) ? "127.0.0.1" : "127.1";
        live.Port = port;
        session.Settings.Servers = session.Settings.Servers.ToList();
        session.ApplySettings();
    }

    // ---- Waits -----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Waits (bounded) for a state that raises no event, such as files deleted by a background clean-up; looks every 50 ms.
    /// <paramref name="describe"/> tells the state when the time is up.
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan timeout, Func<string>? describe = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > timeout) throw new TimeoutException($"Timed out waiting for {what}. {describe?.Invoke()}");
            await Task.Delay(50);
        }
    }

    /// <summary>Clears the finished jobs until the job is gone from the queue (it may still be saving its result).</summary>
    public static Task ClearFinishedAsync(AppSession session, Guid jobId) =>
        WaitUntilAsync(() =>
        {
            session.Downloads.ClearFinished();
            return session.Downloads.GetSnapshot().All(j => j.Id != jobId);
        }, "the finished job to be cleared from the queue", E2eWorld.EventTimeout, () => RecoveryKit.State(session, jobId));
}
