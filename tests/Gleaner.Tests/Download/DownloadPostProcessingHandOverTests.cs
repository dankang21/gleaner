using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

/// <summary>
/// What the download manager hands to post-processing and takes from its result; also the queue stored one file per
/// job, the wait for a rejected login, the data kept when a job is removed, and files added after Dispose.
/// </summary>
public sealed class DownloadPostProcessingHandOverTests
{
    private static PostedFile Data(string id, string name, int seed, int size = 20_000, int parts = 2) =>
        Posts.YEncFile(id, name, name, Posts.RandomData(seed, size), parts);

    // ---- post-processing hand-over --------------------------------------------------------------------------

    [Fact]
    public async Task VolumesNamedByPostProcessingAreTheOnesFetched()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var data = Data("vn-data", "show.bin", 7001);
        var index = Data("vn-index", "show.par2", 7002, 2_000, 1);
        var vol1 = Data("vn-v1", "show.vol00+01.par2", 7003, 3_000, 1);
        var vol2 = Data("vn-v2", "show.vol01+02.par2", 7004, 5_000, 1);
        var vol4 = Data("vn-v4", "show.vol03+04.par2", 7005, 9_000, 1);
        foreach (var file in new[] { data, index, vol1, vol2, vol4 }) server.Add(file);
        var post = new FakePostProcessor((_, call) => call == 1
            ? new PostProcessResult
            {
                Outcome = PostProcessOutcome.NeedRecoveryBlocks,
                AdditionalBlocksNeeded = 3,
                VolumesToFetch = new[] { "show.vol03+04.par2" },
            }
            : new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired 3 blocks" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("vn", data, index, vol1, vol2, vol4);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(new[] { "show.vol00+01.par2", "show.vol01+02.par2", "show.vol03+04.par2" }, post.Requests[0].HeldBackVolumes.ToArray());
        Assert.Equal(7, post.Requests[0].RecoveryBlocksOnServer);
        var requested = server.BodyRequests();
        Assert.Contains(vol4.Parts[0].MessageId, requested);
        // The cheapest pick (1 + 2 blocks) is not what post-processing asked for (e.g. those belong to another set).
        Assert.DoesNotContain(vol1.Parts[0].MessageId, requested);
        Assert.DoesNotContain(vol2.Parts[0].MessageId, requested);
    }

    [Fact]
    public async Task FilesThatCouldNotBeDownloadedAreNamedToPostProcessing()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var lost = Data("ff-lost", "lost.bin", 7011);
        var kept = Data("ff-kept", "kept.bin", 7012);
        var index = Data("ff-index", "ff.par2", 7013, 2_000, 1);
        server.Add(kept);
        server.Add(index); // lost.bin is not on the server at all
        var post = new FakePostProcessor((_, _) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ff", lost, kept, index);
        await h.WaitFinishedAsync(job.Id);

        var request = Assert.Single(post.Requests);
        Assert.Equal(new[] { "lost.bin" }, request.FailedFiles.ToArray());
        Assert.Empty(request.HeldBackVolumes);
        Assert.Empty(request.AlreadyExtracted);
    }

    [Fact]
    public async Task OnlyTheFilesPar2VerifiedAreNoLongerDamaged()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var a = Data("vf-a", "a.bin", 7021, 30_000, 3);
        var b = Data("vf-b", "b.bin", 7022, 30_000, 3);
        var index = Data("vf-index", "vf.par2", 7023, 2_000, 1);
        server.Add(a, p => p != a.Parts[1]);
        server.Add(b, p => p != b.Parts[1]);
        server.Add(index);
        var post = new FakePostProcessor((request, _) => new PostProcessResult
        {
            Outcome = PostProcessOutcome.Success,
            Summary = "Repaired 2 blocks",
            VerifiedFiles = request.Files.Where(f => Path.GetFileName(f) is "a.bin" or "vf.par2").ToList(),
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("vf", a, b, index);
        var done = await h.WaitFinishedAsync(job.Id);

        var fileA = done.Files.Single(f => f.FileName == "a.bin");
        var fileB = done.Files.Single(f => f.FileName == "b.bin");
        Assert.Equal(FileStatus.Completed, fileA.Status);
        Assert.Null(fileA.Error);
        Assert.Equal(FileStatus.Completed, h.Manager.History.GetStatus(a.Parts[0].MessageId));
        Assert.Equal(FileStatus.Damaged, fileB.Status);
        Assert.Equal(FileStatus.Damaged, h.Manager.History.GetStatus(b.Parts[0].MessageId));
        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        Assert.Equal("Repaired 2 blocks; 1 damaged file(s)", done.Message);
    }

    [Fact]
    public async Task FileRebuiltByPar2AfterItCouldNotBeDownloadedIsCompleted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var lost = Data("rb-lost", "lost.bin", 7031);
        var index = Data("rb-index", "rb.par2", 7032, 2_000, 1);
        server.Add(index);
        var post = new FakePostProcessor((request, _) =>
        {
            string rebuilt = Path.Combine(request.Folder, "lost.bin");
            File.WriteAllBytes(rebuilt, lost.Data); // what a PAR2 repair does
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired 2 blocks", VerifiedFiles = new[] { rebuilt } };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("rb", lost, index);
        var done = await h.WaitFinishedAsync(job.Id);

        var file = done.Files.Single(f => f.FileName == "lost.bin");
        Assert.Equal(FileStatus.Completed, file.Status);
        FileAssert.Content(lost.Data, file.OutputPath);
        Assert.Equal(JobStatus.Completed, done.Status);
    }

    [Fact]
    public async Task FilesMovedByPostProcessingAreFollowedAndDeletedWithTheJob()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Data("mv-data", "a8f3e1c9.bin", 7041);
        server.Add(posted);
        string? real = null;
        var post = new FakePostProcessor((request, _) =>
        {
            string from = request.Files.Single();
            real = Path.Combine(request.Folder, "movie.mkv");
            File.Move(from, real); // PAR2 gave the obfuscated file its real name
            return new PostProcessResult
            {
                Outcome = PostProcessOutcome.Success,
                Summary = "Renamed 1 file",
                MovedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [from] = real },
            };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("mv", posted);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.NotNull(real);
        Assert.Equal(real, done.Files[0].OutputPath);

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        await h.WaitUntilAsync(() => !File.Exists(real), what: "the renamed file to be deleted with the job");
    }

    [Fact]
    public async Task ArchivesExtractedBeforeAreNotExtractedAgainAfterARestart()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var zip = Data("ea-zip", "pack.zip", 7051);
        var nfo = Data("ea-nfo", "pack.nfo", 7052, 2_000, 1);
        server.Add(zip);
        server.Add(nfo);
        var post = new FakePostProcessor((request, call) => new PostProcessResult
        {
            Outcome = PostProcessOutcome.Success,
            Summary = call == 1 ? "Extracted 1 archive" : "Done",
            ExtractedArchives = call == 1 ? request.Files.Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList() : Array.Empty<string>(),
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ea", zip);
        var first = await h.WaitFinishedAsync(job.Id);
        string archive = first.Files[0].OutputPath!;
        await h.RestartAsync();
        Assert.Equal(new[] { archive }, h.Store!.Load().Single(j => j.Id == job.Id).ExtractedArchives);
        h.Manager.Start();

        Assert.True(h.Manager.AddFiles(job.Id, new[] { nfo.ToDownloadFile() }));
        await h.WaitJobAsync(job.Id, j => j.IsFinished && post.Requests.Count == 2, what: "post-processing with the added file");

        var second = post.Requests[1];
        Assert.Equal(2, second.Files.Count);
        Assert.Equal(new[] { archive }, second.AlreadyExtracted.ToArray());
    }

    [Fact]
    public async Task RetriedArchiveIsExtractedAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var zip = Data("re-zip", "broken.zip", 7061, 30_000, 3);
        server.Add(zip);
        server.SetMissing(new[] { zip.Parts[1].MessageId });
        var post = new FakePostProcessor((request, _) => new PostProcessResult
        {
            Outcome = PostProcessOutcome.Success,
            Summary = "Extracted 1 archive",
            ExtractedArchives = request.Files.ToList(),
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("re", zip);
        var first = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, first.Files[0].Status);

        server.ClearMissing();
        h.Manager.RetryJob(job.Id);
        var second = await h.WaitJobAsync(job.Id, j => j.IsFinished && post.Requests.Count == 2, what: "the retry");

        Assert.Equal(FileStatus.Completed, second.Files[0].Status);
        Assert.Empty(post.Requests[1].AlreadyExtracted);
    }

    // ---- the queue stored one file per job ------------------------------------------------------------------

    private static DownloadJob StoredJob(string name) => new()
    {
        Name = name,
        Folder = Path.Combine(Path.GetTempPath(), "gleaner-download-tests", "never-created", name),
        Paused = true,
        Status = JobStatus.Paused,
        Files =
        {
            new DownloadFile
            {
                FileName = name + ".bin",
                Segments = { new DownloadSegment { Number = 1, MessageId = $"{name}.{Guid.NewGuid():N}@stored.invalid", Bytes = 5 } },
            },
        },
    };

    private static string JobFileOf(AppPaths paths, Guid id) => Path.Combine(Path.GetDirectoryName(paths.QueueFile)!, "queue", id.ToString("N") + ".json");

    [Fact]
    public void QueueSavedPerJobWritesOnlyTheJobsThatChanged()
    {
        using var temp = new TempFolder();
        var paths = new AppPaths(temp.Combine("data"));
        var store = new QueueStore(paths);
        var a = StoredJob("a");
        var b = StoredJob("b");
        store.SaveChanged(new[] { a, b }, new HashSet<Guid> { a.Id, b.Id });
        Assert.StartsWith("{\"Version\":2,\"Order\":[", File.ReadAllText(paths.QueueFile), StringComparison.Ordinal);
        string fileA = JobFileOf(paths, a.Id);
        string fileB = JobFileOf(paths, b.Id);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fileB, stamp);

        a.Name = "a2";
        store.SaveChanged(new[] { b, a }, new HashSet<Guid> { a.Id });
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(fileB)); // unchanged: not written again
        var loaded = store.Load();
        Assert.Equal(new[] { "b", "a2" }, loaded.Select(j => j.Name).ToArray());
        Assert.Equal(a.Files[0].Segments[0].MessageId, loaded[1].Files[0].Segments[0].MessageId);

        store.SaveChanged(new[] { a }, new HashSet<Guid>());
        Assert.False(File.Exists(fileB)); // the job left the queue
        Assert.Equal(new[] { "a2" }, store.Load().Select(j => j.Name).ToArray());

        // A job file that went missing is written again even when the job did not change.
        File.Delete(fileA);
        store.SaveChanged(new[] { a }, new HashSet<Guid>());
        Assert.True(File.Exists(fileA));

        // The format of Save is still read (and a format-1 file is replaced by the next per-job save).
        store.Save(new[] { b });
        Assert.Equal(new[] { "b" }, store.Load().Select(j => j.Name).ToArray());
    }

    [Fact]
    public void JobFileThatCannotBeReadMakesTheStoredQueueUnreadable()
    {
        using var temp = new TempFolder();
        var paths = new AppPaths(temp.Combine("data"));
        var store = new QueueStore(paths);
        var a = StoredJob("a");
        var b = StoredJob("b");
        store.SaveChanged(new[] { a, b }, new HashSet<Guid> { a.Id, b.Id });
        string fileB = JobFileOf(paths, b.Id);

        using (new FileStream(fileB, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<StoreUnreadableException>(() => store.Load());
            Assert.Empty(store.Load(out bool unreadable));
            Assert.True(unreadable);
        }

        // Missing (deleted, or never written before a crash) is not unreadable: the other jobs load.
        File.Delete(fileB);
        Assert.Equal(new[] { "a" }, store.Load().Select(j => j.Name).ToArray());
    }

    [Fact]
    public async Task ProgressOfOneJobDoesNotRewriteTheStoredFileOfAnother()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var active = Data("pj-active", "active.bin", 7072, 40_000, 8);
        server.Add(active);
        var paths = new AppPaths(temp.Combine("data"));
        var waiting = StoredJob("waiting");
        new QueueStore(paths).Save(new[] { waiting });

        await using var h = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true);
        h.Manager.Start();
        string file = JobFileOf(paths, waiting.Id);
        await h.WaitUntilAsync(() => File.Exists(file), what: "the stored queue to be saved one file per job");
        await Task.Delay(300);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);

        var job = h.Enqueue("pj-active", active);
        await h.WaitFinishedAsync(job.Id);
        await h.WaitUntilAsync(() => h.Store!.Load().Exists(j => j.Id == job.Id && j.Status == JobStatus.Completed),
            what: "the finished job to be saved");

        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Contains(h.Store!.Load(), j => j.Id == waiting.Id && j.Paused);
    }

    // ---- other cases ----------------------------------------------------------------------------------------

    [Fact]
    public async Task JobWaitingForARejectedLoginSaysSo()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { Username = "reader", Password = "secret" });
        var posted = Data("lw", "lw.bin", 7081);
        server.Add(posted);
        var config = server.Config("locked", 2);
        config.Username = "reader";
        config.SetPassword("wrong");
        await using var h = new Harness(temp, new[] { config });
        h.Manager.Start();

        var job = h.Enqueue("lw", posted);
        var waiting = await h.WaitJobAsync(job.Id, j => j.Message == "Waiting for locked: login rejected", what: "the login wait message");

        Assert.False(waiting.IsFinished);
        Assert.Equal(0, waiting.SegmentsMissing);
        Assert.Equal(1, h.Log.Count(LogLevel.Error, "was rejected"));
    }

    [Fact]
    public async Task RemovingAJobWhoseRetryTookSpoolPartsBackKeepsThemJoined()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.UUFile("kp-uu", "kp.bin", "kp.bin", Posts.RandomData(7091, 30_000), 4);
        server.Add(post, p => p != post.Parts[2]);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();

        var job = h.Enqueue("kp", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.NotEqual(FileStatus.Completed, damaged.Files[0].Status);
        byte[] downloaded = File.ReadAllBytes(damaged.Files[0].OutputPath!);

        h.Manager.PauseJob(job.Id);
        h.Manager.RetryJob(job.Id);
        await h.WaitJobAsync(job.Id, j => j.Files[0].OutputPath is null, what: "the retry to take the data back");
        h.Manager.RemoveJob(job.Id, deleteFiles: false);

        string folder = h.JobFolder("kp");
        await h.WaitUntilAsync(() => !Directory.Exists(Path.Combine(folder, "_incomplete")), what: "the clean-up");
        string[] left = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);
        Assert.Contains(left, f => File.ReadAllBytes(f).AsSpan().SequenceEqual(downloaded));
    }

    [Fact]
    public async Task FilesAddedAfterDisposeAreRejected()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Data("ad", "ad.bin", 7101);
        server.Add(posted);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();
        var job = h.Enqueue("ad", posted);
        await h.WaitFinishedAsync(job.Id);

        await h.Manager.DisposeAsync();

        Assert.False(h.Manager.AddFiles(job.Id, new[] { Data("ad2", "ad2.bin", 7102).ToDownloadFile() }));
        Assert.Throws<ObjectDisposedException>(() => h.Enqueue("ad-late", posted));
    }
}
