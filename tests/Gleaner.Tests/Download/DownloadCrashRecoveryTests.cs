using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// Files on disk when the app ended unexpectedly: outputs renamed by a post-processing run the app did not see end
/// (FollowLostOutputs), what "Remove and also delete the downloaded files" deletes (IsSavedOutput), and the restore of
/// a file finished right before the app ended (pending tail, gap in the middle, Retry and AddOrRequeueFiles after the
/// check at the start failed).
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadCrashRecoveryTests
{
    // ---- the pending-tail restore of a complete spool-mode file ---------------------------------------------------

    [Fact]
    public async Task CompleteUUFileFinishedBeforeTheAppEndedIsNotDestroyedWhenItsLastPartIsGoneFromTheServer()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("cr-uu", "cr-uu.bin", "cr-uu.bin", Posts.RandomData(41_001, 6_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("cr-uu", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.True(done.Files[0].Status == FileStatus.Completed, Harness.Describe(done));
            output = done.Files[0].OutputPath!;
        }
        FileAssert.Content(posted.Data, output); // the user has the whole file
        // The app ended right after the file was moved into the job folder; the last save came before its last part.
        MarkUnfinishedInStore(temp, jobId, pendingTail: 1);
        // By the next start the last article is gone from the server (expired, taken down).
        server.SetMissing(new[] { posted.Parts[2].MessageId });

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        // The complete file that was on the disk must not be traded for a damaged one.
        string[] left = Directory.GetFiles(Path.GetDirectoryName(output)!).Select(f => Path.GetFileName(f)).ToArray();
        byte[]? now = File.Exists(output) ? File.ReadAllBytes(output) : null;
        Assert.True(now is not null && now.AsSpan().SequenceEqual(posted.Data),
            $"\"{output}\" held the complete file ({posted.Data.Length} bytes) before the restart; now it "
            + (now is null ? "is gone" : $"holds {now.Length} bytes") + $". The job folder holds [{string.Join(", ", left)}]."
            + Environment.NewLine + Harness.Describe(finished));
    }

    [Fact]
    public async Task RemovingTheJobWithoutItsFilesKeepsTheCompleteUUFileFinishedBeforeTheAppEnded()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("cr-keep", "cr-keep.bin", "cr-keep.bin", Posts.RandomData(41_601, 6_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("cr-keep", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.True(done.Files[0].Status == FileStatus.Completed, Harness.Describe(done));
            output = done.Files[0].OutputPath!;
        }
        FileAssert.Content(posted.Data, output); // the user has the whole file
        // The app ended right after the file was moved into the job folder; the last save came before its last part.
        MarkUnfinishedInStore(temp, jobId, pendingTail: 1);

        // Downloads are paused when the app starts again (no server reachable has the same effect).
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Pause();
        second.Manager.Start();
        await second.WaitUntilAsync(() => second.Log.Has("had not saved all of its parts"), what: "the restore of the file");
        // The user, who has the file, removes the job back in the queue and keeps the downloaded files.
        second.Manager.RemoveJob(jobId, deleteFiles: false);
        await second.Manager.StopAsync(); // waits for the removed job's cleanup

        string folder = Path.GetDirectoryName(output)!;
        string[] left = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).ToArray() : Array.Empty<string>();
        byte[]? now = File.Exists(output) ? File.ReadAllBytes(output) : null;
        Assert.True(now is not null && now.AsSpan().SequenceEqual(posted.Data),
            $"\"{output}\" held the complete file ({posted.Data.Length} bytes) before the restart; after removing the job without "
            + "its files it " + (now is null ? "is gone" : $"holds {now.Length} bytes") + $". The job folder holds [{string.Join(", ", left)}].");
    }

    // ---- a multi-volume set renamed by a run the app did not see end ----------------------------------------------

    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    public async Task VolumesRenamedByARunTheAppDidNotSeeEndAreFollowedAlsoWhenTheSetHasMoreThanSixteenOfThem(int count)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // An obfuscated release: RAR volumes of the same size (all but the last of a set are).
        var volumes = new List<PostedFile>();
        for (int i = 0; i < count; i++)
        {
            string obfuscated = $"{0x5a17c0 + (i * 7919):x8}.bin";
            var volume = Posts.YEncFile($"cr-vol{i}", obfuscated, obfuscated, Posts.RandomData(41_100 + i, 6_000), 2);
            volumes.Add(volume);
            server.Add(volume);
        }
        List<DownloadJob>? storedDuringRun = null;
        var renamed = new List<string>();
        var renaming = new ScriptedRun((request, call) =>
        {
            // PAR2 gives every volume its real name; the stored queue is what the next start finds if the app ends now.
            int n = 0;
            foreach (string file in request.Files.OrderBy(f => f, StringComparer.Ordinal))
            {
                string real = Path.Combine(request.Folder, $"movie.part{++n:00}.rar");
                File.Move(file, real);
                renamed.Add(real);
            }
            storedDuringRun = new QueueStore(new AppPaths(temp.Combine("data"))).Load();
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" };
        });
        Guid jobId;
        await using (var first = new Harness(temp, new[] { server.Config("main", 4) }, withStore: true, postProcessor: renaming))
        {
            first.Manager.Start();
            var job = first.Enqueue("cr-set", volumes.ToArray());
            jobId = job.Id;
            await first.WaitFinishedAsync(job.Id, 60_000);
        }
        Assert.NotNull(storedDuringRun);
        Assert.Equal(count, renamed.Count);
        // The app ended during that run: the next start finds the queue stored before it.
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        store.SaveChanged(storedDuringRun, storedDuringRun.Select(j => j.Id).ToHashSet());

        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var second = new Harness(temp, new[] { server.Config("main", 4) }, withStore: true, postProcessor: post);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId, 60_000);

        int followed = finished.Files.Count(f => f.OutputPath is { } path && renamed.Contains(path, StringComparer.OrdinalIgnoreCase));
        int stale = finished.Files.Count(f => f.OutputPath is { } path && !File.Exists(path));
        Assert.True(followed == count,
            $"{followed} of {count} volumes renamed by the interrupted run were followed; {stale} file(s) still point to a path that "
            + "no longer exists, so post-processing and \"Remove and also delete the downloaded files\" miss them."
            + Environment.NewLine + Harness.Describe(finished));

        // "Remove and also delete the downloaded files" removes the job's volumes.
        second.Manager.RemoveJob(jobId, deleteFiles: true);
        await second.Manager.StopAsync(); // waits for the removed job's cleanup
        Assert.DoesNotContain(renamed, File.Exists);
    }

    // ---- IsSavedOutput: a rebuilt file's name taken by another file -----------------------------------------------

    [Fact]
    public async Task RemovingAJobWithItsFilesKeepsTheUsersFileSavedUnderTheNameOfARebuiltFileRightAfterDeletingIt()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var here = Posts.YEncFile("cr-here", "cr-here.bin", "cr-here.bin", Posts.RandomData(41_201, 20_000), 2);
        var lost = Posts.YEncFile("cr-lost", "notes.txt", "notes.txt", Posts.RandomData(41_202, 30_000), 3);
        server.Add(here); // the other file is on no server: PAR2 rebuilds it
        var post = new FakePostProcessor((request, call) =>
        {
            string rebuilt = Path.Combine(request.Folder, "notes.txt");
            File.WriteAllBytes(rebuilt, lost.Data);
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired", VerifiedFiles = new[] { rebuilt } };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("cr-rebuilt", here, lost);
        var done = await h.WaitFinishedAsync(job.Id);
        string rebuiltOutput = done.Files[1].OutputPath!;
        Assert.True(done.Files[1].Status == FileStatus.Completed && done.CompletedUtc is not null, Harness.Describe(done));

        // Later the user deletes the rebuilt file and saves a file of their own under that name (as in
        // DownloadFollowedOutputTests.RemovingAJobWithItsFilesKeepsAFileCreatedUnderTheNameOfARebuiltFileAfterTheJobFinished,
        // without setting the creation time by hand: NTFS gives a file created under a name deleted moments before the
        // old file's creation time).
        await Task.Delay(2_500); // well after the job finished
        byte[] users = Posts.RandomData(41_203, 12_345);
        File.Delete(rebuiltOutput);
        File.WriteAllBytes(rebuiltOutput, users);
        var created = File.GetCreationTimeUtc(rebuiltOutput);

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        await h.Manager.StopAsync(); // waits for the removed job's cleanup

        Assert.False(File.Exists(done.Files[0].OutputPath), "The job's own file was not deleted.");
        Assert.True(File.Exists(rebuiltOutput),
            $"\"{rebuiltOutput}\" (another {users.Length}-byte file, saved {DateTime.UtcNow - done.CompletedUtc!.Value:g} after the "
            + $"job finished; creation time {created:o}, job completed {done.CompletedUtc:o}) was deleted by removing the job with its files.");
        FileAssert.Content(users, rebuiltOutput);
    }

    // ---- a spool-mode file finished before the app ended whose last save missed a part in the middle --------------

    [Fact]
    public async Task UUFileFinishedBeforeTheAppEndedWithAnUnsavedMiddlePartIsNotDownloadedAgainAsASecondCopy()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("cr-gap", "cr-gap.bin", "cr-gap.bin", Posts.RandomData(41_301, 6_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("cr-gap", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.True(done.Files[0].Status == FileStatus.Completed, Harness.Describe(done));
            output = done.Files[0].OutputPath!;
        }
        // The parts come in over several connections: the last save came after the third part was in, before the
        // second; the app ended right after the file was moved into the job folder.
        MarkUnfinishedInStore(temp, jobId, pendingAt: new[] { 1 });
        int logFrom = server.LogCount;

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        var fetched = server.BodyRequests(logFrom);
        string[] left = Directory.GetFiles(Path.GetDirectoryName(output)!).Select(f => Path.GetFileName(f)).ToArray();
        Assert.True(left.Length == 1 && string.Equals(finished.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase),
            $"\"{Path.GetFileName(output)}\", finished before the app ended with every part the queue recorded, was not found: "
            + $"{fetched.Count} of {posted.Parts.Count} article(s) were downloaded again and the job folder now holds "
            + $"[{string.Join(", ", left)}]." + Environment.NewLine + Harness.Describe(finished));
    }

    // ---- Retry of a file that could not be checked at the start ---------------------------------------------------

    [Fact]
    public async Task RetryingAFileThatCouldNotBeCheckedAtTheStartFetchesItsMissingParts()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cr-retry", "cr-retry.bin", "cr-retry.bin", Posts.RandomData(41_401, 30_000), 3);
        server.Add(posted);
        server.SetMissing(new[] { posted.Parts[1].MessageId }); // not on the server while the job downloads
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("cr-retry", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.True(done.Files[0].Status == FileStatus.Damaged && done.Files[0].SegmentsMissing == 1, Harness.Describe(done));
            output = done.Files[0].OutputPath!;
        }
        // The app ended right after the damaged file was moved into the job folder, before the queue was saved.
        MarkUnfinishedInStore(temp, jobId, allDone: false);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        DownloadJobSnapshot afterStart;
        using (new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.None)) // another program has it open
        {
            second.Manager.Start();
            afterStart = await second.WaitFinishedAsync(jobId);
        }
        Assert.True(afterStart.Files[0].Status == FileStatus.Damaged && afterStart.Files[0].OutputPath is null, Harness.Describe(afterStart));

        // The program is closed and the missing article can be had now (e.g. from a server added since): the user
        // retries, as the file's message says.
        server.ClearMissing();
        int logFrom = server.LogCount;
        second.Manager.RetryJob(jobId);
        var retried = await second.WaitFinishedAsync(jobId);

        var fetched = server.BodyRequests(logFrom);
        Assert.True(retried.Files[0].Status == FileStatus.Completed,
            $"Retry did not fetch the part missing from \"{Path.GetFileName(output)}\" ({fetched.Count} article(s) requested; "
            + $"after the start the file said: {afterStart.Files[0].Error}). " + Harness.Describe(retried));
        FileAssert.Content(posted.Data, retried.Files[0].OutputPath!);
    }

    // ---- picking such a file again (AddOrRequeueFiles) ------------------------------------------------------------

    [Fact]
    public async Task PickingAgainAFileThatCouldNotBeCheckedAtTheStartDoesNotDownloadItAsASecondCopy()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cr-pick", "cr-pick.bin", "cr-pick.bin", Posts.RandomData(41_501, 30_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("cr-pick", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.True(done.Files[0].Status == FileStatus.Completed, Harness.Describe(done));
            output = done.Files[0].OutputPath!;
        }
        // The app ended right after the file was moved into the job folder; the last save came before its last part.
        MarkUnfinishedInStore(temp, jobId, pendingTail: 1);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        DownloadJobSnapshot afterStart;
        using (new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.None)) // another program has it open
        {
            second.Manager.Start();
            afterStart = await second.WaitFinishedAsync(jobId);
        }
        Assert.True(afterStart.Files[0].Status == FileStatus.Damaged && afterStart.Files[0].OutputPath is null, Harness.Describe(afterStart));

        // The program is closed; the user picks the post again (Download on a post the job has: AppSession's
        // AddOrRequeueFiles, "retried the way RetryJob retries it").
        int logFrom = server.LogCount;
        Assert.True(second.Manager.AddOrRequeueFiles(jobId, new[] { posted.ToDownloadFile() }, out _, out int requeued) && requeued == 1);
        var finished = await second.WaitFinishedAsync(jobId);

        var fetched = server.BodyRequests(logFrom);
        string[] left = Directory.GetFiles(Path.GetDirectoryName(output)!).Select(f => Path.GetFileName(f)).ToArray();
        Assert.True(left.Length == 1 && string.Equals(finished.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase),
            $"Picking \"{Path.GetFileName(output)}\" again (the file was in the job folder with every part but the last) made "
            + $"{fetched.Count} BODY request(s) for its {posted.Parts.Count} articles and the job folder now holds "
            + $"[{string.Join(", ", left)}]." + Environment.NewLine + Harness.Describe(finished));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>
    /// What the process leaves when it dies within the save delay after the move into the job folder; with
    /// <paramref name="pendingTail"/> the last save also came before that many of the file's last parts were in.
    /// </summary>
    private static void MarkUnfinishedInStore(TempFolder temp, Guid jobId, int pendingTail = 0, int? onlyFile = null,
        int[]? pendingAt = null, bool allDone = true)
    {
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
        var file = onlyFile is { } index ? job.Files[index] : job.Files.Single();
        if (allDone) Assert.All(file.Segments, s => Assert.Equal(SegmentState.Done, s.State));
        file.Status = FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        var ordered = file.Segments.OrderBy(s => s.Number).ToList();
        foreach (var segment in ordered.TakeLast(pendingTail)) ResetStoredSegment(segment);
        foreach (int k in pendingAt ?? Array.Empty<int>()) ResetStoredSegment(ordered[k]);
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    private static void ResetStoredSegment(DownloadSegment segment)
    {
        segment.State = SegmentState.Pending;
        segment.Attempts = 0;
        segment.MissingOn = null;
        segment.DecodedOffset = -1;
        segment.DecodedSize = 0;
        segment.DecodedCrc = 0;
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
