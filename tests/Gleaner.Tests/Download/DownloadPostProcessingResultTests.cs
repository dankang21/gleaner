using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

/// <summary>
/// What the download manager takes from post-processing: files PAR2 verified or rebuilt in a run whose result is not
/// the job's result, files rebuilt under names the queue does not know, outputs moved without a report, and the name a
/// retried file is kept under; also the queue states of a file held by several jobs, the warnings of a flaky server,
/// and files finished right before the app ended.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadPostProcessingResultTests
{
    // ---- queue states of a file that more than one job holds -------------------------------------------------

    [Fact]
    public async Task FileOfAFailedJobQueuedAgainAtTheTopIsReportedQueuedThenCompleted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("ppr-rank", "rank.bin", "rank.bin", Posts.RandomData(9701, 20_000), 2);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();
        // Not on the server yet: the first job fails.
        var failed = h.Enqueue("ppr-rank", post);
        Assert.Equal(FileStatus.Failed, (await h.WaitFinishedAsync(failed.Id)).Files[0].Status);
        string id = post.Parts[0].MessageId;

        // It is posted again; downloading is paused, the new job waits at the top, the failed one stays behind it.
        server.Add(post);
        h.Manager.Pause();
        var again = h.Manager.Enqueue("ppr-rank again", new[] { post.ToDownloadFile() }, h.JobFolder("ppr-rank again"), top: true);
        Assert.Equal(again.Id, h.Manager.GetSnapshot()[0].Id);
        Assert.Equal(FileStatus.Queued, h.Manager.GetFileStatesByMessageId()[id]);

        h.Manager.Resume();
        var done = await h.WaitFinishedAsync(again.Id);
        Assert.Equal(FileStatus.Completed, done.Files[0].Status);
        // The failed job is still in the queue (until Clear Finished): the file is downloaded, whatever the order.
        Assert.Equal(FileStatus.Completed, h.Manager.GetFileStatesByMessageId()[id]);
    }

    // ---- a server that keeps dropping connections between good answers --------------------------------------

    [Fact]
    public async Task ServerThatKeepsDroppingConnectionsWarnsOncePerIntervalAndCountsTheQuietFailures()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { DropAfterBodies = 2 });
        var first = Posts.YEncFile("ppr-drop1", "drop1.bin", "drop1.bin", Posts.RandomData(9711, 24_000), 12);
        var second = Posts.YEncFile("ppr-drop2", "drop2.bin", "drop2.bin", Posts.RandomData(9712, 12_000), 6);
        server.Add(first);
        server.Add(second);
        long later = 0;
        await using var h = new Harness(temp, new[] { server.Config("main", 1) },
            tune: t => t.Clock = () => MonotonicClock.Now() + Interlocked.Read(ref later));
        h.Manager.Start();

        var job = h.Enqueue("ppr-drop1", first);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(first.Data, done.Files[0].OutputPath);
        int drops = server.BodyRequests().Count - first.Parts.Count;
        Assert.True(drops >= 3, $"The server dropped only {drops} connections; the test needs a few.");
        int quiet = h.Log.Entries.Count(e => e.Level == LogLevel.Debug && IsTransientFailure(e));
        Assert.True(h.Log.Entries.Count(e => e.Level == LogLevel.Warning && IsTransientFailure(e)) == 1 && quiet == drops - 1,
            $"{drops} drops:{Environment.NewLine}{h.Log}");

        // Ten minutes later the server still drops connections: one more warning, which says how many were not warned about.
        Interlocked.Add(ref later, TimeSpan.FromMinutes(11).Ticks);
        var next = h.Enqueue("ppr-drop2", second);
        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(next.Id)).Status);
        var warnings = h.Log.Entries.Where(e => e.Level == LogLevel.Warning && IsTransientFailure(e)).ToList();
        Assert.True(warnings.Count == 2 && warnings[1].Message.Contains($"({quiet} more failure(s)", StringComparison.Ordinal), h.Log.ToString());
    }

    /// <summary>A transient failure of a server as the download manager logs it (a segment or a connection).</summary>
    private static bool IsTransientFailure(CapturedLog entry) =>
        entry.Source == "Download"
        && (entry.Message.Contains("\" failed: ", StringComparison.Ordinal)
            || entry.Message.StartsWith("Cannot get a connection to ", StringComparison.Ordinal));

    // ---- what a run reports that is not the job's result -----------------------------------------------------

    [Fact]
    public async Task FileRebuiltInARunThatAlsoAskedForRecoveryBlocksStaysCompleted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] data = Posts.RandomData(9771, 20_000);
        var lost = Posts.YEncFile("ppr-need", "set.bin", "set.bin", data, 2); // never on the server
        var index = Posts.YEncFile("ppr-need-idx", "set.par2", "set.par2", Posts.RandomData(9772, 2_000), 1);
        var volume = Posts.YEncFile("ppr-need-vol", "set.vol00+01.par2", "set.vol00+01.par2", Posts.RandomData(9773, 4_000), 1);
        server.Add(index);
        server.Add(volume);
        var post = new FakePostProcessor((request, call) =>
        {
            string rebuilt = Path.Combine(request.Folder, "set.bin");
            if (call > 1)
            {
                // The next run does not report set.bin: it is no file of the job to it (the queue had no output for it).
                return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired", VerifiedFiles = Array.Empty<string>() };
            }
            // One set was rebuilt (set.bin is whole now); another needs a block of the held-back volume.
            File.WriteAllBytes(rebuilt, data);
            return new PostProcessResult
            {
                Outcome = PostProcessOutcome.NeedRecoveryBlocks,
                AdditionalBlocksNeeded = 1,
                Summary = "Need 1 more recovery block",
                VerifiedFiles = new[] { rebuilt },
            };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ppr-need", lost, index, volume);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(2, post.Requests.Count);
        var file = done.Files.Single(f => f.FileName == "set.bin");
        Assert.True(file.Status == FileStatus.Completed && done.Status == JobStatus.Completed, Harness.Describe(done));
        FileAssert.Content(data, file.OutputPath);
    }

    [Fact]
    public async Task WhatAStoppedRunReportsStaysDone()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] data = Posts.RandomData(9791, 20_000);
        var lost = Posts.YEncFile("ppr-partial", "part.bin", "part.bin", data, 2); // never on the server
        var index = Posts.YEncFile("ppr-partial-idx", "part.par2", "part.par2", Posts.RandomData(9792, 2_000), 1);
        server.Add(index);
        var rebuiltNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var post = new ScriptedPostProcessor(async (request, call, ct) =>
        {
            if (call > 1) return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done", VerifiedFiles = Array.Empty<string>() };
            string rebuilt = Path.Combine(request.Folder, "part.bin");
            File.WriteAllBytes(rebuilt, data);
            rebuiltNow.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct); // extracting...
            }
            catch (OperationCanceledException ex)
            {
                throw new PostProcessCanceledException(new PostProcessResult { VerifiedFiles = new[] { rebuilt } }, ex, ct);
            }
            return new PostProcessResult();
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ppr-partial", lost, index);
        await rebuiltNow.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await h.Manager.StopAsync();
        h.Manager.Start();
        var done = await h.WaitFinishedAsync(job.Id);

        var file = done.Files.Single(f => f.FileName == "part.bin");
        Assert.True(file.Status == FileStatus.Completed && done.Status == JobStatus.Completed, Harness.Describe(done));
    }

    // ---- files PAR2 rebuilt under names the queue does not know ------------------------------------------------

    [Fact]
    public async Task FilesRebuiltUnderTheirRealNamesAreMatchedWithTheObfuscatedOnesBySize()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] small = Posts.RandomData(9781, 30_000);
        byte[] large = Posts.RandomData(9782, 60_000);
        var a = Posts.YEncFile("ppr-obf-a", "0a1b2c3d.bin", "0a1b2c3d.bin", small, 3); // never on the server
        var b = Posts.YEncFile("ppr-obf-b", "4e5f6a7b.bin", "4e5f6a7b.bin", large, 6); // never on the server
        var index = Posts.YEncFile("ppr-obf-idx", "movie.par2", "movie.par2", Posts.RandomData(9783, 2_000), 1);
        server.Add(index);
        var post = new FakePostProcessor((request, call) =>
        {
            string cd1 = Path.Combine(request.Folder, "movie.cd1.bin");
            string cd2 = Path.Combine(request.Folder, "movie.cd2.bin");
            File.WriteAllBytes(cd1, large);
            File.WriteAllBytes(cd2, small);
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired", VerifiedFiles = new[] { cd1, cd2 } };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ppr-obf", a, b, index);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.True(done.Status == JobStatus.Completed, Harness.Describe(done));
        Assert.Equal("movie.cd2.bin", Path.GetFileName(done.Files.Single(f => f.FileName == "0a1b2c3d.bin").OutputPath));
        Assert.Equal("movie.cd1.bin", Path.GetFileName(done.Files.Single(f => f.FileName == "4e5f6a7b.bin").OutputPath));
    }

    [Fact]
    public async Task OnlyDataFilesCountAsProblemsOncePar2VerifiedTheJob()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var notes = Posts.YEncFile("ppr-cnt", "notes.bin", "notes.bin", Posts.RandomData(9801, 20_000), 2);
        var covered = Posts.YEncFile("ppr-cnt-set", "covered.bin", "covered.bin", Posts.RandomData(9803, 20_000), 2);
        var index = Posts.YEncFile("ppr-cnt-idx", "notes.par2", "notes.par2", Posts.RandomData(9802, 4_000), 2);
        // Both lost an article: a data file no PAR2 set describes, and the index.
        server.Add(notes, p => p != notes.Parts[1]);
        server.Add(covered);
        server.Add(index, p => p != index.Parts[1]);
        // PAR2 verified the data file its set describes.
        var post = new FakePostProcessor((request, call) => new PostProcessResult
        {
            Outcome = PostProcessOutcome.Success,
            Summary = "PAR2 OK",
            VerifiedFiles = request.Files.Where(f => Path.GetFileName(f) == "covered.bin").ToArray(),
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ppr-cnt", notes, covered, index);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        Assert.Equal("PAR2 OK; 1 damaged file(s)", done.Message);
    }

    // ---- outputs moved by post-processing without a report -----------------------------------------------------

    [Fact]
    public async Task OutputRenamedByAPostProcessorThatThenFailsIsFollowed()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("ppr-throw", "d1e2f3a4.bin", "d1e2f3a4.bin", Posts.RandomData(9721, 30_000), 3);
        server.Add(posted);
        var post = new ScriptedPostProcessor(async (request, call, ct) =>
        {
            File.Move(request.Files.Single(), Path.Combine(request.Folder, "movie.mkv"));
            await Task.Yield();
            throw new InvalidOperationException("the external tool crashed");
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ppr-throw", posted);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        Assert.Contains("the external tool crashed", done.Message, StringComparison.Ordinal);
        Assert.True(SamePath(Path.Combine(h.JobFolder("ppr-throw"), "movie.mkv"), done.Files[0].OutputPath), Harness.Describe(done));
        FileAssert.Content(posted.Data, done.Files[0].OutputPath);
    }

    [Fact]
    public async Task FileWrittenAnewUnderItsRealNameBeforeTheJobWasRemovedIsDeletedWithIt()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("ppr-anew", "e5f6a7b8.bin", "e5f6a7b8.bin", Posts.RandomData(9731, 40_000), 4);
        server.Add(posted);
        var written = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var post = new ScriptedPostProcessor(async (request, call, ct) =>
        {
            // A repair writes the file anew under its PAR2 name (a new file: another creation time) and deletes the copy.
            string from = request.Files.Single();
            string to = Path.Combine(request.Folder, "movie.mkv");
            File.WriteAllBytes(to, File.ReadAllBytes(from));
            File.Delete(from);
            written.TrySetResult(to);
            await Task.Delay(Timeout.Infinite, ct); // extracting...
            return new PostProcessResult();
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ppr-anew", posted);
        string real = await written.Task.WaitAsync(TimeSpan.FromSeconds(30));
        h.Manager.RemoveJob(job.Id, deleteFiles: true);

        await h.WaitUntilAsync(() => !File.Exists(real), 10_000, "the file written under the real name to be deleted with the job");
    }

    [Fact]
    public async Task OutputRenamedRightBeforeTheAppEndedIsFoundWhenPostProcessingRunsAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("ppr-crash", "9a8b7c6d.bin", "9a8b7c6d.bin", Posts.RandomData(9741, 30_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("ppr-crash", posted);
            var done = await first.WaitFinishedAsync(job.Id);
            jobId = job.Id;
            output = done.Files[0].OutputPath!;
        }

        // The app ended while post-processing ran, right after PAR2 had given the file its real name.
        string real = Path.Combine(Path.GetDirectoryName(output)!, "movie.mkv");
        File.Move(output, real);
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var storedJob = stored.Single();
        storedJob.Status = JobStatus.Verifying;
        storedJob.CompletedUtc = null;
        storedJob.Message = null;
        storedJob.PostProcessed = false;
        store.Save(stored);

        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        var files = post.Requests.Single().Files;
        Assert.True(files.Count == 1 && SamePath(real, files[0]), $"Post-processed: [{string.Join(", ", files)}]");
        Assert.True(finished.Status == JobStatus.Completed && SamePath(real, finished.Files[0].OutputPath), Harness.Describe(finished));
    }

    // ---- files finished right before the app ended ------------------------------------------------------------

    [Fact]
    public async Task UUFileFinishedBeforeACrashIsKeptWhereItIsWhenItsOutputIsInUse()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.UUFile("ppr-uu", "ppr-uu.bin", "ppr-uu.bin", Posts.RandomData(9751, 6_000), 3);
        server.Add(post);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("ppr-uu", post);
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.Equal(FileStatus.Completed, done.Files[0].Status);
            jobId = job.Id;
            output = done.Files[0].OutputPath!;
        }
        MarkUnfinishedInStore(temp, jobId);

        int boundary = server.LogCount;
        DownloadJobSnapshot finished;
        using (var player = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
            second.Manager.Start();
            finished = await second.WaitFinishedAsync(jobId);
        }

        FileAssert.Content(post.Data, output);
        Assert.Empty(server.BodyRequests(boundary));
        Assert.True(finished.Files[0].Status == FileStatus.Completed && finished.Status == JobStatus.Completed
            && SamePath(output, finished.Files[0].OutputPath), Harness.Describe(finished));
    }

    [Fact]
    public async Task CrashRecoveryNeverTakesAnotherJobsOutputOfTheSameName()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("ppr-twice", "twice.bin", "twice.bin", Posts.RandomData(9761, 30_000), 3);
        server.Add(post);
        string folder = temp.Combine("jobs", "shared");
        Guid firstId, secondId;
        string firstOutput, secondOutput;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            // The same post downloaded twice into one folder: the second copy gets a unique name.
            var a = first.Manager.Enqueue("twice a", new[] { post.ToDownloadFile() }, folder);
            firstOutput = (await first.WaitFinishedAsync(a.Id)).Files[0].OutputPath!;
            var b = first.Manager.Enqueue("twice b", new[] { post.ToDownloadFile() }, folder);
            secondOutput = (await first.WaitFinishedAsync(b.Id)).Files[0].OutputPath!;
            Assert.NotEqual(firstOutput, secondOutput, StringComparer.OrdinalIgnoreCase);
            firstId = a.Id;
            secondId = b.Id;
        }
        // The app ended right after the second copy was moved into the folder: the plain name holds the same data, but it
        // is the first job's file.
        MarkUnfinishedInStore(temp, secondId);

        int boundary = server.LogCount;
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(secondId);

        Assert.Empty(server.BodyRequests(boundary));
        Assert.True(finished.Status == JobStatus.Completed && SamePath(secondOutput, finished.Files[0].OutputPath), Harness.Describe(finished));
        Assert.True(SamePath(firstOutput, second.Job(firstId)!.Files[0].OutputPath), Harness.Describe(second.Job(firstId)));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        FileAssert.Content(post.Data, firstOutput);
        FileAssert.Content(post.Data, secondOutput);
    }

    // ---- the name a retried file is kept under ----------------------------------------------------------------

    [Fact]
    public async Task AfterARestartRemovingAJobWhoseRetryTookBackARenamedFileKeepsItUnderTheNameTheUserHad()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("ppr-ren", "b1c2d3e4.bin", "b1c2d3e4.bin", Posts.RandomData(9811, 40_000), 4);
        server.Add(posted, p => p != posted.Parts[2]);
        string? real = null;
        var post = new FakePostProcessor((request, call) =>
        {
            if (call > 1) return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" };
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
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ppr-ren", posted);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        byte[] downloaded = File.ReadAllBytes(real!);

        // The user retries the damaged job (the job is paused), the app is closed and started again, and then the user
        // removes the job and keeps its files.
        h.Manager.PauseJob(job.Id);
        h.Manager.RetryJob(job.Id);
        await h.WaitJobAsync(job.Id, j => j.Files[0].OutputPath is null, what: "the retry to take the data back");
        await h.RestartAsync();
        h.Manager.Start();
        await h.WaitJobAsync(job.Id, j => true, what: "the stored job");
        h.Manager.RemoveJob(job.Id, deleteFiles: false);

        string folder = h.JobFolder("ppr-ren");
        await h.WaitUntilAsync(() => !Directory.Exists(Path.Combine(folder, "_incomplete")), 10_000, "the removed job's cleanup");
        string[] left = Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).ToArray();
        Assert.True(File.Exists(real) && File.ReadAllBytes(real!).AsSpan().SequenceEqual(downloaded),
            $"The job folder holds [{string.Join(", ", left)}]");
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static bool SamePath(string? expected, string? actual) =>
        expected is not null && actual is not null
        && string.Equals(Path.GetFullPath(expected), Path.GetFullPath(actual), StringComparison.OrdinalIgnoreCase);

    /// <summary>What the process leaves when it dies within the save delay after the move into the job folder.</summary>
    private static void MarkUnfinishedInStore(TempFolder temp, Guid jobId)
    {
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
        var file = job.Files.Single();
        Assert.All(file.Segments, s => Assert.Equal(SegmentState.Done, s.State));
        file.Status = FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        store.Save(stored);
    }

    /// <summary>A post-processor whose every run is a script (call number from 1).</summary>
    private sealed class ScriptedPostProcessor : IPostProcessor
    {
        private readonly Func<PostProcessRequest, int, CancellationToken, Task<PostProcessResult>> _run;
        private int _calls;

        public ScriptedPostProcessor(Func<PostProcessRequest, int, CancellationToken, Task<PostProcessResult>> run) => _run = run;

        public Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct)
        {
            status?.Report("Verifying");
            return _run(request, Interlocked.Increment(ref _calls), ct);
        }
    }
}
