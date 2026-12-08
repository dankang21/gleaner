using System.Diagnostics;
using System.Globalization;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Download journeys around files finished, repaired and kept in place: a file finished right before the app ended
/// while the stored queue lacked one of its parts (the part still on the server, gone everywhere, or the file changed
/// meanwhile), yEnc and UU; a download saved under a name the user freed from a finished job, repaired by its own PAR2
/// in the same session and retried after a restart; one job with two PAR2 sets naming the same file at the same size; a
/// UU file repaired in place and post-processed again; a file PAR2 rebuilt from nothing that the user replaced; private
/// extraction folders of others in the download folder; Post-process Again of an old job whose archive name now holds
/// another job's archive; and the cost of a job of 2,000 small files with three PAR2 sets. Real AppSession,
/// DownloadManager and PostProcessor against demo NNTP servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class InPlaceJourneyTests
{
    private const string InPlaceGroup = "alt.binaries.journey.inplace";
    private const string FreedGroup = "alt.binaries.journey.freed";
    private const string SetsGroup = "alt.binaries.journey.sets";
    private const string UnpackGroup = "alt.binaries.journey.unpack";
    private const string ManyGroup = "alt.binaries.journey.many";

    // ---- Finished right before the app ended, the stored queue without one of its parts ----------------------------------

    public const string OnServer = "the part is still on the server";
    public const string GoneLast = "the last part is gone everywhere";
    public const string GoneMiddle = "a middle part is gone everywhere";
    public const string Changed = "the file was changed meanwhile";

    /// <summary>
    /// The file was moved into place right before the app ended, and the last queue save came before one of its parts was
    /// in (for the last part of a yEnc post also before the whole-file CRC its trailer declares). After the restart:
    /// with the part still on the server, the file is finished where it is, its bytes and time stamps unchanged, without a
    /// copy, and only that part is downloaded (to be compared). With the part gone everywhere the file stays as it is,
    /// Completed when the declared CRC of the whole file vouches for it, else Damaged; Remove with its files then deletes it
    /// when it can tell it is the job's file, else keeps it and logs that. A file changed meanwhile is left alone and the
    /// file is downloaded again as " (1)".
    /// </summary>
    [Theory]
    [InlineData(false, OnServer)]
    [InlineData(true, OnServer)]
    [InlineData(false, GoneLast)]
    [InlineData(true, GoneLast)]
    [InlineData(false, GoneMiddle)]
    [InlineData(true, GoneMiddle)]
    [InlineData(false, Changed)]
    [InlineData(true, Changed)]
    public async Task File_finished_right_before_the_app_ended_while_the_stored_queue_lacked_a_part_is_finished_in_place_kept_or_left_alone(bool uu,
        string variant)
    {
        bool gone = variant is GoneLast or GoneMiddle;
        bool changed = variant == Changed;
        string name = uu ? "notes.txt" : "data.bin";
        byte[] data = RecoveryKit.RandomBytes(150_000, uu ? 501 : 502);
        var posted = DateTime.UtcNow.AddHours(-2);
        var articles = uu
            ? RemovalKit.UUArticles(name, data, 6, "inplace-uu", "", posted)
            : RemovalKit.YEncArticles(name, data, 25_000, "inplace-y", "", posted);
        Assert.Equal(6, articles.Count);
        int pending = variant == GoneMiddle ? 2 : 5;
        string pendingId = articles[pending].MessageId;
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(InPlaceGroup, articles)], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, InPlaceGroup);
        DownloadJob job;
        string output;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "In Place"));
            var first = await watcher.WaitAsync(job.Id, session: session);
            Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + E2e.LogTail(session));
            output = E2e.JobFile(first, name).OutputPath!;
        }
        string folder = Path.GetDirectoryName(output)!;
        await world.CloseSessionAsync(session);

        // The app ended right after the move; the last save came before the part (and, for the last part, before its CRC).
        InPlaceKit.MarkFinishedBeforeTheSave(paths, job.Id, [pending], forgetFileCrc: pending == 5);
        Assert.Equal(new[] { pendingId }, RecoveryKit.PendingInStore(paths, job.Id).ToArray());
        byte[] onDisk = data;
        if (changed)
        {
            // A tag editor changed the file meanwhile (same length), inside the part the queue had not recorded.
            onDisk = (byte[])data.Clone();
            int at = data.Length - 10_000;
            for (int i = at; i < at + 16; i++) onDisk[i] ^= 0x5A;
            File.WriteAllBytes(output, onDisk);
        }
        if (gone) E2e.SetArticleMissing(demo, pendingId, missing: true);
        var stamps = InPlaceKit.StampsOf(output);
        int logStart = E2e.LogCount(demo);

        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        using var recorder = new LogRecorder(restarted.Log);
        restarted.Start();
        var finished = await watcher2.WaitAsync(job.Id, session: restarted);
        var file = E2e.JobFile(finished, name);
        var asked = E2e.BodyRequests(demo, logStart);
        string Context() =>
            $"{variant} ({(uu ? "UU" : "yEnc")}): {JobWatcher.Describe(finished)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}; "
            + $"{asked.Count} article(s) downloaded ({asked.Count(id => id != pendingId)} of them recorded before){Environment.NewLine}"
            + JourneyKit.Describe(recorder.Entries.TakeLast(14));

        if (changed)
        {
            string copy = Path.Combine(folder, InPlaceKit.FirstCopyName(name));
            Assert.True(JourneyKit.SameBytes(output, onDisk) && InPlaceKit.StampsOf(output) == stamps,
                "The file the user changed was touched. " + Context());
            Assert.True(finished.Status == JobStatus.Completed && file.Status == FileStatus.Completed && RecoveryKit.SamePath(file.OutputPath, copy)
                        && JourneyKit.SameBytes(copy, data), "The file was not downloaded again as a copy. " + Context());
            Assert.True(recorder.Entries.Any(e => e.Message.Contains("does not hold the parts of", StringComparison.Ordinal)
                                                  || e.Message.Contains("no file in the job folder holds the data", StringComparison.Ordinal)),
                "The log does not say why the file was downloaded again. " + Context());

            // Remove with its files: the copy goes, the user's changed file is not the job's and stays.
            restarted.Downloads.RemoveJob(job.Id, deleteFiles: true);
            await world.CloseSessionAsync(restarted);
            Assert.True(JourneyKit.Entries(folder).SequenceEqual([name]) && JourneyKit.SameBytes(output, onDisk),
                $"After Remove with its files the folder holds {JourneyKit.Listing(folder)}; the changed file intact: {JourneyKit.SameBytes(output, onDisk)}.");
            return;
        }

        // Finished where it is and never changed: no copy, only the part the queue lacked was asked for.
        Assert.True(JourneyKit.SameBytes(output, data) && InPlaceKit.StampsOf(output) == stamps,
            $"The file finished before the app ended was changed (bytes intact: {JourneyKit.SameBytes(output, data)}, "
            + $"stamps {stamps} -> {InPlaceKit.StampsOf(output)}). " + Context());
        Assert.True(JourneyKit.Entries(folder).SequenceEqual([name]), "A copy or leftover is in the job folder. " + Context());
        Assert.True(asked.Count >= 1 && asked.All(id => id == pendingId), "Other articles than the one the queue lacked were downloaded. " + Context());
        Assert.True(RecoveryKit.SamePath(file.OutputPath, output), "The queue does not have the file as its output. " + Context());
        bool vouched = !gone || (!uu && variant == GoneMiddle); // the declared CRC (known from the last part) vouches for it
        if (vouched)
        {
            Assert.True(file.Status == FileStatus.Completed && finished.Status == JobStatus.Completed, "The file is not Completed. " + Context());
        }
        else
        {
            Assert.True(file.Status == FileStatus.Damaged && (file.Error ?? "").Contains("could not be downloaded again to check", StringComparison.Ordinal),
                "A file whose unsaved part cannot be compared any more is not Damaged with the documented reason. " + Context());
        }
        if (!gone)
        {
            Assert.True(recorder.Entries.Any(e => e.Message.Contains("was finished before the app ended, but the queue had not saved all of its parts",
                StringComparison.Ordinal)), "The log does not say that the file is finished in place. " + Context());
        }

        // Remove with its files: deleted when the job can tell it is its file (yEnc: every recorded part at its offset and
        // the declared length); a file nothing identifies is kept, and the log says so.
        using var removal = new LogRecorder(restarted.Log);
        restarted.Downloads.RemoveJob(job.Id, deleteFiles: true);
        await world.CloseSessionAsync(restarted);
        var kept = removal.Entries.Where(e => e.Message.Contains("was not deleted with", StringComparison.Ordinal)).ToList();
        if (File.Exists(output))
        {
            Assert.True(uu && gone, $"Remove with its files kept the yEnc file finished in place ({variant}): "
                                    + JourneyKit.Describe(removal.Entries));
            Assert.True(kept.Any(e => e.Message.Contains(output, StringComparison.OrdinalIgnoreCase)),
                "The file finished in place was kept by Remove with its files without a log line: " + JourneyKit.Describe(removal.Entries));
            Assert.True(JourneyKit.SameBytes(output, data), "The kept file changed.");
            Assert.True(JourneyKit.Entries(folder).SequenceEqual([name]), "Remove with its files left: " + JourneyKit.Listing(folder));
        }
        else
        {
            Assert.True(JourneyKit.Entries(folder).Count == 0, "Remove with its files left: " + JourneyKit.Listing(folder));
        }
    }

    // ---- A download under a name the user freed from a finished job --------------------------------------------------------

    public const string SameSession = "in the same session";
    public const string RunAfterRestart = "the run after a restart";
    public const string RetryAfterRestart = "Retry after a restart";

    /// <summary>
    /// Job A finished "movie.bin" into a shared folder and stays in the queue; the user moved the file to the library.
    /// Job B (the fixed re-release with a PAR2 set, same name and size) is saved into the same folder under the freed name,
    /// one of its articles gone everywhere. In the same session B's post-processing takes its own file and repairs it with
    /// its PAR2 set. When the app is closed as B's post-processing starts, the run after the restart leaves the contested
    /// file out (documented: the session's record of who saved the file last is not stored, and the log says so) and makes
    /// no copy of B's file that no job records; when B is not finished then, Retry of B takes its own file back instead of
    /// downloading it again, and the log tells what happened.
    /// </summary>
    [Theory]
    [InlineData(SameSession)]
    [InlineData(RunAfterRestart)]
    [InlineData(RetryAfterRestart)]
    public async Task Download_saved_under_a_name_the_user_freed_from_a_finished_job_is_repaired_by_its_par2_and_retried_in_place_after_a_restart(
        string when)
    {
        const string name = "movie.bin";
        const string shared = "Shared";
        byte[] old = RecoveryKit.RandomBytes(100_000, 511);
        byte[] fresh = (byte[])old.Clone();
        for (int i = 30_000; i < 30_016; i++) fresh[i] ^= 0x5A; // the fixed re-release: same name and size, a few bytes differ
        var par2 = RecoveryKit.Par2For([(name, fresh)], "movie", 4096, 16, 2);
        var posted = DateTime.UtcNow.AddHours(-3);
        int count = 1 + par2.Count;
        var oldArticles = RemovalKit.YEncArticles(name, old, 25_000, "old", "Old release - ", posted);
        var freshArticles = RemovalKit.YEncArticles(name, fresh, 25_000, "fix", RemovalKit.SetPrefix("Fixed release", 1, count), posted.AddHours(1));
        var par2Articles = RemovalKit.Par2Articles(par2, "Fixed release", 2, count, "fix-par2", posted.AddHours(1));
        string lost = freshArticles[2].MessageId;
        var freshIds = freshArticles.Select(x => x.MessageId).ToHashSet(StringComparer.Ordinal);
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(lost);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(FreedGroup, [.. oldArticles, .. freshArticles, .. par2Articles])], options);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, FreedGroup);
        var oldPost = InPlaceKit.PostWith(group, oldArticles[0].MessageId);
        var freshPosts = group.GetPostsSnapshot().Where(p => !ReferenceEquals(p, oldPost)).ToList();
        Assert.Equal(count, freshPosts.Count);

        using var watcher = new JobWatcher(session.Downloads);
        var a = Assert.Single(session.QueueDownload(group, [oldPost], jobName: "Old release", folder: shared));
        var aDone = await watcher.WaitAsync(a.Id, session: session);
        string folder = aDone.Folder;
        string output = Path.Combine(folder, name);
        Assert.True(aDone.Status == JobStatus.Completed && JourneyKit.SameBytes(output, old) && RecoveryKit.SamePath(E2e.JobFile(aDone, name).OutputPath, output),
            JobWatcher.Describe(aDone) + Environment.NewLine + JourneyKit.Listing(folder));

        // The user moves the finished file to the library; job A stays in the queue and still records it there.
        string library = Path.Combine(world.Root, "library");
        Directory.CreateDirectory(library);
        File.Move(output, Path.Combine(library, name));
        string Holding() => "[" + string.Join(", ", InPlaceKit.FilesHolding(folder, fresh).Select(Path.GetFileName)) + "]";

        if (when == SameSession)
        {
            using var recorder = new LogRecorder(session.Log);
            var b = Assert.Single(session.QueueDownload(group, freshPosts, jobName: "Fixed release", folder: shared));
            var bDone = await watcher.WaitAsync(b.Id, session: session);
            string context = $"{JobWatcher.Describe(bDone)}{Environment.NewLine}{JourneyKit.Listing(folder)}{Environment.NewLine}"
                             + JourneyKit.Describe(recorder.Entries.TakeLast(20));
            Assert.True(bDone.Status == JobStatus.Completed && JourneyKit.SameBytes(output, fresh), "B's file was not repaired by its PAR2 set: " + context);
            Assert.True(RecoveryKit.SamePath(E2e.JobFile(bDone, name).OutputPath, output), context);
            Assert.True(RecoveryKit.NumberedCopies(folder).Count == 0, "A second copy was made: " + context);
            Assert.DoesNotContain(recorder.Entries, e => e.Message.Contains("is left out of post-processing", StringComparison.Ordinal));
            Assert.True(JourneyKit.SameBytes(Path.Combine(library, name), old), "The user's file in the library changed.");
            Assert.Equal(JobStatus.Completed, RemovalKit.Job(session, a.Id).Status);
            return;
        }

        // The app is closed right as B's post-processing starts (B's file is in place, damaged: one article is gone).
        DownloadJob job;
        using (var breakpoint = new LogBreakpoint(session.Log, QueueSnapshotter.IsRunStart))
        {
            job = Assert.Single(session.QueueDownload(group, freshPosts, jobName: "Fixed release", folder: shared));
            await breakpoint.WaitReachedAsync(session, job.Id, "the post-processing of the fixed release");
            await breakpoint.CloseWhileHeldAsync(world, session);
        }
        Assert.True(File.Exists(output) && !JourneyKit.SameBytes(output, fresh), "B's damaged file is not in place: " + JourneyKit.Listing(folder));

        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        using var recorder2 = new LogRecorder(restarted.Log);
        int restartLog = E2e.LogCount(demo);
        restarted.Start();
        var afterRestart = await watcher2.WaitAsync(job.Id, session: restarted);
        var bFile = E2e.JobFile(afterRestart, name);
        bool finished = afterRestart.Status == JobStatus.Completed && bFile.OutputPath is { } at && JourneyKit.SameBytes(at, fresh);
        string afterRestartState = $"after the restart: {JobWatcher.Describe(afterRestart)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}; "
            + $"files holding B's data: {Holding()}; B's file records \"{Path.GetFileName(bFile.OutputPath ?? "")}\" ({bFile.Status}); "
            + $"{E2e.BodyRequests(demo, restartLog).Count} article(s) fetched{Environment.NewLine}"
            + JourneyKit.Describe(recorder2.Entries.Where(e => e.Source is "PostProcess" or "Download" or "Downloads"));
        Assert.True(JourneyKit.SameBytes(Path.Combine(library, name), old), "The user's file in the library changed.");

        if (when == RunAfterRestart)
        {
            // Left out (documented and logged) unless B got its file; either way no copy of B's data that no job records.
            Assert.True(finished || recorder2.Entries.Any(e => e.Message.Contains("is left out of post-processing", StringComparison.Ordinal)
                                                               && e.Message.Contains(name, StringComparison.Ordinal)),
                "The log does not say why B's file was not repaired after the restart: " + afterRestartState);
            var strays = InPlaceKit.FilesHolding(folder, fresh)
                .Where(p => !(bFile.Status == FileStatus.Completed && RecoveryKit.SamePath(bFile.OutputPath, p))).ToList();
            Assert.True(strays.Count == 0,
                $"The run after the restart made a copy of B's file that no job records ({string.Join(", ", strays.Select(Path.GetFileName))}), "
                + $"while B's file stays {bFile.Status}: " + afterRestartState);
            return;
        }

        if (finished) return; // B has its file after the restart: there is nothing to retry.
        Assert.True(recorder2.Entries.Any(e => e.Message.Contains("is left out of post-processing", StringComparison.Ordinal)
                                               && e.Message.Contains(name, StringComparison.Ordinal)),
            "The log does not say why B's file was not repaired after the restart: " + afterRestartState);

        // The user retries B (Retry applies: it did not finish cleanly).
        int logStart = E2e.LogCount(demo);
        int mark = recorder2.Entries.Count;
        restarted.Downloads.RetryJob(job.Id);
        var retried = await watcher2.WaitAsync(job.Id, occurrence: 2, session: restarted);
        var asked = E2e.BodyRequests(demo, logStart);
        var since = recorder2.Entries.Skip(mark).ToList();
        int again = asked.Count(id => freshIds.Contains(id) && id != lost);
        string context2 = $"{JobWatcher.Describe(retried)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}; "
                          + $"{again} part(s) of B's file downloaded again; files holding B's data: {Holding()}{Environment.NewLine}"
                          + JourneyKit.Describe(since.TakeLast(20)) + Environment.NewLine + "---- " + afterRestartState;
        Assert.True(again == 0, "Retry of B after the restart did not take its own file back; it downloaded the file again: " + context2);
        Assert.True(retried.Status == JobStatus.Completed && JourneyKit.SameBytes(output, fresh)
                    && RecoveryKit.SamePath(E2e.JobFile(retried, name).OutputPath, output), "B did not complete in place: " + context2);
        Assert.True(since.Any(e => e.Message.StartsWith($"Retrying \"{name}\"", StringComparison.Ordinal)
                                   && e.Message.Contains("kept", StringComparison.Ordinal)),
            "The log does not tell that the retry kept the downloaded parts: " + context2);
        Assert.True(JourneyKit.SameBytes(Path.Combine(library, name), old), "The user's file in the library changed.");
    }

    // ---- One job, two PAR2 sets naming the same file at the same size ------------------------------------------------------

    /// <summary>
    /// A post set holds the same file name twice (a first upload with its PAR2 set and a fixed one with another PAR2 set,
    /// equal sizes, other data). The user queues the first; its PAR2 set verifies it intact, the other set's file is not
    /// there (another file of the same size is under its name). Then the user picks the second upload: it joins the job and
    /// is saved as " (1)", one of its articles gone. Its set repairs it with its own recovery volume, but never replaces the
    /// file the first set verified; the first set's volume is never fetched, the job ends after a bounded number of runs,
    /// and Post-process Again twice fetches nothing and changes nothing.
    /// </summary>
    [Fact]
    public async Task Job_with_two_par2_sets_naming_one_file_at_the_same_size_keeps_the_verified_file_and_fetches_no_volume_back_and_forth()
    {
        const string name = "show.mkv"; // not an archive: no extractor is installed here
        const string title = "Show";
        byte[] first = RecoveryKit.RandomBytes(60_000, 551);
        byte[] second = RecoveryKit.RandomBytes(60_000, 552);
        // Each set can rebuild the whole file (15 slices) on its own: 16 recovery blocks in one volume.
        var setA = RecoveryKit.Par2For([(name, first)], "show", 4096, 16, 1);
        var setB = RecoveryKit.Par2For([(name, second)], "show-fix", 4096, 16, 1);
        int count = 2 + setA.Count + setB.Count;
        var posted = DateTime.UtcNow.AddHours(-2);
        var firstArticles = RemovalKit.YEncArticles(name, first, 20_000, "showA", RemovalKit.SetPrefix(title, 1, count), posted);
        var aPar2 = RemovalKit.Par2Articles(setA, title, 2, count, "showA-par2", posted);
        var secondArticles = RemovalKit.YEncArticles(name, second, 20_000, "showB", RemovalKit.SetPrefix(title, 2 + setA.Count, count),
            posted.AddMinutes(30));
        var bPar2 = RemovalKit.Par2Articles(setB, title, 3 + setA.Count, count, "showB-par2", posted.AddMinutes(30));
        var aVolumeIds = RemovalKit.IdsOf(aPar2, setA[1].Name);
        var bVolumeIds = RemovalKit.IdsOf(bPar2, setB[1].Name);
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(secondArticles[1].MessageId);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetsGroup, [.. firstArticles, .. aPar2, .. secondArticles, .. bPar2])], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetsGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = Assert.Single(session.QueueDownload(group, [InPlaceKit.PostWith(group, firstArticles[0].MessageId)]));
        var done1 = await watcher.WaitAsync(job.Id, session: session);
        string folder = done1.Folder;
        string target = Path.Combine(folder, name);
        string Context(DownloadJobSnapshot snapshot) =>
            $"{JobWatcher.Describe(snapshot)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}{Environment.NewLine}"
            + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Download" or "Downloads").TakeLast(24));
        Assert.True(JourneyKit.SameBytes(target, first), "The first upload is not under its name: " + Context(done1));
        var stamps = InPlaceKit.StampsOf(target);

        // The user picks the second upload of the set: it joins the job.
        var joined = session.QueueDownload(group, [InPlaceKit.PostWith(group, secondArticles[0].MessageId)]);
        Assert.Equal(job.Id, Assert.Single(joined).Id);
        var done2 = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        Assert.True(JourneyKit.SameBytes(target, first) && InPlaceKit.StampsOf(target) == stamps,
            "The file the first PAR2 set verified intact was replaced: " + Context(done2));
        var holdingSecond = InPlaceKit.FilesHolding(folder, second);
        Assert.True(holdingSecond.Count == 1 && done2.Status == JobStatus.Completed,
            $"The second upload is not repaired in the folder ({holdingSecond.Count} file(s) hold it): " + Context(done2));
        var asked = E2e.BodyRequests(demo);
        Assert.True(!asked.Any(aVolumeIds.Contains) && bVolumeIds.All(id => asked.Count(x => x == id) <= 1),
            $"Recovery volumes were fetched back and forth: the first set's {asked.Count(aVolumeIds.Contains)} time(s), the second set's "
            + $"{string.Join("/", bVolumeIds.Select(id => asked.Count(x => x == id)))} time(s). " + Context(done2));

        // Post-process Again, twice: nothing is fetched or changed.
        var before = InPlaceKit.Snapshot(folder);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            int logStart = E2e.LogCount(demo);
            session.Downloads.ReprocessJob(job.Id);
            var again = await watcher.WaitAsync(job.Id, occurrence: 2 + attempt, session: session);
            var changes = InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder));
            Assert.True(E2e.BodyRequests(demo, logStart).Count == 0 && changes.Count == 0 && again.Status == JobStatus.Completed,
                $"Post-process Again #{attempt}: {E2e.BodyRequests(demo, logStart).Count} article(s) fetched, changes: [{string.Join("; ", changes)}]. "
                + Context(again));
        }
        int runs = log.Entries.Count(e => QueueSnapshotter.IsRunStart(e) && e.Message.Contains(folder, StringComparison.OrdinalIgnoreCase));
        Assert.True(runs <= 6, $"{runs} post-processing runs for two picks and two Post-process Again: " + Context(RemovalKit.Job(session, job.Id)));
    }

    // ---- A UU file repaired in place, post-processed again, removed with its files -----------------------------------------

    /// <summary>
    /// A UU file with an article no server has is joined without it (no offsets, no declared size) and repaired by PAR2 in
    /// place; the job completes. Post-process Again then fetches nothing and changes nothing (bytes, time stamps, names),
    /// and Remove with its files deletes the repaired file and the PAR2 files, none of the user's.
    /// </summary>
    [Fact]
    public async Task UU_file_repaired_in_place_by_par2_survives_post_process_again_and_is_deleted_by_remove_with_its_files()
    {
        const string name = "letters.txt";
        byte[] data = RecoveryKit.RandomBytes(60_000, 561);
        var par2 = RecoveryKit.Par2For([(name, data)], "letters", 4096, 16, 2);
        var posted = DateTime.UtcNow.AddHours(-2);
        int count = 1 + par2.Count;
        var articles = RemovalKit.UUArticles(name, data, 3, "uu", RemovalKit.SetPrefix("Letters", 1, count), posted);
        string lostPart = articles[1].MessageId;
        articles.AddRange(RemovalKit.Par2Articles(par2, "Letters", 2, count, "uu-par2", posted));
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(lostPart);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetsGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetsGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Letters"));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string path = Path.Combine(finished.Folder, name);
        Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(path, data)
                    && RecoveryKit.SamePath(E2e.JobFile(finished, name).OutputPath, path),
            $"{JobWatcher.Describe(finished)}{Environment.NewLine}{JourneyKit.Listing(finished.Folder)}{Environment.NewLine}{E2e.LogTail(session)}");

        var before = InPlaceKit.Snapshot(finished.Folder);
        var stamps = InPlaceKit.StampsOf(path);
        int logStart = E2e.LogCount(demo);
        session.Downloads.ReprocessJob(job.Id);
        var again = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        var changes = InPlaceKit.Changes(before, InPlaceKit.Snapshot(finished.Folder));
        Assert.True(again.Status == JobStatus.Completed && changes.Count == 0 && InPlaceKit.StampsOf(path) == stamps
                    && E2e.BodyRequests(demo, logStart).Count == 0 && E2e.JobFile(again, name).Status == FileStatus.Completed,
            $"Post-process Again of the repaired UU file: {E2e.BodyRequests(demo, logStart).Count} article(s) fetched, changes: "
            + $"[{string.Join("; ", changes)}], stamps {stamps} -> {InPlaceKit.StampsOf(path)}.{Environment.NewLine}{JobWatcher.Describe(again)}"
            + Environment.NewLine + JourneyKit.Describe(log.Entries.TakeLast(16)));

        await RemovalCheck.RemoveWithFilesAsync(world, session, job.Id, [], "a UU file repaired by PAR2 and post-processed again");
    }

    // ---- A file PAR2 rebuilt from nothing, replaced by the user ----------------------------------------------------------

    /// <summary>
    /// No server has any article of a file of the set; PAR2 rebuilds it from nothing. The user then saves a file of their
    /// own under that name (same length, other data; or another length), overwriting it in place (the creation time stays).
    /// Remove with its files deletes the job's other files and keeps the user's file, and says so in the log.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task File_par2_rebuilt_from_nothing_that_the_user_replaced_is_kept_by_remove_with_its_files(bool sameLength)
    {
        const string title = "Rebuilt";
        byte[] keep = RecoveryKit.RandomBytes(40_000, 571);
        byte[] lost = RecoveryKit.RandomBytes(30_000, 572);
        var par2 = RecoveryKit.Par2For([("keep.bin", keep), ("lost.bin", lost)], "rebuilt", 4096, 16, 2);
        int count = 2 + par2.Count;
        var posted = DateTime.UtcNow.AddHours(-2);
        var keepArticles = RemovalKit.YEncArticles("keep.bin", keep, 20_000, "keep", RemovalKit.SetPrefix(title, 1, count), posted);
        var lostArticles = RemovalKit.YEncArticles("lost.bin", lost, 15_000, "lost", RemovalKit.SetPrefix(title, 2, count), posted);
        var par2Articles = RemovalKit.Par2Articles(par2, title, 3, count, "rebuilt-par2", posted);
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (var article in lostArticles) options.MissingMessageIds.Add(article.MessageId);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SetsGroup, [.. keepArticles, .. lostArticles, .. par2Articles])], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SetsGroup);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: title));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string folder = finished.Folder;
        string lostPath = Path.Combine(folder, "lost.bin");
        Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(lostPath, lost)
                    && E2e.JobFile(finished, "lost.bin").Status == FileStatus.Completed,
            $"{JobWatcher.Describe(finished)}{Environment.NewLine}{JourneyKit.Listing(folder)}{Environment.NewLine}{E2e.LogTail(session)}");

        // The user saves their own file under the rebuilt file's name.
        byte[] mine = RecoveryKit.RandomBytes(sameLength ? lost.Length : lost.Length + 1_234, 573);
        File.WriteAllBytes(lostPath, mine);

        IReadOnlyList<LogEntry> entries;
        using (var recorder = new LogRecorder(session.Log))
        {
            session.Downloads.RemoveJob(job.Id, deleteFiles: true);
            await world.CloseSessionAsync(session); // waits for the removal's clean-up
            entries = recorder.Entries;
        }
        Assert.True(JourneyKit.SameBytes(lostPath, mine),
            $"The user's file saved over the rebuilt one ({(sameLength ? "same length" : "another length")}) was deleted or changed by Remove with "
            + $"its files. Folder: {JourneyKit.Listing(folder)}{Environment.NewLine}{JourneyKit.Describe(entries)}");
        Assert.True(JourneyKit.Entries(folder).SequenceEqual(["lost.bin"]), "Remove with its files left: " + JourneyKit.Listing(folder));
        Assert.True(entries.Any(e => e.Message.Contains("was not deleted with", StringComparison.Ordinal) && e.Message.Contains(lostPath, StringComparison.OrdinalIgnoreCase)),
            "The log does not say that the user's file was kept: " + JourneyKit.Describe(entries));
    }

    // ---- Private extraction folders of others in the job folder ---------------------------------------------------------------

    /// <summary>
    /// The job folder already holds private extraction folders: one of another Gleaner extracting there right now (its
    /// owner file held open), one of an older version extracting there (no owner file, its file held open), one a crash
    /// left (no owner file, nothing open) and one a power cut left (its owner file, not open). The job's extraction leaves
    /// the two in use alone and removes the two leftovers (logged), and leaves no folder of its own behind.
    /// </summary>
    [Fact]
    public async Task Extraction_leaves_private_folders_in_use_by_others_alone_and_removes_the_leftovers_of_a_crash()
    {
        const string folderName = "Unpack";
        byte[] picture = RecoveryKit.RandomBytes(30_000, 581);
        byte[] readme = Encoding.ASCII.GetBytes("Readme: extract me.\r\n");
        byte[] zip = RemovalKit.Zip(("readme.txt", readme), ("picture.bin", picture));
        var articles = RemovalKit.YEncArticles("unpack.zip", zip, 20_000, "unpack", "", DateTime.UtcNow.AddHours(-2));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(UnpackGroup, articles)], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, UnpackGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        string folder = Path.Combine(session.Settings.DownloadFolder!, folderName);
        Directory.CreateDirectory(folder);
        byte[] partial = RecoveryKit.RandomBytes(5_000, 582);
        string running = Path.Combine(folder, "_gleaner-unpack-0a1b2c3d");
        string older = Path.Combine(folder, "_gleaner-unpack-12345678");
        string crashed = Path.Combine(folder, "_gleaner-unpack-4e5f6a7b");
        string powerCut = Path.Combine(folder, "_gleaner-unpack-8c9d0e1f");
        foreach (string dir in new[] { running, older, crashed, powerCut }) Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(running, "episode.mkv"), partial);
        File.WriteAllBytes(Path.Combine(older, "older.bin"), partial);
        File.WriteAllBytes(Path.Combine(crashed, "left.bin"), partial);
        File.WriteAllBytes(Path.Combine(powerCut, ".gleaner-lock"), []);
        File.WriteAllBytes(Path.Combine(powerCut, "half.bin"), partial);
        var owner = new FileStream(Path.Combine(running, ".gleaner-lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var writing = new FileStream(Path.Combine(older, "older.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: folderName, folder: folderName));
            var finished = await watcher.WaitAsync(job.Id, session: session);
            string context = $"{JobWatcher.Describe(finished)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}{Environment.NewLine}"
                             + JourneyKit.Describe(log.Entries.TakeLast(16));
            Assert.True(RecoveryKit.SamePath(finished.Folder, folder), context);
            Assert.True(finished.Status == JobStatus.Completed && JourneyKit.SameBytes(Path.Combine(folder, "picture.bin"), picture)
                        && JourneyKit.SameBytes(Path.Combine(folder, "readme.txt"), readme), "The archive was not extracted: " + context);
            Assert.True(JourneyKit.SameBytes(Path.Combine(running, "episode.mkv"), partial) && File.Exists(Path.Combine(running, ".gleaner-lock")),
                "The private folder of the other running extraction was emptied: " + context);
            string olderFile = Path.Combine(older, "older.bin");
            Assert.True(File.Exists(olderFile) && RemovalKit.ReadShared(olderFile).AsSpan().SequenceEqual(partial),
                "The folder an older version is extracting into was emptied: " + context);
            Assert.True(!Directory.Exists(crashed) && !Directory.Exists(powerCut), "A leftover of a crash or power cut is still there: " + context);
            foreach (string leftover in new[] { crashed, powerCut })
            {
                string leftName = Path.GetFileName(leftover);
                Assert.True(log.Entries.Any(e => e.Message.StartsWith("Removed " + leftName, StringComparison.Ordinal)), $"The removal of {leftName} is not logged: " + context);
            }
            var unpackFolders = JourneyKit.Entries(folder).Where(e => e.StartsWith("_gleaner-unpack-", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.True(unpackFolders.Count == 2, "The extraction left a private folder of its own: " + context);
        }
        finally
        {
            await owner.DisposeAsync();
            await writing.DisposeAsync();
        }
    }

    // ---- Post-process Again of an old job whose archive name now holds another job's archive ------------------------------

    /// <summary>
    /// Week one's archive (with a PAR2 set) was extracted into a shared folder; the user moved the archive to the library.
    /// Week two's archive (same name and size, a few bytes and the entry name differ) was saved under the freed name by
    /// another job and extracted. Post-process Again of week one leaves that archive out: it is not repaired back to week
    /// one's data (week one's PAR2 set could), not extracted, not deleted, and nothing else in the folder changes or is
    /// fetched; the log says why.
    /// </summary>
    [Fact]
    public async Task Post_process_again_of_an_old_job_whose_archive_name_now_holds_another_jobs_archive_leaves_it_out()
    {
        const string name = "photos.zip";
        const string shared = "Photos";
        byte[] picture = RecoveryKit.RandomBytes(40_000, 591);
        byte[] retouched = (byte[])picture.Clone();
        for (int i = 20_000; i < 20_016; i++) retouched[i] ^= 0x5A;
        byte[] zipA = RemovalKit.Zip(("photo-a.jpg", picture));
        byte[] zipB = RemovalKit.Zip(("photo-b.jpg", retouched));
        Assert.Equal(zipA.Length, zipB.Length);
        var par2 = RecoveryKit.Par2For([(name, zipA)], "photos", 4096, 8, 2);
        int count = 1 + par2.Count;
        var posted = DateTime.UtcNow.AddHours(-3);
        var aArticles = RemovalKit.YEncArticles(name, zipA, 20_000, "week1", RemovalKit.SetPrefix("Week One", 1, count), posted);
        var aPar2 = RemovalKit.Par2Articles(par2, "Week One", 2, count, "week1-par2", posted);
        var bArticles = RemovalKit.YEncArticles(name, zipB, 20_000, "week2", "Week Two - ", posted.AddHours(1));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(UnpackGroup, [.. aArticles, .. aPar2, .. bArticles])],
            new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, UnpackGroup);
        using var watcher = new JobWatcher(session.Downloads);
        var bPost = InPlaceKit.PostWith(group, bArticles[0].MessageId);
        var aPosts = group.GetPostsSnapshot().Where(p => !ReferenceEquals(p, bPost)).ToList();

        var a = Assert.Single(session.QueueDownload(group, aPosts, jobName: "Week One", folder: shared));
        var aDone = await watcher.WaitAsync(a.Id, session: session);
        string folder = aDone.Folder;
        string zipPath = Path.Combine(folder, name);
        Assert.True(aDone.Status == JobStatus.Completed && JourneyKit.SameBytes(zipPath, zipA) && JourneyKit.SameBytes(Path.Combine(folder, "photo-a.jpg"), picture),
            $"{JobWatcher.Describe(aDone)}{Environment.NewLine}{JourneyKit.Listing(folder)}{Environment.NewLine}{E2e.LogTail(session)}");

        // The user moves week one's archive to the library; week two's is saved under the freed name by another job.
        string library = Path.Combine(world.Root, "library");
        Directory.CreateDirectory(library);
        File.Move(zipPath, Path.Combine(library, name));
        var b = Assert.Single(session.QueueDownload(group, [bPost], jobName: "Week Two", folder: shared));
        var bDone = await watcher.WaitAsync(b.Id, session: session);
        Assert.True(bDone.Status == JobStatus.Completed && JourneyKit.SameBytes(zipPath, zipB) && JourneyKit.SameBytes(Path.Combine(folder, "photo-b.jpg"), retouched),
            $"{JobWatcher.Describe(bDone)}{Environment.NewLine}{JourneyKit.Listing(folder)}{Environment.NewLine}{E2e.LogTail(session)}");

        var before = InPlaceKit.Snapshot(folder);
        int logStart = E2e.LogCount(demo);
        IReadOnlyList<LogEntry> entries;
        DownloadJobSnapshot again;
        using (var recorder = new LogRecorder(session.Log))
        {
            session.Downloads.ReprocessJob(a.Id);
            again = await watcher.WaitAsync(a.Id, occurrence: 2, session: session);
            entries = recorder.Entries;
        }
        var changes = InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder));
        string context = $"{JobWatcher.Describe(again)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}{Environment.NewLine}{JourneyKit.Describe(entries)}";
        Assert.True(JourneyKit.SameBytes(zipPath, zipB), "Post-process Again of week one changed week two's archive: " + context);
        Assert.True(entries.Any(e => e.Message.Contains("is left out of post-processing \"Week One\"", StringComparison.Ordinal)
                                     && e.Message.Contains(name, StringComparison.Ordinal)),
            "The log does not say that week two's archive was left out: " + context);
        Assert.True(changes.Count == 0, $"Post-process Again of week one changed the folder: [{string.Join("; ", changes)}]. " + context);
        Assert.True(E2e.BodyRequests(demo, logStart).Count == 0,
            $"Post-process Again of week one fetched {E2e.BodyRequests(demo, logStart).Count} article(s) for a file it left out. " + context);
        Assert.True(JourneyKit.SameBytes(Path.Combine(library, name), zipA), "The user's archive in the library changed.");
    }

    // ---- Cost of a job of 2,000 small files with three PAR2 sets -----------------------------------------------------------

    /// <summary>
    /// A post set of 2,000 small files with three PAR2 sets (an index and a volume each) is downloaded as one job: its
    /// post-processing (three sets verified, nothing to repair or extract) and Remove with its files each finish well
    /// within a generous bound (linear work is a few seconds; minutes would mean work far worse than linear).
    /// </summary>
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Job_of_2000_small_files_with_three_par2_sets_is_post_processed_and_removed_with_its_files_in_bounded_time()
    {
        const string title = "Many";
        const int fileCount = 2_000;
        var limit = TestTiming.Limit(60_000);
        var files = new List<(string Name, byte[] Data)>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            files.Add((string.Create(CultureInfo.InvariantCulture, $"many-{i:D4}.bin"), RecoveryKit.RandomBytes(1_500 + (i % 7) * 100, 6_000 + i)));
        }
        var sets = new List<List<(string Name, byte[] Data)>>();
        for (int s = 0; s < 3; s++)
        {
            var members = files.Skip(s * 667).Take(s == 2 ? fileCount - 2 * 667 : 667).ToList();
            sets.Add(RecoveryKit.Par2For(members, string.Create(CultureInfo.InvariantCulture, $"many-{s + 1}"), 2048, 8, 1));
        }
        int count = fileCount + sets.Sum(s => s.Count);
        var posted = DateTime.UtcNow.AddHours(-2);
        var articles = new List<DemoArticle>();
        for (int i = 0; i < fileCount; i++)
        {
            articles.AddRange(RemovalKit.YEncArticles(files[i].Name, files[i].Data, 64 * 1024, string.Create(CultureInfo.InvariantCulture, $"many-{i}"),
                RemovalKit.SetPrefix(title, i + 1, count), posted));
        }
        int index = fileCount + 1;
        for (int s = 0; s < sets.Count; s++)
        {
            articles.AddRange(RemovalKit.Par2Articles(sets[s], title, index, count, string.Create(CultureInfo.InvariantCulture, $"many-par2-{s}"), posted));
            index += sets[s].Count;
        }
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(ManyGroup, articles)], new DemoServerOptions { MaxConnections = 20 });
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ManyGroup);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(count, posts.Length);
        using var watcher = new JobWatcher(session.Downloads);
        using var timed = new TimedLog(session.Log);

        var job = Assert.Single(session.QueueDownload(group, posts, jobName: title));
        var finished = await watcher.WaitAsync(job.Id, timeout: TimeSpan.FromMinutes(6), session: session);
        var finishedAt = timed.Now;
        string folder = finished.Folder;
        Assert.True(finished.Status == JobStatus.Completed && finished.Files.Count(f => f.Status == FileStatus.Completed) >= fileCount,
            JobWatcher.Describe(finished).Split(Environment.NewLine).First() + Environment.NewLine + E2e.LogTail(session, 20));
        var runStart = timed.FirstAt(QueueSnapshotter.IsRunStart);
        Assert.True(runStart is not null, "No post-processing run was logged: " + E2e.LogTail(session, 20));
        var postProcessing = finishedAt - runStart!.Value;
        var download = runStart.Value;

        var clock = Stopwatch.StartNew();
        session.Downloads.RemoveJob(job.Id, deleteFiles: true);
        await world.CloseSessionAsync(session); // waits for the removal's clean-up
        var removal = clock.Elapsed;
        string timing = string.Create(CultureInfo.InvariantCulture,
            $"download {download.TotalSeconds:0.0} s, post-processing {postProcessing.TotalSeconds:0.0} s, Remove with its files {removal.TotalSeconds:0.0} s");
        Assert.True(!Directory.Exists(folder) || JourneyKit.Entries(folder).Count == 0,
            $"Remove with its files left {JourneyKit.Entries(folder).Count} entries in the job folder ({timing}).");
        Assert.True(postProcessing < limit, $"Post-processing 2,000 small files with three PAR2 sets took too long: {timing}.");
        Assert.True(removal < limit, $"Remove with its files of 2,000 small files took too long: {timing}.");
    }
}
