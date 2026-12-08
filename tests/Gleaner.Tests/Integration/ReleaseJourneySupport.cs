using System.Globalization;
using System.Text.RegularExpressions;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Content builders and checks of the journey tests: releases posted as sets by a chosen poster, the posts of one
/// poster, what a job folder must not keep (backups, temporary files, spool and staging folders), BODY and XOVER
/// requests read from a demo server's command log, and the stored queue copied and put back (an app that ended without
/// saving it again).
/// </summary>
internal static class ReleaseKit
{
    public const string Poster = RecoveryKit.Poster;
    public const string OtherPoster = UnsavedProgressKit.OtherPoster;
    public const string ThirdPoster = "Third Poster <third.poster@example.invalid>";

    /// <summary>
    /// The articles of a release posted as one set by <paramref name="poster"/>: '{title} [i/n] - "name" yEnc (p/t)', the
    /// files in the given order (data first, then PAR2), each in parts of <paramref name="partSize"/> bytes (PAR2 files in
    /// parts of 64 KiB), message-ids "{idPrefix}-{i}.p{p}@journey.test".
    /// </summary>
    public static List<DemoArticle> Release(string title, IReadOnlyList<(string Name, byte[] Data)> data, IReadOnlyList<(string Name, byte[] Data)> par2,
        int partSize, string poster, string idPrefix, DateTime posted)
    {
        int count = data.Count + par2.Count;
        var result = new List<DemoArticle>();
        int index = 0;
        foreach (var (name, bytes) in data.Concat(par2))
        {
            index++;
            int size = index > data.Count ? 64 * 1024 : partSize;
            result.AddRange(JourneyKit.FileArticles(name, bytes, size, poster, string.Create(CultureInfo.InvariantCulture, $"{idPrefix}-{index}"),
                RemovalKit.SetPrefix(title, index, count), posted.AddMinutes(index)));
        }
        return result;
    }

    /// <summary>The message-ids of the articles of <paramref name="postedName"/> (in part order).</summary>
    public static List<string> IdsOf(IEnumerable<DemoArticle> articles, string postedName) => RecoveryKit.IdsOf(articles, postedName);

    /// <summary>The articles of <paramref name="postedName"/> (in part order).</summary>
    public static List<DemoArticle> ArticlesOf(IEnumerable<DemoArticle> articles, string postedName) =>
        articles.Where(a => a.Subject.Contains("\"" + postedName + "\"", StringComparison.Ordinal)).ToList();

    /// <summary>The posts of the group whose poster's address contains <paramref name="address"/>, in file order.</summary>
    public static List<PostItem> PostsBy(GroupData group, string address) =>
        group.GetPostsSnapshot().Where(p => (p.From ?? "").Contains(address, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.FileIndex)
            .ThenBy(p => p.FileName, StringComparer.Ordinal).ToList();

    /// <summary>The posts of the group with one of the file names (exactly one post each).</summary>
    public static List<PostItem> Files(GroupData group, IEnumerable<string> names) => names.Select(n => E2e.File(group, n)).ToList();

    // ---- Folders -------------------------------------------------------------------------------------------------------

    private static readonly Regex Numbered = new(@" \(\d+\)(\.[^.\\]*)?$", RegexOptions.CultureInvariant);

    /// <summary>
    /// What a job folder must not keep once its job is done: sub-folders (the "_incomplete" spool and partial files, an
    /// extraction's staging folder), '*.damaged' backups, '*.gleaner-*' temporary files (repair, rename), '*.part' and
    /// '*.tmp' files. Relative paths, folders with a trailing backslash.
    /// </summary>
    public static List<string> Leftovers(string folder)
    {
        var result = new List<string>();
        if (!Directory.Exists(folder)) return result;
        foreach (string path in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories))
        {
            result.Add(Path.GetRelativePath(folder, path) + "\\");
        }
        foreach (string path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".damaged", StringComparison.OrdinalIgnoreCase) || name.Contains(".gleaner-", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(Path.GetRelativePath(folder, path));
            }
        }
        return result;
    }

    /// <summary>Names directly in <paramref name="folder"/> that look like a copy made because the name was taken ("x (1).ext").</summary>
    public static List<string> NumberedNames(string folder) =>
        JourneyKit.Entries(folder).Where(n => Numbered.IsMatch(n.TrimEnd('\\'))).ToList();

    /// <summary>The sub-folders of <paramref name="folder"/> (names, sorted).</summary>
    public static List<string> SubFolders(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetDirectories(folder).Select(p => Path.GetFileName(p)!).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();

    // ---- Server logs ---------------------------------------------------------------------------------------------------

    /// <summary>How often each article was asked for with BODY since the log index <paramref name="from"/>.</summary>
    public static Dictionary<string, int> BodyCounts(DemoNntpServer server, int from = 0)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string id in E2e.BodyRequests(server, from)) counts[id] = counts.GetValueOrDefault(id) + 1;
        return counts;
    }

    /// <summary>The articles asked for more than once since <paramref name="from"/> ("id x2").</summary>
    public static List<string> FetchedTwice(DemoNntpServer server, int from = 0) =>
        BodyCounts(server, from).Where(kv => kv.Value > 1).Select(kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key} x{kv.Value}")).ToList();

    /// <summary>The ranges of the XOVER/OVER commands since the log index <paramref name="from"/> ("a-b", "a-" or "a").</summary>
    public static List<(long From, long To)> Overviews(DemoNntpServer server, int from = 0)
    {
        var log = server.GetCommandLog();
        var result = new List<(long, long)>();
        for (int i = from; i < log.Count; i++)
        {
            string line = log[i];
            string? range = line.StartsWith("XOVER ", StringComparison.OrdinalIgnoreCase) ? line[6..].Trim()
                : line.StartsWith("OVER ", StringComparison.OrdinalIgnoreCase) ? line[5..].Trim() : null;
            if (range is null) continue;
            int dash = range.IndexOf('-', StringComparison.Ordinal);
            long low = long.Parse(dash < 0 ? range : range[..dash], CultureInfo.InvariantCulture);
            long high = dash < 0 ? low : dash == range.Length - 1 ? long.MaxValue : long.Parse(range[(dash + 1)..], CultureInfo.InvariantCulture);
            result.Add((low, high));
        }
        return result;
    }

    // ---- The stored queue ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Copies the stored queue (queue.json and the job files) to <paramref name="store"/>: put back with
    /// <see cref="RestoreStoredQueue"/> it is what the next start finds when the app ended right after this save.
    /// </summary>
    public static async Task CopyStoredQueueAsync(AppSession session, string store)
    {
        Assert.True(await session.Downloads.SaveNowAsync(), "The queue could not be saved.");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(store)) Directory.Delete(store, recursive: true);
                string jobs = Path.Combine(store, "queue");
                Directory.CreateDirectory(jobs);
                File.WriteAllBytes(Path.Combine(store, "queue.json"), RemovalKit.ReadShared(session.Paths.QueueFile));
                foreach (string file in Directory.GetFiles(RemovalKit.QueueFolder(session.Paths), "*.json"))
                {
                    File.WriteAllBytes(Path.Combine(jobs, Path.GetFileName(file)), RemovalKit.ReadShared(file));
                }
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(25); // a save replaced a file right then
            }
        }
    }

    /// <summary>Replaces the stored queue of <paramref name="paths"/> by the copy in <paramref name="store"/>.</summary>
    public static void RestoreStoredQueue(string store, AppPaths paths)
    {
        string folder = RemovalKit.QueueFolder(paths);
        if (Directory.Exists(folder))
        {
            foreach (string file in Directory.GetFiles(folder, "*.json")) File.Delete(file);
        }
        Directory.CreateDirectory(folder);
        foreach (string file in Directory.GetFiles(Path.Combine(store, "queue"), "*.json"))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
        }
        File.Copy(Path.Combine(store, "queue.json"), paths.QueueFile, overwrite: true);
    }

    /// <summary>The message-ids of the segments the stored queue has as done, of every file of the job.</summary>
    public static HashSet<string> DoneInStore(AppPaths paths, Guid jobId)
    {
        var job = new QueueStore(paths).Load().Single(j => j.Id == jobId);
        return job.Files.SelectMany(f => f.Segments).Where(s => s.State == SegmentState.Done).Select(s => s.MessageId).ToHashSet(StringComparer.Ordinal);
    }

    // ---- Waits ---------------------------------------------------------------------------------------------------------

    /// <summary>The job's snapshot now (null when it is not in the queue).</summary>
    public static DownloadJobSnapshot? JobOrNull(AppSession session, Guid jobId) => session.Downloads.GetSnapshot().FirstOrDefault(j => j.Id == jobId);

    /// <summary>
    /// Removes the job with its files and waits (bounded) until the clean-up is done: the job's outputs are gone or the
    /// log says why one was kept. <paramref name="kept"/>: how many "was not deleted" warnings to wait for.
    /// </summary>
    public static async Task<IReadOnlyList<LogEntry>> RemoveWithFilesAsync(AppSession session, Guid jobId, int kept, string what)
    {
        var job = session.Downloads.GetSnapshot().Single(j => j.Id == jobId);
        var outputs = job.Files.Select(f => f.OutputPath).OfType<string>().Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        using var recorder = new LogRecorder(session.Log);
        session.Downloads.RemoveJob(jobId, deleteFiles: true);
        bool Done()
        {
            var warned = recorder.Entries.Where(e => e.Message.Contains("was not deleted with", StringComparison.Ordinal)).ToList();
            if (warned.Count < kept) return false;
            return outputs.All(p => !File.Exists(p) || warned.Any(e => e.Message.Contains(p, StringComparison.OrdinalIgnoreCase)));
        }
        await UnsavedProgressKit.WaitUntilAsync(Done, $"the clean-up after removing {what}", E2eWorld.EventTimeout,
            () => JourneyKit.Describe(recorder.Entries) + Environment.NewLine + "outputs left: " + string.Join(", ", outputs.Where(File.Exists)));
        return recorder.Entries;
    }
}
