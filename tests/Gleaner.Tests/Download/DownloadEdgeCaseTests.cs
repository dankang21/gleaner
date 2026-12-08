using System.Collections;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

/// <summary>
/// Edge cases of the download manager: a job removed while its retry is pending, servers that reject the login, damaged
/// files and PAR2, archives and recovery volumes, a crash right after a file was finished, overlong parts, the stored
/// queue at start and during progress, Enqueue while the manager is disposed, and parts that were never posted.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadEdgeCaseTests
{
    // ---- a job removed while its retry is pending -----------------------------------------------------------

    [Fact]
    public async Task RemovingAJobWhoseRetryIsPendingKeepsTheDownloadedFileWhenFilesAreKept()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("ec-keep", "ec-keep.bin", "ec-keep.bin", Posts.RandomData(4101, 40_000), 4);
        server.Add(post, p => p != post.Parts[2]);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();

        var job = h.Enqueue("ec-keep", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        byte[] downloaded = File.ReadAllBytes(damaged.Files[0].OutputPath!);

        // The queue is paused, the user retries the damaged job, then removes it and keeps its files.
        h.Manager.PauseJob(job.Id);
        h.Manager.RetryJob(job.Id);
        await h.WaitJobAsync(job.Id, j => j.Files[0].OutputPath is null, what: "the retry to take the data back");
        h.Manager.RemoveJob(job.Id, deleteFiles: false);

        string folder = h.JobFolder("ec-keep");
        await PollAsync(() => !Directory.Exists(Path.Combine(folder, "_incomplete")), 5_000);
        string[] left = Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : Array.Empty<string>();
        bool kept = left.Any(f => File.ReadAllBytes(f).AsSpan().SequenceEqual(downloaded));
        Assert.True(kept,
            "Remove without \"Also delete the downloaded files\" deleted the downloaded file of a job whose retry was pending; "
            + $"left in the job folder: [{string.Join(", ", left.Select(f => Path.GetFileName(f)))}]");
    }

    // ---- servers that reject the login ----------------------------------------------------------------------

    [Fact]
    public async Task BackupServerDownloadsWhenThePrimaryRejectsTheLogin()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer(new DemoServerOptions { Username = "reader", Password = "secret" });
        await using var backup = new TestServer();
        var post = Posts.YEncFile("ec-failover", "ec-failover.bin", "ec-failover.bin", Posts.RandomData(4201, 40_000), 4);
        primary.Add(post);
        backup.Add(post);
        var expired = primary.Config("expired primary", 2, priority: 0);
        expired.Username = "reader";
        expired.SetPassword("expired");
        await using var h = new Harness(temp, new[] { expired, backup.Config("backup", 2, priority: 1) });
        h.Manager.Start();

        var job = h.Enqueue("ec-failover", post);
        var finished = await WaitFinishedOrNullAsync(h, job.Id, 6_000);

        Assert.True(finished is { Status: JobStatus.Completed },
            $"The primary rejects the login and the backup has every article, yet after 6 s the backup was asked for "
            + $"{backup.BodyRequests().Count} article(s): {Harness.Describe(h.Job(job.Id))}");
    }

    [Fact]
    public async Task JobFinishesWhenTheOnlyServerWithAMissingArticleRejectsTheLogin()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var block = new TestServer(new DemoServerOptions { Username = "reader", Password = "secret" });
        var post = Posts.YEncFile("ec-block", "ec-block.bin", "ec-block.bin", Posts.RandomData(4202, 40_000), 4);
        primary.Add(post, p => p != post.Parts[2]);
        block.Add(post);
        var blockConfig = block.Config("expired block account", 2, priority: 1);
        blockConfig.Username = "reader";
        blockConfig.SetPassword("expired");
        await using var h = new Harness(temp, new[] { primary.Config("primary", 2, priority: 0), blockConfig });
        h.Manager.Start();

        var job = h.Enqueue("ec-block", post);
        var finished = await WaitFinishedOrNullAsync(h, job.Id, 6_000);

        Assert.True(finished is not null,
            "The block account rejects the login, so the article the primary lacks can never be fetched, yet after 6 s the job "
            + $"still waits for it (no finalize, no PAR2): {Harness.Describe(h.Job(job.Id))}");
    }

    // ---- a damaged file that no PAR2 set covers -------------------------------------------------------------

    [Fact]
    public async Task DamagedFileThatNoPar2SetCoversKeepsTheJobFromCompletingCleanly()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var covered = PostWithPar2(temp, "ec-cov", "covered.bin", Posts.RandomData(4301, 40_000), parts: 4, slice: 4096, recovery: 4, volumes: 1);
        var loose = Posts.YEncFile("ec-loose", "sample.bin", "sample.bin", Posts.RandomData(4302, 40_000), 4);
        foreach (var file in covered) server.Add(file);
        server.Add(loose, p => p != loose.Parts[1]);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Manager.Enqueue("ec-cov", covered.Append(loose).Select(f => f.ToDownloadFile()).ToList(), h.JobFolder("ec-cov"));
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(FileStatus.Damaged, done.Files.Single(f => f.FileName == "sample.bin").Status);
        Assert.True(done.Status == JobStatus.CompletedWithWarnings && (done.Message ?? "").Contains("damaged", StringComparison.OrdinalIgnoreCase),
            $"sample.bin lost an article and no PAR2 file covers it, yet the job ended as: {Harness.Describe(done)}");
    }

    // ---- a file repaired by PAR2 ----------------------------------------------------------------------------

    [Fact]
    public async Task FileRepairedByPar2IsNoLongerReportedDamaged()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var set = PostWithPar2(temp, "ec-rep", "repair.bin", Posts.RandomData(4401, 40_000), parts: 4, slice: 4096, recovery: 4, volumes: 1);
        var data = set[0];
        foreach (var file in set) server.Add(file, p => p != data.Parts[1]);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Manager.Enqueue("ec-rep", set.Select(f => f.ToDownloadFile()).ToList(), h.JobFolder("ec-rep"));
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        var repaired = done.Files[0];
        FileAssert.Content(data.Data, repaired.OutputPath); // PAR2 rebuilt it

        var history = h.Manager.History.GetStatus(data.Parts[0].MessageId);
        Assert.True(repaired.Status == FileStatus.Completed && history == FileStatus.Completed,
            $"The file on disk is the original after the repair, but the queue shows {repaired.Status} (\"{repaired.Error}\") "
            + $"and the download history {history}");
    }

    // ---- archives extracted before --------------------------------------------------------------------------

    [Fact]
    public async Task AddingAFileToAFinishedJobDoesNotExtractItsArchiveAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] zip;
        using (var stream = new MemoryStream())
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var writer = new StreamWriter(archive.CreateEntry("inner.txt").Open());
                writer.Write("extracted once");
            }
            zip = stream.ToArray();
        }
        var pack = Posts.YEncFile("ec-zip", "pack.zip", "pack.zip", zip, 1);
        var nfo = Posts.YEncFile("ec-nfo", "pack.nfo", "pack.nfo", Encoding.ASCII.GetBytes("release notes\r\n"), 1);
        server.Add(pack);
        server.Add(nfo);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Enqueue("ec-zip", pack);
        var first = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, first.Status);
        string folder = first.Folder;
        Assert.True(File.Exists(Path.Combine(folder, "inner.txt")));

        // A later pick from the same set joins the finished job (AppSession.Submit does this through FindJobBySourceKey).
        Assert.True(h.Manager.AddFiles(job.Id, new[] { nfo.ToDownloadFile() }));
        var second = await h.WaitFinishedAsync(job.Id);

        string[] names = Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        bool extractedTwice = names.Contains("inner (1).txt", StringComparer.OrdinalIgnoreCase);
        Assert.False(extractedTwice,
            $"Adding pack.nfo re-ran the extraction of the already extracted pack.zip: [{string.Join(", ", names)}] ({second.Message})");
    }

    // ---- recovery volumes of several sets -------------------------------------------------------------------

    [Fact]
    public async Task RecoveryVolumesAreTakenFromTheSetThatNeedsThem()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // Set A (4 KiB slices) needs three blocks; set B (1 KiB slices, so its volumes are cheaper per block) is intact.
        var setA = PostWithPar2(temp, "ec-sa", "episode05.bin", Posts.RandomData(4601, 40_000), parts: 4, slice: 4096, recovery: 7, volumes: 3);
        var setB = PostWithPar2(temp, "ec-sb", "episode01.bin", Posts.RandomData(4602, 40_000), parts: 4, slice: 1024, recovery: 15, volumes: 4);
        foreach (var file in setA) server.Add(file, p => p != setA[0].Parts[1]);
        foreach (var file in setB) server.Add(file);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Manager.Enqueue("ec-sets", setA.Concat(setB).Select(f => f.ToDownloadFile()).ToList(), h.JobFolder("ec-sets"));
        var done = await h.WaitFinishedAsync(job.Id, 60_000);

        var requested = server.BodyRequests().ToHashSet(StringComparer.Ordinal);
        string[] wasted = setB.Where(f => DownloadFile.IsPar2VolumeName(f.SubjectName) && f.MessageIds.Any(requested.Contains))
            .Select(f => f.SubjectName).ToArray();
        Assert.True(wasted.Length == 0,
            $"Set B is intact, yet its volumes were downloaded for set A's repair: [{string.Join(", ", wasted)}]; {Harness.Describe(done)}");
    }

    // ---- a corrupt article that no other server has ---------------------------------------------------------

    [Fact]
    public async Task CorruptCopyIsKeptWhenTheFillServerDoesNotHaveTheArticle()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var fill = new TestServer(); // a block account without this article
        var post = Posts.YEncFile("ec-crc", "ec-crc.bin", "ec-crc.bin", Posts.RandomData(4701, 40_000), 4);
        var bad = post.Parts[1];
        primary.Add(post, p => p != bad);
        primary.AddArticle(bad.MessageId, Posts.CorruptYEnc(bad.Body)); // one decoded byte differs
        await using var h = new Harness(temp, new[] { primary.Config("primary", 2, 0), fill.Config("fill", 1, 1) });
        h.Manager.Start();

        var job = h.Enqueue("ec-crc", post);
        var done = await h.WaitFinishedAsync(job.Id);
        var file = done.Files[0];
        Assert.Equal(FileStatus.Damaged, file.Status);
        byte[] actual = File.ReadAllBytes(file.OutputPath!);
        int differing = 0;
        for (int i = (int)bad.Offset; i < bad.Offset + bad.Length; i++)
        {
            if (actual[i] != post.Data[i]) differing++;
        }
        Assert.True(differing <= 2,
            $"The primary's copy of part 2 differs from the original in one byte, but {differing} of its {bad.Length} bytes differ "
            + $"in the output (\"{file.Error}\")");
    }

    // ---- a crash right after a file was finished ------------------------------------------------------------

    [Fact]
    public async Task CrashRightAfterAFileWasFinishedDoesNotDownloadItAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("ec-crash", "ec-crash.bin", "ec-crash.bin", Posts.RandomData(4901, 40_000), 4);
        server.Add(post);
        Guid jobId;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("ec-crash", post);
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.Equal(FileStatus.Completed, done.Files[0].Status);
            jobId = job.Id;
        }

        // What the process leaves when it dies within the save delay after the move into the job folder: the output is in
        // place, the stored queue still shows the file downloading with every segment Done.
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var storedJob = stored.Single();
        storedJob.Status = JobStatus.Downloading;
        storedJob.CompletedUtc = null;
        storedJob.Message = null;
        storedJob.PostProcessed = false;
        var storedFile = storedJob.Files.Single();
        Assert.All(storedFile.Segments, s => Assert.Equal(SegmentState.Done, s.State));
        storedFile.Status = FileStatus.Downloading;
        storedFile.OutputPath = null;
        storedFile.Error = null;
        store.Save(stored);

        int boundary = server.LogCount;
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        await second.WaitFinishedAsync(jobId);

        var refetched = server.BodyRequests(boundary);
        string[] files = Directory.GetFiles(second.JobFolder("ec-crash")).Select(f => Path.GetFileName(f)).ToArray();
        Assert.True(refetched.Count == 0 && files.Length == 1,
            $"After a crash right after ec-crash.bin was finished, the restart fetched {refetched.Count} of its 4 segments again "
            + $"and the job folder holds [{string.Join(", ", files)}]");
    }

    // ---- a part longer than its declared range --------------------------------------------------------------

    [Fact]
    public async Task PartLongerThanItsDeclaredRangeDoesNotOverwriteTheNextPart()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var fill = new TestServer(new DemoServerOptions { ResponseDelayMs = 300 });
        byte[] data = Posts.RandomData(5101, 20_000);
        uint fileCrc = Crc32.Compute(data);
        byte[] oversized = data.AsSpan(0, 10_000).ToArray().Concat(Posts.RandomData(5102, 128)).ToArray();
        // Part 1 declares the range 1-10000 but decodes to 10,128 bytes (e.g. a line duplicated on the server).
        byte[] body1 = ReplaceAscii(YEnc.Encode(oversized, "over.bin", data.Length, 1, 2, 0), "=ypart begin=1 end=10128", "=ypart begin=1 end=10000");
        byte[] body2 = YEnc.Encode(data.AsSpan(10_000), "over.bin", data.Length, 2, 2, 10_000, 128, fileCrc);
        string id1 = $"ec-over1.{Guid.NewGuid():N}@test.invalid", id2 = $"ec-over2.{Guid.NewGuid():N}@test.invalid";
        primary.AddArticle(id2, body2); // the primary lacks part 1, so part 2 is written first
        fill.AddArticle(id1, body1);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 1, 0), fill.Config("fill", 1, 1) });
        h.Manager.Start();

        var file = new DownloadFile
        {
            Subject = "\"over.bin\" yEnc (1/2)",
            FileName = "over.bin",
            Segments =
            {
                new DownloadSegment { Number = 1, Bytes = body1.Length, MessageId = id1 },
                new DownloadSegment { Number = 2, Bytes = body2.Length, MessageId = id2 },
            },
        };
        var job = h.Manager.Enqueue("ec-over", new[] { file }, h.JobFolder("ec-over"));
        var done = await h.WaitFinishedAsync(job.Id);

        byte[] actual = File.ReadAllBytes(done.Files[0].OutputPath!);
        Assert.Equal(data.Length, actual.Length);
        int clobbered = 0;
        for (int i = 10_000; i < data.Length; i++)
        {
            if (actual[i] != data[i]) clobbered++;
        }
        Assert.True(clobbered == 0,
            $"Part 2 was downloaded intact, but {clobbered} of its bytes in the output were overwritten by the overlong part 1 "
            + $"(\"{done.Files[0].Error}\")");
    }

    // ---- parts recorded before their data reached the disk --------------------------------------------------

    [Fact]
    public async Task SegmentsRecordedDoneWhoseDataNeverReachedTheDiskAreNotReportedComplete()
    {
        using var temp = new TempFolder();
        byte[] data = Posts.RandomData(5201, 20_000);
        string folder = temp.Combine("jobs", "ec-power");
        var fileId = Guid.NewGuid();
        var file = new DownloadFile
        {
            Id = fileId,
            Subject = "\"power.bin\" yEnc (1/2)",
            FileName = "power.bin",
            FileSize = data.Length,
            FileCrc = Crc32.Compute(data),
            Status = FileStatus.Downloading,
            Segments =
            {
                new DownloadSegment
                {
                    Number = 1, Bytes = 10_400, MessageId = "ec-power1@test.invalid", State = SegmentState.Done,
                    DecodedOffset = 0, DecodedSize = 10_000, DecodedCrc = Crc32.Compute(data.AsSpan(0, 10_000)),
                },
                new DownloadSegment
                {
                    Number = 2, Bytes = 10_400, MessageId = "ec-power2@test.invalid", State = SegmentState.Done,
                    DecodedOffset = 10_000, DecodedSize = 10_000, DecodedCrc = Crc32.Compute(data.AsSpan(10_000)),
                },
            },
        };
        new QueueStore(new AppPaths(temp.Combine("data"))).Save(new[]
        {
            new DownloadJob { Name = "ec-power", Folder = folder, Status = JobStatus.Downloading, Files = { file } },
        });
        // Power loss: queue.json (flushed to disk) records both parts, the pre-sized .part never got their data.
        Directory.CreateDirectory(Path.Combine(folder, "_incomplete"));
        using (var part = File.Create(Path.Combine(folder, "_incomplete", fileId.ToString("D") + ".part"))) part.SetLength(data.Length);

        await using var h = new Harness(temp, Array.Empty<ServerConfig>(), withStore: true);
        h.Manager.Start();
        // The file may be finished as Damaged, or its bad parts sent back to the queue (no server here, so they wait).
        var id = h.Manager.GetSnapshot().Single().Id;
        var done = await WaitFinishedOrNullAsync(h, id, 5_000);

        var snapshot = done ?? h.Job(id)!;
        var result = snapshot.Files[0];
        bool intact = result.OutputPath is not null && File.Exists(result.OutputPath)
            && File.ReadAllBytes(result.OutputPath).AsSpan().SequenceEqual(data);
        Assert.True(intact || result.Status != FileStatus.Completed,
            $"A file whose recorded parts are all zeros on disk finished as {result.Status} (\"{result.Error}\"), job {snapshot.Status}");
    }

    // ---- a stored queue that cannot be read at start --------------------------------------------------------

    [Fact]
    public async Task QueueFileThatCannotBeReadAtStartIsNotOverwrittenWithAnEmptyQueue()
    {
        using var temp = new TempFolder();
        var paths = new AppPaths(temp.Combine("data"));
        var store = new QueueStore(paths);
        var storedId = Guid.NewGuid();
        store.Save(new[]
        {
            new DownloadJob
            {
                Id = storedId,
                Name = "ec-locked",
                Folder = temp.Combine("jobs", "ec-locked"),
                Paused = true,
                Status = JobStatus.Paused,
                Files = { new DownloadFile { FileName = "l.bin", Segments = { new DownloadSegment { Number = 1, MessageId = "ec-l@x", Bytes = 5 } } } },
            },
        });

        await using var h = new Harness(temp, Array.Empty<ServerConfig>(), withStore: true);
        using (new FileStream(paths.QueueFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            h.Manager.Start(); // a backup or sync tool holds queue.json while the app starts
        }
        await Task.Delay(1_000); // several save delays

        var after = store.Load();
        bool kept = after.Exists(j => j.Id == storedId);
        Assert.True(kept,
            $"queue.json could not be read for a moment at start; afterwards it holds {after.Count} job(s) instead of the stored one");
    }

    // ---- progress saves -------------------------------------------------------------------------------------

    [Fact]
    public async Task ProgressSavesDoNotRewriteJobsThatDidNotChange()
    {
        const int BigSegments = 100_000;
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var tiny = Posts.YEncFile("ec-tiny", "ec-tiny.bin", "ec-tiny.bin", Posts.RandomData(5401, 4_000), 2);
        server.Add(tiny);
        var paths = new AppPaths(temp.Combine("data"));
        var big = new DownloadFile { FileName = "season.mkv", Segments = new List<DownloadSegment>(BigSegments) };
        string prefix = Guid.NewGuid().ToString("N");
        for (int i = 0; i < BigSegments; i++)
        {
            big.Segments.Add(new DownloadSegment { Number = i + 1, Bytes = 768_000, MessageId = $"{prefix}.{i}@big.invalid" });
        }
        var stored = new DownloadJob { Name = "big", Folder = temp.Combine("jobs", "big"), Paused = true, Status = JobStatus.Paused, Files = { big } };
        new QueueStore(paths).Save(new[] { stored });

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        var initial = File.GetLastWriteTimeUtc(paths.QueueFile);
        h.Manager.Start();
        // The save after loading stores each job in a file of its own, queue\<id>.json, and writes queue.json last.
        await h.WaitUntilAsync(() => File.GetLastWriteTimeUtc(paths.QueueFile) != initial, what: "the save after loading");
        string bigFile = JobFileOf(paths, stored.Id);
        Assert.True(File.Exists(bigFile), "The save after loading did not store the paused job in a file of its own");
        var written = File.GetLastWriteTimeUtc(bigFile);

        // Only a 2-segment job downloads; the paused 100,000-segment job does not change.
        var job = h.Manager.Enqueue("ec-tiny", new[] { tiny.ToDownloadFile() }, h.JobFolder("ec-tiny"));
        var done = await h.WaitFinishedAsync(job.Id);
        string tinyFile = JobFileOf(paths, job.Id);
        await h.WaitUntilAsync(() => JsonStore.TryRead<DownloadJob>(tinyFile, JsonStore.Options, out var saved, out _)
                                     && saved.Status == done.Status, what: "the finished job to be saved");

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.True(File.GetLastWriteTimeUtc(bigFile) == written,
            $"Downloading 2 segments rewrote the stored file of the unchanged paused {BigSegments:N0}-segment job "
            + $"({new FileInfo(bigFile).Length / (1024 * 1024)} MB)");
    }

    private static string JobFileOf(AppPaths paths, Guid id) => Path.Combine(Path.GetDirectoryName(paths.QueueFile)!, "queue", id.ToString("N") + ".json");

    // ---- retries of a rejected login ------------------------------------------------------------------------

    [Fact]
    public async Task RejectedLoginIsNotRetriedByEveryConnectionAfterEachPause()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { Username = "reader", Password = "secret" });
        var post = Posts.YEncFile("ec-auth", "ec-auth.bin", "ec-auth.bin", Posts.RandomData(5501, 40_000), 4);
        server.Add(post);
        var config = server.Config("changed password", 8);
        config.Username = "reader";
        config.SetPassword("old password");
        await using var h = new Harness(temp, new[] { config }); // AuthPause = 300 ms in the test tuning
        h.Manager.Start();

        h.Enqueue("ec-auth", post);
        await h.WaitUntilAsync(() => h.Log.Has("was rejected"), what: "the first rejected login");
        int before = server.Server.TotalConnections;
        await Task.Delay(1_500); // five pauses
        int logins = server.Server.TotalConnections - before;

        Assert.True(logins <= 6,
            $"With a wrong password, {logins} more logins were attempted within five 300 ms pauses (8 connections each time)");
    }

    // ---- Enqueue while the manager is disposed --------------------------------------------------------------

    [Fact]
    public async Task EnqueueThatRacesDisposeIsEitherRejectedOrSaved()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>(), withStore: true);
        h.Manager.Start();
        var files = new BlockingFileList(new List<DownloadFile>
        {
            new() { FileName = "late.bin", Segments = { new DownloadSegment { Number = 1, MessageId = "ec-late@x", Bytes = 5 } } },
        });

        // An NZB import prepares its files (O(segments) for a big NZB) while the app exits.
        var enqueue = Task.Run(() => h.Manager.Enqueue("ec-late", files, h.JobFolder("ec-late")));
        Assert.True(files.Entered.Wait(TimeSpan.FromSeconds(10)));
        await h.Manager.DisposeAsync();
        files.Release.Set();

        DownloadJob? job = null;
        Exception? rejected = null;
        try
        {
            job = await enqueue;
        }
        catch (ObjectDisposedException ex)
        {
            rejected = ex;
        }
        var stored = new QueueStore(h.Paths).Load();
        bool saved = job is not null && stored.Exists(j => j.Id == job.Id);
        Assert.True(rejected is not null || saved,
            $"Enqueue returned job {job?.Id} after the manager was disposed, but the saved queue has {stored.Count} job(s)");
    }

    // ---- parts that were never posted -----------------------------------------------------------------------

    [Fact]
    public async Task FileWithPartsThatWereNeverPostedIsNotCompleted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("ec-gaps", "ec-gaps.mkv", "ec-gaps.mkv", Posts.RandomData(5601, 200_000), 20, fileCrcOnParts: false);
        int[] neverPosted = { 3, 8, 12, 16, 19 };
        server.Add(post, p => !neverPosted.Contains(post.Parts.IndexOf(p)));
        await using var h = new Harness(temp, new[] { server.Config("main", 4) });
        h.Manager.Start();

        // The header list (and so the queue) only knows the 15 parts that reached the server.
        var file = post.ToDownloadFile();
        file.Segments.RemoveAll(s => neverPosted.Contains(s.Number - 1));
        var job = h.Manager.Enqueue("ec-gaps", new[] { file }, h.JobFolder("ec-gaps"));
        var done = await h.WaitFinishedAsync(job.Id);

        var result = done.Files[0];
        byte[] actual = File.ReadAllBytes(result.OutputPath!);
        int zeroed = neverPosted.Sum(i => post.Parts[i].Length);
        Assert.Equal(post.Data.Length, actual.Length);
        Assert.True(result.Status == FileStatus.Damaged && done.Status == JobStatus.CompletedWithWarnings,
            $"{zeroed} of {post.Data.Length} bytes of the output are zero-filled (5 of 20 parts were never posted), yet: {Harness.Describe(done)}");
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    /// <summary>The real pipeline (native PAR2 and zip only; no external tools).</summary>
    private static PostProcessor RealPostProcessor() =>
        new(new CaptureLog(), () => new ExtractorTools(null, null));

    /// <summary>The data file posted in <paramref name="parts"/> parts plus its PAR2 index and volumes (one part each).</summary>
    private static List<PostedFile> PostWithPar2(TempFolder temp, string id, string name, byte[] data, int parts, long slice, int recovery,
        int volumes)
    {
        string source = temp.Combine("source-" + id);
        Directory.CreateDirectory(source);
        string path = Path.Combine(source, name);
        File.WriteAllBytes(path, data);
        var written = Par2Creator.Create(new[] { path }, Path.Combine(source, Path.GetFileNameWithoutExtension(name)), slice, recovery, volumes);
        var result = new List<PostedFile> { Posts.YEncFile(id, name, name, data, parts) };
        foreach (string par2 in written)
        {
            string fileName = Path.GetFileName(par2);
            result.Add(Posts.YEncFile($"{id}-{fileName}", fileName, fileName, File.ReadAllBytes(par2), 1));
        }
        return result;
    }

    private static async Task<DownloadJobSnapshot?> WaitFinishedOrNullAsync(Harness h, Guid id, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (h.Job(id) is { IsFinished: true } job) return job;
            await Task.Delay(20);
        }
        return null;
    }

    private static async Task PollAsync(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < timeoutMs) await Task.Delay(20);
    }

    /// <summary>Replaces text in the header lines of an encoded body (Latin-1 maps every byte to one char and back).</summary>
    private static byte[] ReplaceAscii(byte[] body, string from, string to)
    {
        string text = Encoding.Latin1.GetString(body);
        int at = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(at >= 0, "header text not found");
        return Encoding.Latin1.GetBytes(text[..at] + to + text[(at + from.Length)..]);
    }

    /// <summary>A file list whose enumeration waits for <see cref="Release"/> (the moment Enqueue prepares the files).</summary>
    private sealed class BlockingFileList : IReadOnlyList<DownloadFile>
    {
        private readonly List<DownloadFile> _files;

        public BlockingFileList(List<DownloadFile> files) => _files = files;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public int Count => _files.Count;

        public DownloadFile this[int index] => _files[index];

        public IEnumerator<DownloadFile> GetEnumerator()
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
            return _files.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
