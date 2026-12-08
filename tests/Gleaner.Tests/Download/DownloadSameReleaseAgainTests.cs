using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.Download;

/// <summary>
/// A joined file whose last part is not in the header list is Damaged also when it is joined after a restart, and a
/// release downloaded again after the first download was moved away is the new job's own: its post-processing is given
/// it, and a retry takes it back.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadSameReleaseAgainTests
{
    /// <summary>Free space that makes a 30 kB file declare more than it allows: its parts are stored separately and joined.</summary>
    private const long LowFreeSpace = (1L << 30) + 20_000;

    // ---- a joined file whose last part is not in the header list ---------------------------------------------------

    /// <summary>
    /// A yEnc file joined from separately stored parts (little free disk space) whose last article never made it into
    /// the header list. Joined in the session that downloaded it, the file is Damaged ("1 of 3 parts missing (not in the
    /// header list)"): the parts' =ybegin total= tells the file has three. When the app ends before the parts are joined
    /// (closed or crashed during the join, or the join failed), the next start joins them without that total (it is not
    /// stored): the file is zero-extended to its declared size, and it must still be Damaged, by the 10 000 bytes its
    /// parts do not fill (documented: the count of parts is known only in the session that downloaded them).
    /// </summary>
    [Fact]
    public async Task JoinedFileMissingItsLastPartIsDamagedAlsoWhenItIsJoinedAfterARestart()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // No whole-file CRC on the parts (many posters put it on none, or only on the last part).
        var posted = Posts.YEncFile("ra-pt", "ra-pt.bin", "ra-pt.bin", Posts.RandomData(66_001, 30_000), 3, fileCrcOnParts: false);
        server.Add(posted);
        string folder = temp.Combine("jobs", "ra-pt");
        Guid jobId;
        string joined;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, tune: LowDisk))
        {
            first.Manager.Pause();
            first.Manager.Start();
            var job = first.Manager.Enqueue("ra-pt", new[] { WithoutLastPart(posted) }, folder);
            jobId = job.Id;
            // The app ends before the parts are joined: here the join cannot be written (a folder stands where the joined
            // file goes); a close or crash while a big file is joined leaves the same queue.
            joined = Path.Combine(folder, DownloadManager.IncompleteFolderName, job.Files[0].Id.ToString("D") + ".part");
            Directory.CreateDirectory(joined);
            first.Manager.Resume();
            await first.WaitUntilAsync(() => first.Log.Has("Could not finish"), what: "the join to fail");
            Assert.Equal(2, first.Job(jobId)!.Files[0].SegmentsDone);
        }
        Directory.Delete(joined);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, tune: LowDisk);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);
        // The same post joined in the session that downloads it.
        var control = second.Manager.Enqueue("ra-pt-control", new[] { WithoutLastPart(posted) }, temp.Combine("jobs", "ra-pt-control"));
        var controlDone = await second.WaitFinishedAsync(control.Id);

        var expected = controlDone.Files[0];
        Assert.True(expected.Status == FileStatus.Damaged
            && (expected.Error ?? "").Contains("1 of 3 parts missing (not in the header list)", StringComparison.Ordinal),
            Harness.Describe(controlDone) + Environment.NewLine + second.Log);
        var file = finished.Files[0];
        Assert.True(file.Status == FileStatus.Damaged && file.Error == "10000 bytes missing (not covered by any downloaded part)",
            $"Joined after the restart: {Harness.Describe(finished)}; the last 10 000 bytes of \"{file.OutputPath}\" are "
            + $"{(file.OutputPath is not null && File.ReadAllBytes(file.OutputPath).AsSpan(20_000).IndexOfAnyExcept((byte)0) < 0 ? "all zero" : "data")}. "
            + $"Joined in the session that downloaded it: {Harness.Describe(controlDone)}{Environment.NewLine}{second.Log}");
    }

    // ---- the same release downloaded again after the user moved the first download away ---------------------------

    /// <summary>
    /// A release that lacks an article on the servers is downloaded (its file saved Damaged, then vouched for by its
    /// PAR2 set); the user moves it to the library, and the finished job stays in the queue, as finished jobs do until
    /// they are cleared. Later the same release is downloaded again into the download folder: its file is saved under
    /// the freed name, Damaged at the same article. That file is the new job's own download (the name was free when it
    /// was saved), although every part the first job downloaded is in it (the same release): the first job's record
    /// does not keep it, and the new job's post-processing is given it, so its PAR2 set can repair it. (Here the new
    /// job's run cannot repair it, see <see cref="SecondRunCannotRepair"/>: what counts is that the run is given it.)
    /// </summary>
    [Fact]
    public async Task ReleaseDownloadedAgainAfterTheFirstDownloadWasMovedAwayIsPostProcessed()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = SecondRunCannotRepair();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        var (data, index, output) = await DownloadAgainAfterMovingTheFirstAwayAsync(h, server, temp, "ra-again", 66_101);
        var again = h.Manager.Enqueue("ra-again", new[] { data.ToDownloadFile(), index.ToDownloadFile() }, h.Settings.DownloadFolder);
        var againDone = await h.WaitFinishedAsync(again.Id);

        var file = againDone.Files.Single(f => f.FileName == "ra-again.bin");
        Assert.True(file.Status == FileStatus.Damaged && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase),
            Harness.Describe(againDone));
        Assert.True(post.Requests.Count == 2 && post.Requests[1].Files.Contains(output, StringComparer.OrdinalIgnoreCase)
            && post.Requests[1].DamagedFiles.Contains(output, StringComparer.OrdinalIgnoreCase),
            $"The download of the release made again was not given its own damaged file ({post.Requests.Count} run(s)): "
            + $"{Harness.Describe(againDone)}{Environment.NewLine}{h.Log}");
    }

    /// <summary>
    /// The same, retried once the article is back: the new job's own file is taken back and only the missing part is
    /// downloaded, as when the two downloads differ
    /// (<see cref="DownloadInPlaceCompareTests.RetryAfterARestartTakesBackTheJobsOwnFileUnderANameAnOlderJobStillRecords"/>);
    /// no second copy is saved under another name.
    /// </summary>
    [Fact]
    public async Task RetryOfAReleaseDownloadedAgainAfterTheFirstDownloadWasMovedAwayFetchesOnlyTheMissingPart()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = SecondRunCannotRepair();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        var (data, index, output) = await DownloadAgainAfterMovingTheFirstAwayAsync(h, server, temp, "ra-retry", 66_201);
        string folder = h.Settings.DownloadFolder;
        var again = h.Manager.Enqueue("ra-retry", new[] { data.ToDownloadFile(), index.ToDownloadFile() }, folder);
        var againDone = await h.WaitFinishedAsync(again.Id);
        Assert.True(againDone.Files.Single(f => f.FileName == "ra-retry.bin") is { Status: FileStatus.Damaged } damaged
            && string.Equals(damaged.OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(againDone));

        server.ClearMissing(); // the article is back (a fill server has it now)
        int boundary = server.LogCount;
        h.Manager.RetryJob(again.Id);
        var retried = await h.WaitJobAsync(again.Id, j => j.IsFinished && j.CompletedUtc > againDone.CompletedUtc, 30_000, "the retry to finish");

        var file = retried.Files.Single(f => f.FileName == "ra-retry.bin");
        Assert.True(file.Status == FileStatus.Completed
            && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase)
            && FileNamesInFolder(folder).SequenceEqual(["ra-retry.bin", "ra-retry.par2"], StringComparer.OrdinalIgnoreCase),
            $"{Harness.Describe(retried)}; the folder holds [{string.Join(", ", FileNamesInFolder(folder))}]; "
            + $"{server.BodyRequests(boundary).Count} article(s) downloaded by the retry{Environment.NewLine}{h.Log}");
        FileAssert.Content(data.Data, output);
        Assert.Equal(new[] { data.Parts[1].MessageId }, server.BodyRequests(boundary));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Downloads a release (a data file whose second article the server lacks, and its PAR2 index) into the download
    /// folder; post-processing vouches for it. Then the user moves both files to the library; the finished job stays in
    /// the queue. Returns the posts and where the data file was saved.
    /// </summary>
    private static async Task<(PostedFile Data, PostedFile Index, string Output)> DownloadAgainAfterMovingTheFirstAwayAsync(Harness h,
        TestServer server, TempFolder temp, string name, int seed)
    {
        var data = Posts.YEncFile(name, name + ".bin", name + ".bin", Posts.RandomData(seed, 30_000), 3);
        var index = Posts.YEncFile(name + "-idx", name + ".par2", name + ".par2", Posts.RandomData(seed + 1, 2_000), 1);
        server.Add(data);
        server.Add(index);
        server.SetMissing([data.Parts[1].MessageId]);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, name + ".bin");
        h.Manager.Start();
        var first = h.Manager.Enqueue(name, new[] { data.ToDownloadFile(), index.ToDownloadFile() }, folder);
        var firstDone = await h.WaitFinishedAsync(first.Id);
        Assert.True(firstDone.Files.Single(f => f.FileName == name + ".bin") is { Status: FileStatus.Completed } saved
            && string.Equals(saved.OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(firstDone));
        File.Move(output, temp.Combine("library-" + name + ".bin"));
        File.Move(Path.Combine(folder, name + ".par2"), temp.Combine("library-" + name + ".par2"));
        Assert.Empty(FileNamesInFolder(folder));
        return (data, index, output);
    }

    /// <summary>
    /// Vouches for the first download (its damaged file is Completed, as when PAR2 made it whole); the run of the release
    /// downloaded again cannot repair it (as when the set has no recovery blocks to spare), so its file stays Damaged.
    /// </summary>
    private static FakePostProcessor SecondRunCannotRepair() =>
        new((request, call) => call == 2
            ? new PostProcessResult { Outcome = PostProcessOutcome.Failed, Summary = "Repair failed" }
            : new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });

    private static void LowDisk(DownloadTuning tuning) => tuning.FreeSpace = static _ => LowFreeSpace;

    /// <summary>The queue entry of <paramref name="posted"/> without its last article (not in the header list).</summary>
    private static DownloadFile WithoutLastPart(PostedFile posted)
    {
        var queued = posted.ToDownloadFile();
        queued.Segments.RemoveAll(s => s.Number == posted.Parts.Count);
        return queued;
    }

    private static string[] FileNamesInFolder(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
}
