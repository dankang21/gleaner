using System.Diagnostics;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

public sealed class DownloadQueueTests
{
    private static PostedFile Small(string id, int seed, int parts = 5, int size = 20_000) =>
        Posts.YEncFile(id, $"{id} subject.bin", $"{id}.bin", Posts.RandomData(seed, size), parts);

    private static DownloadFile Manual(string name, params (string Id, long Bytes)[] segments) => new()
    {
        FileName = name,
        Subject = name,
        Segments = segments.Select((s, i) => new DownloadSegment { Number = i + 1, MessageId = s.Id, Bytes = s.Bytes }).ToList(),
    };

    private static PostProcessResult Ok(string summary) => new() { Outcome = PostProcessOutcome.Success, Summary = summary };

    [Fact]
    public async Task OneConnectionDownloadsJobsInQueueOrder()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var a1 = Small("order-a1", 81);
        var a2 = Small("order-a2", 82);
        var b1 = Small("order-b1", 83);
        server.Add(a1);
        server.Add(a2);
        server.Add(b1);
        await using var h = new Harness(temp, new[] { server.Config("one", connections: 1) });
        h.Manager.Start();

        var jobA = h.Enqueue("A", a1, a2);
        var jobB = h.Enqueue("B", b1);
        await h.WaitFinishedAsync(jobA.Id);
        await h.WaitFinishedAsync(jobB.Id);

        // Inside a job: the first segment of every file, then the rest in file order; job B only after job A.
        var expected = new List<string> { a1.Parts[0].MessageId, a2.Parts[0].MessageId };
        expected.AddRange(a1.MessageIds.Skip(1));
        expected.AddRange(a2.MessageIds.Skip(1));
        expected.AddRange(b1.MessageIds);
        Assert.Equal(expected, server.BodyRequests());
    }

    [Fact]
    public async Task TopInsertAndMoveJobChangeTheOrder()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var a = Small("move-a", 84, parts: 3, size: 6_000);
        var b = Small("move-b", 85, parts: 3, size: 6_000);
        var c = Small("move-c", 86, parts: 3, size: 6_000);
        server.Add(a);
        server.Add(b);
        server.Add(c);
        await using var h = new Harness(temp, new[] { server.Config("one", connections: 1) });
        h.Manager.Start();
        h.Manager.Pause();

        var jobA = h.Enqueue("A", a);
        var jobB = h.Enqueue("B", b);
        var jobC = h.Manager.Enqueue("C", new[] { c.ToDownloadFile() }, h.JobFolder("C"), top: true);
        Assert.Equal(new[] { jobC.Id, jobA.Id, jobB.Id }, h.Manager.GetSnapshot().Select(j => j.Id));

        h.Manager.MoveJob(jobB.Id, 0);
        Assert.Equal(new[] { jobB.Id, jobC.Id, jobA.Id }, h.Manager.GetSnapshot().Select(j => j.Id));
        h.Manager.MoveJob(jobC.Id, 99);
        Assert.Equal(new[] { jobB.Id, jobA.Id, jobC.Id }, h.Manager.GetSnapshot().Select(j => j.Id));
        h.Manager.MoveJob(Guid.NewGuid(), 0);
        h.Manager.MoveJob(jobA.Id, -3);
        Assert.Equal(new[] { jobA.Id, jobB.Id, jobC.Id }, h.Manager.GetSnapshot().Select(j => j.Id));
        h.Manager.MoveJob(jobA.Id, 1);
        Assert.Equal(new[] { jobB.Id, jobA.Id, jobC.Id }, h.Manager.GetSnapshot().Select(j => j.Id));

        h.Manager.Resume();
        foreach (var id in new[] { jobA.Id, jobB.Id, jobC.Id }) await h.WaitFinishedAsync(id);
        Assert.Equal(b.MessageIds.Concat(a.MessageIds).Concat(c.MessageIds), server.BodyRequests());
    }

    [Fact]
    public async Task GlobalPauseStopsNewRequestsUntilResumed()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { ResponseDelayMs = 15 });
        var post = Small("gpause", 87, parts: 20, size: 40_000);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();
        h.Manager.Pause();
        Assert.True(h.Manager.IsPaused);
        Assert.True(h.Manager.GetStats().Paused);
        Assert.Null(h.Manager.GetStats().AutoPauseReason);

        var job = h.Enqueue("gpause", post);
        await Task.Delay(300);
        Assert.Empty(server.BodyRequests());
        Assert.Equal(JobStatus.Queued, h.Job(job.Id)!.Status);
        Assert.Null(h.Manager.GetStats().Eta);

        h.Manager.Resume();
        Assert.False(h.Manager.IsPaused);
        await h.WaitJobAsync(job.Id, j => j.Files[0].SegmentsDone >= 4, what: "some segments");
        h.Manager.Pause();
        int atPause = server.BodyRequests().Count;
        await h.WaitUntilAsync(() => h.Manager.GetStats().ActiveConnections == 0, what: "the requests in flight");
        await Task.Delay(300);
        // Only the segments taken before the pause are requested after it: at most one per connection.
        Assert.InRange(server.BodyRequests().Count - atPause, 0, 2);
        Assert.False(h.Job(job.Id)!.IsFinished);

        h.Manager.Resume();
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
    }

    [Fact]
    public async Task PausedJobsAreSkippedUntilResumed()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Small("jpause1", 88);
        var second = Small("jpause2", 89);
        var third = Small("jpause3", 90);
        server.Add(first);
        server.Add(second);
        server.Add(third);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });

        var job1 = h.Manager.Enqueue("first", new[] { first.ToDownloadFile() }, h.JobFolder("first"), paused: true);
        var job3 = h.Enqueue("third", third);
        h.Manager.PauseJob(job3.Id);
        var job2 = h.Enqueue("second", second);
        Assert.Equal(JobStatus.Paused, h.Job(job1.Id)!.Status);
        Assert.True(h.Job(job3.Id)!.Paused);
        h.Manager.Start();

        await h.WaitFinishedAsync(job2.Id);
        await Task.Delay(100);
        var requests = server.BodyRequests();
        Assert.DoesNotContain(requests, id => first.MessageIds.Contains(id) || third.MessageIds.Contains(id));
        Assert.Equal(JobStatus.Paused, h.Job(job1.Id)!.Status);
        Assert.Equal(0, h.Manager.GetStats().RemainingBytes); // paused jobs are not remaining work

        h.Manager.ResumeJob(job1.Id);
        h.Manager.ResumeJob(job3.Id);
        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(job1.Id)).Status);
        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(job3.Id)).Status);
        FileAssert.Content(first.Data, h.Job(job1.Id)!.Files[0].OutputPath);
        FileAssert.Content(third.Data, h.Job(job3.Id)!.Files[0].OutputPath);
    }

    [Fact]
    public async Task RemoveJobWithFilesLeavesNothingBehind()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { ResponseDelayMs = 20 });
        var done = Small("remove-done", 91, parts: 2, size: 4_000);
        var slow = Small("remove-slow", 92, parts: 40, size: 80_000);
        server.Add(done);
        server.Add(slow);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();

        var job = h.Enqueue("remove", done, slow);
        string folder = h.JobFolder("remove");
        await h.WaitJobAsync(job.Id, j => j.Files[0].Status == FileStatus.Completed && j.Files[1].SegmentsDone >= 3, what: "partial progress");
        Assert.True(File.Exists(h.Job(job.Id)!.Files[0].OutputPath));
        Assert.True(Directory.Exists(Path.Combine(folder, DownloadManager.IncompleteFolderName)));

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        Assert.Null(h.Job(job.Id));
        Assert.DoesNotContain(slow.Parts[0].MessageId, h.Manager.GetFileStatesByMessageId().Keys);
        await h.WaitUntilAsync(() => !Directory.Exists(folder), what: "the job folder to be deleted");
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Combine("jobs")));
        Assert.Equal(0, h.Manager.GetStats().RemainingBytes);
        h.Manager.RemoveJob(job.Id, deleteFiles: true); // unknown now: ignored
    }

    [Fact]
    public async Task RemoveJobWithoutFilesKeepsFinishedOutput()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { ResponseDelayMs = 20 });
        var done = Small("keep-done", 93, parts: 2, size: 4_000);
        var slow = Small("keep-slow", 94, parts: 40, size: 80_000);
        server.Add(done);
        server.Add(slow);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();

        var job = h.Enqueue("keep", done, slow);
        string folder = h.JobFolder("keep");
        var snapshot = await h.WaitJobAsync(job.Id, j => j.Files[0].Status == FileStatus.Completed && j.Files[1].SegmentsDone >= 3,
            what: "partial progress");
        string output = snapshot.Files[0].OutputPath!;

        h.Manager.RemoveJob(job.Id, deleteFiles: false);
        string incomplete = Path.Combine(folder, DownloadManager.IncompleteFolderName);
        await h.WaitUntilAsync(() => !Directory.Exists(incomplete), what: "the partial files to be deleted");
        FileAssert.Content(done.Data, output);
        Assert.Equal(new[] { output }, Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public async Task RetryJobAfterTheMissingArticlesAppearCompletesTheFile()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Small("retry", 95, parts: 30, size: 150_000);
        int[] missing = { 2, 17, 29 };
        server.Add(post, p => !missing.Contains(post.Parts.IndexOf(p)));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) });
        h.Manager.Start();

        var job = h.Enqueue("retry", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.CompletedWithWarnings, damaged.Status);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        Assert.Equal(3, damaged.SegmentsMissing);

        foreach (int i in missing) server.AddArticle(post.Parts[i].MessageId, post.Parts[i].Body);
        int boundary = server.LogCount;
        h.Manager.RetryJob(job.Id);
        Assert.False(h.Job(job.Id)!.IsFinished);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        var file = done.Files[0];
        Assert.Equal(FileStatus.Completed, file.Status);
        Assert.Equal(0, file.SegmentsMissing);
        Assert.Null(file.Error);
        Assert.Equal(Path.Combine(h.JobFolder("retry"), "retry.bin"), file.OutputPath);
        FileAssert.Content(post.Data, file.OutputPath);
        Assert.Equal(missing.Select(i => post.Parts[i].MessageId).Order(StringComparer.Ordinal),
            server.BodyRequests(boundary).Order(StringComparer.Ordinal));
        Assert.Single(Directory.EnumerateFiles(h.JobFolder("retry")));
    }

    [Fact]
    public async Task RetryJobRestartsASpooledFile()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.UUFile("retry-uu", "retry-uu.bin", "retry-uu.bin", Posts.RandomData(96, 30_000), 4);
        server.Add(post, p => p != post.Parts[2]);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();

        var job = h.Enqueue("retry-uu", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);

        server.AddArticle(post.Parts[2].MessageId, post.Parts[2].Body);
        h.Manager.RetryJob(job.Id);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Completed, done.Files[0].Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.Single(Directory.EnumerateFiles(h.JobFolder("retry-uu")));
    }

    [Fact]
    public async Task AddFilesReopensAFinishedJobAndPostProcessesAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Small("add1", 97);
        var second = Small("add2", 98);
        server.Add(first);
        server.Add(second);
        var post = new FakePostProcessor((_, call) => Ok($"PAR2 OK ({call})"));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("add", first);
        var once = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, once.Status);
        Assert.Equal("PAR2 OK (1)", once.Message);

        Assert.False(h.Manager.AddFiles(Guid.NewGuid(), new[] { second.ToDownloadFile() }));
        Assert.True(h.Manager.AddFiles(job.Id, new[] { second.ToDownloadFile(), first.ToDownloadFile() }));
        var reopened = h.Job(job.Id)!;
        Assert.False(reopened.IsFinished);
        Assert.Null(reopened.CompletedUtc);
        Assert.Equal(2, reopened.FileCount);

        var twice = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, twice.Status);
        Assert.Equal("PAR2 OK (2)", twice.Message);
        Assert.Equal(2, post.Requests.Count);
        Assert.Equal(2, post.Requests[1].Files.Count);
        Assert.Equal(h.JobFolder("add"), post.Requests[1].Folder);
        FileAssert.Content(second.Data, twice.Files[1].OutputPath);
        Assert.Equal(10, server.BodyRequests().Count); // the duplicate file was not added again
    }

    [Fact]
    public async Task ReprocessJobRunsPostProcessingAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var file = Small("reprocess", 99);
        server.Add(file);
        var post = new FakePostProcessor((_, call) => call == 1
            ? new PostProcessResult { Outcome = PostProcessOutcome.Failed, Summary = "Extraction failed: password required" }
            : Ok("Extracted 1 archive"));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("reprocess", file);
        var first = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.CompletedWithWarnings, first.Status);
        Assert.Equal("Extraction failed: password required", first.Message);

        h.Manager.ReprocessJob(job.Id);
        var second = await h.WaitJobAsync(job.Id, j => j.IsFinished && post.Requests.Count == 2, what: "post-processing again");
        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal("Extracted 1 archive", second.Message);
        Assert.Equal(5, server.BodyRequests().Count);
    }

    [Fact]
    public async Task StopAndStartAgainContinuesTheDownload()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { ResponseDelayMs = 20 });
        var post = Small("restart", 100, parts: 24, size: 48_000);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();

        var job = h.Enqueue("restart", post);
        await h.WaitJobAsync(job.Id, j => j.Files[0].SegmentsDone >= 4, what: "progress");
        await h.Manager.StopAsync();
        int requests = server.BodyRequests().Count;
        Assert.False(h.Job(job.Id)!.IsFinished);
        await Task.Delay(200);
        Assert.Equal(requests, server.BodyRequests().Count);

        h.Manager.Start();
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
    }

    [Fact]
    public async Task WriteErrorsPauseAutomaticallyAndResumeContinues()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Small("blocked", 101, parts: 10, size: 30_000);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        string folder = h.JobFolder("blocked");
        Directory.CreateDirectory(folder);
        string blocker = Path.Combine(folder, DownloadManager.IncompleteFolderName);
        File.WriteAllText(blocker, "a file where the incomplete folder should go");
        h.Manager.Start();

        var job = h.Enqueue("blocked", post);
        await h.WaitUntilAsync(() => h.Manager.GetStats().AutoPauseReason is not null, what: "the automatic pause");
        var stats = h.Manager.GetStats();
        Assert.True(stats.Paused);
        Assert.StartsWith("Cannot write to", stats.AutoPauseReason);
        Assert.False(h.Manager.IsPaused);
        await Task.Delay(200);
        var waiting = h.Job(job.Id)!;
        Assert.Equal(0, waiting.SegmentsMissing);
        Assert.Equal(0, waiting.Files[0].SegmentsDone);
        Assert.True(h.Log.Count(LogLevel.Error, "paused automatically") >= 1);

        File.Delete(blocker);
        h.Manager.Resume();
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.Null(h.Manager.GetStats().AutoPauseReason);
    }

    [Fact]
    public async Task EnqueueCopiesAndNormalizesTheFiles()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        var withDuplicates = new DownloadFile
        {
            FileName = "dups.bin",
            Segments = new List<DownloadSegment>
            {
                new() { Number = 2, MessageId = " <b@x> ", Bytes = 200 },
                new() { Number = 1, MessageId = "a@x", Bytes = 100 },
                new() { Number = 3, MessageId = "b@x", Bytes = 300 },
                new() { Number = 4, MessageId = "", Bytes = 400 },
                new() { Number = 5, MessageId = "<c@x>", Bytes = -50 },
            },
        };
        var empty = new DownloadFile { FileName = "empty.bin" };
        var unnamed = new DownloadFile
        {
            Subject = "Some \"quoted\" subject: part 1/1",
            Segments = new List<DownloadSegment> { new() { Number = 1, MessageId = "d@x", Bytes = 10 } },
        };

        var job = h.Manager.Enqueue("normalize", new[] { withDuplicates, empty, unnamed }, h.JobFolder("normalize"), sourceKey: "g\np\nkey");
        var snapshot = h.Job(job.Id)!;
        Assert.Equal(3, snapshot.FileCount);
        Assert.Equal(3, snapshot.Files[0].Segments);
        Assert.Equal(300, snapshot.Files[0].TotalBytes);
        Assert.Equal(FileStatus.Failed, snapshot.Files[1].Status);
        Assert.Equal("No segments", snapshot.Files[1].Error);
        Assert.Equal("Some _quoted_ subject_ part 1_1", snapshot.Files[2].FileName); // a display text, not a path
        Assert.Equal(h.JobFolder("normalize"), snapshot.Folder);
        Assert.Equal("g\np\nkey", job.SourceKey);

        // The caller's objects are untouched.
        Assert.NotSame(withDuplicates, job.Files[0]);
        Assert.Equal(5, withDuplicates.Segments.Count);
        Assert.Equal(" <b@x> ", withDuplicates.Segments[0].MessageId);
        Assert.Equal(FileStatus.Queued, empty.Status);
        Assert.Equal("", unnamed.FileName);

        var states = h.Manager.GetFileStatesByMessageId();
        Assert.Equal(2, states.Count);
        Assert.Equal(FileStatus.Queued, states["a@x"]);
        Assert.Equal(FileStatus.Queued, states["d@x"]);

        var newer = h.Manager.Enqueue("normalize again", new[] { Manual("x.bin", ("e@x", 1)) }, h.JobFolder("again"), sourceKey: "g\np\nkey");
        Assert.Equal(newer.Id, h.Manager.FindJobBySourceKey("g\np\nkey"));
        Assert.Null(h.Manager.FindJobBySourceKey("unknown"));
        Assert.Null(h.Manager.FindJobBySourceKey(""));
    }

    [Fact]
    public async Task DefaultFoldersFollowTheSettings()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        var job = h.Manager.Enqueue("Lumen/Drift - Live", new[] { Manual("a.bin", ("f1@x", 1)) });
        Assert.Equal(Path.Combine(h.Settings.DownloadFolder, "Lumen_Drift - Live"), job.Folder);

        h.Settings.SubfolderPerJob = false;
        var flat = h.Manager.Enqueue("flat", new[] { Manual("b.bin", ("f2@x", 1)) });
        Assert.Equal(Path.GetFullPath(h.Settings.DownloadFolder), flat.Folder);

        Assert.Throws<ArgumentException>(() => h.Manager.Enqueue("bad", new[] { Manual("c.bin", ("f3@x", 1)) }, "C:\\bad\0folder"));
        Assert.Throws<ArgumentNullException>(() => h.Manager.Enqueue("null", null!));
        Assert.Equal(2, h.Manager.GetSnapshot().Count);
    }

    [Fact]
    public async Task Par2VolumesAreHeldBackOnDemand()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        var withIndex = h.Manager.Enqueue("with index", new[]
        {
            Manual("data.rar", ("w1@x", 1000)),
            Manual("set.par2", ("w2@x", 50)),
            Manual("set.vol00+01.par2", ("w3@x", 100)),
            Manual("set.vol01+02.par2", ("w4@x", 200)),
        }, h.JobFolder("with index"));
        var snapshot = h.Job(withIndex.Id)!;
        Assert.Equal(new[] { false, false, true, true }, snapshot.Files.Select(f => f.Paused));
        Assert.Equal(FileStatus.Skipped, snapshot.Files[2].Status);
        Assert.Equal(1050, snapshot.TotalBytes);

        var withoutIndex = h.Manager.Enqueue("no index", new[]
        {
            Manual("data.rar", ("n1@x", 1000)),
            Manual("set.vol03+04.par2", ("n2@x", 400)),
            Manual("set.vol00+01.par2", ("n3@x", 100)),
            Manual("set.vol01+02.par2", ("n4@x", 200)),
        }, h.JobFolder("no index"));
        Assert.Equal(new[] { false, true, false, true }, h.Job(withoutIndex.Id)!.Files.Select(f => f.Paused));

        h.Settings.DownloadPar2VolumesOnDemand = false;
        var all = h.Manager.Enqueue("all", new[] { Manual("set.par2", ("a1@x", 50)), Manual("set.vol00+01.par2", ("a2@x", 100)) },
            h.JobFolder("all"));
        Assert.All(h.Job(all.Id)!.Files, f => Assert.False(f.Paused));
    }

    [Fact]
    public async Task JobWithoutUsableFilesFailsRightAway()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>(), postProcessor: new FakePostProcessor((_, _) => Ok("never")));
        var finished = new List<DownloadJobSnapshot>();
        h.Manager.JobFinished += (_, s) =>
        {
            lock (finished) finished.Add(s);
        };
        var job = h.Manager.Enqueue("nothing", new[] { new DownloadFile { FileName = "a" }, new DownloadFile { FileName = "b" } },
            h.JobFolder("nothing"));
        h.Manager.Start();

        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Failed, done.Status);
        Assert.Equal("No file could be downloaded", done.Message);
        Assert.Empty(((FakePostProcessor)h.PostProcessor!).Requests);
        await h.WaitUntilAsync(() =>
        {
            lock (finished) return finished.Count == 1;
        }, what: "JobFinished");

        h.Manager.ClearFinished();
        Assert.Empty(h.Manager.GetSnapshot());
    }

    [Fact]
    public async Task ClearFinishedKeepsUnfinishedJobs()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Small("clear", 102);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();
        var finished = h.Enqueue("clear", post);
        await h.WaitFinishedAsync(finished.Id);
        var waiting = h.Manager.Enqueue("waiting", new[] { Manual("w.bin", ("never@x", 10)) }, h.JobFolder("waiting"), paused: true);

        h.Manager.ClearFinished();
        Assert.Equal(new[] { waiting.Id }, h.Manager.GetSnapshot().Select(j => j.Id));
        FileAssert.Content(post.Data, Path.Combine(h.JobFolder("clear"), "clear.bin"));
    }

    [Fact]
    public async Task QueueChangedIsCoalesced()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { ResponseDelayMs = 5 });
        var post = Small("events", 103, parts: 40, size: 40_000);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) },
            tune: t => t.QueueChangedInterval = TimeSpan.FromMilliseconds(250));
        var times = new List<long>();
        var watch = Stopwatch.StartNew();
        h.Manager.QueueChanged += (_, _) =>
        {
            lock (times) times.Add(watch.ElapsedMilliseconds);
        };
        h.Manager.Start();

        var job = h.Enqueue("events", post);
        await h.WaitFinishedAsync(job.Id);
        await Task.Delay(400);

        // At most one event per 250 ms (a slow machine only spreads them further apart); without coalescing, the 40
        // segments alone would raise about 40 events while the job downloads.
        long elapsed = watch.ElapsedMilliseconds;
        lock (times)
        {
            Assert.NotEmpty(times);
            Assert.True(times.Count <= elapsed / 200 + 2, $"{times.Count} events in {elapsed} ms, at {string.Join(", ", times)} ms");
        }
    }

    [Fact]
    public async Task RaiseJobFinishedForTestOnlySetsTheStatusAndRaises()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        var raised = new List<DownloadJobSnapshot>();
        h.Manager.JobFinished += (_, s) => raised.Add(s);
        var job = h.Manager.Enqueue("hook", new[] { Manual("h.bin", ("hook@x", 10)) }, h.JobFolder("hook"));

        h.Manager.RaiseJobFinishedForTest(job.Id, JobStatus.CompletedWithWarnings);
        var snapshot = Assert.Single(raised);
        Assert.Equal(JobStatus.CompletedWithWarnings, snapshot.Status);
        Assert.Equal(job.Id, snapshot.Id);
        Assert.Equal(JobStatus.CompletedWithWarnings, h.Job(job.Id)!.Status);
        Assert.Equal(FileStatus.Queued, h.Job(job.Id)!.Files[0].Status);

        h.Manager.RaiseJobFinishedForTest(Guid.NewGuid(), JobStatus.Failed);
        Assert.Single(raised);
    }

    [Fact]
    public async Task DisposeIsIdempotentAndStopsTheManager()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        h.Manager.Start();
        h.Manager.Enqueue("x", new[] { Manual("x.bin", ("dispose@x", 10)) }, h.JobFolder("x"));
        await h.Manager.DisposeAsync();
        await h.Manager.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => h.Manager.Start());
        Assert.Throws<ObjectDisposedException>(() => h.Manager.Enqueue("y", new[] { Manual("y.bin", ("y@x", 1)) }));
        h.Manager.ApplySettings();
        Assert.Single(h.Manager.GetSnapshot());
        await h.Manager.StopAsync();
    }
}
