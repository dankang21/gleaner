using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Content builders and checks of the journey tests: the stored queue as it is when the app ended right after a file
/// was moved into place (any of its parts not yet saved, the whole-file CRC not yet known), file stamps and folder
/// snapshots, posts by message-id and their marks, groups with articles posted since, NZB files dropped into a folder.
/// </summary>
internal static class InPlaceKit
{
    public const string Poster = RecoveryKit.Poster;

    /// <summary>
    /// The stored queue as it is when the app ended right after the file of <paramref name="jobId"/> was moved into its
    /// folder and the last queue save came before the parts at <paramref name="pendingIndexes"/> (in part order) were in:
    /// the job and its file are still downloading, the file has no output, those segments are pending. With
    /// <paramref name="forgetFileCrc"/> the save also came before the whole-file CRC was known (a yEnc poster declares it
    /// in the trailer of the last part only).
    /// </summary>
    public static void MarkFinishedBeforeTheSave(AppPaths paths, Guid jobId, IReadOnlyCollection<int> pendingIndexes, bool forgetFileCrc)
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
        if (forgetFileCrc) file.FileCrc = null;
        var ordered = file.Segments.OrderBy(s => s.Number).ToList();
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
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    /// <summary>Creation and last-write time of a file.</summary>
    public static (DateTime Created, DateTime Written) StampsOf(string path) => (File.GetCreationTimeUtc(path), File.GetLastWriteTimeUtc(path));

    /// <summary>Every file below <paramref name="folder"/> (relative path → content).</summary>
    public static Dictionary<string, byte[]> Snapshot(string folder)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(folder)) return result;
        foreach (string path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            result[Path.GetRelativePath(folder, path)] = File.ReadAllBytes(path);
        }
        return result;
    }

    /// <summary>What changed between two snapshots (empty when nothing did).</summary>
    public static List<string> Changes(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after)
    {
        var changes = new List<string>();
        foreach (var (name, data) in before)
        {
            if (!after.TryGetValue(name, out var now)) changes.Add($"{name} is gone");
            else if (!now.AsSpan().SequenceEqual(data)) changes.Add($"{name} changed ({data.Length} -> {now.Length} bytes)");
        }
        foreach (string name in after.Keys.Where(n => !before.ContainsKey(n))) changes.Add($"{name} is new");
        return changes;
    }

    /// <summary>The paths of the files below <paramref name="folder"/> that hold exactly <paramref name="data"/>.</summary>
    public static List<string> FilesHolding(string folder, byte[] data) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(p => new FileInfo(p).Length == data.Length && File.ReadAllBytes(p).AsSpan().SequenceEqual(data)).ToList()
            : new List<string>();

    /// <summary>The " (1)" name a file gets when its name is taken.</summary>
    public static string FirstCopyName(string name) => Path.GetFileNameWithoutExtension(name) + " (1)" + Path.GetExtension(name);

    // ---- Posts and marks ------------------------------------------------------------------------------------------------

    /// <summary>The post that has the article <paramref name="messageId"/> (exactly one).</summary>
    public static PostItem PostWith(GroupData group, string messageId)
    {
        var matches = group.GetPostsSnapshot().Where(p => E2e.MessageIds(group, p).Contains(messageId)).ToList();
        Assert.True(matches.Count == 1, $"Expected one post with the article <{messageId}>, found {matches.Count}.");
        return matches[0];
    }

    /// <summary>The message-ids of every article of every post of the group.</summary>
    public static HashSet<string> AllIds(GroupData group)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var post in group.GetPostsSnapshot()) ids.UnionWith(E2e.MessageIds(group, post));
        return ids;
    }

    /// <summary>The post of <paramref name="readId"/> is read (not deleted), that of <paramref name="deletedId"/> deleted, no other post deleted.</summary>
    public static void AssertMarked(GroupData group, string readId, string deletedId, string when)
    {
        var read = PostWith(group, readId);
        Assert.True(read.HasFlag(PostFlags.Read) && !read.HasFlag(PostFlags.Deleted), $"{read.Subject} lost its read mark {when} ({read.Flags}).");
        var deleted = PostWith(group, deletedId);
        Assert.True(deleted.HasFlag(PostFlags.Deleted), $"{deleted.Subject} is no longer deleted {when} ({deleted.Flags}).");
        var others = group.GetPostsSnapshot().Where(p => p.HasFlag(PostFlags.Deleted) && !ReferenceEquals(p, deleted)).Select(p => p.Subject).ToList();
        Assert.True(others.Count == 0, $"Posts deleted {when} that the user did not delete: {string.Join(" | ", others)}");
    }

    /// <summary>Every article of the server's group is in the group once, under its number there, and nothing else is.</summary>
    public static void AssertServed(GroupData group, DemoGroup served, string when)
    {
        var numbers = served.Articles.ToDictionary(a => a.MessageId, a => a.Number, StringComparer.Ordinal);
        var posts = group.GetPostsSnapshot();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var problems = new List<string>();
        lock (group.SyncRoot)
        {
            foreach (var post in posts)
            {
                foreach (var segment in post.Segments)
                {
                    if (!seen.Add(segment.MessageId)) problems.Add($"{segment.MessageId} is listed twice ({post.Subject})");
                    if (!numbers.TryGetValue(segment.MessageId, out long number)) problems.Add($"{segment.MessageId} is not on the server ({post.Subject})");
                    else if (number != segment.ArticleNumber) problems.Add($"{post.Subject}: article {segment.ArticleNumber} is {number} on the server");
                }
            }
        }
        var lost = numbers.Keys.Where(id => !seen.Contains(id)).ToList();
        if (lost.Count > 0) problems.Add(string.Create(CultureInfo.InvariantCulture, $"{lost.Count} articles of the server are not in the list, e.g. {lost[0]}"));
        Assert.True(problems.Count == 0,
            $"{when}: {posts.Length} posts, {problems.Count} problems:{Environment.NewLine}" + string.Join(Environment.NewLine, problems.Take(12)));
    }

    /// <summary>Appends <paramref name="articles"/> to the group, numbered on from its newest article.</summary>
    public static void Append(DemoGroup group, IEnumerable<DemoArticle> articles)
    {
        long number = group.Articles.Count == 0 ? 0 : group.Articles.Max(a => a.Number);
        foreach (var article in articles)
        {
            article.Number = ++number;
            group.Articles.Add(article);
        }
    }

    /// <summary><paramref name="count"/> short text posts of other people ("chatter"), ids "{idPrefix}.{i}@journey.test".</summary>
    public static IEnumerable<DemoArticle> Chatter(int count, string idPrefix, DateTime date)
    {
        for (int i = 1; i <= count; i++)
        {
            yield return new DemoArticle
            {
                MessageId = string.Create(CultureInfo.InvariantCulture, $"{idPrefix}.{i}@journey.test"),
                Subject = string.Create(CultureInfo.InvariantCulture, $"Re: what are you watching ({i})"),
                From = "Someone Else <someone@example.invalid>",
                DateUtc = date.AddSeconds(i),
                Body = "Nothing much.\r\n"u8.ToArray(),
            };
        }
    }

    // ---- NZB files -------------------------------------------------------------------------------------------------------

    /// <summary>An NZB of one file (its articles in part order).</summary>
    public static byte[] NzbOf(string group, string subject, IReadOnlyList<DemoArticle> articles)
    {
        var document = new NzbDocument();
        var file = new NzbFile { Poster = Poster, Subject = subject, Date = 1_780_000_000 };
        file.Groups.Add(group);
        for (int i = 0; i < articles.Count; i++) file.Segments.Add(new NzbSegment(i + 1, articles[i].Body.Length, articles[i].MessageId));
        document.Files.Add(file);
        using var stream = new MemoryStream();
        NzbSerializer.Write(document, stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Writes the NZB elsewhere and moves it into place in one step (as a browser finishing a download does), replacing a
    /// file of that name; returns its last-write time.
    /// </summary>
    public static DateTime DropInto(E2eWorld world, byte[] nzb, string path)
    {
        string staging = Path.Combine(world.Root, "staging-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllBytes(staging, nzb);
        DateTime written = File.GetLastWriteTimeUtc(staging);
        File.Move(staging, path, overwrite: true);
        return written;
    }
}

/// <summary>Every log entry written while it is attached, with the time it was written (a stopwatch from the start).</summary>
internal sealed class TimedLog : IDisposable
{
    private readonly AppLog _log;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<(TimeSpan At, LogEntry Entry)> _entries = new();

    public TimedLog(AppLog log)
    {
        _log = log;
        log.EntryAdded += OnEntry;
    }

    public TimeSpan Now => _clock.Elapsed;

    public IReadOnlyList<(TimeSpan At, LogEntry Entry)> Entries => _entries.ToArray();

    /// <summary>When the first entry matching <paramref name="match"/> was written (null when none was).</summary>
    public TimeSpan? FirstAt(Func<LogEntry, bool> match)
    {
        foreach (var (at, entry) in _entries)
        {
            if (match(entry)) return at;
        }
        return null;
    }

    private void OnEntry(LogEntry entry) => _entries.Enqueue((_clock.Elapsed, entry));

    public void Dispose() => _log.EntryAdded -= OnEntry;
}
