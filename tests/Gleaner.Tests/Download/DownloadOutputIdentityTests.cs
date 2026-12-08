using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// A file finished right before the app ended is never taken apart (the parts the stored queue lacks are downloaded
/// only to be compared with it), a retry takes back only the file the job saved, post-processing gets only the outputs
/// that are still the job's files, and a file PAR2 made whole is recognised by the length and CRC PAR2 verified.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadOutputIdentityTests
{
    // ---- a file finished before the app ended, with parts the stored queue lacks ------------------------------------

    /// <summary>
    /// The offset-mode variant of the pending-tail case: the last part, gone from the server by the next start, cannot be
    /// compared. The file stays as it was, at its place; it is Completed when the declared CRC of the whole file vouches
    /// for it, else Damaged with a message that says what could not be checked.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileFinishedBeforeTheAppEndedWhoseUnsavedPartIsGoneIsKeptAsItWas(bool wholeFileCrc)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("oid-gone", "oid-gone.bin", "oid-gone.bin", Posts.RandomData(42_001, 30_000), 3, wholeFileCrc);
        server.Add(posted);
        var (jobId, output) = await FinishAsync(temp, server, "oid-gone", posted);
        StoreAsUnfinished(temp, jobId, pendingTail: 1);
        server.SetMissing(new[] { posted.Parts[2].MessageId });

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        var file = finished.Files[0];
        Assert.True(string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(finished));
        FileAssert.Content(posted.Data, output);
        Assert.Equal(new[] { Path.GetFileName(output) }, Directory.GetFiles(Path.GetDirectoryName(output)!).Select(f => Path.GetFileName(f)));
        if (wholeFileCrc)
        {
            Assert.True(file.Status == FileStatus.Completed, Harness.Describe(finished));
        }
        else
        {
            Assert.True(file.Status == FileStatus.Damaged && (file.Error ?? "").Contains("could not be downloaded again to check", StringComparison.Ordinal),
                Harness.Describe(finished));
        }
    }

    /// <summary>
    /// The file in the job folder holds every part the stored queue recorded, but not the part downloaded to compare
    /// with it: it is not this download's file. It is left as it is, and the file is saved again under another name.
    /// </summary>
    [Fact]
    public async Task FileInTheJobFolderThatDoesNotHoldThePartDownloadedToCompareIsLeftAloneAndTheFileIsSavedAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("oid-cmp", "oid-cmp.bin", "oid-cmp.bin", Posts.RandomData(42_101, 30_000), 3);
        server.Add(posted);
        var (jobId, output) = await FinishAsync(temp, server, "oid-cmp", posted);
        // The last part of the file there differs from the one on the server.
        byte[] other = File.ReadAllBytes(output);
        other[^1] ^= 0xFF;
        File.WriteAllBytes(output, other);
        StoreAsUnfinished(temp, jobId, pendingTail: 1);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        FileAssert.Content(other, output);
        var file = finished.Files[0];
        Assert.True(file.Status == FileStatus.Completed && file.OutputPath is not null
            && !string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(finished));
        FileAssert.Content(posted.Data, file.OutputPath);
        Assert.True(second.Log.Has("does not hold the parts"), second.Log.ToString());
    }

    // ---- a retry takes back only the file the job saved -------------------------------------------------------------

    /// <summary>
    /// A retry moved the output back into the incomplete folder and the app ended; by the next start another file was
    /// saved under that name. That file is left as it is, and the retry goes on from the data it had moved: only the
    /// parts it lacks are downloaded, and the file is saved under another name.
    /// </summary>
    [Fact]
    public async Task InterruptedRetryWhoseOutputNameWasTakenMeanwhileGoesOnFromItsOwnData()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("oid-ir", "oid-ir.bin", "oid-ir.bin", Posts.RandomData(42_401, 40_000), 8);
        int[] missing = { 2, 6 };
        server.Add(posted, p => !missing.Contains(posted.Parts.IndexOf(p)));
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        h.Manager.Start();
        var job = h.Enqueue("oid-ir", posted);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.True(damaged.Files[0].Status == FileStatus.Damaged, Harness.Describe(damaged));
        string output = damaged.Files[0].OutputPath!;

        // What RetryJob stores before it touches the disk, then the output moved into the incomplete folder.
        await h.RestartAsync();
        var jobs = h.Store!.Load();
        var stored = jobs.Single(j => j.Id == job.Id);
        stored.Status = JobStatus.Queued;
        stored.PostProcessed = false;
        stored.CompletedUtc = null;
        stored.Message = null;
        var storedFile = stored.Files.Single();
        storedFile.Status = FileStatus.Queued;
        h.Store.Save(jobs);
        string incomplete = Path.Combine(h.JobFolder("oid-ir"), DownloadManager.IncompleteFolderName);
        Directory.CreateDirectory(incomplete);
        File.Move(output, Path.Combine(incomplete, storedFile.Id.ToString("D") + ".part"));
        byte[] users = Posts.RandomData(42_402, 40_000);
        File.WriteAllBytes(output, users);

        foreach (int i in missing) server.AddArticle(posted.Parts[i].MessageId, posted.Parts[i].Body);
        int boundary = server.LogCount;
        h.Manager.Start();
        var done = await h.WaitFinishedAsync(job.Id);

        FileAssert.Content(users, output);
        var file = done.Files[0];
        Assert.True(file.Status == FileStatus.Completed && file.OutputPath is not null
            && !string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(done));
        FileAssert.Content(posted.Data, file.OutputPath);
        Assert.Equal(missing.Select(i => posted.Parts[i].MessageId).Order(StringComparer.Ordinal),
            server.BodyRequests(boundary).Order(StringComparer.Ordinal));
        Assert.True(h.Log.Has("is left as it is"), h.Log.ToString());
    }

    // ---- post-processing gets only the outputs that are still the job's files ---------------------------------------

    [Fact]
    public async Task PostProcessingAgainLeavesOutAnOutputThatNoLongerHoldsTheJobsData()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var a = Posts.YEncFile("oid-pa", "oid-a.bin", "oid-a.bin", Posts.RandomData(42_201, 20_000), 2);
        var b = Posts.YEncFile("oid-pb", "oid-b.bin", "oid-b.bin", Posts.RandomData(42_202, 20_000), 2);
        server.Add(a);
        server.Add(b);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("oid-pp", a, b);
        var done = await h.WaitFinishedAsync(job.Id);
        string outputA = done.Files[0].OutputPath!, outputB = done.Files[1].OutputPath!;
        Assert.Equal(new[] { outputA, outputB }, post.Requests[0].Files);

        // The user saved a file of their own under the second file's name (same length, other content).
        byte[] users = Posts.RandomData(42_203, 20_000);
        File.WriteAllBytes(outputB, users);
        h.Manager.ReprocessJob(job.Id);
        await h.WaitUntilAsync(() => post.Requests.Count == 2, what: "the second run");
        await h.WaitFinishedAsync(job.Id);

        Assert.Equal(new[] { outputA }, post.Requests[1].Files);
        Assert.True(h.Log.Has("is left out of post-processing"), h.Log.ToString());
        FileAssert.Content(users, outputB);
    }

    /// <summary>
    /// A UU file joined without a missing part and repaired by PAR2 in place is still the job's file afterwards: post-processing
    /// it again gets it, and Remove with its files deletes it.
    /// </summary>
    [Fact]
    public async Task JoinedFileRepairedByPar2IsStillTheJobsFileForTheNextRunAndForRemoveWithItsFiles()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("oid-uu", "oid-uu.bin", "oid-uu.bin", Posts.RandomData(42_301, 9_000), 3);
        server.Add(posted, p => p != posted.Parts[1]);
        var post = new FakePostProcessor((request, call) =>
        {
            string path = request.Files.Single();
            if (call == 1) File.WriteAllBytes(path, posted.Data); // repaired in place
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired", VerifiedFiles = new[] { path } };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("oid-uu", posted);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.True(done.Files[0].Status == FileStatus.Completed, Harness.Describe(done));
        string output = done.Files[0].OutputPath!;

        h.Manager.ReprocessJob(job.Id);
        await h.WaitUntilAsync(() => post.Requests.Count == 2, what: "the second run");
        await h.WaitFinishedAsync(job.Id);
        Assert.Equal(new[] { output }, post.Requests[1].Files);

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        await h.Manager.StopAsync(); // waits for the removed job's cleanup
        Assert.False(File.Exists(output), h.Log.ToString());
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static async Task<(Guid JobId, string Output)> FinishAsync(TempFolder temp, TestServer server, string name, PostedFile posted)
    {
        await using var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        first.Manager.Start();
        var job = first.Enqueue(name, posted);
        var done = await first.WaitFinishedAsync(job.Id);
        Assert.True(done.Files[0].Status == FileStatus.Completed, Harness.Describe(done));
        return (job.Id, done.Files[0].OutputPath!);
    }

    /// <summary>
    /// What the process leaves when it dies within the save delay after the move into the job folder, the last save
    /// having come before the last <paramref name="pendingTail"/> parts were in.
    /// </summary>
    private static void StoreAsUnfinished(TempFolder temp, Guid jobId, int pendingTail)
    {
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
        var file = job.Files.Single();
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
}
