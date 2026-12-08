using System.Diagnostics;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

[Collection(AppSessionCollection.Name)]
public sealed class AppSessionDownloadTests
{
    private const string GroupName = "alt.binaries.test";
    private const string PosterA = "Poster A <a@example.com>";
    private const string PosterB = "Poster B <b@example.com>";
    private const string Impostor = "Impostor <i@example.com>";
    private const string SetGroup = "alt.binaries.setr";
    private const string Volume = "setr.vol00+01.par2";

    /// <summary>Set A (4 files, 2 of them PAR2), set B (3 files), two single files and a stranger's file with set A's subject.</summary>
    private static DemoGroup SetContent()
    {
        var g = new DemoGroup(GroupName);
        g.Articles.AddRange(Binary("seta.part1.rar", Bytes(4000, 1), 2, PosterA, "a1", "SetA [1/4] - "));
        g.Articles.AddRange(Binary("seta.part2.rar", Bytes(4000, 2), 2, PosterA, "a2", "SetA [2/4] - "));
        g.Articles.AddRange(Binary("seta.par2", Bytes(500, 3), 1, PosterA, "a3", "SetA [3/4] - "));
        g.Articles.AddRange(Binary("seta.vol00+01.par2", Bytes(1500, 4), 1, PosterA, "a4", "SetA [4/4] - "));
        g.Articles.AddRange(Binary("setb.r00", Bytes(3000, 5), 2, PosterB, "b1", "SetB [1/3] - "));
        g.Articles.AddRange(Binary("setb.r01", Bytes(3000, 6), 2, PosterB, "b2", "SetB [2/3] - "));
        g.Articles.AddRange(Binary("setb.par2", Bytes(400, 7), 1, PosterB, "b3", "SetB [3/3] - "));
        g.Articles.AddRange(Binary("single1.jpg", Bytes(1000, 8), 1, "Someone <s1@example.com>", "s1"));
        g.Articles.AddRange(Binary("single2.zip", Bytes(1000, 9), 1, "Someone Else <s2@example.com>", "s2"));
        g.Articles.AddRange(Binary("seta.par2", Bytes(500, 10), 1, Impostor, "x3", "SetA [3/4] - "));
        return g;
    }

    private static async Task<(AppSession Session, ServerConfig Server, GroupData Group)> OpenAsync(SessionTestEnv env,
        Action<AppSettings>? configure = null)
    {
        var demo = env.StartServer(SetContent());
        var session = env.CreateSession(configure);
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, GroupName);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(10, group.Count);
        return (session, server, group);
    }

    private static PostItem Post(GroupData group, string name, string poster) => Find(group, p => p.FileName == name && p.From == poster);

    [Fact]
    public async Task QueueDownload_makes_a_job_per_set_and_one_for_single_files()
    {
        await using var env = new SessionTestEnv();
        var (session, _, group) = await OpenAsync(env, s =>
        {
            s.AutoAddPar2ForSets = true;
            s.SaveSingleFilesFlat = true;
        });
        var a1 = Post(group, "seta.part1.rar", PosterA);
        var b1 = Post(group, "setb.r00", PosterB);
        var b2 = Post(group, "setb.r01", PosterB);
        var s1 = FindFile(group, "single1.jpg");
        var s2 = FindFile(group, "single2.zip");
        Assert.Equal(4, a1.FileCount);
        Assert.NotNull(a1.SetKey);

        var jobs = session.QueueDownload(group, [a1, s1, b1, b2, s2]);

        // Sets A and B, the plain single file (saved flat) and the single archive (a folder of its own: its post-processing
        // never runs in the download folder itself).
        Assert.Equal(4, jobs.Count);
        Assert.Equal(4, session.Downloads.GetSnapshot().Count);

        var setA = jobs[0];
        Assert.Equal(GroupName + "\n" + PosterA + "\n" + a1.SetKey, setA.SourceKey);
        Assert.Equal(new[] { "seta.part1.rar", "seta.par2", "seta.vol00+01.par2" }, setA.Files.Select(f => f.FileName));
        Assert.Equal(a1.Segments.Select(s => s.MessageId), setA.Files[0].Segments.Select(s => s.MessageId));
        Assert.StartsWith(env.DownloadFolder + Path.DirectorySeparatorChar, setA.Folder, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('/', setA.Name);

        var setB = jobs[1];
        Assert.Equal(GroupName + "\n" + PosterB + "\n" + b1.SetKey, setB.SourceKey);
        Assert.Equal(new[] { "setb.r00", "setb.r01", "setb.par2" }, setB.Files.Select(f => f.FileName));
        Assert.NotEqual(setA.Folder, setB.Folder);

        var singles = jobs[2];
        Assert.Null(singles.SourceKey);
        Assert.Equal(env.DownloadFolder, singles.Folder);
        Assert.Equal(new[] { "single1.jpg" }, singles.Files.Select(f => f.FileName));

        var archive = jobs[3];
        Assert.Null(archive.SourceKey);
        Assert.StartsWith(env.DownloadFolder + Path.DirectorySeparatorChar, archive.Folder, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { "single2.zip" }, archive.Files.Select(f => f.FileName));

        foreach (var post in new[]
                 {
                     a1, Post(group, "seta.par2", PosterA), Post(group, "seta.vol00+01.par2", PosterA), b1, b2,
                     Post(group, "setb.par2", PosterB), s1, s2,
                 })
        {
            Assert.True(post.HasFlag(PostFlags.Queued), post.Subject);
            Assert.True(post.IsRead, post.Subject);
        }
        var stranger = Post(group, "seta.par2", Impostor);
        var a2 = Post(group, "seta.part2.rar", PosterA);
        Assert.False(stranger.HasFlag(PostFlags.Queued));
        Assert.False(a2.HasFlag(PostFlags.Queued));
        Assert.Equal(2, group.UnreadCount);
        Assert.True(session.Downloads.GetFileStatesByMessageId().ContainsKey(a1.Segments[0].MessageId));

        // Queued posts are skipped.
        Assert.Empty(session.QueueDownload(group, [a1, s1]));
        Assert.Equal(4, session.Downloads.GetSnapshot().Count);

        // A later pick from set A joins its job instead of making a new folder.
        var joined = Assert.Single(session.QueueDownload(group, [a2]));
        Assert.Equal(setA.Id, joined.Id);
        var snapshot = session.Downloads.GetSnapshot();
        Assert.Equal(4, snapshot.Count);
        Assert.Equal(4, snapshot.Single(j => j.Id == setA.Id).FileCount);
        Assert.True(a2.HasFlag(PostFlags.Queued));
        Assert.Equal(1, group.UnreadCount);
    }

    [Fact]
    public async Task QueueDownload_with_a_name_or_folder_makes_exactly_one_job()
    {
        await using var env = new SessionTestEnv();
        var (session, _, group) = await OpenAsync(env, s =>
        {
            s.AutoAddPar2ForSets = false;
            s.SaveSingleFilesFlat = false;
        });
        var a1 = Post(group, "seta.part1.rar", PosterA);
        var a2 = Post(group, "seta.part2.rar", PosterA);
        var b1 = Post(group, "setb.r00", PosterB);
        var b2 = Post(group, "setb.r01", PosterB);
        var s1 = FindFile(group, "single1.jpg");
        var s2 = FindFile(group, "single2.zip");

        var named = Assert.Single(session.QueueDownload(group, [a1, b1, s1], jobName: "My/Job\\Name"));
        Assert.Equal("My_Job_Name", named.Name);
        Assert.Null(named.SourceKey);
        Assert.Equal(3, named.Files.Count);

        string target = env.NewFolder("custom target");
        var placed = Assert.Single(session.QueueDownload(group, [a2, b2], folder: target));
        Assert.Equal(target, placed.Folder);
        Assert.Equal(2, placed.Files.Count);

        // Not flat: single files get a job (and folder) named after the first file.
        var single = Assert.Single(session.QueueDownload(group, [s2]));
        Assert.Equal("single2", single.Name);
        Assert.Equal(Path.Combine(env.DownloadFolder, "single2"), single.Folder);
        Assert.Null(single.SourceKey);

        // top: the new job is first in the queue.
        var par2 = Post(group, "seta.par2", PosterA);
        var first = Assert.Single(session.QueueDownload(group, [par2], top: true));
        Assert.Equal(first.Id, session.Downloads.GetSnapshot()[0].Id);
        Assert.Equal(4, session.Downloads.GetSnapshot().Count);
    }

    [Fact]
    public async Task Finished_jobs_mark_their_posts_downloaded_or_failed()
    {
        await using var env = new SessionTestEnv();
        var (session, server, group) = await OpenAsync(env);
        var s1 = FindFile(group, "single1.jpg");
        var s2 = FindFile(group, "single2.zip");
        var job1 = Assert.Single(session.QueueDownload(group, [s1]));
        var job2 = Assert.Single(session.QueueDownload(group, [s2]));
        Assert.True(s1.HasFlag(PostFlags.Queued));
        int version = group.Version;
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        group.Changed += (_, _) => changed.TrySetResult();

        // single2.zip was downloaded once before and is queued again: another job finishing leaves it queued.
        session.Downloads.History.Add(s2.Segments[0].MessageId, "single2.zip", FileStatus.Completed);
        session.Downloads.History.Add(s1.Segments[0].MessageId, "single1.jpg", FileStatus.Completed);
        session.Downloads.RaiseJobFinishedForTest(job1.Id, JobStatus.Completed);

        await WaitUntilAsync(() => s1.HasFlag(PostFlags.Downloaded), "the Downloaded flag");
        Assert.False(s1.HasFlag(PostFlags.Queued));
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(group.Version > version);
        Assert.True(s2.HasFlag(PostFlags.Queued));
        Assert.False(s2.HasFlag(PostFlags.Downloaded));

        session.Downloads.History.Add(s2.Segments[0].MessageId, "single2.zip", FileStatus.Failed);
        session.Downloads.RaiseJobFinishedForTest(job2.Id, JobStatus.Failed);
        await WaitUntilAsync(() => s2.HasFlag(PostFlags.Failed), "the Failed flag");
        Assert.False(s2.HasFlag(PostFlags.Queued));
        Assert.False(s2.HasFlag(PostFlags.Downloaded));
        Assert.True(s1.HasFlag(PostFlags.Downloaded));

        // Finished jobs cleared from the queue: loading the group again takes the marks from the history.
        session.Downloads.RemoveJob(job1.Id, deleteFiles: false);
        session.Downloads.RemoveJob(job2.Id, deleteFiles: false);
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, GroupName);
        Assert.True(FindFile(group, "single1.jpg").HasFlag(PostFlags.Downloaded));
        Assert.True(FindFile(group, "single2.zip").HasFlag(PostFlags.Failed));
        Assert.False(FindFile(group, "single1.jpg").HasFlag(PostFlags.Queued));
        Assert.False(FindFile(group, "single2.zip").HasFlag(PostFlags.Queued));
    }

    [Fact]
    public async Task Posts_of_a_removed_job_can_be_queued_again_and_lose_the_Queued_mark()
    {
        await using var env = new SessionTestEnv();
        var (session, _, group) = await OpenAsync(env);
        var s1 = FindFile(group, "single1.jpg");
        var s2 = FindFile(group, "single2.zip");
        var a1 = Post(group, "seta.part1.rar", PosterA);
        var job = Assert.Single(session.QueueDownload(group, [s1]));
        Assert.Empty(session.QueueDownload(group, [s1]));

        // The job is removed: queueing the post again is not "already queued".
        session.Downloads.RemoveJob(job.Id, deleteFiles: false);
        var again = Assert.Single(session.QueueDownload(group, [s1]));
        Assert.NotEqual(job.Id, again.Id);
        Assert.True(s1.HasFlag(PostFlags.Queued));
        Assert.Single(session.Downloads.GetSnapshot());

        // Any later change of the queue clears the mark of posts whose job is gone.
        var set = Assert.Single(session.QueueDownload(group, [a1]));
        session.Downloads.RemoveJob(set.Id, deleteFiles: false);
        Assert.Single(session.QueueDownload(group, [s2]));
        await WaitUntilAsync(() => !a1.HasFlag(PostFlags.Queued), "the stale Queued mark to go");
        Assert.True(s1.HasFlag(PostFlags.Queued));
        Assert.True(s2.HasFlag(PostFlags.Queued));
        Assert.False(a1.HasFlag(PostFlags.Downloaded));
        Assert.True(a1.IsRead);
    }

    [Fact]
    public async Task A_finished_job_marks_its_posts_after_many_other_jobs_came_and_went()
    {
        const string name = "alt.binaries.jobs";
        const int Others = 600; // several times what the session tracks before it forgets jobs gone from the queue
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteCachedPosts(env, server, name, Others + 1, parts: 1);
        var group = await session.OpenGroupAsync(server, name);
        var posts = group.GetPostsSnapshot().OrderBy(p => p.FileName, StringComparer.Ordinal).ToArray();
        Assert.Equal(Others + 1, posts.Length);
        var kept = posts[0];
        var job = Assert.Single(session.QueueDownload(group, [kept]));

        for (int i = 1; i < posts.Length; i++)
        {
            var other = Assert.Single(session.QueueDownload(group, [posts[i]]));
            Assert.NotEqual(job.Id, other.Id);
            session.Downloads.RemoveJob(other.Id, deleteFiles: false);
        }
        Assert.Single(session.Downloads.GetSnapshot());
        Assert.True(kept.HasFlag(PostFlags.Queued));

        // Nothing in the history: only the session's record of the job's files can mark the post.
        session.Downloads.RaiseJobFinishedForTest(job.Id, JobStatus.Failed);
        await WaitUntilAsync(() => kept.HasFlag(PostFlags.Failed), "the Failed mark of the finished job's post");
        Assert.False(kept.HasFlag(PostFlags.Queued));
    }

    [Fact]
    public async Task Queued_posts_are_flagged_again_when_the_group_is_loaded()
    {
        await using var env = new SessionTestEnv();
        var (session, server, group) = await OpenAsync(env);
        session.QueueDownload(group, [FindFile(group, "single1.jpg")]);
        session.CloseGroup(group);

        group = await session.OpenGroupAsync(server, GroupName);

        var post = FindFile(group, "single1.jpg");
        Assert.True(post.HasFlag(PostFlags.Queued));
        Assert.True(post.IsRead);
        Assert.False(FindFile(group, "single2.zip").HasFlag(PostFlags.Queued));
    }

    /// <summary>
    /// Shift+Space ("download first") on a post whose download failed puts a new job at the top of the queue, while the
    /// failed job stays behind it until Clear Finished. The post's queue state, details and marks say queued, and Space
    /// on it again queues nothing more.
    /// </summary>
    [Fact]
    public async Task Download_first_on_a_post_whose_job_failed_keeps_it_marked_queued_and_queues_it_once()
    {
        const string name = "alt.binaries.top";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("lonely.bin", Bytes(1500, 31), 1, PosterA, "lonely"));
        var options = new DemoServerOptions();
        options.MissingMessageIds.Add("lonely.part1@test");
        var demo = env.StartServer(options, content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.Start();
        session.Downloads.Resume();
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        using var finished = new FinishedJobs(session.Downloads);
        var post = FindFile(group, "lonely.bin");
        string id = AppSession.FirstMessageId(post)!;

        var failedJob = Assert.Single(session.QueueDownload(group, [post]));
        await finished.WaitAsync(failedJob.Id);
        await WaitUntilAsync(() => post.HasFlag(PostFlags.Failed) && !post.HasFlag(PostFlags.Queued), "the Failed mark");

        // The article can be had now (a fill server, late propagation). The queue is paused, so the new job waits.
        lock (options.MissingMessageIds) options.MissingMessageIds.Clear();
        session.Downloads.Pause();
        var topJob = Assert.Single(session.QueueDownload(group, [post], top: true));
        Assert.Equal(topJob.Id, session.Downloads.GetSnapshot()[0].Id);

        var state = session.Downloads.GetFileStatesByMessageId()[id];
        string status = StatusLine(session.GetPostDetails(group, post));
        // The marks are brought up to date a second after the queue changed: Queued (waiting) or Failed (not waiting).
        await TryWaitUntilAsync(() => post.HasFlag(PostFlags.Queued) != post.HasFlag(PostFlags.Failed), 15_000);
        var flags = post.Flags;
        // Space on the post again (or Ctrl+Space on the list): it waits at the top of the queue already.
        var again = session.QueueDownload(group, [post]);
        int waiting = session.Downloads.GetSnapshot().Count(j => j.Files.Any(f => f.Status == FileStatus.Queued));

        Assert.True(state == FileStatus.Queued && status.Contains("queued", StringComparison.Ordinal)
                    && flags.HasFlag(PostFlags.Queued) && !flags.HasFlag(PostFlags.Failed) && again.Count == 0 && waiting == 1,
            $"Shift+Space put \"{topJob.Name}\" at the top of the queue, but the queue state of its file is {state} (the failed job "
            + $"behind it wins), the details say \"{status}\", a second later the post is marked {flags}, and Space on it again "
            + $"queued {again.Count} more job(s): {waiting} jobs now wait to download the same file");
    }

    [Fact]
    public async Task A_held_back_par2_volume_stays_held_back_when_another_file_of_the_set_joins_its_job()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(ParSet());
        var session = env.CreateSession(s =>
        {
            s.AutoAddPar2ForSets = true;
            s.DownloadPar2VolumesOnDemand = true;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, SetGroup);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var job = Assert.Single(session.QueueDownload(group, [FindFile(group, "setr.part1.rar")]));
        Assert.True(VolumeOf(session, job.Id) is { Paused: true, Status: FileStatus.Skipped }, "The volume was not held back.");

        var joined = Assert.Single(session.QueueDownload(group, [FindFile(group, "setr.part2.rar")]));

        Assert.Equal(job.Id, joined.Id);
        var files = Assert.Single(session.Downloads.GetSnapshot()).Files;
        Assert.Equal(["setr.par2", "setr.part1.rar", "setr.part2.rar", Volume], files.Select(f => f.FileName).Order(StringComparer.Ordinal));
        var volume = VolumeOf(session, job.Id);
        Assert.True(volume is { Paused: true, Status: FileStatus.Skipped }, $"The held-back volume is {volume.Status} now (paused: {volume.Paused}).");

        // Picked itself, the volume is downloaded.
        Assert.Equal(job.Id, Assert.Single(session.QueueDownload(group, [FindFile(group, Volume)])).Id);
        Assert.True(VolumeOf(session, job.Id) is { Paused: false, Status: FileStatus.Queued });
    }

    [Fact]
    public async Task Exported_nzb_imports_as_a_job_with_the_same_files()
    {
        await using var env = new SessionTestEnv();
        var (session, _, group) = await OpenAsync(env);
        var a1 = Post(group, "seta.part1.rar", PosterA);
        var s1 = FindFile(group, "single1.jpg");
        string path = Path.Combine(env.Root, "exported.nzb");

        session.ExportNzb(group, [a1, s1], path);

        Assert.True(File.Exists(path));
        Assert.False(a1.HasFlag(PostFlags.Queued));
        var job = session.ImportNzb(path);
        Assert.Equal("exported", job.Name);
        Assert.Null(job.SourceKey);
        Assert.Equal(new[] { "seta.part1.rar", "single1.jpg" }, job.Files.Select(f => f.FileName));
        Assert.Equal(a1.Segments.Select(s => s.MessageId), job.Files[0].Segments.Select(s => s.MessageId));
        Assert.Equal(new[] { GroupName }, job.Files[0].Groups);
        Assert.Contains(session.Downloads.GetSnapshot(), j => j.Id == job.Id);

        string folder = env.NewFolder("nzb target");
        var paused = session.ImportNzb(path, folder, paused: true);
        Assert.Equal(folder, paused.Folder);
        Assert.True(paused.Paused);

        var titled = NzbSerializer.Load(path);
        titled.Meta["title"] = "A Nice Title";
        string titledPath = Path.Combine(env.Root, "other-name.nzb");
        NzbSerializer.Save(titled, titledPath);
        Assert.Equal("A Nice Title", session.ImportNzb(titledPath).Name);

        string empty = Path.Combine(env.Root, "empty.nzb");
        NzbSerializer.Save(new NzbDocument(), empty);
        Assert.Throws<InvalidDataException>(() => session.ImportNzb(empty));
        string garbage = Path.Combine(env.Root, "garbage.nzb");
        File.WriteAllText(garbage, "this is not an nzb");
        Assert.Throws<InvalidDataException>(() => session.ImportNzb(garbage));
        Assert.Equal(3, session.Downloads.GetSnapshot().Count);
    }

    [Fact]
    public async Task Watch_folder_imports_and_renames_nzb_files_once()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch");
        SaveNzb(Path.Combine(watch, "first.nzb"), "w1");
        File.WriteAllText(Path.Combine(watch, "broken.nzb"), "not an nzb");
        File.WriteAllText(Path.Combine(watch, "notes.txt"), "ignored");

        var session = env.CreateSession(s => s.NzbWatchFolder = watch);
        session.Start();
        session.Downloads.Pause();

        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "first.nzb.imported"))
                                   && File.Exists(Path.Combine(watch, "broken.nzb.failed")), "the initial scan");
        Assert.False(File.Exists(Path.Combine(watch, "first.nzb")));
        Assert.True(File.Exists(Path.Combine(watch, "notes.txt")));
        Assert.Contains(session.Downloads.GetSnapshot(), j => j.Name == "first");
        Assert.Contains(session.Log.GetRecent(), e => e.Level == LogLevel.Error && e.Message.Contains("broken.nzb", StringComparison.Ordinal));

        SaveNzb(Path.Combine(watch, "second.nzb"), "w2");
        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "second.nzb.imported")), "a file dropped later");
        Assert.Contains(session.Downloads.GetSnapshot(), j => j.Name == "second");

        // Another folder: the watcher moves along.
        string moved = env.NewFolder("watch2");
        session.Settings.NzbWatchFolder = moved;
        session.ApplySettings();
        SaveNzb(Path.Combine(moved, "third.nzb"), "w3");
        await WaitUntilAsync(() => File.Exists(Path.Combine(moved, "third.nzb.imported")), "the new watch folder");

        await Task.Delay(500);
        Assert.Equal(3, session.Downloads.GetSnapshot().Count);
    }

    private static void SaveNzb(string path, string id)
    {
        var document = new NzbDocument();
        var file = new NzbFile { Poster = "Poster <p@example.com>", Subject = $"\"{id}.bin\" yEnc (1/1)", Date = 1_700_000_000 };
        file.Groups.Add(GroupName);
        file.Segments.Add(new NzbSegment(1, 1000, id + "@test"));
        document.Files.Add(file);
        NzbSerializer.Save(document, path);
    }

    /// <summary>Set R: two archives, its PAR2 index and one volume.</summary>
    private static DemoGroup ParSet()
    {
        var group = new DemoGroup(SetGroup);
        group.Articles.AddRange(Binary("setr.part1.rar", Bytes(4_000, 31), 2, PosterA, "r1", "SetR [1/4] - "));
        group.Articles.AddRange(Binary("setr.part2.rar", Bytes(4_000, 32), 2, PosterA, "r2", "SetR [2/4] - "));
        group.Articles.AddRange(Binary("setr.par2", Bytes(500, 33), 1, PosterA, "r3", "SetR [3/4] - "));
        group.Articles.AddRange(Binary(Volume, Bytes(1_500, 34), 1, PosterA, "r4", "SetR [4/4] - "));
        return group;
    }

    private static DownloadFileSnapshot VolumeOf(AppSession session, Guid jobId) =>
        session.Downloads.GetSnapshot().Single(j => j.Id == jobId).Files.Single(f => f.FileName == Volume);

    private static string StatusLine(string details) =>
        details.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Status", StringComparison.Ordinal)) ?? details;

    private static async Task<bool> TryWaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) return false;
            await Task.Delay(25);
        }
        return true;
    }
}
