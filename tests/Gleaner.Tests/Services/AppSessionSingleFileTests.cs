using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Single files (posted without file counters) with the flat layout, the default: plain files picked with a PAR2 file
/// of their poster join it in a folder of its own, jobs are named after a PAR2 file or archive without the extension of
/// the file it is named after, and the files are downloaded, repaired and saved under their names. A damaged file
/// picked again is retried in its job only when it belongs to a set.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionSingleFileTests
{
    private const string PosterA = "Poster A <a@example.com>";
    private const string PosterB = "Poster B <b@example.com>";

    // ---- Queueing ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A file posted without file counters, its PAR2 index and volume (one poster) and a picture of another poster are
    /// picked together: the file and its PAR2 files form one job in a folder of its own named after the PAR2 files
    /// ("holiday.mkv.par2": "holiday"), the volume held back for a repair; the other poster's picture is still saved flat.
    /// </summary>
    [Fact]
    public async Task Plain_file_picked_with_a_par2_file_of_its_poster_joins_it_and_another_posters_file_stays_flat()
    {
        const string name = "alt.binaries.joined";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("holiday.mkv", Bytes(6_000, 81), 2, PosterA, "h1"));
        content.Articles.AddRange(Binary("holiday.mkv.par2", Bytes(500, 82), 1, PosterA, "h2"));
        content.Articles.AddRange(Binary("holiday.mkv.vol00+01.par2", Bytes(900, 83), 1, PosterA, "h3"));
        content.Articles.AddRange(Binary("sunset.jpg", Bytes(2_000, 84), 1, PosterB, "s1"));
        var demo = env.StartServer(content);
        var session = env.CreateSession(); // default options: SaveSingleFilesFlat, SubfolderPerJob, volumes on demand
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(4, posts.Length);
        Assert.All(posts, p => Assert.True(p.IsBinary && p.SetKey is null, "precondition: a single file " + p.Subject));

        var jobs = session.QueueDownload(group, posts);

        Assert.Equal(2, jobs.Count);
        var release = Assert.Single(jobs, j => j.Files.Exists(f => f.FileName == "holiday.mkv"));
        Assert.Equal(new[] { "holiday.mkv", "holiday.mkv.par2", "holiday.mkv.vol00+01.par2" },
            release.Files.Select(f => f.FileName).Order(StringComparer.Ordinal));
        Assert.Equal("holiday", release.Name);
        Assert.Equal(Path.Combine(env.DownloadFolder, "holiday"), release.Folder, ignoreCase: true);
        Assert.True(release.Files.Single(f => f.FileName == "holiday.mkv.vol00+01.par2").Paused, "The PAR2 volume is not held back.");
        var picture = Assert.Single(jobs, j => j.Id != release.Id);
        Assert.Equal(env.DownloadFolder, picture.Folder);
        Assert.Equal(new[] { "sunset.jpg" }, picture.Files.Select(f => f.FileName));
    }

    /// <summary>
    /// An album posted without file counters: its tracks are named apart from its PAR2 files ("Album - 01.flac",
    /// "Album.par2"). Picked together, the tracks join the PAR2 files of their poster in one job named after the PAR2 files.
    /// </summary>
    [Fact]
    public async Task Plain_files_named_apart_from_the_par2_file_of_their_poster_join_it_in_a_job_named_after_it()
    {
        const string name = "alt.binaries.album";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("Album - 01.flac", Bytes(4_000, 86), 2, PosterA, "a1"));
        content.Articles.AddRange(Binary("Album - 02.flac", Bytes(4_000, 87), 2, PosterA, "a2"));
        content.Articles.AddRange(Binary("Album.par2", Bytes(500, 88), 1, PosterA, "a3"));
        content.Articles.AddRange(Binary("Album.vol00+01.par2", Bytes(900, 89), 1, PosterA, "a4"));
        var demo = env.StartServer(content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(4, posts.Length);

        var job = Assert.Single(session.QueueDownload(group, posts));

        Assert.Equal("Album", job.Name);
        Assert.Equal(Path.Combine(env.DownloadFolder, "Album"), job.Folder, ignoreCase: true);
        Assert.Equal(new[] { "Album - 01.flac", "Album - 02.flac", "Album.par2", "Album.vol00+01.par2" },
            job.Files.Select(f => f.FileName).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A single PAR2 file or archive picked alone: its job is named after it without its extensions and, when it is named
    /// after a whole file name, without that file's extension too ("holiday.mkv.par2": "holiday", not the path of a
    /// "holiday.mkv" saved flat). A release name that merely has dots keeps them.
    /// </summary>
    [Theory]
    [InlineData("holiday.mkv.par2", "holiday")]
    [InlineData("holiday.mkv.vol00+01.par2", "holiday")]
    [InlineData("notes.pdf.zip", "notes")]
    [InlineData("Some.Show.S01E01.par2", "Some.Show.S01E01")]
    public async Task Job_of_a_single_par2_file_or_archive_is_named_without_the_extension_of_the_file_it_is_named_after(string fileName,
        string jobName)
    {
        const string name = "alt.binaries.named";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary(fileName, Bytes(1_500, 85), 1, PosterA, "n1"));
        var demo = env.StartServer(content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        var job = Assert.Single(session.QueueDownload(group, [FindFile(group, fileName)]));

        Assert.Equal(jobName, job.Name);
        Assert.Equal(Path.Combine(env.DownloadFolder, jobName), job.Folder, ignoreCase: true);
    }

    /// <summary>
    /// A release posted without file counters: the user picks its archive first, then its PAR2 files. Picked alone, the
    /// PAR2 files (a job of nothing but PAR2 files) save into the archive's folder. Picked together with a plain file of
    /// their poster (the release's .nfo), that file joins them, so the job is no longer one of nothing but PAR2 files and
    /// gets a folder of its own like any other job ("rel (2)" while the archive's job is in the queue): the documented
    /// limitation (DESIGN.md, Queueing).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Par2_files_picked_after_the_archive_save_into_its_folder_only_when_picked_alone(bool withNfo)
    {
        const string name = "alt.binaries.nocount";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("rel.zip", Bytes(6_000, 91), 2, PosterA, "z1"));
        content.Articles.AddRange(Binary("rel.nfo", Bytes(300, 92), 1, PosterA, "z2"));
        content.Articles.AddRange(Binary("rel.par2", Bytes(500, 93), 1, PosterA, "z3"));
        content.Articles.AddRange(Binary("rel.vol00+01.par2", Bytes(900, 94), 1, PosterA, "z4"));
        var demo = env.StartServer(content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        var archive = Assert.Single(session.QueueDownload(group, [FindFile(group, "rel.zip")]));
        var picked = new List<PostItem> { FindFile(group, "rel.par2"), FindFile(group, "rel.vol00+01.par2") };
        if (withNfo) picked.Add(FindFile(group, "rel.nfo"));
        var par2 = Assert.Single(session.QueueDownload(group, picked));

        Assert.Equal(Path.Combine(env.DownloadFolder, "rel"), archive.Folder, ignoreCase: true);
        Assert.Equal(withNfo ? archive.Folder + " (2)" : archive.Folder, par2.Folder, ignoreCase: true);
        Assert.Equal(withNfo, par2.Files.Exists(f => f.FileName == "rel.nfo"));
    }

    // ---- Downloading ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// A file posted without file counters ('"name.ext" yEnc (x/y)', as many single-file posts of ISO images or videos are)
    /// together with its PAR2 index and volume: the user selects all three posts and presses Space (default options).
    /// One article of the file is gone, which the volume can repair.
    /// </summary>
    [Fact]
    public async Task Single_file_posted_without_file_counters_and_queued_with_its_par2_files_is_repaired()
    {
        await using var env = new SessionTestEnv();
        var run = await QueueCounterlessFileWithPar2Async(env, "alt.binaries.counterless", missingArticle: "h1.part3@test");

        var file = run.Jobs.SelectMany(j => j.Files).FirstOrDefault(f => f.FileName == "holiday.mkv");
        bool repaired = file?.OutputPath is { } path && File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(run.Data);
        Assert.True(repaired, "holiday.mkv lost one article that its PAR2 volume can repair, but it was not repaired: " + Describe(run));
    }

    /// <summary>
    /// The same posts with nothing missing: the download is complete and intact, so no job should report a problem.
    /// </summary>
    [Fact]
    public async Task Single_file_posted_without_file_counters_and_queued_with_its_par2_files_completes_without_warnings()
    {
        await using var env = new SessionTestEnv();
        var run = await QueueCounterlessFileWithPar2Async(env, "alt.binaries.counterless.ok", missingArticle: null);

        var file = run.Jobs.SelectMany(j => j.Files).FirstOrDefault(f => f.FileName == "holiday.mkv");
        Assert.True(file?.OutputPath is { } path && File.ReadAllBytes(path).AsSpan().SequenceEqual(run.Data), "precondition: holiday.mkv downloaded intact");
        Assert.True(run.Jobs.All(j => j.Status == JobStatus.Completed),
            "Every article of holiday.mkv and its PAR2 files is on the server and the file was saved intact, yet a job reports a problem: "
            + Describe(run));
    }

    /// <summary>
    /// The PAR2 files of a single file are often named after the whole file name ("holiday.mkv.par2",
    /// "holiday.mkv.vol00+04.par2", par2cmdline's names when it is given just the file). The user selects the counter-less
    /// file and its PAR2 files and presses Space; nothing is missing on the server.
    /// </summary>
    [Fact]
    public async Task Single_file_with_par2_files_named_after_the_whole_file_name_is_saved_under_its_name()
    {
        await using var env = new SessionTestEnv();
        var run = await QueueCounterlessFileWithPar2Async(env, "alt.binaries.counterless.full", missingArticle: null, par2Base: "holiday.mkv");

        var file = run.Jobs.SelectMany(j => j.Files).FirstOrDefault(f => f.FileName == "holiday.mkv");
        bool saved = file?.OutputPath is { } path && File.Exists(path) && Path.GetFileName(path) == "holiday.mkv"
                     && File.ReadAllBytes(path).AsSpan().SequenceEqual(run.Data);
        Assert.True(saved && run.Jobs.All(j => j.Status == JobStatus.Completed),
            "holiday.mkv and its PAR2 files are all on the server, yet the download did not end with holiday.mkv saved intact under its name "
            + "and every job Completed: " + Describe(run) + " || download folder holds: " + Listing(env.DownloadFolder));
    }

    /// <summary>
    /// The user downloads the counter-less file alone (saved flat as "holiday.mkv" in the download folder) and queues its
    /// PAR2 files ("holiday.mkv.par2", "holiday.mkv.vol00+04.par2", par2cmdline's names) afterwards, to check it.
    /// </summary>
    [Fact]
    public async Task Par2_files_named_after_a_file_already_saved_flat_are_downloaded_when_queued_later()
    {
        await using var env = new SessionTestEnv();
        var run = await QueueCounterlessFileWithPar2Async(env, "alt.binaries.counterless.later", missingArticle: null, par2Base: "holiday.mkv",
            queueFileFirst: true);

        Assert.Equal(JobStatus.Completed, run.Jobs[0].Status); // precondition: holiday.mkv saved flat and intact
        Assert.True(File.Exists(Path.Combine(env.DownloadFolder, "holiday.mkv")), "precondition: holiday.mkv saved flat");
        var index = run.Jobs.SelectMany(j => j.Files).FirstOrDefault(f => f.FileName == "holiday.mkv.par2");
        Assert.True(run.AutoPauseReason is null && index is { Status: FileStatus.Completed, OutputPath: { } path } && File.Exists(path),
            "The PAR2 files of holiday.mkv are on the server, yet queueing them after the file did not save them"
            + ": " + Describe(run)
            + " || download folder holds: " + Listing(env.DownloadFolder));
    }

    /// <summary>
    /// The header list lacked the third of four parts (not propagated yet), so the download is saved Damaged. Once the
    /// header list has it, the user picks the post again. A file of a post set goes into its job, which retries it with
    /// the part it lacked (the same file, in place). A single file (posted without file counters) has no job to join:
    /// it is a new job, downloaded whole under a numbered name next to the damaged one, which is left as it is
    /// (DESIGN.md, Download: the documented limitation).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Damaged_file_picked_again_after_the_header_list_gained_its_part_is_retried_only_when_it_is_a_set_file(bool setFile)
    {
        string name = "alt.binaries.again" + (setFile ? ".set" : ".single");
        await using var env = new SessionTestEnv();
        byte[] data = Bytes(16_000, 77);
        var parts = Binary("holiday.mkv", data, 4, PosterA, "ag", subjectPrefix: setFile ? "[1/2] - " : "");
        var content = new DemoGroup(name);
        content.Articles.AddRange([parts[0], parts[1], parts[3]]);
        if (setFile) content.Articles.AddRange(Binary("holiday.nfo", Bytes(300, 78), 1, PosterA, "nf", subjectPrefix: "[2/2] - "));
        var demo = env.StartServer(content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var finished = Channel.CreateUnbounded<DownloadJobSnapshot>();
        session.Downloads.JobFinished += (_, job) => finished.Writer.TryWrite(job);
        session.Start();
        session.Downloads.Resume();
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var post = FindFile(group, "holiday.mkv");
        Assert.Equal(setFile, post.SetKey is not null && post.FileCount > 1);

        var first = await QueuePostAndWaitAsync(session, group, post, finished.Reader);
        string damagedPath = Path.Combine(env.DownloadFolder, setFile ? "holiday" : "", "holiday.mkv");
        Assert.True(first.Files.Single(f => f.FileName == "holiday.mkv") is { Status: FileStatus.Damaged, OutputPath: { } output }
                    && string.Equals(output, damagedPath, StringComparison.OrdinalIgnoreCase),
            "precondition: holiday.mkv saved Damaged: " + DescribeJob(first));
        byte[] damaged = File.ReadAllBytes(damagedPath);

        demo.AddArticle(name, parts[2]);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var again = await QueuePostAndWaitAsync(session, group, FindFile(group, "holiday.mkv"), finished.Reader);

        var file = again.Files.Single(f => f.FileName == "holiday.mkv");
        string text = DescribeJob(first) + " || picked again: " + DescribeJob(again);
        Assert.True(file.Status == FileStatus.Completed && file.OutputPath is { } path && File.ReadAllBytes(path).AsSpan().SequenceEqual(data), text);
        if (setFile)
        {
            Assert.True(again.Id == first.Id && string.Equals(file.OutputPath, damagedPath, StringComparison.OrdinalIgnoreCase), text);
        }
        else
        {
            Assert.True(again.Id != first.Id && string.Equals(file.OutputPath, Path.Combine(env.DownloadFolder, "holiday (1).mkv"),
                StringComparison.OrdinalIgnoreCase), text);
            Assert.True(File.ReadAllBytes(damagedPath).AsSpan().SequenceEqual(damaged), "The damaged download was changed: " + text);
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    private sealed record QueueRun(byte[] Data, List<DownloadJobSnapshot> Jobs, string? AutoPauseReason);

    private static async Task<QueueRun> QueueCounterlessFileWithPar2Async(SessionTestEnv env, string name, string? missingArticle,
        string par2Base = "holiday", bool queueFileFirst = false)
    {
        string source = env.NewFolder("source");
        string video = Path.Combine(source, "holiday.mkv");
        byte[] data = Bytes(32_768, 71);
        File.WriteAllBytes(video, data);
        var par2 = await Par2Creator.CreateAsync([video], Path.Combine(source, par2Base), 4096, 4);
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("holiday.mkv", data, 4, PosterA, "h1"));
        for (int i = 0; i < par2.Count; i++)
        {
            content.Articles.AddRange(Binary(Path.GetFileName(par2[i]), File.ReadAllBytes(par2[i]), 1, PosterA,
                "h" + (i + 2).ToString(CultureInfo.InvariantCulture)));
        }
        var options = new DemoServerOptions();
        if (missingArticle is not null) options.MissingMessageIds.Add(missingArticle); // two of the eight slices are then missing
        var demo = env.StartServer(options, content);
        var session = env.CreateSession(); // default options: SaveSingleFilesFlat, AutoAddPar2ForSets, volumes on demand
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.Start();
        session.Downloads.Resume();
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(1 + par2.Count, posts.Length);
        Assert.All(posts, p => Assert.True(p.IsBinary && p.SetKey is null, "precondition: a single file " + p.Subject));
        if (queueFileFirst)
        {
            // The user downloads the file alone first and queues its PAR2 files afterwards.
            var first = await QueueAndWaitAsync(session, group, posts.Where(p => p.FileName == "holiday.mkv").ToList());
            if (first.AutoPauseReason is not null) return first with { Data = data };
            var later = await QueueAndWaitAsync(session, group, posts.Where(p => p.FileName != "holiday.mkv").ToList());
            return new QueueRun(data, [.. first.Jobs, .. later.Jobs], later.AutoPauseReason);
        }
        return (await QueueAndWaitAsync(session, group, posts)) with { Data = data };
    }

    /// <summary>Queues the posts and waits until every job they made has finished, or the downloads paused automatically.</summary>
    private static async Task<QueueRun> QueueAndWaitAsync(AppSession session, GroupData group, IReadOnlyList<PostItem> posts)
    {
        using var watch = new JobWatch(session.Downloads);
        var jobs = session.QueueDownload(group, posts);
        Assert.NotEmpty(jobs);
        var results = new List<DownloadJobSnapshot>();
        foreach (var job in jobs)
        {
            var (snapshot, reason) = await watch.WaitAsync(job.Id, 120_000);
            results.Add(snapshot);
            if (reason is not null) return new QueueRun([], results, reason);
        }
        return new QueueRun([], results, null);
    }

    /// <summary>Queues the post (one job) and waits for that job's JobFinished event (at most a minute).</summary>
    private static async Task<DownloadJobSnapshot> QueuePostAndWaitAsync(AppSession session, GroupData group, PostItem post,
        ChannelReader<DownloadJobSnapshot> finished)
    {
        var job = Assert.Single(session.QueueDownload(group, [post]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        while (true)
        {
            DownloadJobSnapshot done;
            try
            {
                done = await finished.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                var current = session.Downloads.GetSnapshot().FirstOrDefault(j => j.Id == job.Id);
                throw new TimeoutException($"Job \"{job.Name}\" did not finish: {current?.Status} {current?.Message}");
            }
            if (done.Id == job.Id) return done;
        }
    }

    private static string Listing(string folder) =>
        !Directory.Exists(folder)
            ? "(no download folder)"
            : string.Join(", ", Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
                .Select(e => Path.GetRelativePath(folder, e) + (Directory.Exists(e) ? "\\" : "")).Order(StringComparer.Ordinal));

    private static string Describe(QueueRun run) =>
        string.Join(" | ", run.Jobs.Select(j => $"job \"{j.Name}\" in {j.Folder}: {j.Status} ({j.Message}); "
                                                + string.Join(", ", j.Files.Select(f => $"{f.FileName}={f.Status}"))))
        + (run.AutoPauseReason is { } reason ? " | downloads paused automatically: " + reason : "");

    private static string DescribeJob(DownloadJobSnapshot job) =>
        $"job {job.Id.ToString()[..8]} \"{job.Name}\" in {job.Folder}: {job.Status} ({job.Message}); "
        + string.Join(", ", job.Files.Select(f => $"{f.FileName}={f.Status} [{f.Error}] -> {f.OutputPath}"));

    /// <summary>Collects JobFinished events.</summary>
    private sealed class JobWatch : IDisposable
    {
        private readonly DownloadManager _downloads;
        private readonly List<DownloadJobSnapshot> _finished = new();

        public JobWatch(DownloadManager downloads)
        {
            _downloads = downloads;
            downloads.JobFinished += OnFinished;
        }

        /// <summary>The job's snapshot when it finished, or its current snapshot and the reason when the downloads paused automatically.</summary>
        public async Task<(DownloadJobSnapshot Job, string? AutoPauseReason)> WaitAsync(Guid jobId, int timeoutMs)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                lock (_finished)
                {
                    var match = _finished.LastOrDefault(j => j.Id == jobId);
                    if (match is not null) return (match, null);
                }
                if (_downloads.GetStats().AutoPauseReason is { } reason
                    && _downloads.GetSnapshot().FirstOrDefault(j => j.Id == jobId) is { } current)
                {
                    return (current, reason);
                }
                if (clock.ElapsedMilliseconds > timeoutMs)
                {
                    var job = _downloads.GetSnapshot().FirstOrDefault(j => j.Id == jobId);
                    throw new TimeoutException($"Job {jobId} did not finish: {job?.Status.ToString() ?? "not in the queue"} {job?.Message} "
                                               + string.Join(", ", job?.Files.Select(f => $"{f.FileName}={f.Status}") ?? Enumerable.Empty<string>()));
                }
                await Task.Delay(25);
            }
        }

        public void Dispose() => _downloads.JobFinished -= OnFinished;

        private void OnFinished(object? sender, DownloadJobSnapshot job)
        {
            lock (_finished) _finished.Add(job);
        }
    }
}
