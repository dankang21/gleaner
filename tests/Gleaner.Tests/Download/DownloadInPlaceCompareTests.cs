using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// The in-place compare of a file finished right before the app ended (FileState.InPlacePending) keeps the file the
/// job's own through a retry, picking the file again, Remove with its files and a damaged copy of a part; also, a file
/// downloaded whole between two queue saves is found again, a joined file whose part numbers skip a part is saved
/// Damaged, an output another file records is the job's when that file's data is not there (also after a restart), and
/// a job whose data files were all left out of post-processing is not run.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadInPlaceCompareTests
{
    // ---- the compare of a file finished before the app ended ---------------------------------------------------------

    /// <summary>
    /// The part the stored queue lacked comes back damaged at the next start (its article is corrupt on the server now):
    /// it tells nothing about the file finished before the app ended. The file stays as it is, the job's file (the
    /// declared CRC of the whole file vouches for it); no second copy is downloaded.
    /// </summary>
    [Fact]
    public async Task DamagedCopyOfThePartToCompareDoesNotMakeTheFileFinishedBeforeTheAppEndedLookForeign()
    {
        using var temp = new TempFolder();
        var posted = Posts.YEncFile("cmp-dmg", "cmp-dmg.bin", "cmp-dmg.bin", Posts.RandomData(55_001, 30_000), 3);
        Guid jobId;
        string output;
        await using (var server = new TestServer())
        {
            server.Add(posted);
            (jobId, output) = await FinishAsync(temp, server, "cmp-dmg", posted, FileStatus.Completed);
        }
        StoreUnfinished(temp, jobId, pendingAt: [2]);
        await using var corrupt = new TestServer();
        corrupt.Add(posted, p => p != posted.Parts[2]);
        corrupt.AddArticle(posted.Parts[2].MessageId, Posts.CorruptYEnc(posted.Parts[2].Body));

        await using var second = new Harness(temp, new[] { corrupt.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        string folder = Path.GetDirectoryName(output)!;
        Assert.True(finished.Files[0].Status == FileStatus.Completed
            && string.Equals(finished.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase)
            && FileNamesIn(folder).SequenceEqual([Path.GetFileName(output)], StringComparer.OrdinalIgnoreCase),
            $"{Harness.Describe(finished)}; the folder holds [{string.Join(", ", FileNamesIn(folder))}]{Environment.NewLine}{second.Log}");
        FileAssert.Content(posted.Data, output);
    }

    /// <summary>
    /// Retry while the file finished before the app ended is compared: the segment that was missing is not fetched into
    /// the compare (the file never held it), and the log says to retry once the file is finished. Retried then, the file
    /// is taken back and only that segment is downloaded: the job's file is completed where it was, and no copy is made.
    /// </summary>
    [Fact]
    public async Task RetryDuringTheCompareIsDoneOnceTheFileIsFinishedAndFetchesOnlyTheMissingSegment()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cmp-rt", "cmp-rt.bin", "cmp-rt.bin", Posts.RandomData(55_101, 30_000), 3);
        server.Add(posted, p => p != posted.Parts[1]);
        var (jobId, output) = await FinishAsync(temp, server, "cmp-rt", posted, FileStatus.Damaged);
        StoreUnfinished(temp, jobId, pendingAt: [2]);
        server.AddArticle(posted.Parts[1].MessageId, posted.Parts[1].Body);

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        h.Manager.Pause();
        h.Manager.Start();
        await h.WaitUntilAsync(() => h.Log.Has("had not saved all of its parts"), what: "the restore of the file");
        h.Manager.RetryJob(jobId);
        Assert.True(h.Log.Has("retry it once that is done"), h.Log.ToString());
        int resumed = server.LogCount;
        h.Manager.Resume();
        var compared = await h.WaitFinishedAsync(jobId);
        Assert.True(compared.Files[0].Status == FileStatus.Damaged
            && string.Equals(compared.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase),
            Harness.Describe(compared) + Environment.NewLine + h.Log);
        Assert.DoesNotContain(posted.Parts[1].MessageId, server.BodyRequests(resumed));

        int boundary = server.LogCount;
        h.Manager.RetryJob(jobId);
        var retried = await h.WaitJobAsync(jobId, j => j.IsFinished && j.CompletedUtc > compared.CompletedUtc, 30_000, "the retry to finish");

        string folder = Path.GetDirectoryName(output)!;
        Assert.True(retried.Files[0].Status == FileStatus.Completed
            && string.Equals(retried.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase)
            && FileNamesIn(folder).SequenceEqual([Path.GetFileName(output)], StringComparer.OrdinalIgnoreCase),
            $"{Harness.Describe(retried)}; the folder holds [{string.Join(", ", FileNamesIn(folder))}]{Environment.NewLine}{h.Log}");
        FileAssert.Content(posted.Data, output);
        Assert.Equal(new[] { posted.Parts[1].MessageId }, server.BodyRequests(boundary));
    }

    // ---- Retry (or picking the file again) while the file is being compared ------------------------------------------

    /// <summary>
    /// A file finished damaged (an article was missing) right before the app ended; the last save had the missing
    /// segment and lacked the last part. At the next start the restore finds the file and compares the last part with
    /// it. The missing article is on the server by then, and the user retries the job (or picks the file again in the
    /// header view) before the compare is done (downloads paused, or the job waits behind others). The file stays the
    /// job's file: no second copy is downloaded, and the part recorded before the app ended is not downloaded again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryWhileAFileFinishedBeforeTheAppEndedIsComparedDoesNotDownloadItAgainAsASecondCopy(bool pickedAgain)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cmp-rtc", "cmp-rtc.bin", "cmp-rtc.bin", Posts.RandomData(51_001, 30_000), 3);
        server.Add(posted, p => p != posted.Parts[1]);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("cmp-rtc", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.True(done.Files[0].Status == FileStatus.Damaged, Harness.Describe(done));
            output = done.Files[0].OutputPath!;
        }
        string folder = Path.GetDirectoryName(output)!;
        // The app ended right after the file was moved into the job folder; the last save came after the second
        // segment was found missing and before the last part was in.
        StoreUnfinished(temp, jobId, pendingAt: new[] { 2 });
        Assert.Equal(SegmentState.Missing, LoadStoredFile(temp, jobId).Segments.OrderBy(s => s.Number).ElementAt(1).State);
        // The missing article shows up on the server.
        server.AddArticle(posted.Parts[1].MessageId, posted.Parts[1].Body);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Pause(); // downloads paused at the start (a job ahead in the queue has the same effect)
        second.Manager.Start();
        await second.WaitUntilAsync(() => second.Log.Has("had not saved all of its parts"), what: "the restore of the file");
        int boundary = server.LogCount;
        if (pickedAgain)
        {
            Assert.True(second.Manager.AddOrRequeueFiles(jobId, new[] { posted.ToDownloadFile() }, out _, out _));
        }
        else
        {
            second.Manager.RetryJob(jobId);
        }
        second.Manager.Resume();
        var finished = await second.WaitFinishedAsync(jobId);

        string[] files = Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(files.Length == 1 && string.Equals(files[0], Path.GetFileName(output), StringComparison.OrdinalIgnoreCase),
            $"the job folder should hold only \"{Path.GetFileName(output)}\" (the job's own file); it holds [{string.Join(", ", files)}]."
            + Environment.NewLine + Harness.Describe(finished) + Environment.NewLine + second.Log);
        Assert.True(string.Equals(finished.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(finished));
        // The first part was in the file and recorded before the app ended: it is not downloaded once more.
        Assert.DoesNotContain(posted.Parts[0].MessageId, server.BodyRequests(boundary));
    }

    // ---- Remove and also delete the downloaded files while a joined (UU) file is being compared ----------------------

    /// <summary>
    /// A UU file (joined in segment order) finished right before the app ended, the last save before its last part. At
    /// the next start the restore finds it, holding every recorded part, and keeps it as the job's file while the last
    /// part waits to be compared (downloads paused, or the job waits behind others). The user removes the job and its
    /// files: the file is the job's own, as the restore found, so "Remove and also delete" deletes it, as it does the
    /// same file in offset mode (yEnc with part offsets).
    /// </summary>
    [Fact]
    public async Task RemoveWithItsFilesWhileAJoinedFileFinishedBeforeTheAppEndedIsComparedDeletesThatFile()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("cmp-uurm", "cmp-uurm.bin", "cmp-uurm.bin", Posts.RandomData(51_101, 9_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("cmp-uurm", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.True(done.Files[0].Status == FileStatus.Completed, Harness.Describe(done));
            output = done.Files[0].OutputPath!;
        }
        FileAssert.Content(posted.Data, output);
        // The app ended right after the file was moved into the job folder; the last save came before its last part.
        StoreUnfinished(temp, jobId, pendingAt: new[] { 2 });

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Pause();
        second.Manager.Start();
        await second.WaitUntilAsync(() => second.Log.Has("had not saved all of its parts"), what: "the restore of the file");
        second.Manager.RemoveJob(jobId, deleteFiles: true);
        await second.Manager.StopAsync(); // waits for the removed job's cleanup

        Assert.False(File.Exists(output),
            $"\"{output}\", the job's own file (the restore had found it holding every recorded part), was kept by Remove with its files."
            + Environment.NewLine + second.Log);
    }

    // ---- a file downloaded whole between two queue saves -------------------------------------------------------------

    /// <summary>
    /// A file that has not started has a file under its name in the job folder, created since the job was added, but not
    /// its data (another file of the same length): it is only compared with the parts downloaded, left as it is,
    /// and the file is saved under another name.
    /// </summary>
    [Fact]
    public async Task NewFileUnderTheNameOfAFileThatHasNotStartedIsLeftAloneWhenItDoesNotHoldItsData()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cmp-zp", "cmp-zp.bin", "cmp-zp.bin", Posts.RandomData(55_501, 30_000), 3);
        server.Add(posted);
        Guid jobId = await QueueOnlyAsync(temp, server, "cmp-zp", posted);
        string folder = temp.Combine("jobs", "cmp-zp");
        Directory.CreateDirectory(folder);
        string users = Path.Combine(folder, "cmp-zp.bin");
        byte[] mine = Posts.RandomData(55_502, 30_000);
        File.WriteAllBytes(users, mine);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        FileAssert.Content(mine, users);
        var file = finished.Files[0];
        Assert.True(file.Status == FileStatus.Completed && file.OutputPath is not null
            && !string.Equals(file.OutputPath, users, StringComparison.OrdinalIgnoreCase), Harness.Describe(finished) + Environment.NewLine + second.Log);
        FileAssert.Content(posted.Data, file.OutputPath);
        Assert.True(second.Log.Has("does not hold the parts"), second.Log.ToString());
    }

    /// <summary>The same with a file there from before the job was added: it is not looked at, and the file is downloaded once.</summary>
    [Fact]
    public async Task OlderFileUnderTheNameOfAFileThatHasNotStartedIsNotLookedAt()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cmp-old", "cmp-old.bin", "cmp-old.bin", Posts.RandomData(55_511, 30_000), 3);
        server.Add(posted);
        Guid jobId = await QueueOnlyAsync(temp, server, "cmp-old", posted);
        string folder = temp.Combine("jobs", "cmp-old");
        Directory.CreateDirectory(folder);
        string users = Path.Combine(folder, "cmp-old.bin");
        byte[] mine = Posts.RandomData(55_512, 30_000);
        File.WriteAllBytes(users, mine);
        File.SetCreationTimeUtc(users, DateTime.UtcNow.AddHours(-1));
        int boundary = server.LogCount;

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        FileAssert.Content(mine, users);
        var file = finished.Files[0];
        Assert.True(file.Status == FileStatus.Completed && file.OutputPath is not null
            && !string.Equals(file.OutputPath, users, StringComparison.OrdinalIgnoreCase), Harness.Describe(finished) + Environment.NewLine + second.Log);
        FileAssert.Content(posted.Data, file.OutputPath);
        Assert.False(second.Log.Has("may have been finished before the app ended"), second.Log.ToString());
        Assert.Equal(posted.Parts.Count, server.BodyRequests(boundary).Count);
    }

    /// <summary>
    /// Remove with its files while such a file waits to be compared (downloads paused): nothing tells yet that it is the
    /// job's (no part of it has been downloaded), so it is kept.
    /// </summary>
    [Fact]
    public async Task RemoveWithItsFilesKeepsAFileUnderTheNameOfAFileThatHasNotStartedBeforeItIsCompared()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cmp-rm", "cmp-rm.bin", "cmp-rm.bin", Posts.RandomData(55_521, 30_000), 3);
        server.Add(posted);
        Guid jobId = await QueueOnlyAsync(temp, server, "cmp-rm", posted);
        string folder = temp.Combine("jobs", "cmp-rm");
        Directory.CreateDirectory(folder);
        string users = Path.Combine(folder, "cmp-rm.bin");
        byte[] mine = Posts.RandomData(55_522, 30_000);
        File.WriteAllBytes(users, mine);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Pause();
        second.Manager.Start();
        await second.WaitUntilAsync(() => second.Log.Has("before the queue saved any of its parts"), what: "the restore of the file");
        second.Manager.RemoveJob(jobId, deleteFiles: true);
        await second.Manager.StopAsync(); // waits for the removed job's cleanup

        FileAssert.Content(mine, users);
    }

    /// <summary>
    /// A file downloaded whole between two queue saves had to take a numbered name (a file from before the job had its
    /// name). The next start finds it under that name (no part was recorded: its parts are downloaded to check it) and
    /// keeps it: no third copy is made, and the older file is left as it is.
    /// </summary>
    [Fact]
    public async Task FileDownloadedWholeBetweenTwoSavesUnderANumberedNameIsFoundAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("cmp-num", "cmp-num.bin", "cmp-num.bin", Posts.RandomData(55_601, 30_000), 3);
        server.Add(posted);
        string folder = temp.Combine("jobs", "cmp-num");
        Directory.CreateDirectory(folder);
        string older = Path.Combine(folder, "cmp-num.bin");
        byte[] olderData = Posts.RandomData(55_602, 1_000);
        File.WriteAllBytes(older, olderData);
        File.SetCreationTimeUtc(older, DateTime.UtcNow.AddHours(-1));
        var (jobId, output) = await FinishAsync(temp, server, "cmp-num", posted, FileStatus.Completed);
        Assert.Equal("cmp-num (1).bin", Path.GetFileName(output));
        StoreUnfinished(temp, jobId, pendingAt: [0, 1, 2], forget: true);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);

        Assert.True(finished.Files[0].Status == FileStatus.Completed
            && string.Equals(finished.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase)
            && FileNamesIn(folder).SequenceEqual(["cmp-num (1).bin", "cmp-num.bin"], StringComparer.OrdinalIgnoreCase),
            $"{Harness.Describe(finished)}; the folder holds [{string.Join(", ", FileNamesIn(folder))}]{Environment.NewLine}{second.Log}");
        FileAssert.Content(posted.Data, output);
        FileAssert.Content(olderData, older);
    }

    // ---- a joined file whose part numbers skip a part ----------------------------------------------------------------

    /// <summary>
    /// A UU post whose third article is not in the header list: the queue joins parts 1, 2 and 4. The part numbers show
    /// the gap, so the file is saved Damaged and given to post-processing as damaged (its PAR2 set can rebuild it).
    /// </summary>
    [Fact]
    public async Task JoinedFileWhosePartNumbersSkipAPartIsSavedDamaged()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("cmp-uu", "cmp-uu.bin", "cmp-uu.bin", Posts.RandomData(55_201, 12_000), 4);
        server.Add(posted);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();
        var queued = posted.ToDownloadFile();
        queued.Segments.RemoveAll(s => s.Number == 3);
        var job = h.Manager.Enqueue("cmp-uu", new[] { queued }, h.JobFolder("cmp-uu"));
        var done = await h.WaitFinishedAsync(job.Id);

        var file = done.Files[0];
        Assert.True(file.Status == FileStatus.Damaged
            && (file.Error ?? "").Contains("1 of 4 parts missing (not in the header list)", StringComparison.Ordinal), Harness.Describe(done));
        Assert.Contains(file.OutputPath!, post.Requests.Single().DamagedFiles, StringComparer.OrdinalIgnoreCase);
    }

    // ---- an output another file of the queue records too -------------------------------------------------------------

    /// <summary>
    /// The job's own damaged file under a name a finished job still records (the user had moved that job's file away):
    /// after a restart, Retry takes it back as in the session it was saved in (the other job's data is not there), and
    /// only the part that was missing is downloaded.
    /// </summary>
    [Fact]
    public async Task RetryAfterARestartTakesBackTheJobsOwnFileUnderANameAnOlderJobStillRecords()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Posts.YEncFile("cmp-st-a", "cmp-stale.bin", "cmp-stale.bin", Posts.RandomData(55_401, 20_000), 4);
        var second = Posts.YEncFile("cmp-st-b", "cmp-stale.bin", "cmp-stale.bin", Posts.RandomData(55_402, 20_000), 4);
        server.Add(first);
        server.Add(second, p => p != second.Parts[3]);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "cmp-stale.bin");
        h.Manager.Start();

        var a = h.Manager.Enqueue("first", new[] { first.ToDownloadFile() }, folder);
        await h.WaitFinishedAsync(a.Id);
        File.Move(output, temp.Combine("library.bin"));
        var b = h.Manager.Enqueue("again", new[] { second.ToDownloadFile() }, folder);
        var bDone = await h.WaitFinishedAsync(b.Id);
        Assert.True(bDone.Files[0].Status == FileStatus.Damaged
            && string.Equals(bDone.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(bDone));

        await h.RestartAsync();
        h.Manager.Start();
        await h.WaitUntilAsync(() => h.Job(b.Id) is not null, what: "the stored queue");
        server.Add(second, p => p == second.Parts[3]);
        int boundary = server.LogCount;
        h.Manager.RetryJob(b.Id);
        var again = await h.WaitJobAsync(b.Id, j => j.IsFinished && j.CompletedUtc > bDone.CompletedUtc, 30_000, "the retry to finish");

        Assert.True(again.Files[0].Status == FileStatus.Completed
            && string.Equals(again.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase)
            && FileNamesIn(folder).SequenceEqual([Path.GetFileName(output)], StringComparer.OrdinalIgnoreCase),
            $"{Harness.Describe(again)}; the folder holds [{string.Join(", ", FileNamesIn(folder))}]{Environment.NewLine}{h.Log}");
        FileAssert.Content(second.Data, output);
        Assert.Equal(new[] { second.Parts[3].MessageId }, server.BodyRequests(boundary));
    }

    /// <summary>
    /// Post-process Again of a job whose only data file's name now holds another job's file (the user moved the job's file
    /// away, and the other job saved its own there): that file is left out, and with only the job's PAR2 file left the
    /// run is not started (on its own, the PAR2 set would take the other job's file for a damaged copy of its own). The
    /// job's message says so.
    /// </summary>
    [Fact]
    public async Task JobWhoseDataFilesAreAllLeftOutIsNotPostProcessed()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Posts.YEncFile("cmp-skip-a", "cmp-skip.bin", "cmp-skip.bin", Posts.RandomData(55_301, 20_000), 2);
        var index = Posts.YEncFile("cmp-skip-idx", "cmp-skip.par2", "cmp-skip.par2", Posts.RandomData(55_302, 2_000), 1);
        var second = Posts.YEncFile("cmp-skip-b", "cmp-skip.bin", "cmp-skip.bin", Posts.RandomData(55_303, 20_000), 2);
        server.Add(first);
        server.Add(index);
        server.Add(second);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "cmp-skip.bin");
        h.Manager.Start();

        var a = h.Manager.Enqueue("first", new[] { first.ToDownloadFile(), index.ToDownloadFile() }, folder);
        var aDone = await h.WaitFinishedAsync(a.Id);
        Assert.Equal(output, aDone.Files.Single(f => f.FileName == "cmp-skip.bin").OutputPath, ignoreCase: true);
        File.Move(output, temp.Combine("library.bin"));
        var b = h.Manager.Enqueue("second", new[] { second.ToDownloadFile() }, folder);
        var bDone = await h.WaitFinishedAsync(b.Id);
        Assert.Equal(output, bDone.Files[0].OutputPath, ignoreCase: true);
        Assert.Equal(2, post.Requests.Count);

        h.Manager.ReprocessJob(a.Id);
        var again = await h.WaitJobAsync(a.Id, j => j.IsFinished && j.CompletedUtc > aDone.CompletedUtc, 30_000, "Post-process Again");

        Assert.True(post.Requests.Count == 2, $"the job was post-processed with [{string.Join(", ", post.Requests[^1].Files)}]; {h.Log}");
        Assert.True(h.Log.Has("is left out of post-processing \"first\""), h.Log.ToString());
        Assert.StartsWith("Not post-processed", again.Message ?? "", StringComparison.Ordinal);
        FileAssert.Content(second.Data, output);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static async Task<(Guid JobId, string Output)> FinishAsync(TempFolder temp, TestServer server, string name, PostedFile posted,
        FileStatus expected)
    {
        await using var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        first.Manager.Start();
        var job = first.Enqueue(name, posted);
        var done = await first.WaitFinishedAsync(job.Id);
        Assert.True(done.Files[0].Status == expected && done.Files[0].OutputPath is not null, Harness.Describe(done));
        return (job.Id, done.Files[0].OutputPath!);
    }

    /// <summary>
    /// Queues the file with downloads paused and ends the app: the stored queue has it with no part downloaded. The job is
    /// stored as downloading (the app ended right after it had started): only then is a file of which no part was
    /// recorded looked for in the job folder (a job that waited for its turn wrote no file there).
    /// </summary>
    private static async Task<Guid> QueueOnlyAsync(TempFolder temp, TestServer server, string name, PostedFile posted)
    {
        Guid jobId;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Pause();
            first.Manager.Start();
            jobId = first.Enqueue(name, posted).Id;
            Assert.True(await first.Manager.SaveNowAsync());
        }
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        stored.Single(j => j.Id == jobId).Status = JobStatus.Downloading;
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
        return jobId;
    }

    /// <summary>
    /// What the process leaves when it dies within the save delay after the move into the job folder: the job and the
    /// file are not finished, the file has no output, and the segments at <paramref name="pendingAt"/> (by number order)
    /// had not been recorded yet. Segments recorded missing stay missing. With <paramref name="forget"/> (no part had been
    /// recorded) nothing learned from the parts is stored either.
    /// </summary>
    private static void StoreUnfinished(TempFolder temp, Guid jobId, int[] pendingAt, bool forget = false)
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
        if (forget)
        {
            file.FileSize = 0;
            file.FileCrc = null;
        }
        var ordered = file.Segments.OrderBy(s => s.Number).ToList();
        foreach (int k in pendingAt)
        {
            var segment = ordered[k];
            Assert.Equal(SegmentState.Done, segment.State);
            segment.State = SegmentState.Pending;
            segment.Attempts = 0;
            segment.MissingOn = null;
            segment.DecodedOffset = -1;
            segment.DecodedSize = 0;
            segment.DecodedCrc = 0;
        }
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    private static DownloadFile LoadStoredFile(TempFolder temp, Guid jobId) =>
        new QueueStore(new AppPaths(temp.Combine("data"))).Load().Single(j => j.Id == jobId).Files.Single();

    private static string[] FileNamesIn(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
}
