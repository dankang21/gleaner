using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Content builders and checks of the download journeys: post sets with PAR2 files made for the test (also with
/// obfuscated names), the stored queue as it is when the app ends at an awkward moment, and folder checks.
/// </summary>
internal static class RecoveryKit
{
    public const string Poster = "Journey Poster <journey@example.invalid>";

    /// <summary>Deterministic pseudo-random bytes.</summary>
    public static byte[] RandomBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>
    /// The PAR2 index and volumes (Par2Creator's order: index first) of <paramref name="files"/>, made in a private temp
    /// folder that is deleted again.
    /// </summary>
    public static List<(string Name, byte[] Data)> Par2For(IReadOnlyList<(string Name, byte[] Data)> files, string baseName, int sliceSize,
        int recoveryBlocks, int volumes)
    {
        string folder = Path.Combine(Path.GetTempPath(), "gleaner-par2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var paths = new List<string>();
            foreach (var (name, data) in files)
            {
                string path = Path.Combine(folder, name);
                File.WriteAllBytes(path, data);
                paths.Add(path);
            }
            var written = Par2Creator.Create(paths, Path.Combine(folder, baseName), sliceSize, recoveryBlocks, volumes);
            return written.Select(p => (Path.GetFileName(p), File.ReadAllBytes(p))).ToList();
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A scanner may hold a file for a moment; it is only a temp folder.
            }
        }
    }

    /// <summary>
    /// The articles of a post set "<paramref name="title"/> [i/n] - "name" yEnc (p/t)": every file under the name it is
    /// posted as (subject and yEnc name), message-ids "{idPrefix}-{i}.p{p}@journey.test".
    /// </summary>
    public static List<DemoArticle> SetArticles(string title, IReadOnlyList<(string PostedName, byte[] Data, int PartSize)> files, string idPrefix,
        DateTime posted)
    {
        var result = new List<DemoArticle>();
        for (int i = 0; i < files.Count; i++)
        {
            var (name, data, partSize) = files[i];
            result.AddRange(JourneyKit.FileArticles(name, data, partSize, Poster, string.Create(CultureInfo.InvariantCulture, $"{idPrefix}-{i + 1}"),
                string.Create(CultureInfo.InvariantCulture, $"{title} [{i + 1}/{files.Count}] - "), posted.AddMinutes(i)));
        }
        return result;
    }

    /// <summary>The message-ids of the articles posted for <paramref name="postedName"/>, in part order.</summary>
    public static List<string> IdsOf(IEnumerable<DemoArticle> articles, string postedName) =>
        articles.Where(a => a.Subject.Contains("\"" + postedName + "\"", StringComparison.Ordinal)).Select(a => a.MessageId).ToList();

    /// <summary>The demo pack with the zip posted under <paramref name="obfuscatedName"/>; the PAR2 files as posted.</summary>
    public static (DemoGroup Group, List<string> ZipIds) ObfuscatedPack(DateTime now, string groupName, string obfuscatedName)
    {
        var assets = DemoAssets.Shared;
        DateTime posted = now.AddHours(-5);
        var zip = JourneyKit.FileArticles(obfuscatedName, DemoOriginals.Data(DemoOriginals.ZipName), DemoAssets.ArticleSize,
            DemoBinariesGroup.DemoPoster, "obf.zip", "Gleaner Demo Pack [1/6] - ", posted);
        var articles = new List<DemoArticle>(zip);
        for (int i = 0; i < assets.Par2Files.Count; i++)
        {
            posted = posted.AddMinutes(1);
            articles.AddRange(JourneyKit.FileArticles(assets.Par2Files[i], DemoBinariesGroup.DemoPoster, "obf.par2-" + i,
                $"Gleaner Demo Pack [{i + 2}/6] - ", posted));
        }
        return (JourneyKit.Group(groupName, articles), zip.Select(a => a.MessageId).ToList());
    }

    /// <summary>
    /// A set of an .nfo, a zip (the demo zip) and PAR2 files over both (an index and three volumes, eight recovery
    /// blocks), posted as "{title} [i/6]".
    /// </summary>
    public static (DemoGroup Group, List<DemoArticle> Articles, byte[] Nfo) NfoZipSet(string groupName, string title, string baseName, DateTime posted)
    {
        var text = new StringBuilder();
        for (int i = 1; i <= 60; i++) text.Append(CultureInfo.InvariantCulture, $"{title} - release notes line {i:D2}: nothing to see here.\r\n");
        byte[] nfo = Encoding.ASCII.GetBytes(text.ToString());
        byte[] zip = DemoOriginals.Data(DemoOriginals.ZipName);
        var par2 = Par2For([(baseName + ".nfo", nfo), (baseName + ".zip", zip)], baseName, 64 * 1024, 8, 3);
        var files = new List<(string, byte[], int)> { (baseName + ".nfo", nfo, DemoAssets.ArticleSize), (baseName + ".zip", zip, DemoAssets.ArticleSize) };
        files.AddRange(par2.Select(p => (p.Name, p.Data, DemoAssets.ArticleSize)));
        var articles = SetArticles(title, files, baseName, posted);
        return (JourneyKit.Group(groupName, articles), articles, nfo);
    }

    /// <summary>A session on a fresh data folder with one demo server subscribed to <paramref name="groupName"/> only; the group fetched.</summary>
    public static async Task<(AppSession Session, ServerConfig Server, GroupData Group)> OpenGroupAsync(E2eWorld world, DemoNntpServer demo,
        string groupName, Action<AppSettings>? configure = null, string dataName = "data")
    {
        var session = world.OpenSession(world.Paths(dataName));
        var server = E2eWorld.AddDemoServer(session, demo.Port, "Demo server", subscribe: false);
        session.Subscribe(server, groupName);
        configure?.Invoke(session.Settings);
        session.ApplySettings();
        session.Start();
        var group = await E2eWorld.OpenAndFetchAsync(session, server, groupName);
        return (session, server, group);
    }

    /// <summary>
    /// The stored queue as it is when the app ended right after the file of <paramref name="jobId"/> was moved into its
    /// folder, before the queue was saved again: the job and its file are still downloading and the file has no output.
    /// With <paramref name="pendingTail"/> the last save also came before that many of its last parts were in.
    /// </summary>
    public static void MarkUnfinishedInStore(AppPaths paths, Guid jobId, int pendingTail = 0)
    {
        var store = new QueueStore(paths);
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
        var file = job.Files.Single(f => !f.Paused);
        Assert.All(file.Segments, s => Assert.Equal(SegmentState.Done, s.State));
        file.Status = FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        foreach (var segment in file.Segments.OrderBy(s => s.Number).TakeLast(pendingTail))
        {
            segment.State = SegmentState.Pending;
            segment.Attempts = 0;
            segment.MissingOn = null;
            segment.DecodedOffset = -1;
            segment.DecodedSize = 0;
            segment.DecodedCrc = 0;
        }
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    /// <summary>The job as the stored queue has it (what the next start begins with).</summary>
    public static DownloadJob StoredJob(AppPaths paths, Guid jobId) => new QueueStore(paths).Load().Single(j => j.Id == jobId);

    /// <summary>The message-ids of the stored segments of the job's (only unpaused) file that the stored queue has as pending.</summary>
    public static HashSet<string> PendingInStore(AppPaths paths, Guid jobId)
    {
        var job = new QueueStore(paths).Load().Single(j => j.Id == jobId);
        return job.Files.Single(f => !f.Paused).Segments.Where(s => s.State != SegmentState.Done).Select(s => s.MessageId)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static readonly Regex NumberedCopy = new(@" \(\d+\)(\.[^.\\]*)?$", RegexOptions.CultureInvariant);

    /// <summary>Names in the folder (and below) that look like a second copy made because the name was taken: "x (1).ext".</summary>
    public static List<string> NumberedCopies(string folder)
    {
        if (!Directory.Exists(folder)) return new List<string>();
        return Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(folder, p))
            .Where(p => NumberedCopy.IsMatch(p))
            .ToList();
    }

    /// <summary>Every file the job has as Completed has its output on disk.</summary>
    public static void AssertCompletedOutputsExist(DownloadJobSnapshot job, string listing)
    {
        foreach (var file in job.Files.Where(f => f.Status == FileStatus.Completed))
        {
            Assert.True(!string.IsNullOrEmpty(file.OutputPath) && File.Exists(file.OutputPath),
                $"\"{file.FileName}\" is Completed, but its output \"{file.OutputPath}\" does not exist. Folder: {listing}");
        }
    }

    /// <summary>The names of the entries of the demo zip, sorted like <see cref="JourneyKit.Entries"/>.</summary>
    public static List<string> ZipEntryNames() => JourneyKit.ZipEntries().Select(e => e.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();

    public static bool SamePath(string? a, string? b) =>
        a is not null && b is not null
        && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);

    public static string State(AppSession session, Guid jobId) =>
        JobWatcher.Describe(session.Downloads.GetSnapshot().FirstOrDefault(j => j.Id == jobId));
}

/// <summary>
/// Holds the thread that writes the first log entry matching a condition until <see cref="Release"/> (at most a minute):
/// the app can then be closed at exactly that point of a background run (the log is written on the working thread).
/// </summary>
internal sealed class LogBreakpoint : IDisposable
{
    private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(60);

    private readonly AppLog _log;
    private readonly Func<LogEntry, bool> _match;
    private readonly TaskCompletionSource<LogEntry> _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _release = new(false);
    private int _hit;

    public LogBreakpoint(AppLog log, Func<LogEntry, bool> match)
    {
        _log = log;
        _match = match;
        log.EntryAdded += OnEntry;
    }

    private void OnEntry(LogEntry entry)
    {
        if (Volatile.Read(ref _hit) != 0 || !_match(entry) || Interlocked.Exchange(ref _hit, 1) != 0) return;
        _reached.TrySetResult(entry);
        _release.Wait(HoldLimit);
    }

    /// <summary>Waits (bounded) until the entry is written; the writing thread is held from then on.</summary>
    public async Task WaitReachedAsync(AppSession session, Guid jobId, string what)
    {
        try
        {
            await _reached.Task.WaitAsync(E2eWorld.JobTimeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{what} was never logged. Job: {RecoveryKit.State(session, jobId)}{Environment.NewLine}{E2e.LogTail(session, 60)}");
        }
    }

    /// <summary>
    /// Closes the session the way the main window does on exit while the entry's thread is held: closing asks every
    /// download and post-processing run to stop before it waits for anything, then the thread goes on.
    /// </summary>
    public async Task CloseWhileHeldAsync(E2eWorld world, AppSession session)
    {
        var closing = world.CloseSessionAsync(session);
        Release();
        await closing.WaitAsync(E2eWorld.JobTimeout);
    }

    public void Release() => _release.Set();

    public void Dispose()
    {
        _log.EntryAdded -= OnEntry;
        _release.Set();
    }
}

/// <summary>Every log entry written while it is attached (also Debug ones when the log's level lets them through).</summary>
internal sealed class LogRecorder : IDisposable
{
    private readonly AppLog _log;
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly SemaphoreSlim _signal = new(0);

    public LogRecorder(AppLog log)
    {
        _log = log;
        log.EntryAdded += OnEntry;
    }

    public IReadOnlyList<LogEntry> Entries => _entries.ToArray();

    private void OnEntry(LogEntry entry)
    {
        _entries.Enqueue(entry);
        _signal.Release();
    }

    /// <summary>Waits (bounded, event-driven) for an entry matching <paramref name="match"/>.</summary>
    public async Task<LogEntry> WaitForAsync(Func<LogEntry, bool> match, string what, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? E2eWorld.JobTimeout);
        while (true)
        {
            var found = _entries.FirstOrDefault(match);
            if (found is not null) return found;
            try
            {
                await _signal.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("Timed out waiting for the log entry: " + what + Environment.NewLine + JourneyKit.Describe(_entries.TakeLast(40)));
            }
        }
    }

    public void Dispose() => _log.EntryAdded -= OnEntry;
}
