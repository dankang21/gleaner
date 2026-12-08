using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// End-to-end download journeys that combine features: a rejected login with a backup server and a corrected
/// password, a server that keeps dropping connections, a restart in the middle of a PAR2 repair, two jobs of one set
/// in one folder, and an obfuscated download that PAR2 renames, retried and removed. Real AppSession, DownloadManager and
/// PostProcessor against demo NNTP servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class JourneyTests
{
    private const string VolumeName = "gleaner-demo.vol03+04.par2";
    private const string ObfuscatedGroup = "alt.binaries.journey.obfuscated";
    private const string ObfuscatedName = "q8Rz3vXk1LmP.bin";

    // ---- Rejected login, backup server, corrected password --------------------------------------------------------

    [Fact]
    public async Task Rejected_primary_login_downloads_the_pack_from_the_backup_and_a_corrected_password_brings_the_primary_back()
    {
        await using var world = new E2eWorld();
        var primaryDemo = world.StartDemoServer(options: new DemoServerOptions { MaxConnections = 20, Username = "reader", Password = "right-password" });
        var backupDemo = world.StartDemoServer(options: new DemoServerOptions { MaxConnections = 20 });
        var session = world.OpenSession(world.Paths());
        var primary = E2eWorld.AddDemoServer(session, primaryDemo.Port, "Primary", connections: 4, priority: 0, subscribe: false);
        primary.Username = "reader";
        primary.SetPassword("wrong-password");
        var backup = E2eWorld.AddDemoServer(session, backupDemo.Port, "Backup", connections: 4, priority: 1);
        session.ApplySettings();
        using var watcher = new JobWatcher(session.Downloads);
        session.Start();

        var group = await E2eWorld.OpenAndFetchAsync(session, backup, DemoContent.BinariesGroup);
        var pack = E2e.PackPosts(group);
        int mark = JourneyKit.LogMark(session);
        var job = Assert.Single(session.QueueDownload(group, [pack[0]]));
        var finished = await watcher.WaitAsync(job.Id, session: session);

        // The backup stood in for the primary: the pack is complete and extracted, nothing came from the primary.
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        Assert.True(JourneyKit.SameBytes(E2e.JobFile(finished, DemoOriginals.ZipName).OutputPath!, DemoOriginals.Data(DemoOriginals.ZipName)),
            "The zip differs from the original.");
        JourneyKit.AssertZipExtracted(finished.Folder);
        Assert.Empty(E2e.BodyRequests(primaryDemo));
        Assert.NotEmpty(E2e.BodyRequests(backupDemo));

        // One error says what is wrong; the primary is not asked again and again.
        var errors = JourneyKit.LogSince(session, mark).Where(e => e.Level == LogLevel.Error).ToList();
        Assert.True(errors.Count == 1 && errors[0].Message.Contains("Login to Primary was rejected", StringComparison.Ordinal),
            "Expected one error about the rejected login, got:" + Environment.NewLine + JourneyKit.Describe(errors));
        int logins = primaryDemo.GetCommandLog().Count(l => l.StartsWith("AUTHINFO PASS", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(logins, 1, primary.Connections);

        // The user corrects the password: without a restart the next download comes from the primary again.
        primary.SetPassword("right-password");
        session.ApplySettings();
        int primaryStart = E2e.LogCount(primaryDemo);
        int backupStart = E2e.LogCount(backupDemo);
        var random = E2e.File(group, DemoAssets.RandomName);
        var second = Assert.Single(session.QueueDownload(group, [random]));
        var done = await watcher.WaitAsync(second.Id, session: session);

        Assert.True(done.Status == JobStatus.Completed, JobWatcher.Describe(done) + Environment.NewLine + E2e.LogTail(session));
        Assert.True(JourneyKit.SameBytes(E2e.JobFile(done, DemoAssets.RandomName).OutputPath!, DemoOriginals.Data(DemoAssets.RandomName)),
            "random-data.bin differs from the original.");
        var fromPrimary = E2e.BodyRequests(primaryDemo, primaryStart).ToHashSet(StringComparer.Ordinal);
        Assert.All(E2e.MessageIds(group, random), id => Assert.True(fromPrimary.Contains(id), id + " was not fetched from the primary."));
        Assert.Empty(E2e.BodyRequests(backupDemo, backupStart));
    }

    // ---- A server that keeps dropping connections ------------------------------------------------------------------

    [Fact]
    public async Task Primary_that_keeps_dropping_connections_delivers_a_byte_exact_file_without_flooding_the_log()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer(options: new DemoServerOptions { MaxConnections = 20, DropAfterBodies = 3 });
        var session = world.OpenSession(world.Paths());
        var server = E2eWorld.AddDemoServer(session, demo.Port, "Flaky primary", connections: 2);
        session.Downloads.Tuning.RetryBaseDelay = TimeSpan.FromMilliseconds(20);
        session.Downloads.Tuning.MaxRetryDelay = TimeSpan.FromMilliseconds(200);
        using var watcher = new JobWatcher(session.Downloads);
        session.Start();

        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var random = E2e.File(group, DemoAssets.RandomName);
        int mark = JourneyKit.LogMark(session);
        int bodiesBefore = E2e.BodyRequests(demo).Count;
        var job = Assert.Single(session.QueueDownload(group, [random]));
        var finished = await watcher.WaitAsync(job.Id, session: session);

        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        Assert.True(JourneyKit.SameBytes(E2e.JobFile(finished, DemoAssets.RandomName).OutputPath!, DemoOriginals.Data(DemoAssets.RandomName)),
            "random-data.bin differs from the original.");

        // Every BODY beyond one per part went to a connection that was closed without an answer.
        int drops = E2e.BodyRequests(demo).Count - bodiesBefore - random.TotalParts;
        Assert.True(drops >= 5, $"The server dropped only {drops} connections; the test needs a few.");
        var noisy = JourneyKit.LogSince(session, mark).Where(e => e.Level >= LogLevel.Warning).ToList();
        Assert.True(noisy.Count <= 3,
            $"A server that dropped the connection {drops} times while one 32-part file downloaded wrote {noisy.Count} warnings "
            + "and errors (one per drop); a large download from it floods the log:" + Environment.NewLine + JourneyKit.Describe(noisy.Take(12)));
    }

    // ---- Restart in the middle of a PAR2 repair --------------------------------------------------------------------

    [Fact]
    public async Task Restart_while_the_repair_volume_downloads_resumes_from_the_stored_queue_and_the_queue_folder_follows_the_jobs()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(demo, connections: 4);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var pack = E2e.PackPosts(group);
        var volumeIds = E2e.MessageIds(group, E2e.File(group, VolumeName)).ToHashSet(StringComparer.Ordinal);

        // From now on every answer of the server takes a second (on loopback the whole pack would otherwise arrive before
        // the test could look), so the volume the repair asks for is still on its way when the app is closed right after
        // asking for it.
        demo.Options.ResponseDelayMs = 1_000;
        var job = Assert.Single(session.QueueDownload(group, [pack[0]]));
        await TestContent.WaitUntilAsync(() => E2e.BodyRequests(demo).Any(volumeIds.Contains), "a BODY of " + VolumeName, 60_000);
        await world.CloseSessionAsync(session);
        demo.Options.ResponseDelayMs = 0;

        // On disk: queue.json (format 2) lists the job, whose file is the only one in the queue folder; the volume is no
        // longer held back and still has segments to fetch.
        var (version, order) = JourneyKit.ReadQueueIndex(paths);
        Assert.Equal(2, version);
        Assert.Equal(new[] { job.Id }, order);
        Assert.Equal(new[] { JourneyKit.JobFileName(job.Id) }, JourneyKit.JobFileNames(paths));
        var stored = Assert.Single(new QueueStore(paths).Load());
        var storedVolume = stored.Files.Single(f => f.FileName == VolumeName);
        Assert.False(storedVolume.Paused, VolumeName + " is held back again in the stored queue.");
        Assert.Contains(storedVolume.Segments, s => s.State != SegmentState.Done);
        var doneBefore = stored.Files.SelectMany(f => f.Segments).Where(s => s.State == SegmentState.Done).Select(s => s.MessageId)
            .ToHashSet(StringComparer.Ordinal);

        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);

        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(restarted));
        Assert.Contains("repaired 4 blocks", finished.Message, StringComparison.OrdinalIgnoreCase);
        var asked = E2e.BodyRequests(demo, logStart);
        Assert.True(asked.All(id => volumeIds.Contains(id) || id == DemoBinariesGroup.MissingArticleId),
            "After the restart more than the volume was fetched: " + string.Join(", ", asked.Where(id => !volumeIds.Contains(id))));
        Assert.DoesNotContain(asked, doneBefore.Contains);
        Assert.True(JourneyKit.SameBytes(E2e.JobFile(finished, DemoOriginals.ZipName).OutputPath!, DemoOriginals.Data(DemoOriginals.ZipName)),
            "The repaired zip differs from the original.");
        JourneyKit.AssertZipExtracted(finished.Folder);

        // The queue folder holds exactly the jobs of the queue; removing the job removes its file.
        Assert.True(await restarted.Downloads.SaveNowAsync(), "The queue could not be saved.");
        var live = restarted.Downloads.GetSnapshot().Select(j => JourneyKit.JobFileName(j.Id)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(live, JourneyKit.JobFileNames(paths));
        restarted.Downloads.RemoveJob(job.Id, deleteFiles: false);
        Assert.True(await restarted.Downloads.SaveNowAsync(), "The queue could not be saved.");
        Assert.Empty(JourneyKit.JobFileNames(paths));
        Assert.Empty(JourneyKit.ReadQueueIndex(paths).Order);
        Assert.True(File.Exists(E2e.JobFile(finished, DemoOriginals.ZipName).OutputPath), "Removing the job without its files deleted the zip.");
    }

    // ---- Two jobs of one set in one folder ------------------------------------------------------------------------

    [Fact]
    public async Task Zip_and_its_par2_files_imported_as_two_jobs_into_one_folder_are_repaired_without_either_job_touching_the_others_files()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo, configure: s => s.SubfolderPerJob = false);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var pack = E2e.PackPosts(group);
        string zipNzb = Path.Combine(world.Root, "Pack zip.nzb");
        string par2Nzb = Path.Combine(world.Root, "Pack par2.nzb");
        session.ExportNzb(group, [pack[0]], zipNzb);
        session.ExportNzb(group, pack.Skip(1).ToList(), par2Nzb);
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.Settings.DownloadFolder!));
        byte[] original = DemoOriginals.Data(DemoOriginals.ZipName);
        using var watcher = new JobWatcher(session.Downloads);

        var zipJob = session.ImportNzb(zipNzb);
        var par2Job = session.ImportNzb(par2Nzb, paused: true);
        Assert.Equal(folder, Path.TrimEndingDirectorySeparator(Path.GetFullPath(zipJob.Folder)));
        Assert.Equal(folder, Path.TrimEndingDirectorySeparator(Path.GetFullPath(par2Job.Folder)));

        // The zip job alone: one article is missing and it has no PAR2 files, so its zip stays damaged.
        var zipDone = await watcher.WaitAsync(zipJob.Id, session: session);
        string zipPath = E2e.JobFile(zipDone, DemoOriginals.ZipName).OutputPath!;
        Assert.True(File.Exists(zipPath), JobWatcher.Describe(zipDone));
        byte[] zipJobBytes = File.ReadAllBytes(zipPath);
        Assert.False(zipJobBytes.AsSpan().SequenceEqual(original), "The zip job had nothing to repair with, yet its zip is intact.");

        // The PAR2 job repairs the set in the shared folder.
        session.Downloads.ResumeJob(par2Job.Id);
        var par2Done = await watcher.WaitAsync(par2Job.Id, session: session);
        string listing = JourneyKit.Listing(folder);
        Assert.True(par2Done.Status == JobStatus.Completed, JobWatcher.Describe(par2Done) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.Contains("repaired 4 blocks", par2Done.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(JourneyKit.SameBytes(zipPath, zipJobBytes), $"The PAR2 job replaced or deleted the zip job's {zipPath}. Folder: {listing}");
        var intact = Directory.GetFiles(folder).Where(p => JourneyKit.SameBytes(p, original)).ToList();
        Assert.True(intact.Count == 1, $"Expected one intact copy of the zip, found {intact.Count}. Folder: {listing}");
        JourneyKit.AssertZipExtracted(folder);

        // Removing a job with its files takes only that job's files.
        var par2Outputs = par2Done.Files.Where(f => f.OutputPath is not null).Select(f => f.OutputPath!).ToList();
        Assert.NotEmpty(par2Outputs);
        session.Downloads.RemoveJob(par2Job.Id, deleteFiles: true);
        await TestContent.WaitUntilAsync(() => par2Outputs.All(p => !File.Exists(p)), "the PAR2 job's files to be deleted", 30_000);
        Assert.True(JourneyKit.SameBytes(zipPath, zipJobBytes), "Removing the PAR2 job with its files deleted the zip job's file.");
        Assert.True(JourneyKit.SameBytes(intact[0], original), "Removing the PAR2 job with its files deleted the intact zip.");
        session.Downloads.RemoveJob(zipJob.Id, deleteFiles: true);
        await TestContent.WaitUntilAsync(() => !File.Exists(zipPath), "the zip job's file to be deleted", 30_000);
    }

    // ---- An obfuscated zip that PAR2 renames, retried and removed ---------------------------------------------------

    [Fact]
    public async Task Obfuscated_zip_short_of_blocks_is_retried_then_renamed_and_repaired_and_removing_the_job_keeps_exactly_its_files()
    {
        var (content, zipIds) = ObfuscatedPack(DateTime.UtcNow);
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (int part in new[] { 3, 5, 7 }) options.MissingMessageIds.Add(zipIds[part - 1]);
        await using var demo = JourneyKit.StartServer([content], options);
        await using var world = new E2eWorld(); // disposed first: its sessions close while the server still runs
        var (session, group) = await OpenObfuscatedAsync(world, demo);
        using var watcher = new JobWatcher(session.Downloads);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(6, posts.Length);
        var job = Assert.Single(session.QueueDownload(group, posts, jobName: "Obfuscated Pack"));

        // Three zip articles are missing: twelve lost blocks against eight recovery blocks, nothing to repair with.
        var first = await watcher.WaitAsync(job.Id, session: session);
        Assert.True(first.Status != JobStatus.Completed, JobWatcher.Describe(first));
        string folder = first.Folder;

        // Two of them come back and the user retries: the zip is completed from the server, repaired with a volume and
        // gets the name PAR2 knows.
        E2e.SetArticleMissing(demo, zipIds[2], missing: false);
        E2e.SetArticleMissing(demo, zipIds[6], missing: false);
        session.Downloads.RetryJob(job.Id);
        var retried = await watcher.WaitAsync(job.Id, occurrence: 2, session: session);
        string listing = JourneyKit.Listing(folder);
        Assert.True(retried.Status == JobStatus.Completed, JobWatcher.Describe(retried) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.Contains("repaired 4 blocks", retried.Message, StringComparison.OrdinalIgnoreCase);
        string zipPath = Path.Combine(folder, DemoOriginals.ZipName);
        Assert.True(JourneyKit.SameBytes(zipPath, DemoOriginals.Data(DemoOriginals.ZipName)), "The renamed zip is not the original. Folder: " + listing);
        var zipFile = retried.Files.Single(f => !DownloadFile.IsPar2VolumeName(f.FileName) && !f.FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
        Assert.True(string.Equals(zipPath, zipFile.OutputPath, StringComparison.OrdinalIgnoreCase),
            $"The queue lost track of the renamed zip: its output is {zipFile.OutputPath}.");
        JourneyKit.AssertZipExtracted(folder);
        var expected = ExpectedFolder(retried);
        Assert.Equal(expected, JourneyKit.Entries(folder));

        // Removing the job but keeping the files leaves the folder exactly as it is.
        session.Downloads.RemoveJob(job.Id, deleteFiles: false);
        await world.CloseSessionAsync(session); // waits for the removal's clean-up
        Assert.Equal(expected, JourneyKit.Entries(folder));
        Assert.True(JourneyKit.SameBytes(zipPath, DemoOriginals.Data(DemoOriginals.ZipName)), "The zip changed when the job was removed.");
    }

    [Fact]
    public async Task Obfuscated_zip_renamed_and_repaired_by_par2_survives_a_retry_and_removing_the_job_with_its_files_deletes_the_renamed_download()
    {
        var (content, zipIds) = ObfuscatedPack(DateTime.UtcNow);
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(zipIds[DemoBinariesGroup.MissingZipPart - 1]);
        await using var demo = JourneyKit.StartServer([content], options);
        await using var world = new E2eWorld();
        var (session, group) = await OpenObfuscatedAsync(world, demo);
        using var watcher = new JobWatcher(session.Downloads);
        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot(), jobName: "Obfuscated Pack"));

        var finished = await watcher.WaitAsync(job.Id, session: session);
        string folder = finished.Folder;
        string listing = JourneyKit.Listing(folder);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        string zipPath = Path.Combine(folder, DemoOriginals.ZipName);
        Assert.True(JourneyKit.SameBytes(zipPath, DemoOriginals.Data(DemoOriginals.ZipName)), "The renamed zip is not the original. Folder: " + listing);
        var expected = ExpectedFolder(finished);
        Assert.Equal(expected, JourneyKit.Entries(folder));

        // A retry finds nothing to fetch again: the job and its files stay as they are.
        int logStart = E2e.LogCount(demo);
        session.Downloads.RetryJob(job.Id);
        Assert.True(await session.Downloads.SaveNowAsync());
        var after = session.Downloads.GetSnapshot().Single(j => j.Id == job.Id);
        Assert.True(after.Status == JobStatus.Completed, JobWatcher.Describe(after));
        Assert.Empty(E2e.BodyRequests(demo, logStart));
        Assert.Equal(expected, JourneyKit.Entries(folder));

        // Removing it with its files deletes what it downloaded, under the names the files have now.
        var outputs = after.Files.Where(f => f.OutputPath is not null).Select(f => f.OutputPath!).ToList();
        Assert.Contains(outputs, p => string.Equals(p, zipPath, StringComparison.OrdinalIgnoreCase));
        session.Downloads.RemoveJob(job.Id, deleteFiles: true);
        await world.CloseSessionAsync(session); // waits for the removal's clean-up
        listing = JourneyKit.Listing(folder);
        Assert.All(outputs, p => Assert.False(File.Exists(p), Path.GetFileName(p) + " was not deleted. Folder: " + listing));
        Assert.False(File.Exists(Path.Combine(folder, ObfuscatedName)), "The obfuscated name came back. Folder: " + listing);
        Assert.False(Directory.Exists(Path.Combine(folder, "_incomplete")), "Partial data was left behind. Folder: " + listing);
    }

    /// <summary>The demo pack with the zip posted under an obfuscated name (subject and yEnc name); the PAR2 files as posted.</summary>
    private static (DemoGroup Group, List<string> ZipIds) ObfuscatedPack(DateTime now)
    {
        var assets = DemoAssets.Shared;
        DateTime posted = now.AddHours(-5);
        var zip = JourneyKit.FileArticles(ObfuscatedName, DemoOriginals.Data(DemoOriginals.ZipName), DemoAssets.ArticleSize,
            DemoBinariesGroup.DemoPoster, "obf.zip", "Gleaner Demo Pack [1/6] - ", posted);
        var articles = new List<DemoArticle>(zip);
        for (int i = 0; i < assets.Par2Files.Count; i++)
        {
            posted = posted.AddMinutes(1);
            articles.AddRange(JourneyKit.FileArticles(assets.Par2Files[i], DemoBinariesGroup.DemoPoster, "obf.par2-" + i,
                $"Gleaner Demo Pack [{i + 2}/6] - ", posted));
        }
        return (JourneyKit.Group(ObfuscatedGroup, articles), zip.Select(a => a.MessageId).ToList());
    }

    private static async Task<(AppSession Session, GroupData Group)> OpenObfuscatedAsync(E2eWorld world, DemoNntpServer demo)
    {
        var session = world.OpenSession(world.Paths());
        var server = E2eWorld.AddDemoServer(session, demo.Port, "Demo server", subscribe: false);
        session.Subscribe(server, ObfuscatedGroup);
        session.ApplySettings();
        session.Start();
        var group = await E2eWorld.OpenAndFetchAsync(session, server, ObfuscatedGroup);
        return (session, group);
    }

    /// <summary>What the folder of a finished obfuscated-pack job holds: the zip under its PAR2 name, the PAR2 files it
    /// downloaded and the extracted entries.</summary>
    private static List<string> ExpectedFolder(DownloadJobSnapshot job)
    {
        var names = new List<string> { DemoOriginals.ZipName };
        names.AddRange(job.Files.Where(f => f.OutputPath is not null && f.FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetFileName(f.OutputPath)!));
        names.AddRange(JourneyKit.ZipEntries().Select(e => e.Name));
        return names.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
