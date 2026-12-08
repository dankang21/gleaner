using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

public sealed class DownloadPersistenceTests
{
    [Fact]
    public async Task StoppedDownloadResumesInANewManagerWithoutRefetchingDoneSegments()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { ResponseDelayMs = 15 });
        var post = Posts.YEncFile("resume", "resume subject.bin", "resume.bin", Posts.RandomData(110, 240_000), 60);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 3) }, withStore: true);
        h.Manager.Start();

        var job = h.Enqueue("resume", post);
        await h.WaitJobAsync(job.Id, j => j.Files[0].SegmentsDone >= 10, what: "progress");
        await h.Manager.StopAsync(); // cancels the segments in flight
        var stopped = h.Job(job.Id)!;
        Assert.False(stopped.IsFinished);
        Assert.InRange(stopped.Files[0].SegmentsDone, 10, 59);

        var storedJob = Assert.Single(h.Store!.Load());
        Assert.Equal(job.Id, storedJob.Id);
        var storedFile = Assert.Single(storedJob.Files);
        var doneIds = storedFile.Segments.Where(s => s.State == SegmentState.Done).Select(s => s.MessageId).ToHashSet();
        Assert.Equal(stopped.Files[0].SegmentsDone, doneIds.Count);
        Assert.Equal("resume.bin", storedFile.FileName);
        Assert.Equal(post.Data.Length, storedFile.FileSize);
        Assert.True(File.Exists(Path.Combine(h.JobFolder("resume"), "_incomplete", storedFile.Id.ToString("D") + ".part")));

        await h.RestartAsync();
        int boundary = server.LogCount;
        h.Manager.Start();
        var resumed = h.Job(job.Id)!;
        Assert.True(resumed.Files[0].SegmentsDone >= doneIds.Count);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("resume.bin", done.Files[0].FileName);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        var refetched = server.BodyRequests(boundary);
        Assert.DoesNotContain(refetched, doneIds.Contains);
        Assert.Equal(post.MessageIds.Where(id => !doneIds.Contains(id)).Order(StringComparer.Ordinal),
            refetched.Distinct().Order(StringComparer.Ordinal));

        // The finished state is saved too.
        await h.WaitUntilAsync(() => h.Store!.Load().FirstOrDefault()?.Status == JobStatus.Completed, what: "the saved final state");
    }

    [Fact]
    public async Task InterruptedStatesAreResetWhenTheQueueIsLoaded()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var lost = Posts.YEncFile("lost", "lost.bin", "lost.bin", Posts.RandomData(111, 50_000), 5);
        server.Add(lost);
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        string lostFolder = temp.Combine("jobs", "lost");
        string verifyFolder = temp.Combine("jobs", "verify");
        Directory.CreateDirectory(verifyFolder);
        string finishedOutput = Path.Combine(verifyFolder, "done.bin");
        File.WriteAllBytes(finishedOutput, new byte[] { 1, 2, 3 });

        // A file that was downloading: three segments are Done, but its partial file is gone.
        var lostFile = lost.ToDownloadFile();
        lostFile.Status = FileStatus.Downloading;
        lostFile.FileName = "lost.bin";
        lostFile.FileSize = lost.Data.Length;
        for (int i = 0; i < 3; i++)
        {
            var segment = lostFile.Segments[i];
            segment.State = SegmentState.Done;
            segment.DecodedOffset = lost.Parts[i].Offset;
            segment.DecodedSize = lost.Parts[i].Length;
        }
        var verifyFile = new DownloadFile
        {
            FileName = "done.bin",
            Status = FileStatus.Completed,
            OutputPath = finishedOutput,
            Segments = { new DownloadSegment { Number = 1, MessageId = "done@x", Bytes = 3, State = SegmentState.Done } },
        };
        store.Save(new[]
        {
            new DownloadJob { Name = "lost", Folder = lostFolder, Status = JobStatus.Downloading, Files = { lostFile } },
            new DownloadJob { Name = "verify", Folder = verifyFolder, Status = JobStatus.Verifying, Files = { verifyFile } },
        });

        var post = new FakePostProcessor((_, _) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "verified" });
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, withStore: true, postProcessor: post);
        h.Manager.Start();
        var jobs = h.Manager.GetSnapshot();
        Assert.Equal(new[] { "lost", "verify" }, jobs.Select(j => j.Name));
        Assert.True(h.Log.Has("they are downloaded again"), h.Log.ToString());

        var doneLost = await h.WaitFinishedAsync(jobs[0].Id);
        Assert.Equal(JobStatus.Completed, doneLost.Status);
        FileAssert.Content(lost.Data, doneLost.Files[0].OutputPath);
        Assert.Equal(5, server.BodyRequests().Count);

        var doneVerify = await h.WaitFinishedAsync(jobs[1].Id);
        Assert.Equal(JobStatus.Completed, doneVerify.Status);
        Assert.Equal("verified", doneVerify.Message);
        Assert.Contains(post.Requests, r => r.Folder == verifyFolder && r.Files.Contains(finishedOutput));
    }

    [Fact]
    public async Task JobsQueuedBeforeStartNeverOverwriteTheStoredQueue()
    {
        using var temp = new TempFolder();
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var storedId = Guid.NewGuid();
        store.Save(new[]
        {
            new DownloadJob
            {
                Id = storedId,
                Name = "stored",
                Folder = temp.Combine("jobs", "stored"),
                Paused = true,
                Status = JobStatus.Paused,
                Files = { new DownloadFile { FileName = "s.bin", Segments = { new DownloadSegment { Number = 1, MessageId = "s@x", Bytes = 5 } } } },
            },
        });

        await using var h = new Harness(temp, Array.Empty<ServerConfig>(), withStore: true);
        var early = h.Manager.Enqueue("early", new[]
        {
            new DownloadFile { FileName = "e.bin", Segments = { new DownloadSegment { Number = 1, MessageId = "e@x", Bytes = 5 } } },
        }, h.JobFolder("early"), paused: true);
        // A save now (what the save timer would start) leaves the stored queue alone: Start has not read it yet.
        Assert.False(await h.Manager.SaveNowAsync());
        Assert.Equal(new[] { storedId }, store.Load().Select(j => j.Id));

        h.Manager.Start();
        Assert.Equal(new[] { storedId, early.Id }, h.Manager.GetSnapshot().Select(j => j.Id));
        await h.WaitUntilAsync(() => store.Load().Count == 2, what: "the merged queue to be saved");
        Assert.Equal(new[] { storedId, early.Id }, store.Load().Select(j => j.Id));
    }

    [Fact]
    public async Task CorruptQueueFileStartsEmpty()
    {
        using var temp = new TempFolder();
        var paths = new AppPaths(temp.Combine("data"));
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.QueueFile, "{ \"Jobs\": [ { this is not json");
        await using var h = new Harness(temp, Array.Empty<ServerConfig>(), withStore: true);
        h.Manager.Start();
        Assert.Empty(h.Manager.GetSnapshot());

        var job = h.Manager.Enqueue("after", new[]
        {
            new DownloadFile { FileName = "a.bin", Segments = { new DownloadSegment { Number = 1, MessageId = "after@x", Bytes = 5 } } },
        }, h.JobFolder("after"));
        await h.WaitUntilAsync(() => h.Store!.Load().Count == 1, what: "the debounced save");
        Assert.Equal(job.Id, h.Store!.Load()[0].Id);
    }
}
