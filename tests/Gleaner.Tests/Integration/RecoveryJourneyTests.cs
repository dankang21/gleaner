using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Download journeys that recover from interruptions and missing data: the app closed while post-processing runs after
/// PAR2 gave an obfuscated download its real name (and while it extracts), a file no server has rebuilt by PAR2 under
/// its real name, files finished right before the app ended (held open by a player, missing their last parts in the
/// stored queue, one of two copies of the same post), an .nfo with its set's PAR2 files, a set job whose archives were
/// deleted after the extraction taking another file, and a server that keeps dropping connections. Real AppSession,
/// DownloadManager and PostProcessor against demo NNTP servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class RecoveryJourneyTests
{
    private const string ObfuscatedGroup = "alt.binaries.journey.obfuscated";
    private const string ObfuscatedName = "Zr4kQ9wLx2Tb.bin";
    private const string SetGroup = "alt.binaries.journey.sets";

    // ---- The app is closed while post-processing runs -------------------------------------------------------------

    [Fact]
    public async Task App_closed_right_after_par2_repaired_an_obfuscated_zip_under_its_real_name_completes_after_a_restart_without_doing_anything_twice()
    {
        var (content, zipIds) = RecoveryKit.ObfuscatedPack(DateTime.UtcNow, ObfuscatedGroup, ObfuscatedName);
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(zipIds[DemoBinariesGroup.MissingZipPart - 1]);
        await using var demo = JourneyKit.StartServer([content], options);
        await using var world = new E2eWorld(); // disposed first: its sessions close while the server still runs
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ObfuscatedGroup);

        // The zip lacks an article: a recovery volume is fetched, the repair writes the zip under the name PAR2 knows and
        // deletes the obfuscated copy. Right then the user closes the app.
        DownloadJob job;
        using (var breakpoint = new LogBreakpoint(session.Log, e => e.Source == "PostProcess"
                                                        && e.Message.Contains("deleted the damaged copy " + ObfuscatedName, StringComparison.Ordinal)))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Obfuscated Pack"));
            await breakpoint.WaitReachedAsync(session, job.Id, "The deletion of the obfuscated copy");
            await breakpoint.CloseWhileHeldAsync(world, session);
        }
        string folder = job.Folder;
        string zipPath = Path.Combine(folder, DemoOriginals.ZipName);
        // The close interrupted the post-processing: the stored queue has the job waiting for it, with the zip under its real name.
        var stored = RecoveryKit.StoredJob(paths, job.Id);
        var storedZip = stored.Files.Single(f => !f.FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
        Assert.True(stored.Status == JobStatus.Queued && !stored.PostProcessed && RecoveryKit.SamePath(storedZip.OutputPath, zipPath),
            $"After the close the stored job is {stored.Status} (post-processed: {stored.PostProcessed}), its zip at \"{storedZip.OutputPath}\".");
        Assert.True(JourneyKit.SameBytes(zipPath, DemoOriginals.Data(DemoOriginals.ZipName)),
            "The repaired zip is not in place under its real name. Folder: " + JourneyKit.Listing(folder));
        Assert.False(File.Exists(Path.Combine(folder, ObfuscatedName)), "The obfuscated copy is still there. Folder: " + JourneyKit.Listing(folder));

        // The next start completes the job with the files as they are: nothing is downloaded, repaired or extracted twice.
        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);
        AssertCompletedOnce(finished, restarted, zipPath);
        Assert.Empty(E2e.BodyRequests(demo, logStart));

        // Removing the job with its files leaves only what is not its download: the files extracted from its zip.
        restarted.Downloads.RemoveJob(job.Id, deleteFiles: true);
        await world.CloseSessionAsync(restarted); // waits for the removal's clean-up
        Assert.Equal(RecoveryKit.ZipEntryNames(), JourneyKit.Entries(folder));
    }

    [Fact]
    public async Task App_closed_while_the_zip_par2_gave_its_real_name_is_extracted_completes_after_a_restart_without_extracting_it_twice()
    {
        var (content, _) = RecoveryKit.ObfuscatedPack(DateTime.UtcNow, ObfuscatedGroup, ObfuscatedName);
        await using var demo = JourneyKit.StartServer([content], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ObfuscatedGroup);

        // PAR2 renames the intact zip; its entries are put into the folder; right then the user closes the app.
        DownloadJob job;
        using (var breakpoint = new LogBreakpoint(session.Log, e => e.Source == "Extract" && e.Message == DemoOriginals.ZipName + ": OK"))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Obfuscated Pack"));
            await breakpoint.WaitReachedAsync(session, job.Id, "The extraction of the renamed zip");
            await breakpoint.CloseWhileHeldAsync(world, session);
        }
        string folder = job.Folder;
        string zipPath = Path.Combine(folder, DemoOriginals.ZipName);
        // The close interrupted the post-processing: the stored queue has the job waiting for it, and knows the zip was extracted.
        var stored = RecoveryKit.StoredJob(paths, job.Id);
        Assert.True(stored.Status == JobStatus.Queued && !stored.PostProcessed
                    && (stored.ExtractedArchives ?? []).Exists(p => RecoveryKit.SamePath(p, zipPath)),
            $"After the close the stored job is {stored.Status} (post-processed: {stored.PostProcessed}), extracted: "
            + string.Join(", ", stored.ExtractedArchives ?? []));
        JourneyKit.AssertZipExtracted(folder);

        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);
        AssertCompletedOnce(finished, restarted, zipPath);
        Assert.Empty(E2e.BodyRequests(demo, logStart));

        restarted.Downloads.RemoveJob(job.Id, deleteFiles: true);
        await world.CloseSessionAsync(restarted);
        Assert.Equal(RecoveryKit.ZipEntryNames(), JourneyKit.Entries(folder));
    }

    /// <summary>
    /// The job is Completed, every Completed file's output exists, the zip is whole under its real name and extracted once
    /// (no "x (1)" copies), and the obfuscated name is gone.
    /// </summary>
    private static void AssertCompletedOnce(DownloadJobSnapshot finished, AppSession session, string zipPath)
    {
        string folder = finished.Folder;
        string listing = JourneyKit.Listing(folder);
        Assert.True(finished.Status == JobStatus.Completed,
            JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        RecoveryKit.AssertCompletedOutputsExist(finished, listing);
        var zip = finished.Files.Single(f => !f.FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
        Assert.True(RecoveryKit.SamePath(zip.OutputPath, zipPath), $"The queue has the zip at \"{zip.OutputPath}\". Folder: {listing}");
        Assert.True(JourneyKit.SameBytes(zipPath, DemoOriginals.Data(DemoOriginals.ZipName)), "The zip differs from the original. Folder: " + listing);
        JourneyKit.AssertZipExtracted(folder);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
        Assert.False(File.Exists(Path.Combine(folder, ObfuscatedName)), "The obfuscated name came back. Folder: " + listing);
    }

    // ---- A file no server has, rebuilt by PAR2 under its real name ---------------------------------------------------

    [Fact]
    public async Task File_no_server_has_is_rebuilt_by_par2_under_its_real_name_and_the_queue_the_history_and_the_removal_follow_it()
    {
        const string lostName = "Kq2Wv8XzP0.bin";   // frame-a.bin as posted
        const string keptName = "Mn5Rt7YpL3.bin";   // frame-b.bin as posted
        byte[] frameA = RecoveryKit.RandomBytes(150_000, 31);
        byte[] frameB = RecoveryKit.RandomBytes(300_000, 32);
        var par2 = RecoveryKit.Par2For([("frame-a.bin", frameA), ("frame-b.bin", frameB)], "frames", 16 * 1024, 12, 2);
        var files = new List<(string, byte[], int)> { (lostName, frameA, 64 * 1024), (keptName, frameB, 64 * 1024) };
        files.AddRange(par2.Select(p => (p.Name, p.Data, 64 * 1024)));
        var articles = RecoveryKit.SetArticles("Frames", files, "frames", DateTime.UtcNow.AddHours(-4));
        var lostIds = RecoveryKit.IdsOf(articles, lostName);
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (string id in lostIds) options.MissingMessageIds.Add(id); // no server has any article of it
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], options);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Frames"));
        Guid lostId = job.Files.Single(f => f.Segments.Any(s => s.MessageId == lostIds[0])).Id;
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string folder = finished.Folder;
        string listing = JourneyKit.Listing(folder);
        string pathA = Path.Combine(folder, "frame-a.bin");
        string pathB = Path.Combine(folder, "frame-b.bin");

        // PAR2 rebuilt the file under its real name; the queue knows it there and calls it Completed.
        Assert.True(finished.Status == JobStatus.Completed,
            JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.True(JourneyKit.SameBytes(pathA, frameA), "frame-a.bin was not rebuilt. Folder: " + listing);
        Assert.True(JourneyKit.SameBytes(pathB, frameB), "frame-b.bin is not under its real name. Folder: " + listing);
        var lost = finished.Files.Single(f => f.Id == lostId);
        Assert.True(lost.Status == FileStatus.Completed && RecoveryKit.SamePath(lost.OutputPath, pathA),
            $"The file no server has is {lost.Status} at \"{lost.OutputPath}\" in the queue. Folder: {listing}");
        RecoveryKit.AssertCompletedOutputsExist(finished, listing);
        Assert.False(File.Exists(Path.Combine(folder, lostName)) || File.Exists(Path.Combine(folder, keptName)),
            "An obfuscated name is still in the folder: " + listing);

        // The history and the list say Completed / downloaded for it, also after a restart.
        Assert.Equal(FileStatus.Completed, session.Downloads.History.GetStatus(lostIds[0]));
        var post = E2e.File(group, lostName);
        await E2e.WaitForGroupAsync(group, () => post.HasFlag(PostFlags.Downloaded) && !post.HasFlag(PostFlags.Failed) && !post.HasFlag(PostFlags.Queued),
            "the rebuilt post to be marked downloaded (flags now: " + post.Flags + ")");
        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), SetGroup);
        var again = E2e.File(reopened, lostName);
        Assert.True(again.HasFlag(PostFlags.Downloaded) && !again.HasFlag(PostFlags.Failed), $"After a restart the rebuilt post is marked {again.Flags}.");
        Assert.Equal(FileStatus.Completed, restarted.Downloads.History.GetStatus(lostIds[0]));

        // Removing the job with its files deletes the rebuilt file too (and the folder, which is empty then).
        var outputs = restarted.Downloads.GetSnapshot().Single(j => j.Id == job.Id).Files.Where(f => f.OutputPath is not null)
            .Select(f => f.OutputPath!).ToList();
        Assert.Contains(outputs, p => RecoveryKit.SamePath(p, pathA));
        restarted.Downloads.RemoveJob(job.Id, deleteFiles: true);
        await world.CloseSessionAsync(restarted);
        listing = JourneyKit.Listing(folder);
        Assert.False(File.Exists(pathA), "Removing the job with its files left the rebuilt file. Folder: " + listing);
        Assert.All(outputs, p => Assert.False(File.Exists(p), Path.GetFileName(p) + " was not deleted. Folder: " + listing));
        Assert.False(Directory.Exists(folder), "The job folder is left: " + listing);
    }

    /// <summary>
    /// A file no server has is being rebuilt by PAR2 when the app is cut off (a crash, a power cut): the repair's temporary
    /// file ("frame-a.bin.gleaner-repair", the full length, its first slices rebuilt and the rest still zeros) stays in the
    /// job folder. The next start finishes the job: the file is rebuilt and the leftover is gone. With
    /// <paramref name="obfuscated"/> the file was posted under a name that tells nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_no_server_has_is_rebuilt_after_a_restart_although_a_repair_cut_off_by_a_crash_left_its_temporary_file(bool obfuscated)
    {
        const int slice = 16 * 1024;
        string lostName = obfuscated ? "Vb7Qe2Ns4Hx.bin" : "frame-a.bin";
        string keptName = obfuscated ? "Gt3Lm9Rw1Zc.bin" : "frame-b.bin";
        byte[] frameA = RecoveryKit.RandomBytes(150_000, 41);
        byte[] frameB = RecoveryKit.RandomBytes(300_000, 42);
        var par2 = RecoveryKit.Par2For([("frame-a.bin", frameA), ("frame-b.bin", frameB)], "frames", slice, 12, 2);
        var files = new List<(string, byte[], int)> { (lostName, frameA, 64 * 1024), (keptName, frameB, 64 * 1024) };
        files.AddRange(par2.Select(p => (p.Name, p.Data, 64 * 1024)));
        var articles = RecoveryKit.SetArticles("Frames", files, obfuscated ? "cut-o" : "cut", DateTime.UtcNow.AddHours(-4));
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (string id in RecoveryKit.IdsOf(articles, lostName)) options.MissingMessageIds.Add(id);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], options);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);

        // The recovery volumes came, the repair of frame-a.bin starts: the app ends.
        DownloadJob job;
        using (var breakpoint = new LogBreakpoint(session.Log, e => e.Source == "PostProcess" && e.Message.Contains(": repairing ", StringComparison.Ordinal)))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Frames"));
            await breakpoint.WaitReachedAsync(session, job.Id, "The repair of frame-a.bin");
            await breakpoint.CloseWhileHeldAsync(world, session);
        }
        string folder = job.Folder;
        Assert.Equal(JobStatus.Queued, RecoveryKit.StoredJob(paths, job.Id).Status);
        // What the repair cut off by the crash left: its temporary file, the first five slices of frame-a.bin rebuilt.
        byte[] partial = new byte[frameA.Length];
        Array.Copy(frameA, partial, 5 * slice);
        string temp = Path.Combine(folder, "frame-a.bin.gleaner-repair");
        File.WriteAllBytes(temp, partial);

        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);

        string listing = JourneyKit.Listing(folder);
        string pathA = Path.Combine(folder, "frame-a.bin");
        Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(pathA, frameA),
            $"After the restart the job is {JobWatcher.Describe(finished)}{Environment.NewLine}frame-a.bin rebuilt: {JourneyKit.SameBytes(pathA, frameA)}. "
            + $"Folder: {listing}{Environment.NewLine}{E2e.LogTail(restarted, 16)}");
        Assert.False(File.Exists(temp), "The repair's leftover is still there. Folder: " + listing);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, "frame-b.bin"), frameB), "frame-b.bin is not under its real name. Folder: " + listing);
        RecoveryKit.AssertCompletedOutputsExist(finished, listing);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
        Assert.DoesNotContain(E2e.BodyRequests(demo, logStart), id => !options.MissingMessageIds.Contains(id));
    }

    // ---- A file finished right before the app ended ------------------------------------------------------------------

    [Fact]
    public async Task File_finished_right_before_the_app_ended_and_held_open_by_a_player_is_completed_in_place_after_a_restart()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        DownloadJob job;
        DownloadJobSnapshot first;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, [E2e.File(group, DemoAssets.RandomName)]));
            first = await watcher.WaitAsync(job.Id, session: session);
        }
        Assert.Equal(JobStatus.Completed, first.Status);
        string output = E2e.JobFile(first, DemoAssets.RandomName).OutputPath!;
        string folder = Path.GetDirectoryName(output)!;
        await world.CloseSessionAsync(session);

        // The app ended right after the file was moved into place: the stored queue still has it downloading.
        RecoveryKit.MarkUnfinishedInStore(paths, job.Id);
        int logStart = E2e.LogCount(demo);
        DownloadJobSnapshot finished;
        AppSession restarted;
        using (new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read)) // a player has it open
        {
            restarted = world.OpenSession(paths);
            using var watcher = new JobWatcher(restarted.Downloads);
            restarted.Start();
            finished = await watcher.WaitAsync(job.Id, session: restarted);
        }
        string listing = JourneyKit.Listing(folder);
        Assert.True(finished.Status == JobStatus.Completed,
            JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(restarted));
        Assert.True(RecoveryKit.SamePath(output, E2e.JobFile(finished, DemoAssets.RandomName).OutputPath), JobWatcher.Describe(finished));
        Assert.Empty(E2e.BodyRequests(demo, logStart));
        Assert.True(JourneyKit.SameBytes(output, DemoOriginals.Data(DemoAssets.RandomName)), "The file changed.");
        Assert.Equal(new[] { DemoAssets.RandomName }, JourneyKit.Entries(folder));
    }

    [Fact]
    public async Task File_moved_into_place_right_before_the_app_ended_is_not_downloaded_again_when_the_last_queue_save_came_before_its_last_parts()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        DownloadJob job;
        DownloadJobSnapshot first;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, [E2e.File(group, DemoAssets.RandomName)]));
            first = await watcher.WaitAsync(job.Id, session: session);
        }
        string output = E2e.JobFile(first, DemoAssets.RandomName).OutputPath!;
        string folder = Path.GetDirectoryName(output)!;
        await world.CloseSessionAsync(session);

        // The queue is saved at most every two seconds while parts come in, and finishing a file moves it into place right
        // after its last part: when the app ends then, the last save has the file downloading with its last parts pending.
        RecoveryKit.MarkUnfinishedInStore(paths, job.Id, pendingTail: 2);
        var pending = RecoveryKit.PendingInStore(paths, job.Id);
        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher2.WaitAsync(job.Id, session: restarted);

        string listing = JourneyKit.Listing(folder);
        var asked = E2e.BodyRequests(demo, logStart);
        var again = asked.Where(id => !pending.Contains(id)).ToList();
        Assert.True(again.Count == 0 && RecoveryKit.NumberedCopies(folder).Count == 0,
            $"The file was in place with all {first.Files[0].Segments} parts, the stored queue missed {pending.Count} of them: after the restart "
            + $"{asked.Count} parts were downloaded ({again.Count} recorded as downloaded before) and the folder holds {listing}. "
            + JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(restarted, 12));
        Assert.True(finished.Status == JobStatus.Completed && RecoveryKit.SamePath(output, E2e.JobFile(finished, DemoAssets.RandomName).OutputPath),
            JobWatcher.Describe(finished));
        Assert.True(JourneyKit.SameBytes(output, DemoOriginals.Data(DemoAssets.RandomName)), "The file differs from the original.");
    }

    // ---- The same post downloaded twice into one folder ---------------------------------------------------------------

    [Fact]
    public async Task Same_post_downloaded_by_two_jobs_into_one_folder_keeps_each_jobs_own_copy_when_the_second_finished_right_before_the_app_ended()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(demo, configure: s => s.SubfolderPerJob = false);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        string nzb = Path.Combine(world.Root, "random.nzb");
        session.ExportNzb(group, [E2e.File(group, DemoAssets.RandomName)], nzb);
        DownloadJob firstJob, secondJob;
        string firstOutput, secondOutput;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            firstJob = session.ImportNzb(nzb);
            secondJob = session.ImportNzb(nzb, paused: true);
            var firstDone = await watcher.WaitAsync(firstJob.Id, session: session);
            session.Downloads.ResumeJob(secondJob.Id);
            var secondDone = await watcher.WaitAsync(secondJob.Id, session: session);
            firstOutput = E2e.JobFile(firstDone, DemoAssets.RandomName).OutputPath!;
            secondOutput = E2e.JobFile(secondDone, DemoAssets.RandomName).OutputPath!;
        }
        Assert.Equal(DemoAssets.RandomName, Path.GetFileName(firstOutput));
        Assert.Equal("random-data (1).bin", Path.GetFileName(secondOutput));
        string folder = Path.GetDirectoryName(firstOutput)!;
        await world.CloseSessionAsync(session);

        // The second job's file was moved into place right before the app ended.
        RecoveryKit.MarkUnfinishedInStore(paths, secondJob.Id);
        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var done = await watcher2.WaitAsync(secondJob.Id, session: restarted);

        string listing = JourneyKit.Listing(folder);
        Assert.True(done.Status == JobStatus.Completed, JobWatcher.Describe(done) + Environment.NewLine + E2e.LogTail(restarted));
        Assert.True(RecoveryKit.SamePath(secondOutput, E2e.JobFile(done, DemoAssets.RandomName).OutputPath),
            $"The second job took \"{E2e.JobFile(done, DemoAssets.RandomName).OutputPath}\". Folder: {listing}");
        var firstNow = restarted.Downloads.GetSnapshot().Single(j => j.Id == firstJob.Id);
        Assert.True(RecoveryKit.SamePath(firstOutput, E2e.JobFile(firstNow, DemoAssets.RandomName).OutputPath), JobWatcher.Describe(firstNow));
        Assert.Empty(E2e.BodyRequests(demo, logStart));
        Assert.Equal(new[] { "random-data (1).bin", DemoAssets.RandomName }, JourneyKit.Entries(folder));
        byte[] original = DemoOriginals.Data(DemoAssets.RandomName);
        Assert.True(JourneyKit.SameBytes(firstOutput, original) && JourneyKit.SameBytes(secondOutput, original), "A copy changed. Folder: " + listing);
    }

    // ---- An .nfo with its set's PAR2 files -----------------------------------------------------------------------------

    [Fact]
    public async Task Job_of_one_nfo_with_its_sets_par2_files_completes_without_fetching_a_volume_or_touching_the_sets_other_files()
    {
        var (content, articles, nfo) = RecoveryKit.NfoZipSet(SetGroup, "Nfo Set", "nfo-set", DateTime.UtcNow.AddHours(-3));
        await using var demo = JourneyKit.StartServer([content], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup, s => s.SubfolderPerJob = false);
        string folder = Path.GetFullPath(session.Settings.DownloadFolder!);
        Directory.CreateDirectory(folder);

        // An earlier download left a damaged copy of the set's zip in the download folder.
        byte[] damaged = DemoOriginals.Data(DemoOriginals.ZipName).ToArray();
        Array.Clear(damaged, 100_000, 20_000);
        string zipPath = Path.Combine(folder, "nfo-set.zip");
        File.WriteAllBytes(zipPath, damaged);
        var written = File.GetLastWriteTimeUtc(zipPath);

        var volumeIds = articles.Where(a => a.Subject.Contains(".vol", StringComparison.Ordinal)).Select(a => a.MessageId).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(volumeIds);
        int logStart = E2e.LogCount(demo);
        using var watcher = new JobWatcher(session.Downloads);
        var job = Assert.Single(session.QueueDownload(group, [E2e.File(group, "nfo-set.nfo")]));
        Assert.Equal(5, job.Files.Count); // the .nfo, the index and the three volumes (held back)
        var finished = await watcher.WaitAsync(job.Id, session: session);

        string listing = JourneyKit.Listing(folder);
        Assert.True(finished.Status == JobStatus.Completed,
            JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        var asked = E2e.BodyRequests(demo, logStart);
        Assert.True(!asked.Any(volumeIds.Contains), "A recovery volume was fetched for a job of one .nfo: " + string.Join(", ", asked.Where(volumeIds.Contains)));
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, "nfo-set.nfo"), nfo), "The .nfo differs. Folder: " + listing);
        Assert.True(JourneyKit.SameBytes(zipPath, damaged) && File.GetLastWriteTimeUtc(zipPath) == written,
            "The set's zip that is not the job's was changed. Folder: " + listing);
        Assert.Equal(new[] { "nfo-set.nfo", "nfo-set.par2", "nfo-set.zip" }, JourneyKit.Entries(folder));
    }

    // ---- Archives deleted after the extraction, then another file of the set ---------------------------------------

    [Fact]
    public async Task Set_job_whose_zip_was_deleted_after_extraction_takes_another_file_of_the_set_without_rebuilding_it_or_fetching_volumes()
    {
        var (content, articles, nfo) = RecoveryKit.NfoZipSet(SetGroup, "Pack Set", "pack-set", DateTime.UtcNow.AddHours(-3));
        await using var demo = JourneyKit.StartServer([content], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup, s => s.DeleteArchivesAfterExtract = true);
        var volumeIds = articles.Where(a => a.Subject.Contains(".vol", StringComparison.Ordinal)).Select(a => a.MessageId).ToHashSet(StringComparer.Ordinal);
        using var watcher = new JobWatcher(session.Downloads);

        // The zip (with the set's PAR2 index; the volumes held back): extracted, then deleted.
        var job = Assert.Single(session.QueueDownload(group, [E2e.File(group, "pack-set.zip")]));
        var first = await watcher.WaitAsync(job.Id, session: session);
        string folder = first.Folder;
        string listing = JourneyKit.Listing(folder);
        Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.False(File.Exists(Path.Combine(folder, "pack-set.zip")), "The zip was not deleted after the extraction. Folder: " + listing);
        JourneyKit.AssertZipExtracted(folder);

        // The .nfo of the same set joins the job: post-processing runs again with the zip gone on purpose.
        int logStart = E2e.LogCount(demo);
        int logMark = JourneyKit.LogMark(session);
        var joined = Assert.Single(session.QueueDownload(group, [E2e.File(group, "pack-set.nfo")]));
        Assert.Equal(job.Id, joined.Id);
        var second = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);

        listing = JourneyKit.Listing(folder);
        Assert.True(second.Status == JobStatus.Completed, JobWatcher.Describe(second) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        var asked = E2e.BodyRequests(demo, logStart);
        Assert.True(!asked.Any(volumeIds.Contains), "Recovery volumes were fetched: " + string.Join(", ", asked.Where(volumeIds.Contains))
            + Environment.NewLine + JobWatcher.Describe(second) + Environment.NewLine + "Folder: " + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.False(File.Exists(Path.Combine(folder, "pack-set.zip")), "The deleted zip was rebuilt. Folder: " + listing);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, "pack-set.nfo"), nfo), "The .nfo differs. Folder: " + listing);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
        var expected = RecoveryKit.ZipEntryNames().Concat(["pack-set.nfo", "pack-set.par2"]).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(expected, JourneyKit.Entries(folder));
        Assert.Contains(JourneyKit.LogSince(session, logMark), e => e.Message.Contains("was extracted and deleted before; not rebuilt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Set_job_whose_zip_was_deleted_after_extraction_post_processes_a_joined_nfo_without_rebuilding_the_zip_or_fetching_volumes()
    {
        // As above, except that the set's PAR2 files are not added with the .nfo (AutoAddPar2ForSets turned off for that
        // pick): only the post-processing of the job with the zip deleted on purpose is looked at.
        var (content, articles, nfo) = RecoveryKit.NfoZipSet(SetGroup, "Kit Set", "kit-set", DateTime.UtcNow.AddHours(-3));
        await using var demo = JourneyKit.StartServer([content], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup, s => s.DeleteArchivesAfterExtract = true);
        var volumeIds = articles.Where(a => a.Subject.Contains(".vol", StringComparison.Ordinal)).Select(a => a.MessageId).ToHashSet(StringComparer.Ordinal);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, [E2e.File(group, "kit-set.zip")]));
        var first = await watcher.WaitAsync(job.Id, session: session);
        string folder = first.Folder;
        Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + E2e.LogTail(session));
        Assert.False(File.Exists(Path.Combine(folder, "kit-set.zip")), "The zip was not deleted after the extraction. Folder: " + JourneyKit.Listing(folder));

        session.Settings.AutoAddPar2ForSets = false;
        int logStart = E2e.LogCount(demo);
        int logMark = JourneyKit.LogMark(session);
        var joined = Assert.Single(session.QueueDownload(group, [E2e.File(group, "kit-set.nfo")]));
        Assert.Equal(job.Id, joined.Id);
        var second = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);

        string listing = JourneyKit.Listing(folder);
        Assert.True(second.Status == JobStatus.Completed, JobWatcher.Describe(second) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        var asked = E2e.BodyRequests(demo, logStart);
        Assert.True(!asked.Any(volumeIds.Contains), "Recovery volumes were fetched: " + string.Join(", ", asked.Where(volumeIds.Contains))
            + Environment.NewLine + E2e.LogTail(session));
        Assert.False(File.Exists(Path.Combine(folder, "kit-set.zip")), "The deleted zip was rebuilt. Folder: " + listing);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, "kit-set.nfo"), nfo), "The .nfo differs. Folder: " + listing);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
        var expected = RecoveryKit.ZipEntryNames().Concat(["kit-set.nfo", "kit-set.par2"]).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(expected, JourneyKit.Entries(folder));
        Assert.Contains(JourneyKit.LogSince(session, logMark), e => e.Message.Contains("kit-set.zip was extracted and deleted before; not rebuilt", StringComparison.Ordinal));
        RecoveryKit.AssertCompletedOutputsExist(second with { Files = second.Files.Where(f => !f.FileName.EndsWith(".zip", StringComparison.Ordinal)).ToList() }, listing);
    }

    // ---- A primary that keeps dropping connections --------------------------------------------------------------------

    [Fact]
    public async Task Primary_that_keeps_dropping_connections_during_a_large_download_warns_once_for_the_episode_and_logs_the_rest_at_debug()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer(options: new DemoServerOptions { MaxConnections = 20, DropAfterBodies = 2 });
        var session = world.OpenSession(world.Paths());
        var server = E2eWorld.AddDemoServer(session, demo.Port, "Flaky primary", connections: 3);
        session.Downloads.Tuning.RetryBaseDelay = TimeSpan.FromMilliseconds(20);
        session.Downloads.Tuning.MaxRetryDelay = TimeSpan.FromMilliseconds(200);
        session.Log.MinimumLevel = LogLevel.Debug;
        using var watcher = new JobWatcher(session.Downloads);
        session.Start();

        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var random = E2e.File(group, DemoAssets.RandomName);
        int bodiesBefore = E2e.BodyRequests(demo).Count;
        DownloadJobSnapshot finished;
        IReadOnlyList<LogEntry> entries;
        using (var recorder = new LogRecorder(session.Log))
        {
            var job = Assert.Single(session.QueueDownload(group, [random]));
            finished = await watcher.WaitAsync(job.Id, session: session);
            entries = recorder.Entries;
        }

        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        Assert.True(JourneyKit.SameBytes(E2e.JobFile(finished, DemoAssets.RandomName).OutputPath!, DemoOriginals.Data(DemoAssets.RandomName)),
            "random-data.bin differs from the original.");
        int drops = E2e.BodyRequests(demo).Count - bodiesBefore - random.TotalParts;
        Assert.True(drops >= 8, $"The server dropped only {drops} connections; the test needs an episode of them.");

        var loud = entries.Where(e => e.Level >= LogLevel.Warning).ToList();
        Assert.True(loud.Count == 1 && loud[0].Message.Contains("Flaky primary", StringComparison.Ordinal),
            $"{drops} dropped connections while one {random.TotalParts}-part file downloaded gave {loud.Count} warnings or errors (one expected):"
            + Environment.NewLine + JourneyKit.Describe(loud.Take(12)));
        var quiet = entries.Where(e => e.Level == LogLevel.Debug && e.Source == "Download" && e.Message.Contains("Flaky primary", StringComparison.Ordinal)
                                       && e.Message.Contains("failed", StringComparison.Ordinal)).ToList();
        Assert.True(quiet.Count >= drops - 1,
            $"{drops} drops, one warning, but only {quiet.Count} of the others are in the Debug log:" + Environment.NewLine + JourneyKit.Describe(quiet.Take(12)));
    }
}
