using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// Outputs are followed only after a post-processing run that did not report what it moved, a file finished right
/// before the app ended is taken only when it is that download's file, "Remove and also delete the downloaded files"
/// deletes only the files the job saved, and rebuilt files are credited only when it is clear which file they are.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadFollowedOutputTests
{
    // ---- following outputs moved by post-processing --------------------------------------------------------------

    [Fact]
    public async Task OutputTheUserRenamedInTheJobFolderIsNotFollowedWhenTheJobCompletesAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var x = Posts.YEncFile("fol-ren", "fol-ren.bin", "fol-ren.bin", Posts.RandomData(32_001, 30_000), 3);
        var y = Posts.YEncFile("fol-ren-late", "fol-ren-late.bin", "fol-ren-late.bin", Posts.RandomData(32_002, 20_000), 2);
        server.Add(x);
        server.Add(y);
        server.SetMissing(y.MessageIds); // not on the server yet
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("fol-ren", x, y);
        var first = await h.WaitFinishedAsync(job.Id);
        string output = first.Files[0].OutputPath!;
        string renamed = Path.Combine(Path.GetDirectoryName(output)!, "holiday.bin");
        File.Move(output, renamed);

        // The user moved it, not a run: when the job completes again (with a run that succeeds), the queue leaves it alone.
        server.ClearMissing();
        h.Manager.RetryJob(job.Id);
        var retried = await h.WaitJobAsync(job.Id, j => j.IsFinished && j.Files[1].Status == FileStatus.Completed, what: "the retried job to finish");
        Assert.False(SamePath(renamed, retried.Files[0].OutputPath), Harness.Describe(retried));

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        await h.Manager.StopAsync(); // waits for the removed job's cleanup
        Assert.False(File.Exists(retried.Files[1].OutputPath), "The job's own file was not deleted.");
        FileAssert.Content(x.Data, renamed);
    }

    [Fact]
    public async Task FileOlderThanTheJobIsNotTakenForAnOutputMissingAfterTheAppEndedDuringPostProcessing()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("fol-old", "5e6f7a8b.bin", "5e6f7a8b.bin", Posts.RandomData(32_011, 30_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("fol-old", posted);
            jobId = job.Id;
            output = (await first.WaitFinishedAsync(job.Id)).Files[0].OutputPath!;
        }
        // The output is gone; the job folder has a copy of the same data that was there long before the job.
        File.Delete(output);
        string backup = Path.Combine(Path.GetDirectoryName(output)!, "backup.bin");
        File.WriteAllBytes(backup, posted.Data);
        File.SetCreationTimeUtc(backup, DateTime.UtcNow.AddHours(-1));
        MarkRunningInStore(temp, jobId, "Post-processing");

        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);
        Assert.False(SamePath(backup, finished.Files[0].OutputPath), Harness.Describe(finished));

        second.Manager.RemoveJob(jobId, deleteFiles: true);
        await second.Manager.StopAsync();
        FileAssert.Content(posted.Data, backup);
    }

    [Fact]
    public async Task OutputTheUserMovedIntoASubfolderIsNotFollowedAfterTheAppEndedDuringPostProcessing()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("fol-sub", "9c8d7e6f.bin", "9c8d7e6f.bin", Posts.RandomData(32_021, 30_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("fol-sub", posted);
            jobId = job.Id;
            output = (await first.WaitFinishedAsync(job.Id)).Files[0].OutputPath!;
        }
        // PAR2 renames and rebuilds files where they are: a file in a subfolder was put there by the user.
        string filed = Path.Combine(Path.GetDirectoryName(output)!, "kept", "9c8d7e6f.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(filed)!);
        File.Move(output, filed);
        MarkRunningInStore(temp, jobId, "Post-processing");

        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);
        Assert.False(SamePath(filed, finished.Files[0].OutputPath), Harness.Describe(finished));

        second.Manager.RemoveJob(jobId, deleteFiles: true);
        await second.Manager.StopAsync();
        FileAssert.Content(posted.Data, filed);
    }

    [Fact]
    public async Task JobThatWaitedForItsTurnWhenTheAppEndedDoesNotFollowAFileTheUserRenamed()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("fol-wait", "fol-wait.bin", "fol-wait.bin", Posts.RandomData(32_031, 30_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("fol-wait", posted);
            jobId = job.Id;
            output = (await first.WaitFinishedAsync(job.Id)).Files[0].OutputPath!;
        }
        string renamed = Path.Combine(Path.GetDirectoryName(output)!, "renamed by the user.bin");
        File.Move(output, renamed);
        // No run of the job had started: it waited while another job was post-processed.
        MarkRunningInStore(temp, jobId, "Waiting for post-processing");

        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        Assert.False(SamePath(renamed, finished.Files[0].OutputPath), Harness.Describe(finished));
        Assert.DoesNotContain(post.Requests.Single().Files, f => SamePath(renamed, f));
    }

    [Fact]
    public async Task OutputRenamedByARunTheAppDidNotSeeEndIsFollowedFromTheQueueStoredBeforeTheRun()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("fol-mid", "0a1b2c3d.bin", "0a1b2c3d.bin", Posts.RandomData(32_041, 30_000), 3);
        server.Add(posted);
        List<DownloadJob>? storedDuringRun = null;
        string? real = null;
        var renaming = new ScriptedRun((request, call) =>
        {
            // PAR2 gives the file its real name; the stored queue is what the next start finds if the app ends now.
            real = Path.Combine(request.Folder, "movie.mkv");
            File.Move(request.Files.Single(), real);
            storedDuringRun = new QueueStore(new AppPaths(temp.Combine("data"))).Load();
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" };
        });
        Guid jobId;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: renaming))
        {
            first.Manager.Start();
            var job = first.Enqueue("fol-mid", posted);
            jobId = job.Id;
            await first.WaitFinishedAsync(job.Id);
        }
        Assert.NotNull(storedDuringRun);
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        store.SaveChanged(storedDuringRun, storedDuringRun.Select(j => j.Id).ToHashSet());

        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        Assert.True(SamePath(real, finished.Files[0].OutputPath), Harness.Describe(finished));
        Assert.True(SamePath(real, post.Requests.Single().Files.Single()), $"Post-processed: [{string.Join(", ", post.Requests.Single().Files)}]");
    }

    // ---- files finished right before the app ended ------------------------------------------------------------

    [Fact]
    public async Task FileUnderTheNameThatNoLongerHoldsTheDownloadedDataIsLeftAloneAndTheFileDownloadedAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("fol-edit", "fol-edit.bin", "fol-edit.bin", Posts.RandomData(32_051, 30_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("fol-edit", posted);
            jobId = job.Id;
            output = (await first.WaitFinishedAsync(job.Id)).Files[0].OutputPath!;
        }
        MarkUnfinishedInStore(temp, jobId);
        // The file under its name was changed since (by the user, or it is another file of that name).
        byte[] edited = posted.Data.ToArray();
        edited[20_000] ^= 0xFF;
        File.WriteAllBytes(output, edited);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        int boundary = server.LogCount;
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        Assert.True(finished.Files[0].Status == FileStatus.Completed && !SamePath(output, finished.Files[0].OutputPath), Harness.Describe(finished));
        FileAssert.Content(posted.Data, finished.Files[0].OutputPath);
        FileAssert.Content(edited, output);
        Assert.Equal(3, server.BodyRequests(boundary).Count);
    }

    [Fact]
    public async Task UUFileMovedIntoPlaceBeforeTheQueueSavedItsLastPartGetsOnlyThatPartAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("fol-uu", "fol-uu.bin", "fol-uu.bin", Posts.RandomData(32_091, 6_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("fol-uu", posted);
            jobId = job.Id;
            output = (await first.WaitFinishedAsync(job.Id)).Files[0].OutputPath!;
        }
        // The last save came before the last part was in; the file (its size is not known from UU) was finished since.
        MarkUnfinishedInStore(temp, jobId, pendingTail: 1);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        int boundary = server.LogCount;
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        Assert.Equal(new[] { posted.Parts[2].MessageId }, server.BodyRequests(boundary));
        Assert.True(finished.Files[0].Status == FileStatus.Completed && SamePath(output, finished.Files[0].OutputPath), Harness.Describe(finished));
        FileAssert.Content(posted.Data, output);
        Assert.Equal(new[] { "fol-uu.bin" }, Directory.GetFiles(Path.GetDirectoryName(output)!).Select(f => Path.GetFileName(f)));
    }

    // ---- "Remove and also delete the downloaded files" ------------------------------------------------------------

    [Fact]
    public async Task RemovingAJobWithItsFilesKeepsAFileSavedUnderTheNameOfItsOutputSince()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var kept = Posts.YEncFile("fol-keep", "fol-keep.bin", "fol-keep.bin", Posts.RandomData(32_061, 30_000), 3);
        var gone = Posts.YEncFile("fol-gone", "fol-gone.bin", "fol-gone.bin", Posts.RandomData(32_062, 20_000), 2);
        server.Add(kept);
        server.Add(gone);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();

        var job = h.Enqueue("fol-keep", kept, gone);
        var done = await h.WaitFinishedAsync(job.Id);
        string keptOutput = done.Files[0].OutputPath!;
        byte[] users = Posts.RandomData(32_063, 30_000);
        File.WriteAllBytes(keptOutput, users); // the user saved another file under that name

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        await h.Manager.StopAsync(); // waits for the removed job's cleanup

        Assert.False(File.Exists(done.Files[1].OutputPath), "The job's own file was not deleted.");
        FileAssert.Content(users, keptOutput);
        Assert.Equal(1, h.Log.Count(LogLevel.Warning, "was not deleted"));
    }

    [Fact]
    public async Task RemovingAJobWithItsFilesKeepsAFileCreatedUnderTheNameOfARebuiltFileAfterTheJobFinished()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var here = Posts.YEncFile("fol-here", "fol-here.bin", "fol-here.bin", Posts.RandomData(32_071, 20_000), 2);
        var lost = Posts.YEncFile("fol-lost", "fol-lost.bin", "fol-lost.bin", Posts.RandomData(32_072, 30_000), 3);
        server.Add(here); // the other file is on no server: PAR2 rebuilds it
        var post = new FakePostProcessor((request, call) =>
        {
            string rebuilt = Path.Combine(request.Folder, "fol-lost.bin");
            File.WriteAllBytes(rebuilt, lost.Data);
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired", VerifiedFiles = new[] { rebuilt } };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("fol-rebuilt", here, lost);
        var done = await h.WaitFinishedAsync(job.Id);
        string rebuiltOutput = done.Files[1].OutputPath!;
        Assert.True(done.Files[1].Status == FileStatus.Completed && done.CompletedUtc is not null, Harness.Describe(done));
        // Later the user saves another file under that name (a new file, created after the job finished).
        byte[] users = Posts.RandomData(32_073, lost.Data.Length);
        File.Delete(rebuiltOutput);
        File.WriteAllBytes(rebuiltOutput, users);
        File.SetCreationTimeUtc(rebuiltOutput, done.CompletedUtc!.Value.AddMinutes(1));

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        await h.Manager.StopAsync();

        Assert.False(File.Exists(done.Files[0].OutputPath), "The job's own file was not deleted.");
        FileAssert.Content(users, rebuiltOutput);
    }

    // ---- files PAR2 rebuilt under names the queue does not know ------------------------------------------------

    [Fact]
    public async Task EqualSizedFilesThatPar2RebuiltAllOfAreAllCompleted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // Two obfuscated volumes of one set, of the same size, on no server; PAR2 rebuilds both under their real names.
        byte[] r00 = Posts.RandomData(32_081, 30_000);
        byte[] r01 = Posts.RandomData(32_082, 30_000);
        var x = Posts.YEncFile("fol-eq-x", "1f2e3d4c.bin", "1f2e3d4c.bin", r00, 3);
        var y = Posts.YEncFile("fol-eq-y", "5b6a7988.bin", "5b6a7988.bin", r01, 3);
        var index = Posts.YEncFile("fol-eq-idx", "movie.par2", "movie.par2", Posts.RandomData(32_083, 2_000), 1);
        server.Add(index);
        var post = new FakePostProcessor((request, call) =>
        {
            string first = Path.Combine(request.Folder, "movie.r00");
            string second = Path.Combine(request.Folder, "movie.r01");
            File.WriteAllBytes(first, r00);
            File.WriteAllBytes(second, r01);
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired 2 files", VerifiedFiles = new[] { first, second } };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("fol-eq", x, y, index);
        var done = await h.WaitFinishedAsync(job.Id);

        // Which of the two is which cannot be told, but both are the job's files and both were rebuilt.
        var volumes = done.Files.Where(f => f.FileName != "movie.par2").ToList();
        Assert.True(volumes.All(f => f.Status == FileStatus.Completed), Harness.Describe(done));
        var outputs = volumes.Select(f => Path.GetFileName(f.OutputPath)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "movie.r00", "movie.r01" }, outputs);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static bool SamePath(string? expected, string? actual) =>
        expected is not null && actual is not null
        && string.Equals(Path.GetFullPath(expected), Path.GetFullPath(actual), StringComparison.OrdinalIgnoreCase);

    /// <summary>The stored queue as the app left it when it ended while the finished job was being post-processed.</summary>
    private static void MarkRunningInStore(TempFolder temp, Guid jobId, string message)
    {
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Verifying;
        job.Message = message;
        job.CompletedUtc = null;
        job.PostProcessed = false;
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    /// <summary>
    /// What the process leaves when it dies within the save delay after the move into the job folder; with
    /// <paramref name="pendingTail"/> the last save also came before that many of the file's last parts were in.
    /// </summary>
    private static void MarkUnfinishedInStore(TempFolder temp, Guid jobId, int pendingTail = 0)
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

    /// <summary>A post-processor whose runs are a synchronous script (call number from 1).</summary>
    private sealed class ScriptedRun : IPostProcessor
    {
        private readonly Func<PostProcessRequest, int, PostProcessResult> _run;
        private int _calls;

        public ScriptedRun(Func<PostProcessRequest, int, PostProcessResult> run) => _run = run;

        public Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct) =>
            Task.FromResult(_run(request, Interlocked.Increment(ref _calls)));
    }
}
