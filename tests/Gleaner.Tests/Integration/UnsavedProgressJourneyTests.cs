using System.Diagnostics;
using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Download journeys around progress the stored queue had not saved when the app ended, and files that share a name: a
/// small file fetched whole right before the app ended, before the queue saved any of its parts (alone, or with a file
/// of the user's put under its name); the same release queued twice into one folder, the app ending during the second
/// job's first pass; a UU post whose second part never made it into the header list, repaired by PAR2; a PAR2 set
/// naming a file the job downloaded cleanly with other data of the same size; a repost by another poster next to the
/// failed job of the first upload; an .nzb post saved into a watch folder that is the download folder; Retry while a
/// file finished before the app ended is being compared; two PAR2 sets naming one file and a same-size archive added to
/// the finished job, post-processed again; and the cost of 2,000 small files of two jobs in a flat download folder.
/// Real AppSession, DownloadManager and PostProcessor against demo NNTP servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class UnsavedProgressJourneyTests
{
    private const string SmallGroup = "alt.binaries.journey.small";
    private const string TwiceGroup = "alt.binaries.journey.twice";
    private const string LettersGroup = "alt.binaries.journey.letters";
    private const string MixGroup = "alt.binaries.journey.mix";
    private const string RepostGroup = "alt.binaries.journey.repost";
    private const string WatchGroup = "alt.binaries.journey.watch";
    private const string CheckGroup = "alt.binaries.journey.check";
    private const string ShowGroup = "alt.binaries.journey.show";
    private const string FlatGroup = "alt.binaries.journey.flat";

    // ---- A small file fetched whole before the queue saved any of its parts ----------------------------------------------

    public const string NothingElse = "only the job's file is under its name";
    public const string OtherLength = "a file of another length was put under its name";
    public const string SameLength = "a file of the same length with other data was put under its name";

    /// <summary>
    /// A small file was fetched whole and moved into place right before the app ended; the stored queue has the job
    /// downloading and none of the file's parts. After the restart the file is finished where it is: every part is
    /// downloaded once to compare it, its bytes and time stamps stay, no second copy is made. When the user put a file of
    /// their own under its name meanwhile (another length, or the same length with other data), that file is left alone
    /// and the job's file is saved under a name of its own; Remove with its files then deletes only the job's file.
    /// </summary>
    [Theory]
    [InlineData(NothingElse)]
    [InlineData(OtherLength)]
    [InlineData(SameLength)]
    public async Task Small_file_fetched_whole_before_the_queue_saved_any_of_its_parts_is_finished_in_place_and_a_file_put_under_its_name_is_left_alone(
        string variant)
    {
        const string name = "small.bin";
        byte[] data = RecoveryKit.RandomBytes(30_000, 611);
        var articles = RemovalKit.YEncArticles(name, data, 10_000, "small", "", DateTime.UtcNow.AddHours(-2));
        Assert.Equal(3, articles.Count);
        var ids = articles.Select(a => a.MessageId).ToHashSet(StringComparer.Ordinal);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SmallGroup, articles)]);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SmallGroup);
        DownloadJob job;
        string output;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Small"));
            var first = await watcher.WaitAsync(job.Id, session: session);
            Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + E2e.LogTail(session));
            output = E2e.JobFile(first, name).OutputPath!;
        }
        string folder = Path.GetDirectoryName(output)!;
        await world.CloseSessionAsync(session);

        // The app ended right after the file was moved into place, before the queue saved any of its parts.
        UnsavedProgressKit.EditStoredJob(paths, job.Id, stored =>
        {
            UnsavedProgressKit.Downloading(stored);
            UnsavedProgressKit.Unrecorded(UnsavedProgressKit.FileOf(stored, name), [0, 1, 2]);
        });
        byte[]? mine = variant switch
        {
            OtherLength => RecoveryKit.RandomBytes(21_000, 612),
            SameLength => RecoveryKit.RandomBytes(30_000, 613),
            _ => null,
        };
        if (mine is not null)
        {
            // Before the next start the user saved a file of their own under that name (the job's file went).
            File.Delete(output);
            File.WriteAllBytes(output, mine);
        }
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
            $"{variant}: {JobWatcher.Describe(finished)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}; {asked.Count} article(s) downloaded"
            + Environment.NewLine + JourneyKit.Describe(recorder.Entries.TakeLast(14));

        if (mine is null)
        {
            Assert.True(JourneyKit.SameBytes(output, data) && InPlaceKit.StampsOf(output) == stamps,
                $"The file fetched whole before the app ended was changed (stamps {stamps} -> {InPlaceKit.StampsOf(output)}): " + Context());
            Assert.True(finished.Status == JobStatus.Completed && file.Status == FileStatus.Completed && RecoveryKit.SamePath(file.OutputPath, output),
                "The file was not finished where it is: " + Context());
            Assert.True(JourneyKit.Entries(folder).SequenceEqual([name]), "A second copy or a leftover is in the job folder: " + Context());
            Assert.True(asked.Count == ids.Count && asked.ToHashSet(StringComparer.Ordinal).SetEquals(ids),
                "Every part should be downloaded once, to compare the file with: " + Context());
            Assert.True(recorder.Entries.Any(e => e.Message.Contains("before the queue saved any of its parts", StringComparison.Ordinal)),
                "The log does not say that the file found is checked: " + Context());
            await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, [], "a small file finished in place after the restart");
            return;
        }

        string copy = Path.Combine(folder, InPlaceKit.FirstCopyName(name));
        Assert.True(JourneyKit.SameBytes(output, mine) && InPlaceKit.StampsOf(output) == stamps, "The file put under the name was touched: " + Context());
        Assert.True(finished.Status == JobStatus.Completed && file.Status == FileStatus.Completed && RecoveryKit.SamePath(file.OutputPath, copy)
                    && JourneyKit.SameBytes(copy, data), "The job's file was not saved under a name of its own: " + Context());
        Assert.True(JourneyKit.Entries(folder).SequenceEqual(new[] { name, Path.GetFileName(copy) }.Order(StringComparer.OrdinalIgnoreCase)),
            "Other files than the user's and the job's are in the job folder: " + Context());
        Assert.True(asked.All(id => ids.Contains(id) && asked.Count(x => x == id) <= 2), "A part was downloaded more than twice: " + Context());
        await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, [name], "a job whose file was saved next to the file put under its name");
        Assert.True(JourneyKit.SameBytes(output, mine), "Remove with its files deleted or changed the file put under the job file's name.");
    }

    // ---- The same release queued twice into one folder --------------------------------------------------------------------

    /// <summary>
    /// The same release (a set of three plain files) is queued twice into one folder: the first job finishes and is
    /// cleared from the queue (its files are the user's now), the second saves its copies under numbered names. The app
    /// ends during the second job's first pass: a one-part file was fetched whole before the queue saved it, a file was
    /// finished with only its first part saved, a file had not been reached. After the restart the second job ends with
    /// complete files of its own (two finished in place, one downloaded), the first job's files are never changed, and
    /// Remove with its files of the second job deletes only its own files. With the first job long before, nothing of
    /// it may be taken; with the first job right before the second (within the two seconds a file's creation time may
    /// precede its job), a file of the first job with the same data may count as the not-reached file's own: that is the
    /// accepted window for identical data, and only it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Same_release_queued_twice_into_one_folder_keeps_the_first_jobs_files_when_the_app_ends_during_the_second_jobs_first_pass(
        bool firstLongBefore)
    {
        const string title = "Twice";
        string[] names = ["twice-a.bin", "twice-b.bin", "twice-c.bin"];
        byte[][] contents = [RecoveryKit.RandomBytes(8_000, 621), RecoveryKit.RandomBytes(30_000, 622), RecoveryKit.RandomBytes(20_000, 623)];
        var articles = RecoveryKit.SetArticles(title, names.Select((n, i) => (n, contents[i], 10_000)).ToList(), "twice", DateTime.UtcNow.AddHours(-3));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(TwiceGroup, articles)]);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, TwiceGroup);
        Guid secondId;
        string folder;
        string[] firstFiles;
        string[] secondFiles;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            var first = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot()));
            var done1 = await watcher.WaitAsync(first.Id, session: session);
            Assert.True(done1.Status == JobStatus.Completed, JobWatcher.Describe(done1) + Environment.NewLine + E2e.LogTail(session));
            folder = done1.Folder;
            firstFiles = names.Select(n => E2e.JobFile(done1, n).OutputPath!).ToArray();
            if (firstLongBefore)
            {
                foreach (string path in firstFiles) UnsavedProgressKit.SetBack(path, TimeSpan.FromHours(1));
            }
            // The user clears the finished job from the queue: its files are the user's now.
            await UnsavedProgressKit.ClearFinishedAsync(session, first.Id);

            var second = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot()));
            Assert.NotEqual(first.Id, second.Id);
            secondId = second.Id;
            var done2 = await watcher.WaitAsync(second.Id, session: session);
            Assert.True(done2.Status == JobStatus.Completed, JobWatcher.Describe(done2) + Environment.NewLine + E2e.LogTail(session));
            secondFiles = names.Select(n => E2e.JobFile(done2, n).OutputPath!).ToArray();
        }
        bool shared = RecoveryKit.SamePath(Path.GetDirectoryName(secondFiles[0]), folder);
        var kept = UnsavedProgressKit.Keep(firstFiles);
        await world.CloseSessionAsync(session);

        // The app ended during the second job's first pass: a (one part) was fetched whole before the queue saved it, b was
        // finished with only its first part saved, c had not been reached (no file of it was written).
        UnsavedProgressKit.EditStoredJob(paths, secondId, stored =>
        {
            UnsavedProgressKit.Downloading(stored);
            UnsavedProgressKit.Unrecorded(UnsavedProgressKit.FileOf(stored, names[0]), [0]);
            UnsavedProgressKit.Unrecorded(UnsavedProgressKit.FileOf(stored, names[1]), [1, 2]);
            UnsavedProgressKit.Unrecorded(UnsavedProgressKit.FileOf(stored, names[2]), [0, 1]);
        });
        File.Delete(secondFiles[2]);
        int logStart = E2e.LogCount(demo);

        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        using var recorder = new LogRecorder(restarted.Log);
        restarted.Start();
        var finished = await watcher2.WaitAsync(secondId, session: restarted);
        var asked = E2e.BodyRequests(demo, logStart);
        var outputs = names.Select(n => E2e.JobFile(finished, n).OutputPath).ToArray();
        string Context() =>
            $"{JobWatcher.Describe(finished)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}; first job's files: [{string.Join("; ", UnsavedProgressKit.ChangesOf(kept))}]; "
            + $"{asked.Count} article(s) downloaded{Environment.NewLine}" + JourneyKit.Describe(recorder.Entries.TakeLast(16));

        Assert.True(finished.Status == JobStatus.Completed && finished.Files.All(f => f.Status == FileStatus.Completed),
            "The second job did not end with complete files: " + Context());
        for (int i = 0; i < names.Length; i++)
        {
            Assert.True(outputs[i] is { } path && JourneyKit.SameBytes(path, contents[i]), $"{names[i]}: the second job's file does not hold its data. " + Context());
        }
        Assert.True(RecoveryKit.SamePath(outputs[0], secondFiles[0]) && RecoveryKit.SamePath(outputs[1], secondFiles[1]),
            "The files finished before the app ended were not finished where they are: " + Context());
        Assert.True(asked.Count == asked.Distinct(StringComparer.Ordinal).Count(), "A part was downloaded twice: " + Context());
        Assert.True(UnsavedProgressKit.ChangesOf(kept).All(c => c.EndsWith(" is gone", StringComparison.Ordinal)), "A file of the first job was changed: " + Context());

        if (firstLongBefore)
        {
            Assert.True(UnsavedProgressKit.ChangesOf(kept).Count == 0, "A file of the first job is gone or was replaced: " + Context());
            Assert.True(outputs.All(o => !firstFiles.Contains(o, StringComparer.OrdinalIgnoreCase)),
                "The second job took a file of the first job (the user's) for its own: " + Context());
            Assert.True(asked.Count == 5, "Expected 1 part of a and 2 of b downloaded to compare, and 2 of c to download: " + Context());
            await RemovalCheck.RemoveWithFilesAsync(world, restarted, secondId, shared ? names : Array.Empty<string>(), "the second of two jobs of the same release");
            var after = UnsavedProgressKit.ChangesOf(kept);
            Assert.True(after.Count == 0, $"Remove with its files of the second job touched the first job's files: {string.Join("; ", after)}");
            return;
        }

        // Within the window: a and b were finished in place (their own copies are the newer ones); c may have taken the first
        // job's file of the same data, which Remove with its files of the second job then deletes (accepted).
        bool tookC = outputs[2] is { } c && firstFiles.Contains(c, StringComparer.OrdinalIgnoreCase);
        var own = outputs.OfType<string>().Where(o => !firstFiles.Contains(o, StringComparer.OrdinalIgnoreCase)).ToList();
        Assert.True(!firstFiles.Take(2).Any(f => outputs.Contains(f, StringComparer.OrdinalIgnoreCase)),
            "The second job took a file of the first job for one it had finished itself: " + Context());
        restarted.Downloads.RemoveJob(secondId, deleteFiles: true);
        await world.CloseSessionAsync(restarted); // waits for the removal's clean-up
        var changes = UnsavedProgressKit.ChangesOf(kept);
        string seen = $"c {(tookC ? "took the first job's file" : "was downloaded as its own copy")}; after Remove with its files: "
                      + $"[{string.Join("; ", changes)}], folder {JourneyKit.Listing(folder)}";
        Assert.True(own.All(o => !File.Exists(o)), "Remove with its files left a file of the second job: " + seen);
        Assert.True(changes.Count == (tookC ? 1 : 0) && (!tookC || changes[0] == $"{names[2]} is gone"),
            "Remove with its files of the second job touched more of the first job's files than the accepted window allows: " + seen);
    }

    // ---- A UU post with a part that never made it into the header list ----------------------------------------------------

    /// <summary>
    /// A UU post of four parts whose second part never made it into the header list (the server has no such article), with
    /// a PAR2 set. The joined file is saved Damaged ("not in the header list"), PAR2 rebuilds it in place, the job
    /// completes, and Remove with its files deletes it and the PAR2 files, none of the user's.
    /// </summary>
    [Fact]
    public async Task UU_post_whose_second_part_never_made_it_into_the_header_list_is_saved_damaged_repaired_in_place_and_removed_with_its_files()
    {
        const string name = "letters.txt";
        const string title = "Letters";
        byte[] data = RecoveryKit.RandomBytes(80_000, 631);
        var par2 = RecoveryKit.Par2For([(name, data)], "letters", 4096, 24, 2);
        int count = 1 + par2.Count;
        var posted = DateTime.UtcNow.AddHours(-2);
        var uu = RemovalKit.UUArticles(name, data, 4, "uu", RemovalKit.SetPrefix(title, 1, count), posted);
        Assert.Equal(4, uu.Count);
        var listed = uu.Where((_, i) => i != 1).ToList(); // the second part never made it into the header list
        var par2Articles = RemovalKit.Par2Articles(par2, title, 2, count, "uu-par2", posted);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(LettersGroup, [.. listed, .. par2Articles])]);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, LettersGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: title));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string folder = finished.Folder;
        string path = Path.Combine(folder, name);
        string Context() =>
            $"{JobWatcher.Describe(finished)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}{Environment.NewLine}"
            + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Download" or "Downloads").TakeLast(16));

        Assert.True(log.Entries.Any(e => e.Message.Contains($"\"{name}\"", StringComparison.Ordinal)
                                         && e.Message.Contains("not in the header list", StringComparison.Ordinal)),
            "The file was not saved damaged with the part missing from the header list: " + Context());
        var file = E2e.JobFile(finished, name);
        Assert.True(finished.Status == JobStatus.Completed && file.Status == FileStatus.Completed && RecoveryKit.SamePath(file.OutputPath, path)
                    && JourneyKit.SameBytes(path, data), "The file was not repaired in place by PAR2: " + Context());
        Assert.True(RecoveryKit.NumberedCopies(folder).Count == 0 && InPlaceKit.FilesHolding(folder, data).Count == 1,
            "A second copy of the file is in the job folder: " + Context());

        await RemovalCheck.RemoveWithFilesAsync(world, session, job.Id, [], "a UU file with a part missing from the header list, repaired by PAR2");
    }

    // ---- A PAR2 set naming a file downloaded cleanly with other data of the same size ---------------------------------------

    /// <summary>
    /// An NZB mixes two uploads: the file of the second upload with the PAR2 files of the first (same name, same size,
    /// other data). The file downloads cleanly. The PAR2 set does not vouch for it: the file is left as it is, the job
    /// does not report "PAR2 OK" and names the file, the PAR2 files stay although DeletePar2AfterSuccess is on, and the
    /// PAR2 dialog's way (load the sets in the folder, verify, repair) rebuilds the set's file from them.
    /// </summary>
    [Fact]
    public async Task Par2_set_naming_a_file_downloaded_cleanly_with_other_data_of_the_same_size_is_reported_and_keeps_its_par2_files_for_a_repair()
    {
        const string name = "mix.bin";
        const string title = "Mix";
        byte[] first = RecoveryKit.RandomBytes(60_000, 641); // the upload the PAR2 set was made for
        byte[] second = RecoveryKit.RandomBytes(60_000, 642); // another upload under the same name and size
        var set = RecoveryKit.Par2For([(name, first)], "mix", 4096, 16, 1); // the index and a volume that can rebuild it all
        int count = 1 + set.Count;
        var posted = DateTime.UtcNow.AddHours(-3);
        var firstData = RemovalKit.YEncArticles(name, first, 20_000, "mixA", RemovalKit.SetPrefix(title, 1, count), posted);
        var firstPar2 = RemovalKit.Par2Articles(set, title, 2, count, "mixA-par2", posted);
        var secondData = JourneyKit.FileArticles(name, second, 20_000, UnsavedProgressKit.OtherPoster, "mixB", RemovalKit.SetPrefix(title, 1, 1),
            posted.AddHours(1));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(MixGroup, [.. firstData, .. firstPar2, .. secondData])]);
        await using var world = new E2eWorld();
        var (session, _, _) = await RecoveryKit.OpenGroupAsync(world, demo, MixGroup, s =>
        {
            s.DeletePar2AfterSuccess = true;
            s.DownloadPar2VolumesOnDemand = false; // the volume comes with the job: everything a repair needs is in the folder
        });
        var files = new List<(IReadOnlyList<DemoArticle>, string)> { (secondData, UnsavedProgressKit.OtherPoster) };
        foreach (var (par2Name, _) in set) files.Add((firstPar2.Where(a => a.Subject.Contains("\"" + par2Name + "\"", StringComparison.Ordinal)).ToList(), UnsavedProgressKit.Poster));
        string nzbPath = Path.Combine(world.Root, "mix.nzb");
        File.WriteAllBytes(nzbPath, UnsavedProgressKit.Nzb(title, MixGroup, files));
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = session.ImportNzb(nzbPath);
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string folder = finished.Folder;
        string path = Path.Combine(folder, name);
        var par2Paths = set.Select(p => Path.Combine(folder, p.Name)).ToList();
        var warnings = log.Entries.Where(e => e.Level >= LogLevel.Warning && e.Message.Contains(name, StringComparison.Ordinal)).ToList();
        string Context() =>
            $"{JobWatcher.Describe(finished)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}{Environment.NewLine}"
            + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Download" or "Downloads").TakeLast(16));

        Assert.True(JourneyKit.SameBytes(path, second) && E2e.JobFile(finished, name).Status == FileStatus.Completed,
            "The file downloaded cleanly was not left as it is: " + Context());
        Assert.False(finished.Message?.Contains("PAR2 OK", StringComparison.Ordinal) == true,
            "The job reports \"PAR2 OK\" although its PAR2 set names a file with other data: " + Context());
        Assert.True(finished.Message?.Contains(name, StringComparison.Ordinal) == true || warnings.Count > 0,
            "Neither the job nor the log names the file the PAR2 set does not vouch for: " + Context());
        Assert.True(par2Paths.All(File.Exists), "The PAR2 files were deleted (DeletePar2AfterSuccess) although the set did not verify: " + Context());

        // The PAR2 dialog's way: every set in the folder, verified, repaired.
        var sets = Par2Set.LoadAll(Directory.EnumerateFiles(folder, "*.par2").Order(StringComparer.OrdinalIgnoreCase).ToList(), null);
        var mine = Assert.Single(sets, s => s.Files.Any(f => f.Name == name));
        var verified = Par2Verifier.Verify(mine, folder);
        Assert.False(verified.AllOk, "The PAR2 dialog's verification finds the file intact: " + Context());
        Assert.True(await Par2Repairer.RepairAsync(mine, verified, folder), "The PAR2 dialog's repair failed: " + Context());
        Assert.True(JourneyKit.SameBytes(path, first) && Par2Verifier.Verify(mine, folder).AllOk, "The PAR2 dialog's repair did not rebuild the file: " + Context());
    }

    // ---- A repost by another poster next to the failed job of the first upload -------------------------------------------

    /// <summary>
    /// A release is posted, most of its file never made it (its recovery volume either): its job fails and stays in the
    /// queue. Another poster reposts it under the same subjects: the user queues the repost, a job of the same name in the
    /// default per-job folder. Its files are saved and post-processed under their real names (the set verifies), and the
    /// first job's files are never touched.
    /// </summary>
    [Fact]
    public async Task Repost_by_another_poster_next_to_the_failed_job_of_the_first_upload_is_saved_and_post_processed_under_its_real_names()
    {
        const string title = "Repost";
        const string name = "repost.mkv"; // not an archive: no extractor is installed here
        byte[] data = RecoveryKit.RandomBytes(80_000, 651);
        var par2 = RecoveryKit.Par2For([(name, data)], "repost", 4096, 8, 1);
        int count = 1 + par2.Count;
        var posted = DateTime.UtcNow.AddHours(-6);
        var firstData = JourneyKit.FileArticles(name, data, 20_000, UnsavedProgressKit.Poster, "repA", RemovalKit.SetPrefix(title, 1, count), posted);
        var firstPar2 = UnsavedProgressKit.Par2ArticlesBy(par2, title, 2, count, "repA-par2", posted, UnsavedProgressKit.Poster);
        var secondData = JourneyKit.FileArticles(name, data, 20_000, UnsavedProgressKit.OtherPoster, "repB", RemovalKit.SetPrefix(title, 1, count),
            posted.AddHours(3));
        var secondPar2 = UnsavedProgressKit.Par2ArticlesBy(par2, title, 2, count, "repB-par2", posted.AddHours(3), UnsavedProgressKit.OtherPoster);
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (var article in firstData.Skip(1)) options.MissingMessageIds.Add(article.MessageId);
        foreach (string id in RemovalKit.IdsOf(firstPar2, par2[1].Name)) options.MissingMessageIds.Add(id);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(RepostGroup, [.. firstData, .. firstPar2, .. secondData, .. secondPar2])], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, RepostGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);
        var posts = group.GetPostsSnapshot();
        var firstPosts = posts.Where(p => (p.From ?? "").Contains("journey@", StringComparison.Ordinal)).ToList();
        var secondPosts = posts.Where(p => (p.From ?? "").Contains("other.poster@", StringComparison.Ordinal)).ToList();
        Assert.True(firstPosts.Count == count && secondPosts.Count == count, $"{firstPosts.Count} and {secondPosts.Count} posts of the two uploads.");

        var firstJob = Assert.Single(session.QueueDownload(group, firstPosts));
        var done1 = await watcher.WaitAsync(firstJob.Id, session: session);
        Assert.True(done1.Status != JobStatus.Completed, "The first upload's job should fail: " + JobWatcher.Describe(done1));
        var firstOutputs = done1.Files.Select(f => f.OutputPath).OfType<string>().Where(File.Exists).ToList();
        var kept = UnsavedProgressKit.Keep(firstOutputs);

        var secondJob = Assert.Single(session.QueueDownload(group, secondPosts));
        Assert.NotEqual(firstJob.Id, secondJob.Id);
        var done2 = await watcher.WaitAsync(secondJob.Id, session: session);
        string Context() =>
            $"{JobWatcher.Describe(done2)}{Environment.NewLine}first job: {JobWatcher.Describe(RemovalKit.Job(session, firstJob.Id))}{Environment.NewLine}"
            + $"folder: {JourneyKit.Listing(done2.Folder)}{Environment.NewLine}"
            + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Download" or "Downloads").TakeLast(16));

        Assert.True(done2.Status == JobStatus.Completed, "The repost's job did not complete: " + Context());
        var posted2 = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { [name] = data, [par2[0].Name] = par2[0].Data, [par2[1].Name] = par2[1].Data };
        foreach (var file in done2.Files.Where(f => f.OutputPath is not null))
        {
            Assert.True(string.Equals(Path.GetFileName(file.OutputPath), file.FileName, StringComparison.OrdinalIgnoreCase),
                $"The repost's \"{file.FileName}\" is not under its real name but \"{Path.GetFileName(file.OutputPath)}\": " + Context());
            Assert.True(posted2.TryGetValue(file.FileName, out var expected) && JourneyKit.SameBytes(file.OutputPath!, expected),
                $"The repost's \"{file.FileName}\" does not hold its data: " + Context());
        }
        Assert.True(done2.Message?.Contains("PAR2 OK", StringComparison.Ordinal) == true, "The repost's PAR2 set was not verified: " + Context());
        var changes = UnsavedProgressKit.ChangesOf(kept);
        Assert.True(changes.Count == 0, $"The first job's files were touched: {string.Join("; ", changes)}. " + Context());
        Assert.Equal(done1.Status, RemovalKit.Job(session, firstJob.Id).Status);
    }

    // ---- The watch folder is the download folder --------------------------------------------------------------------------

    /// <summary>
    /// The NZB watch folder is the download folder. The user downloads a single .nzb post: it is saved straight into the
    /// download folder, where the watch folder must not take it for an NZB the user dropped: it is not imported (no job
    /// downloads what it lists) and it keeps its name. An NZB the user drops there afterwards (while the folder is
    /// watched) marks the point by which the watch folder has seen the job's file.
    /// </summary>
    [Fact]
    public async Task Nzb_file_a_job_saves_into_a_watch_folder_that_is_the_download_folder_is_neither_imported_nor_renamed()
    {
        const string listName = "list.nzb";
        const string targetName = "target.bin";
        byte[] target = RecoveryKit.RandomBytes(6_000, 671);
        byte[] other = RecoveryKit.RandomBytes(4_000, 672);
        var posted = DateTime.UtcNow.AddHours(-2);
        var targetArticles = JourneyKit.FileArticles(targetName, target, 3_000, UnsavedProgressKit.Poster, "target", "", posted);
        var otherArticles = JourneyKit.FileArticles("dropped.bin", other, 2_000, UnsavedProgressKit.Poster, "dropped", "", posted);
        byte[] list = InPlaceKit.NzbOf(WatchGroup, targetArticles[0].Subject, targetArticles);
        var listArticles = JourneyKit.FileArticles(listName, list, 64 * 1024, UnsavedProgressKit.Poster, "list", "", posted.AddMinutes(5));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(WatchGroup, [.. targetArticles, .. otherArticles, .. listArticles])]);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, WatchGroup, s =>
        {
            Directory.CreateDirectory(s.DownloadFolder!);
            s.NzbWatchFolder = s.DownloadFolder;
        });
        string downloads = session.Settings.DownloadFolder!;
        bool watching = session.Log.GetRecent().Any(e => e.Source == "Watch" && e.Message.StartsWith("Watching ", StringComparison.Ordinal));
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = Assert.Single(session.QueueDownload(group, [E2e.File(group, listName)]));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string saved = E2e.JobFile(finished, listName).OutputPath ?? Path.Combine(downloads, listName);
        if (watching)
        {
            // An NZB the user drops into the folder now: once the watch folder has dealt with it, it has seen the job's file.
            InPlaceKit.DropInto(world, InPlaceKit.NzbOf(WatchGroup, otherArticles[0].Subject, otherArticles), Path.Combine(downloads, "dropped.nzb"));
            try
            {
                await log.WaitForAsync(e => e.Source == "Watch" && e.Message.Contains("dropped.nzb", StringComparison.Ordinal),
                    "the dropped NZB to be handled", TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException)
            {
                // A watch folder that takes no NZB there at all: there is nothing to wait for.
            }
        }
        string Context() =>
            $"{JobWatcher.Describe(finished)}{Environment.NewLine}download folder: {JourneyKit.Listing(downloads)}{Environment.NewLine}"
            + JourneyKit.Describe(log.Entries.Where(e => e.Source is "Watch" or "Download" or "Downloads").TakeLast(16));

        Assert.True(finished.Status == JobStatus.Completed && E2e.JobFile(finished, listName).Status == FileStatus.Completed,
            "The .nzb post was not downloaded: " + Context());
        Assert.True(JourneyKit.SameBytes(saved, list), "The downloaded .nzb is no longer under its name: " + Context());
        Assert.False(File.Exists(saved + ".imported") || File.Exists(saved + ".failed"), "The watch folder renamed the downloaded .nzb: " + Context());
        Assert.False(log.Entries.Any(e => e.Source == "Watch" && e.Message.Contains($"\"{listName}\"", StringComparison.Ordinal)),
            "The watch folder took the downloaded .nzb for one the user dropped: " + Context());
        Assert.False(session.Downloads.GetSnapshot().Any(j => j.Files.Any(f => f.FileName == targetName)),
            "A job downloads what the downloaded .nzb lists: " + Context());
    }

    // ---- Retry while a file finished before the app ended is being compared -----------------------------------------------

    /// <summary>
    /// A file (yEnc: parts at their offsets, no CRC of the whole file given; UU: parts joined) was finished right before
    /// the app ended, the queue lacking its last three parts. After the restart the first of them is gone (no server has
    /// it) while the others are still being downloaded to compare the file: Retry now is logged and changes nothing. The
    /// comparison ends with the file kept as it is (one part could not be checked). Once the article is back, Retry
    /// downloads only that part and the file is complete where it is, without a copy. Documented limitation for a joined
    /// file (docs/DESIGN.md, Files on disk): the queue does not know how long the part that could not be checked is in
    /// it, so Retry leaves the file as it is and downloads the whole file again under another name.
    /// </summary>
    [Theory]
    [InlineData("yEnc")]
    [InlineData("UU")]
    public async Task Retry_while_a_file_finished_before_the_app_ended_is_being_compared_waits_and_then_fetches_only_what_is_missing(string encoding)
    {
        const string name = "check.txt";
        byte[] data = RecoveryKit.RandomBytes(150_000, 681);
        var date = DateTime.UtcNow.AddHours(-2);
        var articles = encoding == "UU"
            ? RemovalKit.UUArticles(name, data, 6, "check", "", date)
            : UnsavedProgressKit.WithoutFileCrc(RemovalKit.YEncArticles(name, data, 25_000, "check", "", date));
        Assert.Equal(6, articles.Count);
        string lost = articles[3].MessageId;
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(CheckGroup, articles)]);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, server, group) = await RecoveryKit.OpenGroupAsync(world, demo, CheckGroup);
        DownloadJob job;
        string output;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Check"));
            var first = await watcher.WaitAsync(job.Id, session: session);
            Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + E2e.LogTail(session));
            output = E2e.JobFile(first, name).OutputPath!;
        }
        // One connection from now on: the parts are downloaded one after another.
        server.Connections = 1;
        session.ApplySettings();
        await world.CloseSessionAsync(session);
        string folder = Path.GetDirectoryName(output)!;

        // The app ended right after the move; the last save came before the last three parts were in.
        InPlaceKit.MarkFinishedBeforeTheSave(paths, job.Id, [3, 4, 5], forgetFileCrc: true);
        E2e.SetArticleMissing(demo, lost, missing: true);
        demo.Options.ResponseDelayMs = 700; // the comparison is still going on when the gone part is given up
        var stamps = InPlaceKit.StampsOf(output);

        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        using var recorder = new LogRecorder(restarted.Log);
        restarted.Start();
        await E2e.WaitForQueueAsync(restarted.Downloads,
            s => s.Any(j => j.Id == job.Id && j.Files.Any(f => f.FileName == name && f.SegmentsMissing > 0)), "the gone part to be given up");
        restarted.Downloads.PauseJob(job.Id); // the rest of the comparison waits
        var during = RemovalKit.Job(restarted, job.Id);
        restarted.Downloads.RetryJob(job.Id);
        string Context(DownloadJobSnapshot? snapshot) =>
            $"{JobWatcher.Describe(snapshot)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}{Environment.NewLine}"
            + JourneyKit.Describe(recorder.Entries.TakeLast(16));
        Assert.True(recorder.Entries.Any(e => e.Message.Contains($"\"{name}\" is being checked against the file finished before the app ended", StringComparison.Ordinal)),
            "Retry during the comparison was not logged: " + Context(during));
        restarted.Downloads.ResumeJob(job.Id);
        var compared = await watcher2.WaitAsync(job.Id, session: restarted);
        var file = E2e.JobFile(compared, name);
        Assert.True(JourneyKit.SameBytes(output, data) && InPlaceKit.StampsOf(output) == stamps && RecoveryKit.SamePath(file.OutputPath, output)
                    && file.Status == FileStatus.Damaged, "The file was not kept as it is, damaged, when the comparison ended: " + Context(compared));
        Assert.True(JourneyKit.Entries(folder).SequenceEqual([name]), "A copy or a leftover is in the job folder after the comparison: " + Context(compared));

        // The article is back: Retry downloads only what is missing.
        demo.Options.ResponseDelayMs = 0;
        E2e.SetArticleMissing(demo, lost, missing: false);
        int retryStart = E2e.LogCount(demo);
        restarted.Downloads.RetryJob(job.Id);
        var retried = await watcher2.WaitAsync(job.Id, occurrence: 2, session: restarted);
        var asked = E2e.BodyRequests(demo, retryStart);
        if (encoding == "UU")
        {
            string copy = Path.Combine(folder, InPlaceKit.FirstCopyName(name));
            Assert.True(asked.Order(StringComparer.Ordinal).SequenceEqual(articles.Select(a => a.MessageId).Order(StringComparer.Ordinal))
                        && retried.Status == JobStatus.Completed && E2e.JobFile(retried, name) is { Status: FileStatus.Completed } again
                        && RecoveryKit.SamePath(again.OutputPath, copy) && JourneyKit.SameBytes(copy, data)
                        && JourneyKit.SameBytes(output, data) && InPlaceKit.StampsOf(output) == stamps,
                $"Retry of the joined file did not leave it as it is and download the whole file again as \"{Path.GetFileName(copy)}\" "
                + $"(documented): it downloaded [{string.Join(", ", asked)}]. " + Context(retried));
            return;
        }
        Assert.True(asked.SequenceEqual([lost]), $"Retry downloaded [{string.Join(", ", asked)}] instead of only the part that was missing: " + Context(retried));
        Assert.True(retried.Status == JobStatus.Completed && E2e.JobFile(retried, name) is { Status: FileStatus.Completed } done
                    && RecoveryKit.SamePath(done.OutputPath, output) && JourneyKit.SameBytes(output, data),
            "The file was not completed where it is: " + Context(retried));
        Assert.True(JourneyKit.Entries(folder).SequenceEqual([name]), "A second copy is in the job folder after the retry: " + Context(retried));
    }

    /// <summary>
    /// The file of the test above when the part stays gone: the comparison ends with the file kept as it is, damaged. It is
    /// still the job's own file: post-processing does not leave it out as one that no longer holds the downloaded data,
    /// and Remove with its files deletes it (and none of the user's files). Documented limitation for a joined file (see
    /// above): it is not recognised as the job's file any more, so post-processing leaves it out and Remove with its
    /// files keeps it (both logged), untouched.
    /// </summary>
    [Theory]
    [InlineData("yEnc")]
    [InlineData("UU")]
    public async Task File_finished_before_the_app_ended_and_kept_with_a_part_that_could_not_be_checked_is_post_processed_and_removed_with_its_files(
        string encoding)
    {
        const string name = "kept.txt";
        byte[] data = RecoveryKit.RandomBytes(150_000, 682);
        var date = DateTime.UtcNow.AddHours(-2);
        var articles = encoding == "UU"
            ? RemovalKit.UUArticles(name, data, 6, "kept", "", date)
            : UnsavedProgressKit.WithoutFileCrc(RemovalKit.YEncArticles(name, data, 25_000, "kept", "", date));
        Assert.Equal(6, articles.Count);
        string lost = articles[3].MessageId;
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(CheckGroup, articles)]);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, CheckGroup);
        DownloadJob job;
        string output;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Kept"));
            var first = await watcher.WaitAsync(job.Id, session: session);
            Assert.True(first.Status == JobStatus.Completed, JobWatcher.Describe(first) + Environment.NewLine + E2e.LogTail(session));
            output = E2e.JobFile(first, name).OutputPath!;
        }
        await world.CloseSessionAsync(session);
        string folder = Path.GetDirectoryName(output)!;

        // The app ended right after the move; the last save came before the last three parts were in. The first of them is gone.
        InPlaceKit.MarkFinishedBeforeTheSave(paths, job.Id, [3, 4, 5], forgetFileCrc: true);
        E2e.SetArticleMissing(demo, lost, missing: true);
        var stamps = InPlaceKit.StampsOf(output);

        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        using var recorder = new LogRecorder(restarted.Log);
        restarted.Start();
        var finished = await watcher2.WaitAsync(job.Id, session: restarted);
        string context = $"{JobWatcher.Describe(finished)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}{Environment.NewLine}"
                         + JourneyKit.Describe(recorder.Entries.TakeLast(12));
        var file = E2e.JobFile(finished, name);
        Assert.True(file.Status == FileStatus.Damaged && RecoveryKit.SamePath(file.OutputPath, output) && JourneyKit.SameBytes(output, data)
                    && InPlaceKit.StampsOf(output) == stamps, "The file was not kept as it is, damaged, when the comparison ended: " + context);
        var leftOut = recorder.Entries.Where(e => e.Message.Contains("left out of post-processing", StringComparison.Ordinal)).ToList();
        if (encoding == "UU")
        {
            restarted.Downloads.RemoveJob(job.Id, deleteFiles: true);
            await world.CloseSessionAsync(restarted); // waits for the removal's clean-up
            var kept = recorder.Entries.Where(e => e.Message.Contains("was not deleted with", StringComparison.Ordinal)).ToList();
            Assert.True(leftOut.Count > 0 && leftOut.All(e => e.Message.Contains("no longer holds exactly the data downloaded for it", StringComparison.Ordinal))
                        && kept.Count == 1 && kept[0].Message.Contains(name, StringComparison.Ordinal)
                        && JourneyKit.SameBytes(output, data) && InPlaceKit.StampsOf(output) == stamps,
                $"The joined file was not left out of post-processing and kept by Remove with its files, untouched (documented): "
                + $"left out: {JourneyKit.Describe(leftOut)}; kept: {JourneyKit.Describe(kept)}; folder: {JourneyKit.Listing(folder)}. " + context);
            return;
        }

        string? removal = null;
        try
        {
            await RemovalCheck.RemoveWithFilesAsync(world, restarted, job.Id, [], "a file kept with a part that could not be checked");
        }
        catch (Xunit.Sdk.XunitException ex)
        {
            removal = ex.Message;
        }
        var problems = new List<string>();
        if (leftOut.Count > 0) problems.Add("Post-processing left the job's own file out: " + JourneyKit.Describe(leftOut));
        if (removal is not null) problems.Add(removal);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems) + Environment.NewLine + "After the comparison: " + context);
    }

    // ---- Two PAR2 sets naming one file, and a same-size archive added to the finished job -----------------------------------

    /// <summary>
    /// A post set holds one file name twice (two uploads with a PAR2 set each, equal sizes, other data) and a zip of the
    /// same size that no PAR2 set covers. The user queues the first upload; then adds the second upload and the zip to the
    /// finished job. The first set's file stays, the second upload is kept once, the zip is extracted, no recovery volume
    /// is fetched. Post-process Again twice then fetches nothing, changes nothing and replaces no file.
    /// </summary>
    [Fact]
    public async Task Two_par2_sets_naming_one_file_and_a_same_size_archive_added_to_the_finished_job_survive_post_process_again_unchanged()
    {
        const string name = "show.mkv";
        const string title = "Show";
        const string zipName = "show-extras.zip";
        const string entryName = "show-notes.txt";
        byte[] first = RecoveryKit.RandomBytes(60_000, 691);
        byte[] second = RecoveryKit.RandomBytes(60_000, 692);
        var (zip, entry) = UnsavedProgressKit.ZipOfSize(entryName, 60_000, 693);
        var setA = RecoveryKit.Par2For([(name, first)], "show", 4096, 16, 1);
        var setB = RecoveryKit.Par2For([(name, second)], "show-fix", 4096, 16, 1);
        int count = 3 + setA.Count + setB.Count;
        var posted = DateTime.UtcNow.AddHours(-2);
        var firstArticles = RemovalKit.YEncArticles(name, first, 20_000, "showA", RemovalKit.SetPrefix(title, 1, count), posted);
        var aPar2 = RemovalKit.Par2Articles(setA, title, 2, count, "showA-par2", posted);
        var secondArticles = RemovalKit.YEncArticles(name, second, 20_000, "showB", RemovalKit.SetPrefix(title, 2 + setA.Count, count),
            posted.AddMinutes(30));
        var bPar2 = RemovalKit.Par2Articles(setB, title, 3 + setA.Count, count, "showB-par2", posted.AddMinutes(30));
        var zipArticles = RemovalKit.YEncArticles(zipName, zip, 20_000, "showZ", RemovalKit.SetPrefix(title, count, count), posted.AddMinutes(40));
        var volumes = RemovalKit.IdsOf(aPar2, setA[1].Name).Concat(RemovalKit.IdsOf(bPar2, setB[1].Name)).ToHashSet(StringComparer.Ordinal);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(ShowGroup, [.. firstArticles, .. aPar2, .. secondArticles, .. bPar2, .. zipArticles])]);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ShowGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = Assert.Single(session.QueueDownload(group, [InPlaceKit.PostWith(group, firstArticles[0].MessageId)]));
        var done1 = await watcher.WaitAsync(job.Id, session: session);
        string folder = done1.Folder;
        string target = Path.Combine(folder, name);
        string zipPath = Path.Combine(folder, zipName);
        string Context(DownloadJobSnapshot snapshot) =>
            $"{JobWatcher.Describe(snapshot)}{Environment.NewLine}folder: {JourneyKit.Listing(folder)}; volume articles fetched: "
            + $"{E2e.BodyRequests(demo).Count(volumes.Contains)}{Environment.NewLine}"
            + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Download" or "Downloads").TakeLast(20));
        // The second set's file is not in the job yet (another file of its size is under its name): no warning is asked for here.
        Assert.True(done1.Status is JobStatus.Completed or JobStatus.CompletedWithWarnings && JourneyKit.SameBytes(target, first),
            "The first upload is not under its name: " + Context(done1));
        var stamps = InPlaceKit.StampsOf(target);

        // The user adds the second upload and the zip to the finished job.
        var joined = session.QueueDownload(group, [InPlaceKit.PostWith(group, secondArticles[0].MessageId), InPlaceKit.PostWith(group, zipArticles[0].MessageId)]);
        Assert.Equal(job.Id, Assert.Single(joined).Id);
        var done2 = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        Assert.True(done2.Status == JobStatus.Completed, "The job did not complete with the files added: " + Context(done2));
        Assert.True(JourneyKit.SameBytes(target, first) && InPlaceKit.StampsOf(target) == stamps,
            "The file the first PAR2 set verifies was replaced: " + Context(done2));
        Assert.True(InPlaceKit.FilesHolding(folder, second).Count == 1, "The second upload is not in the folder once: " + Context(done2));
        Assert.True(JourneyKit.SameBytes(zipPath, zip), "The zip of the same size was changed or moved: " + Context(done2));
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, entryName), entry), "The zip was not extracted: " + Context(done2));
        Assert.True(!E2e.BodyRequests(demo).Any(volumes.Contains), "A recovery volume was fetched although every file is intact: " + Context(done2));

        // Post-process Again, twice: nothing is fetched, changed or replaced.
        var before = InPlaceKit.Snapshot(folder);
        var everything = UnsavedProgressKit.Keep(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            int logStart = E2e.LogCount(demo);
            session.Downloads.ReprocessJob(job.Id);
            var again = await watcher.WaitAsync(job.Id, occurrence: 2 + attempt, session: session);
            var asked = E2e.BodyRequests(demo, logStart);
            var changes = InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder));
            var replaced = UnsavedProgressKit.ChangesOf(everything);
            Assert.True(asked.Count == 0 && changes.Count == 0 && replaced.Count == 0 && again.Status == JobStatus.Completed,
                $"Post-process Again #{attempt}: {asked.Count} article(s) fetched, changes: [{string.Join("; ", changes)}], replaced: "
                + $"[{string.Join("; ", replaced)}]. " + Context(again));
        }
    }

    // ---- The cost of 2,000 small files of two jobs in a flat download folder ------------------------------------------------

    /// <summary>
    /// The same set of 1,000 small files is downloaded twice straight into the download folder (two jobs, the second
    /// one's copies under numbered names: 2,000 files in one folder), one file of each failing because its article is
    /// gone. Each job's post-processing, the Retry of its one file once the article is back, and Remove with its files
    /// finish well within a generous bound (linear work is a few seconds; minutes would mean work far worse than linear),
    /// and the removal of the second job leaves the first one's files alone.
    /// </summary>
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Flat_download_folder_with_2000_small_files_of_two_jobs_is_post_processed_retried_and_removed_in_bounded_time()
    {
        const string title = "Flat";
        const int fileCount = 1_000;
        var limit = TestTiming.Limit(60_000);
        var files = new List<(string Name, byte[] Data)>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            files.Add((string.Create(CultureInfo.InvariantCulture, $"flat-{i:D4}.bin"), RecoveryKit.RandomBytes(1_500 + (i % 7) * 100, 7_000 + i)));
        }
        var posted = DateTime.UtcNow.AddHours(-2);
        var articles = new List<DemoArticle>();
        for (int i = 0; i < fileCount; i++)
        {
            articles.AddRange(RemovalKit.YEncArticles(files[i].Name, files[i].Data, 64 * 1024, string.Create(CultureInfo.InvariantCulture, $"flat-{i}"),
                RemovalKit.SetPrefix(title, i + 1, fileCount), posted));
        }
        string lostName = files[fileCount / 2].Name;
        string lost = articles[fileCount / 2].MessageId; // the only article of that file
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(lost);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(FlatGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, FlatGroup);
        string downloads = session.Settings.DownloadFolder!;
        var posts = group.GetPostsSnapshot();
        Assert.Equal(fileCount, posts.Length);
        using var watcher = new JobWatcher(session.Downloads);
        using var timed = new TimedLog(session.Log);
        var timings = new List<string>();

        async Task<DownloadJobSnapshot> RunAsync(string jobName)
        {
            var start = timed.Now;
            var job = Assert.Single(session.QueueDownload(group, posts, jobName: jobName, folder: downloads));
            var done = await watcher.WaitAsync(job.Id, timeout: TimeSpan.FromMinutes(6), session: session);
            var finishedAt = timed.Now;
            Assert.True(RecoveryKit.SamePath(done.Folder, downloads), $"\"{jobName}\" is not in the download folder: {done.Folder}");
            Assert.True(done.Files.Count(f => f.Status == FileStatus.Completed) == fileCount - 1,
                JobWatcher.Describe(done).Split(Environment.NewLine)[0] + Environment.NewLine + E2e.LogTail(session, 20));
            var runStart = timed.Entries.LastOrDefault(e => e.At >= start && QueueSnapshotter.IsRunStart(e.Entry));
            Assert.True(runStart.Entry is not null, $"No post-processing run of \"{jobName}\" was logged: " + E2e.LogTail(session, 20));
            var postProcessing = finishedAt - runStart.At;
            timings.Add(string.Create(CultureInfo.InvariantCulture,
                $"{jobName}: download {(runStart.At - start).TotalSeconds:0.0} s, post-processing {postProcessing.TotalSeconds:0.0} s"));
            Assert.True(postProcessing < limit, $"Post-processing \"{jobName}\" in a folder of {Directory.GetFiles(downloads).Length} files took too long: "
                                                + string.Join("; ", timings));
            return done;
        }

        var first = await RunAsync("Flat A");
        var second = await RunAsync("Flat B");
        Assert.True(Directory.GetFiles(downloads).Length == 2 * (fileCount - 1) && RecoveryKit.NumberedCopies(downloads).Count == fileCount - 1,
            $"The download folder holds {Directory.GetFiles(downloads).Length} files, {RecoveryKit.NumberedCopies(downloads).Count} of them numbered copies.");

        // The article is back: Retry of the one file of each job.
        E2e.SetArticleMissing(demo, lost, missing: false);
        var retried = new Dictionary<Guid, DownloadJobSnapshot>();
        foreach (var job in new[] { first, second })
        {
            var start = timed.Now;
            session.Downloads.RetryJob(job.Id);
            var done = await watcher.WaitAsync(job.Id, occurrence: 2, timeout: TimeSpan.FromMinutes(3), session: session);
            var took = timed.Now - start;
            timings.Add(string.Create(CultureInfo.InvariantCulture, $"{job.Name}: Retry of one file {took.TotalSeconds:0.0} s"));
            Assert.True(done.Status == JobStatus.Completed && done.Files.All(f => f.Status == FileStatus.Completed),
                $"\"{job.Name}\" did not complete after the Retry: " + JobWatcher.Describe(done).Split(Environment.NewLine)[0] + Environment.NewLine
                + string.Join(Environment.NewLine, done.Files.Where(f => f.Status != FileStatus.Completed).Select(f => $"  {f.FileName}: {f.Status} {f.Error}")));
            Assert.True(took < limit, $"The Retry of one file of \"{job.Name}\" took too long: " + string.Join("; ", timings));
            retried[job.Id] = done;
        }
        Assert.True(RecoveryKit.SamePath(E2e.JobFile(retried[first.Id], lostName).OutputPath, Path.Combine(downloads, lostName))
                    && RecoveryKit.SamePath(E2e.JobFile(retried[second.Id], lostName).OutputPath, Path.Combine(downloads, InPlaceKit.FirstCopyName(lostName))),
            $"The retried file was not saved under the name of its job's copies: {E2e.JobFile(retried[first.Id], lostName).OutputPath}, "
            + $"{E2e.JobFile(retried[second.Id], lostName).OutputPath}");

        // Remove with its files: the second job first (the first one's files stay), then the first job.
        var firstOutputs = retried[first.Id].Files.Select(f => f.OutputPath!).ToList();
        var secondOutputs = retried[second.Id].Files.Select(f => f.OutputPath!).ToList();
        using var recorder = new LogRecorder(session.Log);
        var clock = Stopwatch.StartNew();
        session.Downloads.RemoveJob(second.Id, deleteFiles: true);
        await UnsavedProgressKit.WaitUntilAsync(() => secondOutputs.All(p => !File.Exists(p)), "the second job's files to be deleted", 2 * limit,
            () => $"{secondOutputs.Count(File.Exists)} left; " + JourneyKit.Describe(recorder.Entries.Where(e => e.Level >= LogLevel.Warning).Take(5)));
        var removeSecond = clock.Elapsed;
        Assert.True(firstOutputs.All(File.Exists), $"Remove with its files of the second job deleted {firstOutputs.Count(p => !File.Exists(p))} file(s) of the first job.");
        clock.Restart();
        session.Downloads.RemoveJob(first.Id, deleteFiles: true);
        await world.CloseSessionAsync(session); // waits for the removal's clean-up
        var removeFirst = clock.Elapsed;
        timings.Add(string.Create(CultureInfo.InvariantCulture,
            $"Remove with its files: second job {removeSecond.TotalSeconds:0.0} s, first job {removeFirst.TotalSeconds:0.0} s"));
        string report = string.Join("; ", timings);
        Assert.True(Directory.GetFiles(downloads).Length == 0, $"Remove with its files left {Directory.GetFiles(downloads).Length} files in the download folder ({report}).");
        Assert.True(removeSecond < limit && removeFirst < limit, "Remove with its files took too long: " + report);
    }
}
