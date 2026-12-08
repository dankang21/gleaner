using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Download journeys around "Remove with its files" and the guards that keep the user's files apart from a job's (the
/// queue saved before a post-processing run, outputs followed after a run that was cut off, the check that a file is
/// still the job's before "Remove with its files" deletes it, files finished right before the app ended found again,
/// archives deleted only by the run that extracted them), driven through whole flows: every way a job can save its
/// files followed by Remove with its files next to the user's own files, the app ending in each stage of
/// post-processing with the queue as stored before the run, a file finished right before the app ended (UU and yEnc,
/// held open by a player), a new archive under the name of one extracted and deleted before, a set whose archives were
/// deleted taking a damaged archive, and a queue that cannot be saved while a job is post-processed. Real AppSession,
/// DownloadManager and PostProcessor against demo NNTP servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class RemovalJourneyTests
{
    private const string SetGroup = "alt.binaries.journey.sets";
    private const string ObfuscatedGroup = "alt.binaries.journey.obfuscated";
    private const string ObfuscatedName = "Pz8Kd3Vq7Wm.bin";

    // ---- Remove with its files after every way a job saves files ------------------------------------------------------

    [Theory]
    [InlineData("plain set")]
    [InlineData("flat single file")]
    [InlineData("set, archives deleted after extraction")]
    [InlineData("set, archives kept")]
    [InlineData("set post-processed again after a file was added")]
    public async Task Remove_with_files_deletes_every_file_the_job_saved_and_none_of_the_users(string flow)
    {
        var posted = DateTime.UtcNow.AddHours(-3);
        DemoGroup content;
        IReadOnlyCollection<string> extracted = [];
        switch (flow)
        {
            case "plain set":
                content = JourneyKit.Group(SetGroup, RecoveryKit.SetArticles("Plain Set",
                [
                    ("track01.flac", RecoveryKit.RandomBytes(150_000, 101), 64 * 1024),
                    ("track02.flac", RecoveryKit.RandomBytes(170_000, 102), 64 * 1024),
                    ("cover.jpg", RecoveryKit.RandomBytes(40_000, 103), 64 * 1024),
                ], "plain", posted));
                break;
            case "flat single file":
                content = JourneyKit.Group(SetGroup, RemovalKit.YEncArticles("lonely.bin", RecoveryKit.RandomBytes(100_000, 104), 64 * 1024, "flat", "", posted));
                break;
            default:
                (content, _, _) = RecoveryKit.NfoZipSet(SetGroup, "Pack Set", "pack-set", posted);
                extracted = RecoveryKit.ZipEntryNames();
                break;
        }
        await using var demo = JourneyKit.StartServer([content], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld(); // disposed first: its sessions close while the server still runs
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup,
            s => s.DeleteArchivesAfterExtract = flow == "set, archives deleted after extraction");
        using var watcher = new JobWatcher(session.Downloads);

        DownloadJob job;
        DownloadJobSnapshot finished;
        if (flow == "set post-processed again after a file was added")
        {
            job = Assert.Single(session.QueueDownload(group, [E2e.File(group, "pack-set.zip")]));
            var first = await watcher.WaitAsync(job.Id, session: session);
            Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + E2e.LogTail(session));
            Assert.Equal(job.Id, Assert.Single(session.QueueDownload(group, [E2e.File(group, "pack-set.nfo")])).Id);
            finished = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        }
        else
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot()));
            finished = await watcher.WaitAsync(job.Id, session: session);
        }
        Assert.True(finished.Status == JobStatus.Completed,
            JobWatcher.Describe(finished) + Environment.NewLine + JourneyKit.Listing(finished.Folder) + Environment.NewLine + E2e.LogTail(session));
        if (flow == "flat single file")
        {
            Assert.True(RecoveryKit.SamePath(finished.Folder, session.Settings.DownloadFolder), $"The single file was saved in \"{finished.Folder}\".");
        }

        await RemovalCheck.RemoveWithFilesAsync(world, session, job.Id, extracted, flow);
    }

    [Fact]
    public async Task Remove_with_files_after_par2_gave_an_obfuscated_download_its_real_name_deletes_it_under_that_name()
    {
        var (content, _) = RecoveryKit.ObfuscatedPack(DateTime.UtcNow, ObfuscatedGroup, ObfuscatedName);
        await using var demo = JourneyKit.StartServer([content], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ObfuscatedGroup);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Obfuscated Pack"));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string zipPath = Path.Combine(finished.Folder, DemoOriginals.ZipName);
        Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(zipPath, DemoOriginals.Data(DemoOriginals.ZipName)),
            JobWatcher.Describe(finished) + Environment.NewLine + JourneyKit.Listing(finished.Folder) + Environment.NewLine + E2e.LogTail(session));
        Assert.False(File.Exists(Path.Combine(finished.Folder, ObfuscatedName)), "The obfuscated name is still there: " + JourneyKit.Listing(finished.Folder));

        await RemovalCheck.RemoveWithFilesAsync(world, session, job.Id, RecoveryKit.ZipEntryNames(), "an obfuscated zip PAR2 renamed");
    }

    [Fact]
    public async Task Remove_with_files_after_par2_rebuilt_a_file_no_server_has_deletes_the_rebuilt_file_and_none_of_the_users()
    {
        const string lostName = "Wq3Rt8Yp1Zx.bin";
        const string keptName = "Lm4Nb7Vc2Kj.bin";
        byte[] frameA = RecoveryKit.RandomBytes(150_000, 105);
        byte[] frameB = RecoveryKit.RandomBytes(300_000, 106);
        var par2 = RecoveryKit.Par2For([("frame-a.bin", frameA), ("frame-b.bin", frameB)], "frames", 16 * 1024, 12, 2);
        var files = new List<(string, byte[], int)> { (lostName, frameA, 64 * 1024), (keptName, frameB, 64 * 1024) };
        files.AddRange(par2.Select(p => (p.Name, p.Data, 64 * 1024)));
        var articles = RecoveryKit.SetArticles("Frames", files, "frames", DateTime.UtcNow.AddHours(-4));
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (string id in RecoveryKit.IdsOf(articles, lostName)) options.MissingMessageIds.Add(id); // no server has it
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot()));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string listing = JourneyKit.Listing(finished.Folder);
        Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(Path.Combine(finished.Folder, "frame-a.bin"), frameA),
            JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));

        await RemovalCheck.RemoveWithFilesAsync(world, session, job.Id, [], "a file no server has, rebuilt by PAR2");
    }

    /// <summary>
    /// A file with an article no server has is repaired by PAR2 where it is (the recovery volumes come on demand); then the
    /// job is removed with its files. As yEnc the hole is at its place in the file; as UU (no offsets, no declared size)
    /// the parts were joined without it, and the repaired file is longer than what was downloaded.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remove_with_files_after_par2_repaired_a_damaged_file_in_place_deletes_the_repaired_file(bool uu)
    {
        string name = uu ? "letters.txt" : "letters.bin";
        byte[] data = RecoveryKit.RandomBytes(60_000, uu ? 107 : 108);
        var par2 = RecoveryKit.Par2For([(name, data)], "letters", 4096, 16, 2);
        var posted = DateTime.UtcNow.AddHours(-2);
        int count = 1 + par2.Count;
        var articles = uu
            ? RemovalKit.UUArticles(name, data, 3, "rep-uu", RemovalKit.SetPrefix("Letters", 1, count), posted)
            : RemovalKit.YEncArticles(name, data, 20_000, "rep-y", RemovalKit.SetPrefix("Letters", 1, count), posted);
        Assert.Equal(3, articles.Count);
        string lostPart = articles[1].MessageId;
        articles.AddRange(RemovalKit.Par2Articles(par2, "Letters", 2, count, uu ? "rep-uu-par2" : "rep-y-par2", posted));
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(lostPart);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        using var watcher = new JobWatcher(session.Downloads);

        // One job named by the user: the UU subjects lack the "yEnc" of the PAR2 posts, so they are no set of their own.
        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Letters"));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string path = Path.Combine(finished.Folder, name);
        string listing = JourneyKit.Listing(finished.Folder);
        Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(path, data),
            $"{JobWatcher.Describe(finished)}{Environment.NewLine}repaired: {JourneyKit.SameBytes(path, data)}; {listing}{Environment.NewLine}{E2e.LogTail(session)}");
        var file = E2e.JobFile(finished, name);
        Assert.True(file.Status == FileStatus.Completed && RecoveryKit.SamePath(file.OutputPath, path), JobWatcher.Describe(finished));

        await RemovalCheck.RemoveWithFilesAsync(world, session, job.Id, [], uu ? "a UU file repaired by PAR2" : "a yEnc file repaired by PAR2");
    }

    [Fact]
    public async Task Remove_with_files_of_a_job_interrupted_by_closing_the_app_and_finished_in_the_next_session_deletes_its_files()
    {
        byte[] a = RecoveryKit.RandomBytes(320_000, 109);
        byte[] b = RecoveryKit.RandomBytes(320_000, 110);
        var articles = RecoveryKit.SetArticles("Slow Set", [("part-a.bin", a, 16 * 1024), ("part-b.bin", b, 16 * 1024)], "slow",
            DateTime.UtcNow.AddHours(-2));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup, s => s.Servers[0].Connections = 2);

        // A slow server: the app is closed while the job downloads.
        demo.Options.ResponseDelayMs = 40;
        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot()));
        await E2e.WaitForQueueAsync(session.Downloads, q => q.Single(j => j.Id == job.Id).Files.Sum(f => f.SegmentsDone) >= 4,
            "a few parts of the job to be downloaded");
        await world.CloseSessionAsync(session);
        var stored = RecoveryKit.StoredJob(paths, job.Id);
        int storedDone = stored.Files.Sum(f => f.Segments.Count(s => s.State == SegmentState.Done));
        Assert.True(stored.Status != JobStatus.Completed && storedDone >= 4 && storedDone < 40,
            $"The close did not interrupt the download: the stored job is {stored.Status} with {storedDone} of 40 parts done.");

        demo.Options.ResponseDelayMs = 0;
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);
        Assert.True(finished.Status == JobStatus.Completed
                    && JourneyKit.SameBytes(Path.Combine(finished.Folder, "part-a.bin"), a)
                    && JourneyKit.SameBytes(Path.Combine(finished.Folder, "part-b.bin"), b),
            JobWatcher.Describe(finished) + Environment.NewLine + JourneyKit.Listing(finished.Folder) + Environment.NewLine + E2e.LogTail(restarted));

        await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, [], "a job interrupted by closing the app");
    }

    [Fact]
    public async Task Remove_with_files_of_a_job_whose_file_was_finished_in_place_after_the_app_ended_before_the_queue_save_deletes_it()
    {
        byte[] data = RecoveryKit.RandomBytes(110_000, 111);
        var articles = RemovalKit.YEncArticles("in-place.bin", data, 25_000, "inplace", "", DateTime.UtcNow.AddHours(-2));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        DownloadJob job;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "In Place"));
            Assert.Equal(JobStatus.Completed, (await watcher.WaitAsync(job.Id, session: session)).Status);
        }
        await world.CloseSessionAsync(session);

        // The app ended right after the file was moved into place, before the queue was saved.
        RecoveryKit.MarkUnfinishedInStore(paths, job.Id);
        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher2.WaitAsync(job.Id, session: restarted);
        Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(Path.Combine(finished.Folder, "in-place.bin"), data),
            JobWatcher.Describe(finished) + Environment.NewLine + JourneyKit.Listing(finished.Folder) + Environment.NewLine + E2e.LogTail(restarted));
        Assert.Empty(E2e.BodyRequests(demo, logStart));

        await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, [], "a file finished in place after the app ended");
    }

    // ---- The app ends during post-processing; the queue is as stored before the run --------------------------------------

    /// <summary>
    /// The app ends (a crash, a power cut) while the job is in a stage of post-processing: the stored queue is the one
    /// saved right before the run, so it knows nothing of what the run did (PAR2 gave the obfuscated zip its real name,
    /// repaired it under that name, extracted it). The next start finishes the job without downloading, renaming or
    /// extracting anything twice, and Remove with its files then deletes the job's files.
    /// </summary>
    [Theory]
    [InlineData("Verifying")]
    [InlineData("Repairing")]
    [InlineData("Extracting")]
    public async Task App_ending_while_a_job_is_post_processed_completes_after_a_restart_from_the_queue_stored_before_the_run(string stage)
    {
        var (content, zipIds) = RecoveryKit.ObfuscatedPack(DateTime.UtcNow, ObfuscatedGroup, ObfuscatedName);
        var options = new DemoServerOptions { MaxConnections = 20 };
        if (stage == "Repairing") options.MissingMessageIds.Add(zipIds[DemoBinariesGroup.MissingZipPart - 1]);
        await using var demo = JourneyKit.StartServer([content], options);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ObfuscatedGroup);
        Func<LogEntry, bool> crashPoint = stage switch
        {
            // PAR2 has checked the files (the zip is found under the obfuscated name) and is about to rename it.
            "Verifying" => e => e.Source == "PostProcess" && e.Message.Contains(" file(s): ", StringComparison.Ordinal)
                                && e.Message.Contains(" renamed, ", StringComparison.Ordinal),
            // The repair wrote the zip under its real name and deleted the damaged obfuscated copy.
            "Repairing" => e => e.Source == "PostProcess" && e.Message.Contains("deleted the damaged copy " + ObfuscatedName, StringComparison.Ordinal),
            // The renamed zip was extracted.
            _ => e => e.Source == "Extract" && e.Message == DemoOriginals.ZipName + ": OK",
        };

        DownloadJob job;
        using (var snapshot = new QueueSnapshotter(session.Log, paths, Path.Combine(world.Root, "queue-before-run"), QueueSnapshotter.IsRunStart))
        using (var breakpoint = new LogBreakpoint(session.Log, crashPoint))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Obfuscated Pack"));
            await breakpoint.WaitReachedAsync(session, job.Id, stage);
            await breakpoint.CloseWhileHeldAsync(world, session);
            snapshot.RestoreInto(paths); // a crash: nothing saved after the run started reached the disk
        }
        string folder = job.Folder;
        string zipPath = Path.Combine(folder, DemoOriginals.ZipName);
        var stored = RecoveryKit.StoredJob(paths, job.Id);
        var storedZip = stored.Files.Single(f => !f.FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
        Assert.True(stored.Status == JobStatus.Verifying && !stored.PostProcessed && RecoveryKit.SamePath(storedZip.OutputPath, Path.Combine(folder, ObfuscatedName)),
            $"The stored queue is not the one before the run: {stored.Status} (post-processed: {stored.PostProcessed}), the zip at \"{storedZip.OutputPath}\".");

        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);

        string listing = JourneyKit.Listing(folder);
        Assert.True(finished.Status == JobStatus.Completed,
            $"After the app ended while {stage}: {JobWatcher.Describe(finished)}{Environment.NewLine}{listing}{Environment.NewLine}{E2e.LogTail(restarted)}");
        var zip = finished.Files.Single(f => !f.FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
        Assert.True(RecoveryKit.SamePath(zip.OutputPath, zipPath), $"The queue has the zip at \"{zip.OutputPath}\". Folder: {listing}");
        Assert.True(JourneyKit.SameBytes(zipPath, DemoOriginals.Data(DemoOriginals.ZipName)), "The zip differs from the original. Folder: " + listing);
        Assert.False(File.Exists(Path.Combine(folder, ObfuscatedName)), "The obfuscated name came back. Folder: " + listing);
        JourneyKit.AssertZipExtracted(folder);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
        RecoveryKit.AssertCompletedOutputsExist(finished, listing);
        Assert.Empty(E2e.BodyRequests(demo, logStart));

        await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, RecoveryKit.ZipEntryNames(), $"after the app ended while {stage}");
    }

    // ---- Finished right before the app ended, the stored queue without its last parts ---------------------------------

    /// <summary>
    /// The file was moved into place right before the app ended, and the last queue save came before its last two parts:
    /// after the restart only those two are downloaded, into the same file (no " (1)" copy). With
    /// <paramref name="heldByPlayer"/> a player has the file open (sharing it for reading only) during the restart: the
    /// file cannot be taken back then; once the player is closed, Retry fetches the two parts.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task File_moved_into_place_right_before_the_app_ended_without_its_last_parts_in_the_stored_queue_fetches_only_those(bool uu, bool heldByPlayer)
    {
        string name = uu ? "tail-notes.txt" : "tail-data.bin";
        byte[] data = RecoveryKit.RandomBytes(150_000, uu ? 112 : 113);
        var posted = DateTime.UtcNow.AddHours(-2);
        var articles = uu
            ? RemovalKit.UUArticles(name, data, 6, "tail-uu", "", posted)
            : RemovalKit.YEncArticles(name, data, 25_000, "tail-y", "", posted);
        Assert.Equal(6, articles.Count);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        DownloadJob job;
        string output;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Tail"));
            var first = await watcher.WaitAsync(job.Id, session: session);
            Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + E2e.LogTail(session));
            output = E2e.JobFile(first, name).OutputPath!;
        }
        string folder = Path.GetDirectoryName(output)!;
        await world.CloseSessionAsync(session);

        RecoveryKit.MarkUnfinishedInStore(paths, job.Id, pendingTail: 2);
        var pending = RecoveryKit.PendingInStore(paths, job.Id);
        int logStart = E2e.LogCount(demo);
        FileStream? player = heldByPlayer ? new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        try
        {
            var restarted = world.OpenSession(paths);
            using var watcher = new JobWatcher(restarted.Downloads);
            restarted.Start();
            var finished = await watcher.WaitAsync(job.Id, session: restarted);
            if (player is not null && E2e.JobFile(finished, name).Status != FileStatus.Completed)
            {
                // The file could not be taken back while the player had it: it is as it was, nothing was downloaded.
                Assert.True(E2e.BodyRequests(demo, logStart).Count == 0 && RecoveryKit.NumberedCopies(folder).Count == 0 && JourneyKit.SameBytes(output, data),
                    $"While the player had the file: {E2e.BodyRequests(demo, logStart).Count} parts downloaded, folder {JourneyKit.Listing(folder)}, "
                    + $"file intact: {JourneyKit.SameBytes(output, data)}. {JobWatcher.Describe(finished)}");
                await player.DisposeAsync();
                player = null;
                restarted.Downloads.RetryJob(job.Id);
                finished = await watcher.WaitAsync(job.Id, occurrence: 2, session: restarted);
            }

            string listing = JourneyKit.Listing(folder);
            var asked = E2e.BodyRequests(demo, logStart);
            Assert.True(asked.Count == pending.Count && asked.All(pending.Contains) && RecoveryKit.NumberedCopies(folder).Count == 0,
                $"The stored queue missed {pending.Count} parts of the file in place: {asked.Count} parts were downloaded "
                + $"({asked.Count(id => !pending.Contains(id))} of them recorded as downloaded before) and the folder holds {listing}."
                + Environment.NewLine + JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(restarted, 14));
            var file = E2e.JobFile(finished, name);
            Assert.True(finished.Status == JobStatus.Completed && file.Status == FileStatus.Completed && RecoveryKit.SamePath(file.OutputPath, output),
                JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(restarted, 14));
            Assert.True(JourneyKit.SameBytes(output, data), "The file differs from the original. Folder: " + listing);
            Assert.Equal(new[] { name }, JourneyKit.Entries(folder));

            // The player is closed; the file finished in place is the job's and goes with it.
            if (player is not null)
            {
                await player.DisposeAsync();
                player = null;
            }
            await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, [], uu ? "a UU file finished in place" : "a yEnc file finished in place");
        }
        finally
        {
            if (player is not null) await player.DisposeAsync();
        }
    }

    // ---- Finished before the app ended, but locked at the next start -------------------------------------------------

    [Fact]
    public async Task File_finished_before_the_app_ended_that_was_locked_at_the_next_start_is_finished_in_place_by_retry_without_downloading_it()
    {
        byte[] data = RecoveryKit.RandomBytes(130_000, 114);
        var articles = RemovalKit.YEncArticles("locked.bin", data, 25_000, "locked", "", DateTime.UtcNow.AddHours(-2));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        DownloadJob job;
        string output;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Locked"));
            var first = await watcher.WaitAsync(job.Id, session: session);
            Assert.Equal(JobStatus.Completed, first.Status);
            output = E2e.JobFile(first, "locked.bin").OutputPath!;
        }
        string folder = Path.GetDirectoryName(output)!;
        await world.CloseSessionAsync(session);
        RecoveryKit.MarkUnfinishedInStore(paths, job.Id);

        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        DownloadJobSnapshot finished;
        using (new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.None)) // a program holds it without sharing
        {
            restarted.Start();
            finished = await watcher2.WaitAsync(job.Id, session: restarted);
        }
        var file = E2e.JobFile(finished, "locked.bin");
        Assert.True(file.Status != FileStatus.Completed && (file.Error ?? "").Contains("retry", StringComparison.OrdinalIgnoreCase),
            $"A file that could not be checked: {JobWatcher.Describe(finished)}");
        Assert.Empty(E2e.BodyRequests(demo, logStart));
        Assert.Empty(RecoveryKit.NumberedCopies(folder));

        // The program is closed; the user retries as the message says.
        restarted.Downloads.RetryJob(job.Id);
        finished = await watcher2.WaitAsync(job.Id, occurrence: 2, session: restarted);
        string listing = JourneyKit.Listing(folder);
        file = E2e.JobFile(finished, "locked.bin");
        Assert.True(finished.Status == JobStatus.Completed && file.Status == FileStatus.Completed && RecoveryKit.SamePath(file.OutputPath, output),
            JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(restarted, 12));
        Assert.Empty(E2e.BodyRequests(demo, logStart));
        Assert.Equal(new[] { "locked.bin" }, JourneyKit.Entries(folder));
        Assert.True(JourneyKit.SameBytes(output, data), "The file changed.");

        await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, [], "a file finished in place by Retry");
    }

    // ---- Two sets in one folder whose failed files have equal sizes, one of them rebuilt by PAR2 -----------------------

    /// <summary>
    /// Two obfuscated sets queued into one folder (one job); no server has either posted data file, both of the same
    /// size. PAR2 rebuilds the first set's file under its real name, the second set has too little recovery data. Which
    /// failed file the rebuilt one belongs to cannot be told: neither may take it (above all not the other set's). Once
    /// the servers have the articles again, Retry completes both sets under their real names.
    /// </summary>
    [Fact]
    public async Task Two_sets_in_one_folder_with_equal_sized_failed_files_adopt_nothing_wrongly_and_retry_completes_both()
    {
        const string alphaPosted = "Ab3Cd4Ef5Gh.bin";
        const string betaPosted = "Ij6Kl7Mn8Op.bin";
        byte[] alpha = RecoveryKit.RandomBytes(96_000, 118);
        byte[] beta = RecoveryKit.RandomBytes(96_000, 119);
        var alphaPar2 = RecoveryKit.Par2For([("alpha.bin", alpha)], "alpha", 16 * 1024, 8, 2); // 6 blocks of data, 8 to rebuild them
        var betaPar2 = RecoveryKit.Par2For([("beta.bin", beta)], "beta", 16 * 1024, 2, 1); // too few to rebuild beta.bin
        var posted = DateTime.UtcNow.AddHours(-3);
        var articles = RecoveryKit.SetArticles("Alpha Set", [(alphaPosted, alpha, 32 * 1024), .. alphaPar2.Select(p => (p.Name, p.Data, 64 * 1024))],
            "alpha", posted);
        articles.AddRange(RecoveryKit.SetArticles("Beta Set", [(betaPosted, beta, 32 * 1024), .. betaPar2.Select(p => (p.Name, p.Data, 64 * 1024))],
            "beta", posted.AddMinutes(30)));
        var lost = RecoveryKit.IdsOf(articles, alphaPosted).Concat(RecoveryKit.IdsOf(articles, betaPosted)).ToList();
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (string id in lost) options.MissingMessageIds.Add(id);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), folder: "Two Sets"));
        var run1 = await watcher.WaitAsync(job.Id, session: session);
        string folder = run1.Folder;
        string alphaPath = Path.Combine(folder, "alpha.bin");
        string details = JobWatcher.Describe(run1) + Environment.NewLine + JourneyKit.Listing(folder) + Environment.NewLine + E2e.LogTail(session, 30);
        Assert.True(JourneyKit.SameBytes(alphaPath, alpha), "Premise: PAR2 rebuilt alpha.bin. " + details);
        var betaFile = E2e.JobFile(run1, betaPosted);
        Assert.True(betaFile.Status != FileStatus.Completed && !RecoveryKit.SamePath(betaFile.OutputPath, alphaPath),
            "The other set's failed file took the file PAR2 rebuilt for the first set. " + details);
        Assert.False(File.Exists(Path.Combine(folder, "beta.bin")), "beta.bin cannot exist yet. " + details);
        Assert.NotEqual(JobStatus.Completed, run1.Status);

        // The servers have the articles again (a backup server was added, or the outage is over): the user retries.
        foreach (string id in lost) E2e.SetArticleMissing(demo, id, missing: false);
        session.Downloads.RetryJob(job.Id);
        var run2 = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        string listing = JourneyKit.Listing(folder);
        details = JobWatcher.Describe(run2) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session, 30);
        Assert.True(run2.Status == JobStatus.Completed, details);
        Assert.True(JourneyKit.SameBytes(alphaPath, alpha) && JourneyKit.SameBytes(Path.Combine(folder, "beta.bin"), beta), "A set's file is wrong. " + details);
        betaFile = E2e.JobFile(run2, betaPosted);
        Assert.True(betaFile.Status == FileStatus.Completed && RecoveryKit.SamePath(betaFile.OutputPath, Path.Combine(folder, "beta.bin")), details);
        var alphaFile = E2e.JobFile(run2, alphaPosted);
        Assert.True(alphaFile.Status == FileStatus.Completed && JourneyKit.SameBytes(alphaFile.OutputPath!, alpha), details);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
    }

    // ---- A new archive under the name of one extracted and deleted before ----------------------------------------------

    [Fact]
    public async Task Repost_of_an_archive_extracted_and_deleted_before_is_saved_under_its_name_extracted_and_deleted_without_extracting_anything_twice()
    {
        byte[] readme = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Repost Set: read me first.\r\n", 40)));
        byte[] body = RecoveryKit.RandomBytes(90_000, 115);
        byte[] changes = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Fixed: the data was cut short in the first post.\r\n", 30)));
        byte[] zipV1 = RemovalKit.Zip(("readme.txt", readme), ("data.bin", body));
        byte[] zipV2 = RemovalKit.Zip(("readme.txt", readme), ("data.bin", body), ("changes.txt", changes));
        var posted = DateTime.UtcNow.AddHours(-6);
        var first = RemovalKit.YEncArticles("repost.zip", zipV1, 32 * 1024, "repost-v1", RemovalKit.SetPrefix("Repost Set", 1, 2), posted);
        var nfo = RemovalKit.YEncArticles("repost.nfo", readme, 32 * 1024, "repost-nfo", RemovalKit.SetPrefix("Repost Set", 2, 2), posted.AddMinutes(1));
        // The poster reposts the archive (fixed) under the same name, in another number of parts.
        var second = RemovalKit.YEncArticles("repost.zip", zipV2, 24 * 1024, "repost-v2", RemovalKit.SetPrefix("Repost Set", 1, 2), posted.AddHours(2));
        Assert.NotEqual(first.Count, second.Count);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, [.. first, .. nfo, .. second])], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup, s => s.DeleteArchivesAfterExtract = true);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, [PostOf(group, first[0].MessageId), PostOf(group, nfo[0].MessageId)]));
        var run1 = await watcher.WaitAsync(job.Id, session: session);
        string folder = run1.Folder;
        string zipPath = Path.Combine(folder, "repost.zip");
        Assert.True(run1.Status == JobStatus.Completed && !File.Exists(zipPath) && JourneyKit.SameBytes(Path.Combine(folder, "data.bin"), body),
            JobWatcher.Describe(run1) + Environment.NewLine + JourneyKit.Listing(folder) + Environment.NewLine + E2e.LogTail(session));

        int mark = JourneyKit.LogMark(session);
        Assert.Equal(job.Id, Assert.Single(session.QueueDownload(group, [PostOf(group, second[0].MessageId)])).Id);
        var run2 = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        string listing = JourneyKit.Listing(folder);
        var log = JourneyKit.LogSince(session, mark);
        Assert.True(run2.Status == JobStatus.Completed, JobWatcher.Describe(run2) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.True(RemovalKit.Logged(log, "Extract", "Extracting repost.zip") && JourneyKit.SameBytes(Path.Combine(folder, "changes.txt"), changes),
            "The repost saved under the name of the archive extracted before was not extracted. Folder: " + listing + Environment.NewLine + JourneyKit.Describe(log));
        Assert.False(File.Exists(zipPath), "The repost was not deleted after its extraction. Folder: " + listing);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
        Assert.Equal(new[] { "changes.txt", "data.bin", "readme.txt", "repost.nfo" }, JourneyKit.Entries(folder));

        await RemovalCheck.RemoveWithFilesAsync(world, session, job.Id, ["changes.txt", "data.bin", "readme.txt"], "a repost of an archive extracted before");
    }

    /// <summary>
    /// The archive of a set was extracted and deleted; the user lost the extracted files and queues an obfuscated repost of
    /// the archive into the same job. PAR2 gives the repost the archive's name; the app is closed right before the
    /// extraction. After the next start the repost (new data under the name of the archive extracted before) is extracted
    /// and deleted.
    /// </summary>
    [Fact]
    public async Task Obfuscated_repost_renamed_by_par2_to_an_archive_extracted_and_deleted_before_is_extracted_after_the_app_was_closed_before_its_extraction()
    {
        byte[] song = RecoveryKit.RandomBytes(120_000, 116);
        byte[] lyrics = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("La la la, the kit is complete.\r\n", 50)));
        byte[] zip = RemovalKit.Zip(("song.flac", song), ("lyrics.txt", lyrics));
        var par2 = RecoveryKit.Par2For([("kit.zip", zip)], "kit", 16 * 1024, 4, 1);
        var posted = DateTime.UtcNow.AddHours(-6);
        int count = 1 + par2.Count;
        var original = RemovalKit.YEncArticles("kit.zip", zip, 32 * 1024, "kit-zip", RemovalKit.SetPrefix("Kit Set", 1, count), posted);
        var par2Articles = RemovalKit.Par2Articles(par2, "Kit Set", 2, count, "kit-par2", posted);
        var repost = RemovalKit.YEncArticles("Xq7Lm2Pz9Tb.bin", zip, 24 * 1024, "kit-repost", RemovalKit.SetPrefix("Kit Set", 1, count), posted.AddHours(2));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, [.. original, .. par2Articles, .. repost])],
            new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup, s => s.DeleteArchivesAfterExtract = true);
        DownloadJob job;
        string folder;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, [PostOf(group, original[0].MessageId)]));
            var run1 = await watcher.WaitAsync(job.Id, session: session);
            folder = run1.Folder;
            Assert.True(run1.Status == JobStatus.Completed && !File.Exists(Path.Combine(folder, "kit.zip"))
                        && JourneyKit.SameBytes(Path.Combine(folder, "song.flac"), song),
                JobWatcher.Describe(run1) + Environment.NewLine + JourneyKit.Listing(folder) + Environment.NewLine + E2e.LogTail(session));
        }
        // The user lost the extracted files and wants them back from a repost.
        File.Delete(Path.Combine(folder, "song.flac"));
        File.Delete(Path.Combine(folder, "lyrics.txt"));

        IReadOnlyList<LogEntry> closing;
        using (var recorder = new LogRecorder(session.Log))
        using (var breakpoint = new LogBreakpoint(session.Log, e => e.Source == "Extract" && e.Message.StartsWith("Extracting kit.zip", StringComparison.Ordinal)))
        {
            Assert.Equal(job.Id, Assert.Single(session.QueueDownload(group, [PostOf(group, repost[0].MessageId)])).Id);
            await breakpoint.WaitReachedAsync(session, job.Id, "The extraction of the renamed repost");
            await breakpoint.CloseWhileHeldAsync(world, session);
            closing = recorder.Entries;
        }
        Assert.True(File.Exists(Path.Combine(folder, "kit.zip")) && !RemovalKit.Logged(closing, "Extract", "kit.zip: OK"),
            "Premise: PAR2 renamed the repost and the close came before its extraction. Folder: " + JourneyKit.Listing(folder)
            + Environment.NewLine + JourneyKit.Describe(closing.TakeLast(20)));
        Assert.False(RecoveryKit.StoredJob(paths, job.Id).PostProcessed, "Premise: the close interrupted the post-processing.");

        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        using var recorder2 = new LogRecorder(restarted.Log);
        restarted.Start();
        var finished = await watcher2.WaitAsync(job.Id, session: restarted);
        string listing = JourneyKit.Listing(folder);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(restarted));
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, "song.flac"), song) && JourneyKit.SameBytes(Path.Combine(folder, "lyrics.txt"), lyrics),
            "The repost the queue has under the name of the archive extracted before was never extracted: the user's files are not back. Folder: "
            + listing + Environment.NewLine + JourneyKit.Describe(recorder2.Entries.Where(e => e.Source is "PostProcess" or "Extract" or "Download").TakeLast(16)));
        Assert.False(File.Exists(Path.Combine(folder, "kit.zip")), "The repost was not deleted after its extraction. Folder: " + listing);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
    }

    // ---- Archives deleted after extraction, then a damaged archive of the same set ------------------------------------

    [Fact]
    public async Task Set_job_whose_archive_was_deleted_after_extraction_keeps_its_volumes_held_back_and_repairs_a_damaged_archive_added_later()
    {
        byte[] alpha = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Alpha, the first archive of the set.\r\n", 1_000)));
        byte[] beta = RecoveryKit.RandomBytes(120_000, 117);
        byte[] alphaZip = RemovalKit.Zip(("alpha.txt", alpha));
        byte[] betaZip = RemovalKit.Zip(("beta.bin", beta));
        var par2 = RecoveryKit.Par2For([("two-a.zip", alphaZip), ("two-b.zip", betaZip)], "two", 16 * 1024, 12, 3);
        var posted = DateTime.UtcNow.AddHours(-5);
        int count = 2 + par2.Count;
        var a = RemovalKit.YEncArticles("two-a.zip", alphaZip, 32 * 1024, "two-a", RemovalKit.SetPrefix("Two Zips", 1, count), posted);
        var b = RemovalKit.YEncArticles("two-b.zip", betaZip, 32 * 1024, "two-b", RemovalKit.SetPrefix("Two Zips", 2, count), posted.AddMinutes(1));
        var p = RemovalKit.Par2Articles(par2, "Two Zips", 3, count, "two-par2", posted.AddMinutes(2));
        var volumeIds = p.Where(x => x.Subject.Contains(".vol", StringComparison.Ordinal)).Select(x => x.MessageId).ToHashSet(StringComparer.Ordinal);
        int volumeFiles = par2.Count(x => DownloadFile.IsPar2VolumeName(x.Name));
        Assert.True(volumeIds.Count > 0 && volumeFiles > 0);
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(b[1].MessageId); // two-b.zip lacks an article everywhere
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetGroup, [.. a, .. b, .. p])], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup, s => s.DeleteArchivesAfterExtract = true);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, [E2e.File(group, "two-a.zip")]));
        var run1 = await watcher.WaitAsync(job.Id, session: session);
        string folder = run1.Folder;
        Assert.True(run1.Status == JobStatus.Completed && !File.Exists(Path.Combine(folder, "two-a.zip")) && JourneyKit.SameBytes(Path.Combine(folder, "alpha.txt"), alpha),
            JobWatcher.Describe(run1) + Environment.NewLine + JourneyKit.Listing(folder) + Environment.NewLine + E2e.LogTail(session));

        // The other archive of the set joins the job: the recovery volumes stay held back.
        int logStart = E2e.LogCount(demo);
        Assert.Equal(job.Id, Assert.Single(session.QueueDownload(group, [E2e.File(group, "two-b.zip")])).Id);
        var joined = RemovalKit.Job(session, job.Id);
        var volumes = joined.Files.Where(f => DownloadFile.IsPar2VolumeName(f.FileName)).ToList();
        Assert.True(volumes.Count == volumeFiles && volumes.All(f => f.Paused),
            "Volumes not held back after the archive joined the job: " + JobWatcher.Describe(joined));

        // two-b.zip is damaged: the volumes are fetched on demand, it is repaired, extracted and deleted; two-a.zip stays gone.
        var run2 = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        string listing = JourneyKit.Listing(folder);
        Assert.True(run2.Status == JobStatus.Completed,
            JobWatcher.Describe(run2) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session, 30));
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, "beta.bin"), beta), "The repaired archive was not extracted. Folder: " + listing);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, "alpha.txt"), alpha), "The first archive's file changed. Folder: " + listing);
        Assert.False(File.Exists(Path.Combine(folder, "two-a.zip")), "The archive deleted after its extraction was rebuilt. Folder: " + listing);
        Assert.False(File.Exists(Path.Combine(folder, "two-b.zip")), "The repaired archive was not deleted after its extraction. Folder: " + listing);
        Assert.Contains(E2e.BodyRequests(demo, logStart), volumeIds.Contains);
        Assert.Empty(RecoveryKit.NumberedCopies(folder));
    }

    // ---- The queue cannot be saved while a job is post-processed -------------------------------------------------------

    [Fact]
    public async Task Job_is_post_processed_and_completed_while_the_queue_cannot_be_saved_and_the_queue_is_saved_once_the_file_is_free()
    {
        var (content, _, nfo) = RecoveryKit.NfoZipSet(SetGroup, "Save Set", "save-set", DateTime.UtcNow.AddHours(-3));
        await using var demo = JourneyKit.StartServer([content], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetGroup);
        using var recorder = new LogRecorder(session.Log);
        using var watcher = new JobWatcher(session.Downloads);

        // A backup program holds queue.json without sharing it while the job downloads and is post-processed.
        DownloadJob job;
        DownloadJobSnapshot finished;
        using (new FileStream(paths.QueueFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot()));
            finished = await watcher.WaitAsync(job.Id, session: session);
            Assert.True(RemovalKit.Logged(recorder.Entries, "Download", "Could not save the download queue"),
                "Premise: the queue could not be saved while queue.json was held." + Environment.NewLine + E2e.LogTail(session));
        }
        string listing = JourneyKit.Listing(finished.Folder);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        JourneyKit.AssertZipExtracted(finished.Folder);
        Assert.True(JourneyKit.SameBytes(Path.Combine(finished.Folder, "save-set.nfo"), nfo), "The .nfo differs. Folder: " + listing);

        await recorder.WaitForAsync(e => e.Message.Contains("The download queue is saved again", StringComparison.Ordinal),
            "the queue to be saved once queue.json is free");
        var stored = RecoveryKit.StoredJob(paths, job.Id);
        Assert.True(stored.Status == JobStatus.Completed && stored.PostProcessed,
            $"The queue saved once the file was free has the job {stored.Status} (post-processed: {stored.PostProcessed}).");
        var failures = recorder.Entries.Where(e => e.Message.Contains("Could not save the download queue", StringComparison.Ordinal)).ToList();
        Assert.True(failures.Count == 1, "The failing save was reported more than once:" + Environment.NewLine + JourneyKit.Describe(failures));
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>The post holding the article <paramref name="messageId"/>.</summary>
    private static PostItem PostOf(GroupData group, string messageId) =>
        group.GetPostsSnapshot().Single(p => E2e.MessageIds(group, p).Contains(messageId));
}
