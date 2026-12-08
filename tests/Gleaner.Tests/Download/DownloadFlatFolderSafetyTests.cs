using Gleaner.Core.Download;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Download;

/// <summary>
/// What the queue treats as a job's output (and so deletes with "Remove and also delete the downloaded files") is a
/// file the job saved there, never another file found elsewhere in the download folder, such as another job's copy or
/// a file renamed into a folder of its own.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadFlatFolderSafetyTests
{
    [Fact]
    public async Task RetryOfAFlatJobNeverTakesOverAnotherJobsFileSoRemoveWithDeleteKeepsIt()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var x = Posts.YEncFile("flt-x", "flt-x.bin", "flt-x.bin", Posts.RandomData(31_001, 30_000), 3);
        var y = Posts.YEncFile("flt-y", "flt-y.bin", "flt-y.bin", Posts.RandomData(31_002, 20_000), 2);
        var z = Posts.YEncFile("flt-z", "flt-z.bin", "flt-z.bin", Posts.RandomData(31_003, 10_000), 2);
        server.Add(x);
        server.Add(z);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();
        string downloads = h.Settings.DownloadFolder;

        // An earlier job saved the file in a folder of its own; the user cleared it from the queue (its files are kept).
        string setFolder = Path.Combine(downloads, "Holiday set");
        var earlier = h.Manager.Enqueue("Holiday set", new[] { x.ToDownloadFile() }, setFolder);
        var earlierDone = await h.WaitFinishedAsync(earlier.Id);
        string usersCopy = earlierDone.Files[0].OutputPath!;
        FileAssert.Content(x.Data, usersCopy);
        await h.WaitUntilAsync(() =>
        {
            h.Manager.ClearFinished();
            return h.Job(earlier.Id) is null;
        }, 10_000, "Clear Finished to remove the earlier job");

        // Single files are saved flat in the download folder: the same file again, and one that is not on the server yet.
        var flat = h.Manager.Enqueue("flt-x.bin", new[] { x.ToDownloadFile(), y.ToDownloadFile(), z.ToDownloadFile() }, downloads);
        var flatDone = await h.WaitFinishedAsync(flat.Id);
        Assert.True(flatDone.Status == JobStatus.CompletedWithWarnings, Harness.Describe(flatDone));
        string duplicate = flatDone.Files[0].OutputPath!;
        string witness = flatDone.Files[2].OutputPath!;
        FileAssert.Content(x.Data, duplicate);
        Assert.NotEqual(Path.GetFullPath(usersCopy), Path.GetFullPath(duplicate), StringComparer.OrdinalIgnoreCase);

        // The user deletes the second copy (they have the file already), and retries the job once the missing file is there.
        File.Delete(duplicate);
        server.Add(y);
        h.Manager.RetryJob(flat.Id);
        var retried = await h.WaitJobAsync(flat.Id, j => j.IsFinished && j.Files[1].Status == FileStatus.Completed, what: "the retried job to finish");
        string afterRetry = Harness.Describe(retried);

        // Removing the flat job with its downloaded files: the earlier job's file is not one of them.
        h.Manager.RemoveJob(flat.Id, deleteFiles: true);
        await h.Manager.StopAsync(); // waits for the removed job's cleanup
        Assert.False(File.Exists(witness), $"The flat job's own file \"{witness}\" was not deleted.");
        Assert.True(File.Exists(usersCopy),
            $"\"{usersCopy}\" (the earlier job's file, kept by the user) was deleted by removing the flat job with its files."
            + $"{Environment.NewLine}After the retry: {afterRetry}{Environment.NewLine}Log:{Environment.NewLine}{h.Log}");
    }

    [Fact]
    public async Task RetryOfAFlatJobDoesNotFollowAFileTheUserRenamedIntoAFolderOfTheirOwn()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var x = Posts.YEncFile("flt-mv", "flt-mv.bin", "flt-mv.bin", Posts.RandomData(31_011, 30_000), 3);
        var y = Posts.YEncFile("flt-mv-late", "flt-mv-late.bin", "flt-mv-late.bin", Posts.RandomData(31_012, 20_000), 2);
        server.Add(x);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();
        string downloads = h.Settings.DownloadFolder;

        var flat = h.Manager.Enqueue("flt-mv.bin", new[] { x.ToDownloadFile(), y.ToDownloadFile() }, downloads);
        var done = await h.WaitFinishedAsync(flat.Id);
        Assert.True(done.Status == JobStatus.CompletedWithWarnings, Harness.Describe(done));
        string output = done.Files[0].OutputPath!;
        FileAssert.Content(x.Data, output);

        // The user files the finished download away under a name of their own (no post-processing ever ran).
        string filed = Path.Combine(downloads, "My videos", "2026", "beach trip.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(filed)!);
        File.Move(output, filed);

        server.Add(y);
        h.Manager.RetryJob(flat.Id);
        var retried = await h.WaitJobAsync(flat.Id, j => j.IsFinished && j.Files[1].Status == FileStatus.Completed, what: "the retried job to finish");
        string afterRetry = Harness.Describe(retried);

        h.Manager.RemoveJob(flat.Id, deleteFiles: true);
        await h.Manager.StopAsync(); // waits for the removed job's cleanup
        Assert.False(File.Exists(retried.Files[1].OutputPath), "The flat job's own file was not deleted.");
        Assert.True(File.Exists(filed),
            $"\"{filed}\" (renamed and filed away by the user) was deleted by removing the job with its files."
            + $"{Environment.NewLine}After the retry: {afterRetry}{Environment.NewLine}Log:{Environment.NewLine}{h.Log}");
    }

    [Fact]
    public async Task RemovingAnOldJobWithItsFilesDoesNotDeleteANewerDownloadThatGotTheFreedName()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // Two posts of different pictures that carry the same camera file name (common in picture groups).
        var older = Posts.YEncFile("flt-old", "DSC00001.JPG", "DSC00001.JPG", Posts.RandomData(31_021, 12_000), 2);
        var newer = Posts.YEncFile("flt-new", "DSC00001.JPG", "DSC00001.JPG", Posts.RandomData(31_022, 15_000), 2);
        server.Add(older);
        server.Add(newer);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();
        string downloads = h.Settings.DownloadFolder;

        // Single files are saved flat in the download folder; finished jobs stay in the queue until they are cleared.
        var first = h.Manager.Enqueue("DSC00001.JPG", new[] { older.ToDownloadFile() }, downloads);
        string firstOutput = (await h.WaitFinishedAsync(first.Id)).Files[0].OutputPath!;
        FileAssert.Content(older.Data, firstOutput);
        // The user files the picture away (outside the download folder).
        string filed = temp.Combine("Pictures", "beach.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(filed)!);
        File.Move(firstOutput, filed);

        // Another post with that file name is downloaded later: the name is free again, so it gets it.
        var second = h.Manager.Enqueue("DSC00001.JPG", new[] { newer.ToDownloadFile() }, downloads);
        string secondOutput = (await h.WaitFinishedAsync(second.Id)).Files[0].OutputPath!;
        FileAssert.Content(newer.Data, secondOutput);
        string firstNow = Harness.Describe(h.Job(first.Id));

        // Cleaning up the queue: the old job is removed together with its downloaded files (it has none left).
        h.Manager.RemoveJob(first.Id, deleteFiles: true);
        await h.Manager.StopAsync(); // waits for the removed job's cleanup
        Assert.True(File.Exists(secondOutput),
            $"\"{secondOutput}\" (the newer job's download, still in the queue) was deleted by removing the old job with its files."
            + $"{Environment.NewLine}Old job before removal: {firstNow}{Environment.NewLine}Newer job: {Harness.Describe(h.Job(second.Id))}");
        FileAssert.Content(older.Data, filed);
    }

    [Fact]
    public async Task CrashRecoveryDoesNotTakeAClearedJobsGoodCopyForItsOwnDamagedOne()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("flt-twice", "flt-twice.bin", "flt-twice.bin", Posts.RandomData(31_031, 30_000), 3);
        server.Add(post);
        Guid secondId;
        string goodCopy, damagedCopy, downloads;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            downloads = first.Settings.DownloadFolder;
            // The post is downloaded complete into the (flat) download folder; the user clears the finished job.
            var a = first.Manager.Enqueue("flt-twice.bin", new[] { post.ToDownloadFile() }, downloads);
            goodCopy = (await first.WaitFinishedAsync(a.Id)).Files[0].OutputPath!;
            FileAssert.Content(post.Data, goodCopy);
            await first.WaitUntilAsync(() =>
            {
                first.Manager.ClearFinished();
                return first.Job(a.Id) is null;
            }, 10_000, "Clear Finished to remove the first job");

            // Queued again later, when an article of it has expired: a damaged second copy under a unique name.
            server.SetMissing(new[] { post.Parts[1].MessageId });
            var b = first.Manager.Enqueue("flt-twice.bin", new[] { post.ToDownloadFile() }, downloads);
            var damaged = await first.WaitFinishedAsync(b.Id);
            Assert.True(damaged.Files[0].Status == FileStatus.Damaged, Harness.Describe(damaged));
            damagedCopy = damaged.Files[0].OutputPath!;
            Assert.NotEqual(Path.GetFullPath(goodCopy), Path.GetFullPath(damagedCopy), StringComparer.OrdinalIgnoreCase);
            secondId = b.Id;
        }
        // The app ended right after the damaged copy was moved into the folder, before the queue recorded it.
        MarkFinishedFileUnrecorded(temp, secondId);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var recovered = await second.WaitFinishedAsync(secondId);
        string afterRecovery = Harness.Describe(recovered);

        // The user removes the job with its downloaded files: its own (damaged) copy, not the good one of the cleared job.
        second.Manager.RemoveJob(secondId, deleteFiles: true);
        await second.Manager.StopAsync(); // waits for the removed job's cleanup
        string left = string.Join(", ", Directory.GetFiles(downloads).Select(f => Path.GetFileName(f)));
        Assert.True(File.Exists(goodCopy),
            $"\"{goodCopy}\" (the complete copy of the cleared job) was deleted by removing the recovered job with its files; "
            + $"the download folder holds [{left}].{Environment.NewLine}After the recovery: {afterRecovery}");
    }

    /// <summary>What the process leaves when it dies within the save delay after the move into the job folder.</summary>
    private static void MarkFinishedFileUnrecorded(TempFolder temp, Guid jobId)
    {
        var store = new Gleaner.Core.Storage.QueueStore(new Gleaner.Core.Storage.AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
        var file = job.Files.Single();
        Assert.DoesNotContain(file.Segments, s => s.State == SegmentState.Pending);
        file.Status = FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        store.Save(stored);
    }
}
