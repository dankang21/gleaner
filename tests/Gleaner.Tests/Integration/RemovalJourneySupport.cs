using System.Globalization;
using System.IO.Compression;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Content builders and checks of the download journeys: UU posts in parts, small zips, the stored queue as it was
/// right before a post-processing run (to play a crash), the user's own files next to a job's, and the removal check.
/// </summary>
internal static class RemovalKit
{
    public const string Poster = RecoveryKit.Poster;

    /// <summary>'{title} [i/n] - ' of a post set.</summary>
    public static string SetPrefix(string title, int index, int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{title} [{index}/{count}] - ");

    /// <summary>
    /// A UU-encoded file posted in <paramref name="parts"/> articles split at line boundaries (the first has "begin", the
    /// last "end"): subjects '{subjectPrefix}"name" (p/t)', message-ids "{idPrefix}.uu{p}@journey.test".
    /// </summary>
    public static List<DemoArticle> UUArticles(string fileName, byte[] data, int parts, string idPrefix, string subjectPrefix, DateTime date)
    {
        var posted = Gleaner.Tests.Download.Posts.UUFile(idPrefix, fileName, fileName, data, parts);
        var result = new List<DemoArticle>(posted.Parts.Count);
        for (int p = 1; p <= posted.Parts.Count; p++)
        {
            result.Add(new DemoArticle
            {
                MessageId = string.Create(CultureInfo.InvariantCulture, $"{idPrefix}.uu{p}@journey.test"),
                Subject = string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}\"{fileName}\" ({p}/{posted.Parts.Count})"),
                From = Poster,
                DateUtc = date.AddSeconds(p),
                Body = posted.Parts[p - 1].Body,
            });
        }
        return result;
    }

    /// <summary>yEnc articles of one file by <see cref="Poster"/> (see <see cref="JourneyKit.FileArticles(string, byte[], int, string, string, string, DateTime, Encoding?)"/>).</summary>
    public static List<DemoArticle> YEncArticles(string fileName, byte[] data, int partSize, string idPrefix, string subjectPrefix, DateTime date) =>
        JourneyKit.FileArticles(fileName, data, partSize, Poster, idPrefix, subjectPrefix, date);

    /// <summary>The articles of PAR2 files posted as files <paramref name="firstIndex"/>.. of a set of <paramref name="count"/>.</summary>
    public static List<DemoArticle> Par2Articles(IReadOnlyList<(string Name, byte[] Data)> par2, string title, int firstIndex, int count, string idPrefix,
        DateTime date)
    {
        var result = new List<DemoArticle>();
        for (int i = 0; i < par2.Count; i++)
        {
            result.AddRange(YEncArticles(par2[i].Name, par2[i].Data, 64 * 1024, string.Create(CultureInfo.InvariantCulture, $"{idPrefix}-{i}"),
                SetPrefix(title, firstIndex + i, count), date.AddMinutes(i + 1)));
        }
        return result;
    }

    /// <summary>A zip of the given entries, stored (not compressed) so that its size follows the data.</summary>
    public static byte[] Zip(params (string Name, byte[] Data)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 2, 3, 4, 6, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(data);
            }
        }
        return memory.ToArray();
    }

    /// <summary>The job as the session's queue has it now.</summary>
    public static DownloadJobSnapshot Job(AppSession session, Guid jobId) => session.Downloads.GetSnapshot().Single(j => j.Id == jobId);

    /// <summary>The folder of the per-job files of the stored queue (format 2).</summary>
    public static string QueueFolder(AppPaths paths) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(paths.QueueFile))!, "queue");

    /// <summary>Reads a file another process may be replacing right now (shared for read, write and delete).</summary>
    public static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Message-ids of the articles of <paramref name="articles"/> whose subject names <paramref name="fileName"/>.</summary>
    public static List<string> IdsOf(IEnumerable<DemoArticle> articles, string fileName) => RecoveryKit.IdsOf(articles, fileName);

    public static bool Logged(IEnumerable<LogEntry> entries, string source, string text) =>
        entries.Any(e => e.Source == source && e.Message.Contains(text, StringComparison.Ordinal));
}

/// <summary>
/// Copies the stored queue (queue.json and the job files) every time a log entry matching a condition is written, on the
/// writing thread: matched with the line a post-processing run starts with, it holds the queue as stored right before
/// that run (the download manager saves it first). <see cref="RestoreInto"/> puts the last copy back: what the next start
/// finds after a crash during that run.
/// </summary>
internal sealed class QueueSnapshotter : IDisposable
{
    private readonly AppLog _log;
    private readonly AppPaths _paths;
    private readonly Func<LogEntry, bool> _match;
    private readonly string _store;
    private readonly object _lock = new();
    private int _taken;
    private Exception? _failure;

    public QueueSnapshotter(AppLog log, AppPaths paths, string store, Func<LogEntry, bool> match)
    {
        _log = log;
        _paths = paths;
        _store = store;
        _match = match;
        log.EntryAdded += OnEntry;
    }

    /// <summary>A post-processing run starts: "Post-processing {folder} ({n} file(s))".</summary>
    public static bool IsRunStart(LogEntry e) =>
        e.Source == "PostProcess" && e.Message.StartsWith("Post-processing ", StringComparison.Ordinal) && e.Message.EndsWith(" file(s))", StringComparison.Ordinal);

    private void OnEntry(LogEntry entry)
    {
        if (!_match(entry)) return;
        lock (_lock)
        {
            try
            {
                if (Directory.Exists(_store)) Directory.Delete(_store, recursive: true);
                string jobs = Path.Combine(_store, "queue");
                Directory.CreateDirectory(jobs);
                if (File.Exists(_paths.QueueFile)) File.WriteAllBytes(Path.Combine(_store, "queue.json"), RemovalKit.ReadShared(_paths.QueueFile));
                string folder = RemovalKit.QueueFolder(_paths);
                if (Directory.Exists(folder))
                {
                    foreach (string file in Directory.GetFiles(folder, "*.json"))
                    {
                        File.WriteAllBytes(Path.Combine(jobs, Path.GetFileName(file)), RemovalKit.ReadShared(file));
                    }
                }
                _taken++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _failure = ex;
            }
        }
    }

    /// <summary>Replaces the stored queue of <paramref name="paths"/> by the last copy.</summary>
    public void RestoreInto(AppPaths paths)
    {
        lock (_lock)
        {
            if (_failure is not null) throw new InvalidOperationException("A copy of the stored queue failed: " + _failure.Message, _failure);
            Assert.True(_taken > 0, "No post-processing run started, so the stored queue was never copied.");
            string folder = RemovalKit.QueueFolder(paths);
            if (Directory.Exists(folder))
            {
                foreach (string file in Directory.GetFiles(folder, "*.json")) File.Delete(file);
            }
            Directory.CreateDirectory(folder);
            foreach (string file in Directory.GetFiles(Path.Combine(_store, "queue"), "*.json"))
            {
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
            }
            File.Copy(Path.Combine(_store, "queue.json"), paths.QueueFile, overwrite: true);
        }
    }

    public void Dispose() => _log.EntryAdded -= OnEntry;
}

/// <summary>
/// The user's own files next to a job's: a copy of every file the job saved under the same name in a folder of the
/// user's inside the job folder and in a folder elsewhere, a copy of the first one under another name in the job folder,
/// and a note of the user's. None of them is the job's.
/// </summary>
internal sealed class UserFiles
{
    public const string OwnFolderName = "Mine";
    public const string NoteName = "notes of mine.txt";

    private readonly List<(string Path, byte[] Data)> _files = new();

    private UserFiles(List<string> namesInJobFolder) => NamesInJobFolder = namesInJobFolder;

    /// <summary>What the user put directly into the job folder (folders with a trailing backslash, like <see cref="JourneyKit.Entries"/>).</summary>
    public IReadOnlyList<string> NamesInJobFolder { get; }

    public static UserFiles Place(string jobFolder, string elsewhere, IReadOnlyList<string> saved)
    {
        Assert.True(saved.Count > 0, "The job saved no file.");
        string copyName = "copy of " + Path.GetFileName(saved[0]);
        var user = new UserFiles([OwnFolderName + "\\", copyName, NoteName]);
        string own = Path.Combine(jobFolder, OwnFolderName);
        Directory.CreateDirectory(own);
        Directory.CreateDirectory(elsewhere);
        foreach (string path in saved)
        {
            byte[] data = File.ReadAllBytes(path);
            user.Write(Path.Combine(own, Path.GetFileName(path)), data);
            user.Write(Path.Combine(elsewhere, Path.GetFileName(path)), data);
        }
        user.Write(Path.Combine(jobFolder, copyName), File.ReadAllBytes(saved[0]));
        user.Write(Path.Combine(jobFolder, NoteName), Encoding.UTF8.GetBytes("Things to remember: the job is not mine to delete.\r\n"));
        return user;
    }

    private void Write(string path, byte[] data)
    {
        File.WriteAllBytes(path, data);
        _files.Add((path, data));
    }

    /// <summary>Every file of the user's is still there with its content.</summary>
    public void AssertUntouched(string when)
    {
        foreach (var (path, data) in _files)
        {
            Assert.True(JourneyKit.SameBytes(path, data), $"The user's file \"{path}\" is gone or changed {when}.");
        }
    }
}

/// <summary>"Remove" with "Also delete the downloaded files", checked against the user's own files.</summary>
internal static class RemovalCheck
{
    /// <summary>
    /// Puts the user's own files next to the job's (<see cref="UserFiles"/>), removes the job with its files and closes
    /// the session (which waits for the clean-up). Then the job folder holds exactly <paramref name="extracted"/> and the
    /// user's files, every file of the user's is unchanged, and no output of the job is left.
    /// </summary>
    public static async Task RemoveWithFilesAsync(E2eWorld world, AppSession session, Guid jobId, IReadOnlyCollection<string> extracted, string what)
    {
        var job = RemovalKit.Job(session, jobId);
        string folder = job.Folder;
        var saved = job.Files.Select(f => f.OutputPath).OfType<string>().Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var user = UserFiles.Place(folder, Path.Combine(world.Root, "elsewhere-" + Guid.NewGuid().ToString("N")[..8]), saved);
        IReadOnlyList<LogEntry> entries;
        using (var recorder = new LogRecorder(session.Log))
        {
            session.Downloads.RemoveJob(jobId, deleteFiles: true);
            await world.CloseSessionAsync(session); // waits for the removal's clean-up
            entries = recorder.Entries;
        }

        var expected = extracted.Concat(user.NamesInJobFolder).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var actual = JourneyKit.Entries(folder);
        var kept = entries.Where(e => e.Message.Contains("was not deleted with", StringComparison.Ordinal)).ToList();
        Assert.True(expected.SequenceEqual(actual, StringComparer.OrdinalIgnoreCase),
            $"{what}: after Remove with its files the job folder holds {JourneyKit.Listing(folder)}; expected [{string.Join(", ", expected)}]."
            + $"{Environment.NewLine}The job had saved: {string.Join(", ", saved.Select(Path.GetFileName))}"
            + (kept.Count == 0 ? "" : Environment.NewLine + "Kept:" + Environment.NewLine + JourneyKit.Describe(kept)));
        user.AssertUntouched($"after removing the job ({what})");
        foreach (string path in saved) Assert.False(File.Exists(path), $"{what}: \"{path}\" was not deleted.");
    }
}
