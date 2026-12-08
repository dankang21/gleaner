using System.IO.Compression;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// End-to-end downloads: AppSession.QueueDownload / ImportNzb through the real DownloadManager and PostProcessor against
/// demo NNTP servers serving the real demo content (PAR2 repair through held-back volumes, zip extraction, resume after a
/// restart, fill servers, damaged files).
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class DownloadIntegrationTests
{
    private const string VideoName = "broken-video.mkv";

    [Fact]
    public async Task Demo_pack_is_repaired_with_only_the_needed_volume_extracted_and_marked_downloaded()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(demo);
        Assert.True(session.Settings.AutoExtract && session.Settings.AutoAddPar2ForSets && session.Settings.DownloadPar2VolumesOnDemand);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var pack = E2e.PackPosts(group);
        Assert.Equal(6, pack.Count);
        using var watcher = new JobWatcher(session.Downloads);
        int logStart = E2e.LogCount(demo);

        // Picking the zip queues the whole set's PAR2 files with it; the volumes are held back.
        var job = Assert.Single(session.QueueDownload(group, [pack[0]]));
        Assert.Equal(pack.Select(p => p.FileName), job.Files.Select(f => f.FileName));
        var queued = session.Downloads.GetSnapshot().Single(j => j.Id == job.Id);
        foreach (string volume in DemoOriginals.Par2Names.Skip(1)) Assert.True(E2e.JobFile(queued, volume).Paused, volume + " is not held back.");
        Assert.All(pack, p => Assert.True(p.HasFlag(PostFlags.Queued), p.FileName));

        var finished = await watcher.WaitAsync(job.Id, session: session);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        Assert.Contains("repaired 4 blocks", finished.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("extracted 1 archive", finished.Message, StringComparison.OrdinalIgnoreCase);

        // Only the volume with the four recovery blocks was fetched (the cheapest that covers the four lost slices).
        var requested = E2e.BodyRequests(demo, logStart);
        var neededVolume = E2e.File(group, "gleaner-demo.vol03+04.par2");
        foreach (var post in new[] { pack[0], E2e.File(group, DemoOriginals.Par2IndexName), neededVolume })
        {
            foreach (string id in E2e.MessageIds(group, post)) Assert.Contains(id, requested);
        }
        foreach (var post in pack.Where(p => p != neededVolume && DownloadFileIsVolume(p)))
        {
            Assert.DoesNotContain(E2e.MessageIds(group, post), requested.Contains);
        }
        Assert.Equal(requested.Count, requested.Distinct().Count());

        // The repaired zip is the original, and its entries were extracted next to it.
        string folder = finished.Folder;
        var zipFile = E2e.JobFile(finished, DemoOriginals.ZipName);
        Assert.Equal(Path.Combine(folder, DemoOriginals.ZipName), zipFile.OutputPath);
        byte[] repaired = File.ReadAllBytes(zipFile.OutputPath!);
        Assert.Equal(DemoOriginals.Crc(DemoOriginals.ZipName), Crc32.Compute(repaired));
        Assert.True(repaired.AsSpan().SequenceEqual(DemoOriginals.Data(DemoOriginals.ZipName)));
        AssertExtracted(folder);
        Assert.False(Directory.Exists(Path.Combine(folder, "_incomplete")), "The _incomplete folder was left behind.");
        Assert.Empty(Directory.GetDirectories(folder, "_gleaner-unpack-*"));

        // The posts become Downloaded; the volumes that were not needed lose the Queued mark.
        var index = E2e.File(group, DemoOriginals.Par2IndexName);
        await E2e.WaitForGroupAsync(group,
            () => pack.All(p => !p.HasFlag(PostFlags.Queued)) && pack[0].HasFlag(PostFlags.Downloaded) && index.HasFlag(PostFlags.Downloaded)
                  && neededVolume.HasFlag(PostFlags.Downloaded),
            "the Downloaded marks");
        foreach (var post in pack.Where(p => p != neededVolume && DownloadFileIsVolume(p)))
        {
            Assert.False(post.HasFlag(PostFlags.Downloaded), post.FileName + " was never downloaded.");
        }

        // A new session takes the marks from the download history.
        await world.CloseSessionAsync(session);
        var next = world.OpenSession(paths);
        next.Start();
        var nextServer = Assert.Single(next.Settings.Servers);
        var reopened = await next.OpenGroupAsync(nextServer, DemoContent.BinariesGroup);
        foreach (string name in new[] { DemoOriginals.ZipName, DemoOriginals.Par2IndexName, "gleaner-demo.vol03+04.par2" })
        {
            var post = E2e.File(reopened, name);
            Assert.True(post.HasFlag(PostFlags.Downloaded), name + " is not marked downloaded after a restart.");
            Assert.False(post.HasFlag(PostFlags.Queued), name);
            Assert.Contains("downloaded", next.GetPostDetails(reopened, post));
        }
        Assert.False(E2e.File(reopened, "gleaner-demo.vol00+01.par2").HasFlag(PostFlags.Downloaded));
    }

    [Fact]
    public async Task Exported_nzb_of_the_pack_imports_into_a_fresh_data_folder_and_repairs_to_the_same_bytes()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (exporter, server) = world.StartDemoSession(demo, "exporter");
        var group = await E2eWorld.OpenAndFetchAsync(exporter, server, DemoContent.BinariesGroup);
        var pack = E2e.PackPosts(group);
        string nzbPath = Path.Combine(world.Root, "Gleaner Demo Pack.nzb");
        exporter.ExportNzb(group, pack, nzbPath);

        var document = NzbSerializer.Load(nzbPath);
        Assert.Equal(6, document.Files.Count);
        for (int i = 0; i < pack.Count; i++)
        {
            Assert.Equal(pack[i].Subject, document.Files[i].Subject);
            Assert.Equal(E2e.MessageIds(group, pack[i]), document.Files[i].Segments.Select(s => s.MessageId));
            Assert.Equal(DemoContent.BinariesGroup, Assert.Single(document.Files[i].Groups));
        }
        await world.CloseSessionAsync(exporter);

        // A different data folder that knows the server but has never seen the group.
        var importer = world.OpenSession(world.Paths("importer"));
        E2eWorld.AddDemoServer(importer, demo.Port, "Demo server", subscribe: false);
        using var watcher = new JobWatcher(importer.Downloads);
        importer.Start();
        int logStart = E2e.LogCount(demo);
        var job = importer.ImportNzb(nzbPath);
        Assert.Equal("Gleaner Demo Pack", job.Name);
        Assert.Equal(new[] { DemoOriginals.ZipName }.Concat(DemoOriginals.Par2Names), job.Files.Select(f => f.FileName));

        var finished = await watcher.WaitAsync(job.Id, session: importer);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(importer));
        Assert.Contains("repaired 4 blocks", finished.Message, StringComparison.OrdinalIgnoreCase);
        byte[] zip = File.ReadAllBytes(E2e.JobFile(finished, DemoOriginals.ZipName).OutputPath!);
        Assert.True(zip.AsSpan().SequenceEqual(DemoOriginals.Data(DemoOriginals.ZipName)));
        AssertExtracted(finished.Folder);
        Assert.StartsWith(Path.Combine(importer.Paths.DataDir, "Downloads"), finished.Folder, StringComparison.OrdinalIgnoreCase);

        // Of the volumes only vol03+04 was fetched.
        var requested = E2e.BodyRequests(demo, logStart).ToHashSet(StringComparer.Ordinal);
        for (int i = 2; i < pack.Count; i++)
        {
            bool needed = pack[i].FileName == "gleaner-demo.vol03+04.par2";
            Assert.Equal(needed, E2e.MessageIds(group, pack[i]).Any(requested.Contains));
        }
    }

    [Fact]
    public async Task Download_interrupted_by_closing_the_session_resumes_after_a_restart_without_refetching_finished_segments()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(demo, connections: 2);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var zipPost = E2e.File(group, DemoOriginals.ZipName);
        int zipParts = zipPost.TotalParts;

        // Slow the server down so the download is still running when the session closes.
        demo.Options.ResponseDelayMs = 200;
        var job = Assert.Single(session.QueueDownload(group, [zipPost]));
        await E2e.WaitForQueueAsync(session.Downloads,
            q => q.Single(j => j.Id == job.Id).Files.Single(f => f.FileName == DemoOriginals.ZipName).SegmentsDone >= 2,
            "two finished segments of the zip");
        await world.CloseSessionAsync(session);

        // The stored queue: the job is unfinished, some zip segments are done and their data is in the partial file.
        var stored = Assert.Single(new QueueStore(paths).Load());
        Assert.Equal(job.Id, stored.Id);
        Assert.False(stored.Status is JobStatus.Completed or JobStatus.CompletedWithWarnings or JobStatus.Failed, stored.Status.ToString());
        var storedZip = stored.Files.Single(f => f.FileName == DemoOriginals.ZipName);
        int zipDone = storedZip.Segments.Count(s => s.State == SegmentState.Done);
        Assert.InRange(zipDone, 2, zipParts - 1);
        Assert.True(File.Exists(Path.Combine(stored.Folder, "_incomplete", storedZip.Id.ToString("D") + ".part")), "No partial file was kept.");
        var finishedIds = stored.Files.SelectMany(f => f.Segments).Where(s => s.State == SegmentState.Done).Select(s => s.MessageId)
            .ToHashSet(StringComparer.Ordinal);

        demo.Options.ResponseDelayMs = 0;
        int logStart = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);

        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(restarted));
        var refetched = E2e.BodyRequests(demo, logStart).Where(finishedIds.Contains).ToList();
        Assert.True(refetched.Count == 0, $"Segments finished before the restart were fetched again: {string.Join(", ", refetched)}");
        Assert.Contains(E2e.BodyRequests(demo, logStart), id => !finishedIds.Contains(id));
        byte[] zip = File.ReadAllBytes(E2e.JobFile(finished, DemoOriginals.ZipName).OutputPath!);
        Assert.True(zip.AsSpan().SequenceEqual(DemoOriginals.Data(DemoOriginals.ZipName)), "The resumed zip differs from the original.");
        AssertExtracted(finished.Folder);

        // The held-back volumes stayed held back across the restart: only vol03+04 was fetched for the repair.
        var requested = E2e.BodyRequests(demo, 0).ToHashSet(StringComparer.Ordinal);
        foreach (var volume in E2e.PackPosts(group).Where(DownloadFileIsVolume))
        {
            bool needed = volume.FileName == "gleaner-demo.vol03+04.par2";
            Assert.True(needed == E2e.MessageIds(group, volume).Any(requested.Contains), volume.FileName + (needed ? " was not fetched." : " was fetched."));
        }
    }

    [Fact]
    public async Task Broken_video_with_parts_that_were_never_posted_finishes_with_a_warning()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var video = E2e.File(group, VideoName);
        Assert.Equal((15, 20), (video.PresentParts, video.TotalParts));
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, [video]));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        var file = E2e.JobFile(finished, VideoName);
        AssertPostedVideoPartsIntact(file.OutputPath);

        // Five of the twenty parts never reached the server: the result must not pass for a complete file.
        Assert.True(file.Status == FileStatus.Damaged && finished.Status == JobStatus.CompletedWithWarnings,
            $"A video with 5 of 20 parts missing (zero-filled) ended as: {JobWatcher.Describe(finished)}");
        Assert.Contains("missing", file.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("damaged", finished.Message ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Retrying_the_broken_video_ends_without_looping_and_keeps_the_downloaded_data()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var video = E2e.File(group, VideoName);
        var postedIds = E2e.MessageIds(group, video).ToHashSet(StringComparer.Ordinal);
        using var watcher = new JobWatcher(session.Downloads);
        var job = Assert.Single(session.QueueDownload(group, [video]));
        var first = await watcher.WaitAsync(job.Id, session: session);
        Assert.True(first.IsFinished);

        for (int retry = 1; retry <= 2; retry++)
        {
            int logStart = E2e.LogCount(demo);
            int finishes = watcher.CountFor(job.Id);
            session.Downloads.RetryJob(job.Id);
            var now = session.Downloads.GetSnapshot().Single(j => j.Id == job.Id);
            var after = now.IsFinished ? now : await watcher.WaitAsync(job.Id, finishes + 1, session: session);
            Assert.True(after.IsFinished, JobWatcher.Describe(after));

            // Nothing that was downloaded is fetched again, nothing keeps running, and the data stays.
            var refetched = E2e.BodyRequests(demo, logStart).Where(postedIds.Contains).ToList();
            Assert.True(refetched.Count == 0, $"Retry {retry} fetched downloaded parts again: {string.Join(", ", refetched)}");
            var stats = session.Downloads.GetStats();
            Assert.Equal(0, stats.RemainingBytes);
            Assert.True(session.Downloads.GetSnapshot().Single(j => j.Id == job.Id).IsFinished, "The retried job did not stay finished.");
            AssertPostedVideoPartsIntact(E2e.JobFile(after, VideoName).OutputPath);
        }
    }

    [Fact]
    public async Task Uu_single_part_text_and_32_part_random_data_download_byte_exact()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var oldSchool = E2e.File(group, "old-school.txt");
        var random = E2e.File(group, "random-data.bin");
        Assert.Equal((32, 32), (random.PresentParts, random.TotalParts));
        using var watcher = new JobWatcher(session.Downloads);

        // Two single files: one job saved flat in the download folder.
        var job = Assert.Single(session.QueueDownload(group, [oldSchool, random]));
        Assert.Equal(Path.GetFullPath(session.Settings.DownloadFolder), job.Folder);
        var finished = await watcher.WaitAsync(job.Id, session: session);

        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        foreach (string name in new[] { "old-school.txt", "random-data.bin" })
        {
            var file = E2e.JobFile(finished, name);
            Assert.Equal(FileStatus.Completed, file.Status);
            Assert.Equal(Path.Combine(job.Folder, name), file.OutputPath);
            Assert.True(File.ReadAllBytes(file.OutputPath!).AsSpan().SequenceEqual(DemoOriginals.Data(name)), name + " differs from the original.");
        }
        await E2e.WaitForGroupAsync(group, () => oldSchool.HasFlag(PostFlags.Downloaded) && random.HasFlag(PostFlags.Downloaded), "the Downloaded marks");
    }

    [Fact]
    public async Task Fill_server_supplies_the_zip_part_the_primary_lacks_so_no_repair_is_needed()
    {
        await using var world = new E2eWorld();
        var primary = world.StartDemoServer(); // answers 430 for zip part 5
        var fill = world.StartDemoServer(options: new DemoServerOptions { MaxConnections = 20 }); // has every article
        var session = world.OpenSession(world.Paths());
        var primaryServer = E2eWorld.AddDemoServer(session, primary.Port, "Demo server");
        E2eWorld.AddDemoServer(session, fill.Port, "Fill server", priority: 1, subscribe: false);
        session.Start();
        var group = await E2eWorld.OpenAndFetchAsync(session, primaryServer, DemoContent.BinariesGroup);
        var pack = E2e.PackPosts(group);
        using var watcher = new JobWatcher(session.Downloads);
        int primaryStart = E2e.LogCount(primary);
        int fillStart = E2e.LogCount(fill);

        var job = Assert.Single(session.QueueDownload(group, [pack[0]]));
        var finished = await watcher.WaitAsync(job.Id, session: session);

        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        Assert.Contains("PAR2 OK", finished.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("repair", finished.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(FileStatus.Completed, E2e.JobFile(finished, DemoOriginals.ZipName).Status);

        // The fill server was asked for exactly the article the primary lacks; no recovery volume was fetched anywhere.
        string missing = Assert.Single(DemoContent.MissingMessageIds);
        Assert.Equal(new[] { missing }, E2e.BodyRequests(fill, fillStart));
        var fromPrimary = E2e.BodyRequests(primary, primaryStart);
        foreach (var volume in pack.Skip(2))
        {
            Assert.DoesNotContain(E2e.MessageIds(group, volume), id => fromPrimary.Contains(id));
        }
        byte[] zip = File.ReadAllBytes(E2e.JobFile(finished, DemoOriginals.ZipName).OutputPath!);
        Assert.True(zip.AsSpan().SequenceEqual(DemoOriginals.Data(DemoOriginals.ZipName)));
        AssertExtracted(finished.Folder);
    }

    [Fact]
    public async Task Zip_repaired_by_par2_is_no_longer_reported_as_damaged()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var zipPost = E2e.File(group, DemoOriginals.ZipName);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, [zipPost]));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        Assert.Contains("repaired 4 blocks", finished.Message, StringComparison.OrdinalIgnoreCase);
        var zipFile = E2e.JobFile(finished, DemoOriginals.ZipName);
        Assert.True(File.ReadAllBytes(zipFile.OutputPath!).AsSpan().SequenceEqual(DemoOriginals.Data(DemoOriginals.ZipName)));

        // The zip on disk is the original now: the queue row and the article details must not call it damaged any more.
        string status = session.GetPostDetails(group, zipPost).Split(Environment.NewLine)
            .Single(l => l.StartsWith("Status: ", StringComparison.Ordinal));
        Assert.True(zipFile.Status == FileStatus.Completed && !status.Contains("damaged", StringComparison.OrdinalIgnoreCase),
            $"After a successful PAR2 repair the zip is {zipFile.Status} (\"{zipFile.Error}\") in the queue and \"{status}\" in the post details.");
    }

    [Fact]
    public async Task Damaged_file_outside_the_par2_set_of_an_imported_nzb_keeps_the_job_from_completing_cleanly()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var pack = E2e.PackPosts(group);
        var random = E2e.File(group, DemoAssets.RandomName);
        // Besides zip part 5 (which PAR2 repairs) the server lost part 7 of random-data.bin, which no PAR2 file covers.
        E2e.SetArticleMissing(demo, E2e.PartId(group, random, 7), missing: true);

        // One NZB with the pack and the unrelated file becomes one job.
        string nzbPath = Path.Combine(world.Root, "Mixed.nzb");
        session.ExportNzb(group, [.. pack, random], nzbPath);
        using var watcher = new JobWatcher(session.Downloads);
        var job = session.ImportNzb(nzbPath);
        Assert.Equal(7, job.Files.Count);
        var finished = await watcher.WaitAsync(job.Id, session: session);

        var zip = E2e.JobFile(finished, DemoOriginals.ZipName);
        Assert.True(File.ReadAllBytes(zip.OutputPath!).AsSpan().SequenceEqual(DemoOriginals.Data(DemoOriginals.ZipName)), "The zip was not repaired.");
        var damaged = E2e.JobFile(finished, DemoAssets.RandomName);
        Assert.Equal(FileStatus.Damaged, damaged.Status);
        E2e.AssertPartsIntact(damaged.OutputPath, DemoAssets.RandomName, DemoAssets.ArticleSize, [7]);
        Assert.False(File.ReadAllBytes(damaged.OutputPath!).AsSpan().SequenceEqual(DemoOriginals.Data(DemoAssets.RandomName)));

        // The PAR2 repair of the zip says nothing about random-data.bin: the job must still warn about it.
        Assert.True(finished.Status == JobStatus.CompletedWithWarnings && (finished.Message ?? "").Contains("damaged", StringComparison.OrdinalIgnoreCase),
            $"A job with a damaged file that no PAR2 file covers ended as: {JobWatcher.Describe(finished)}");
    }

    [Fact]
    public async Task Retrying_a_file_with_a_lost_part_fetches_only_that_part_and_completes_once_the_server_has_it()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var random = E2e.File(group, DemoAssets.RandomName);
        string lostId = E2e.PartId(group, random, 7);
        E2e.SetArticleMissing(demo, lostId, missing: true);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, [random]));
        var first = await watcher.WaitAsync(job.Id, session: session);
        var file = E2e.JobFile(first, DemoAssets.RandomName);
        Assert.True(first.Status == JobStatus.CompletedWithWarnings && file.Status == FileStatus.Damaged, JobWatcher.Describe(first));
        Assert.Contains("missing", file.Error ?? "", StringComparison.OrdinalIgnoreCase);
        E2e.AssertPartsIntact(file.OutputPath, DemoAssets.RandomName, DemoAssets.ArticleSize, [7]);

        // Still lost: a retry asks for that part only, ends again (no loop) and keeps the other 31 parts.
        int logStart = E2e.LogCount(demo);
        session.Downloads.RetryJob(job.Id);
        var second = await watcher.WaitAsync(job.Id, 2, session: session);
        Assert.True(second.Status == JobStatus.CompletedWithWarnings, JobWatcher.Describe(second));
        var asked = E2e.BodyRequests(demo, logStart);
        Assert.True(asked.Count > 0 && asked.All(id => id == lostId), "The retry fetched: " + string.Join(", ", asked));
        file = E2e.JobFile(second, DemoAssets.RandomName);
        Assert.Equal(FileStatus.Damaged, file.Status);
        E2e.AssertPartsIntact(file.OutputPath, DemoAssets.RandomName, DemoAssets.ArticleSize, [7]);
        Assert.Equal(0, session.Downloads.GetStats().RemainingBytes);

        // Back on the server: the next retry completes the file byte-exact, again fetching only that part.
        E2e.SetArticleMissing(demo, lostId, missing: false);
        logStart = E2e.LogCount(demo);
        session.Downloads.RetryJob(job.Id);
        var third = await watcher.WaitAsync(job.Id, 3, session: session);
        Assert.True(third.Status == JobStatus.Completed, JobWatcher.Describe(third) + Environment.NewLine + E2e.LogTail(session));
        Assert.Equal(new[] { lostId }, E2e.BodyRequests(demo, logStart));
        file = E2e.JobFile(third, DemoAssets.RandomName);
        Assert.Equal(FileStatus.Completed, file.Status);
        Assert.True(File.ReadAllBytes(file.OutputPath!).AsSpan().SequenceEqual(DemoOriginals.Data(DemoAssets.RandomName)), "The retried file differs.");
    }

    [Fact]
    public async Task Yenc_file_with_a_hangul_name_downloads_under_its_decoded_name()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var korean = E2e.File(group, DemoAssets.KoreanName);
        using var watcher = new JobWatcher(session.Downloads);

        var job = Assert.Single(session.QueueDownload(group, [korean]));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + E2e.LogTail(session));
        var file = E2e.JobFile(finished, DemoAssets.KoreanName);
        Assert.Equal(Path.Combine(finished.Folder, DemoAssets.KoreanName), file.OutputPath);
        Assert.True(File.ReadAllBytes(file.OutputPath!).AsSpan().SequenceEqual(DemoOriginals.Data(DemoAssets.KoreanName)));
        await E2e.WaitForGroupAsync(group, () => korean.HasFlag(PostFlags.Downloaded), "the Downloaded mark");
    }

    private static bool DownloadFileIsVolume(PostItem post) => DownloadFile.IsPar2VolumeName(post.FileName);

    /// <summary>readme.txt and the four bitmaps of the zip lie in <paramref name="folder"/>, equal to the archive's entries.</summary>
    private static void AssertExtracted(string folder)
    {
        using var archive = new ZipArchive(new MemoryStream(DemoOriginals.Data(DemoOriginals.ZipName)), ZipArchiveMode.Read);
        Assert.Equal(5, archive.Entries.Count);
        foreach (var entry in archive.Entries)
        {
            string path = Path.Combine(folder, entry.FullName);
            Assert.True(File.Exists(path), $"{entry.FullName} was not extracted to {folder}.");
            using var stream = entry.Open();
            using var expected = new MemoryStream();
            stream.CopyTo(expected);
            Assert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected.ToArray()), entry.FullName + " differs from the archive.");
        }
    }

    /// <summary>Every part that was posted is in the output at its yEnc offset.</summary>
    private static void AssertPostedVideoPartsIntact(string? outputPath) =>
        E2e.AssertPartsIntact(outputPath, VideoName, DemoAssets.VideoPartSize, DemoBinariesGroup.MissingVideoParts.ToList());
}
