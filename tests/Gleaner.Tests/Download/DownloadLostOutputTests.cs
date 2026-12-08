using System.IO.Compression;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// Outputs found again by content (FollowLostOutputs), files finished right before the app ended (UnrecordedOutput) and
/// files PAR2 rebuilt under names the queue does not know (AdoptRebuiltFilesLocked) are only ever the job's own files,
/// never another job's copy or a file extracted from an archive; Retry checks such a file again instead of downloading
/// it again, and a PAR2 file that could not be downloaded still warns unless PAR2 verified the data.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadLostOutputTests
{
    // ---- a job saved flat in the download folder and the files of other jobs ------------------------------------

    [Fact]
    public async Task FlatFileTheUserDeletedIsNotFollowedToTheCopyOfAJobClearedFromTheQueue()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] picture = Posts.RandomData(31001, 40_000);
        var photo = Posts.YEncFile("lo-flat-photo", "photo.jpg", "photo.jpg", picture, 4);
        var later = Posts.YEncFile("lo-flat-later", "later.jpg", "later.jpg", Posts.RandomData(31002, 20_000), 2);
        server.Add(photo);
        server.Add(later);
        server.SetMissing(later.MessageIds); // not on the server yet
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();
        string downloads = h.Settings.DownloadFolder;

        // The picture came earlier with an album, in a job folder of its own. That job was cleared from the queue since
        // (Clear Finished keeps the files, and the queue no longer knows them).
        var album = h.Manager.Enqueue("album", new[] { photo.ToDownloadFile() }, Path.Combine(downloads, "album"));
        string albumCopy = (await h.WaitFinishedAsync(album.Id)).Files[0].OutputPath!;
        h.Manager.ClearFinished();

        // Picked again as a single file with another one: plain single files are saved flat, in the download folder.
        var flat = h.Manager.Enqueue("photo.jpg", new[] { photo.ToDownloadFile(), later.ToDownloadFile() }, downloads);
        var first = await h.WaitFinishedAsync(flat.Id);
        string flatCopy = first.Files.Single(f => f.FileName == "photo.jpg").OutputPath!;
        Assert.True(SamePath(Path.Combine(downloads, "photo.jpg"), flatCopy), Harness.Describe(first));

        // The user deletes the duplicate in the download folder, and retries the job once the other picture is there.
        File.Delete(flatCopy);
        server.ClearMissing();
        h.Manager.RetryJob(flat.Id);
        var retried = await h.WaitJobAsync(flat.Id, j => j.IsFinished && j.Files.All(f => f.Status == FileStatus.Completed),
            what: "the retried job to finish");
        string? recorded = retried.Files.Single(f => f.FileName == "photo.jpg").OutputPath;

        // "Remove and also delete the downloaded files".
        h.Manager.RemoveJob(flat.Id, deleteFiles: true);
        string laterCopy = Path.Combine(downloads, "later.jpg");
        await h.WaitUntilAsync(() => !File.Exists(laterCopy), 10_000, "the removed job's files to be deleted");

        Assert.True(File.Exists(albumCopy) && !SamePath(albumCopy, recorded),
            $"The flat job's photo.jpg was recorded as \"{recorded}\" after the retry; after Remove + delete files the album's "
            + $"copy \"{albumCopy}\" exists: {File.Exists(albumCopy)}");
    }

    [Fact]
    public async Task FlatFileTheUserDeletedIsNotFollowedToAFileThatAnotherJobExtracted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] picture = Posts.RandomData(31011, 40_000);
        byte[] zip;
        using (var stream = new MemoryStream())
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("photo.jpg", CompressionLevel.NoCompression).Open();
                entry.Write(picture);
            }
            zip = stream.ToArray();
        }
        var pack = Posts.YEncFile("lo-ext-pack", "album.zip", "album.zip", zip, 4);
        var photo = Posts.YEncFile("lo-ext-photo", "photo.jpg", "photo.jpg", picture, 4);
        var later = Posts.YEncFile("lo-ext-later", "later.jpg", "later.jpg", Posts.RandomData(31012, 20_000), 2);
        server.Add(pack);
        server.Add(photo);
        server.Add(later);
        server.SetMissing(later.MessageIds); // not on the server yet
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();
        string downloads = h.Settings.DownloadFolder;

        // The album was posted as a zip too: its job, still in the queue, extracted photo.jpg into its folder.
        var album = h.Manager.Enqueue("album", new[] { pack.ToDownloadFile() }, Path.Combine(downloads, "album"));
        var albumDone = await h.WaitFinishedAsync(album.Id);
        string extracted = Path.Combine(albumDone.Folder, "photo.jpg");
        Assert.True(albumDone.Status == JobStatus.Completed && File.Exists(extracted), Harness.Describe(albumDone));

        // The same picture posted on its own, picked as a single file with another one: saved flat in the download folder.
        var flat = h.Manager.Enqueue("photo.jpg", new[] { photo.ToDownloadFile(), later.ToDownloadFile() }, downloads);
        var first = await h.WaitFinishedAsync(flat.Id);
        string flatCopy = first.Files.Single(f => f.FileName == "photo.jpg").OutputPath!;
        Assert.True(SamePath(Path.Combine(downloads, "photo.jpg"), flatCopy), Harness.Describe(first));

        // The user deletes it (the album has it), and retries the job once the other picture is on the server.
        File.Delete(flatCopy);
        server.ClearMissing();
        h.Manager.RetryJob(flat.Id);
        var retried = await h.WaitJobAsync(flat.Id, j => j.IsFinished && j.Files.All(f => f.Status == FileStatus.Completed),
            what: "the retried job to finish");
        string? recorded = retried.Files.Single(f => f.FileName == "photo.jpg").OutputPath;

        h.Manager.RemoveJob(flat.Id, deleteFiles: true);
        string laterCopy = Path.Combine(downloads, "later.jpg");
        await h.WaitUntilAsync(() => !File.Exists(laterCopy), 10_000, "the removed job's files to be deleted");

        Assert.True(File.Exists(extracted) && !SamePath(extracted, recorded),
            $"The flat job's photo.jpg was recorded as \"{recorded}\" after the retry; after Remove + delete files the file "
            + $"the album job (still queued) extracted, \"{extracted}\", exists: {File.Exists(extracted)}");
    }

    [Fact]
    public async Task RetryOfADamagedFlatFileNeverTakesTheDataOutOfAnotherJobsFolder()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var photo = Posts.YEncFile("lo-move-photo", "photo.jpg", "photo.jpg", Posts.RandomData(31061, 40_000), 4);
        server.Add(photo);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        h.Manager.Start();
        string downloads = h.Settings.DownloadFolder;

        // The picture came earlier with an album; that job was cleared from the queue since.
        var album = h.Manager.Enqueue("album", new[] { photo.ToDownloadFile() }, Path.Combine(downloads, "album"));
        string albumCopy = (await h.WaitFinishedAsync(album.Id)).Files[0].OutputPath!;
        h.Manager.ClearFinished();

        // Picked again as a single file while one of its articles is missing: saved flat and damaged.
        server.SetMissing(new[] { photo.Parts[2].MessageId });
        var flat = h.Manager.Enqueue("photo.jpg", new[] { photo.ToDownloadFile() }, downloads);
        var first = await h.WaitFinishedAsync(flat.Id);
        Assert.Equal(FileStatus.Damaged, first.Files[0].Status);

        // The user deletes the damaged copy (the album has the picture) and runs Post-process Again on the job ...
        File.Delete(first.Files[0].OutputPath!);
        h.Manager.ReprocessJob(flat.Id);
        Assert.False(h.Job(flat.Id)!.IsFinished);
        var reprocessed = await h.WaitFinishedAsync(flat.Id);
        // ... and later retries it, once the missing article is on a server.
        server.ClearMissing();
        h.Manager.RetryJob(flat.Id);
        var retried = await h.WaitJobAsync(flat.Id, j => j.IsFinished && j.Files[0].Status == FileStatus.Completed,
            what: "the retried job to finish");

        Assert.True(File.Exists(albumCopy),
            $"The album's \"{albumCopy}\" is gone. After Post-process Again the flat job's photo.jpg was recorded as "
            + $"\"{reprocessed.Files[0].OutputPath}\"; after the retry it is \"{retried.Files[0].OutputPath}\".");
    }

    // ---- an output deleted and the same file extracted from the job's archive -----------------------------------

    [Fact]
    public async Task OutputTheUserDeletedIsNotFollowedToTheSameFileExtractedFromTheJobsArchive()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // A picture set posted as loose pictures and as a zip of the album (with its own top folder).
        byte[] picture = Posts.RandomData(31051, 40_000);
        byte[] zip;
        using (var stream = new MemoryStream())
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("Album/photo01.jpg", CompressionLevel.NoCompression).Open();
                entry.Write(picture);
            }
            zip = stream.ToArray();
        }
        var photo = Posts.YEncFile("lo-set-photo", "photo01.jpg", "photo01.jpg", picture, 4);
        var pack = Posts.YEncFile("lo-set-pack", "album.zip", "album.zip", zip, 4);
        var later = Posts.YEncFile("lo-set-later", "photo02.jpg", "photo02.jpg", Posts.RandomData(31052, 20_000), 2);
        server.Add(photo);
        server.Add(pack);
        server.Add(later);
        server.SetMissing(later.MessageIds); // not on the server yet
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Enqueue("lo-set", photo, pack, later);
        var first = await h.WaitFinishedAsync(job.Id);
        string loose = first.Files.Single(f => f.FileName == "photo01.jpg").OutputPath!;
        string extracted = Path.Combine(first.Folder, "Album", "photo01.jpg");
        Assert.True(File.Exists(extracted), Harness.Describe(first));

        // The user keeps the album folder and deletes the loose copy, then retries the job once the missing picture is there.
        File.Delete(loose);
        server.ClearMissing();
        h.Manager.RetryJob(job.Id);
        var retried = await h.WaitJobAsync(job.Id, j => j.IsFinished && j.Files.All(f => f.Status == FileStatus.Completed),
            what: "the retried job to finish");
        string? recorded = retried.Files.Single(f => f.FileName == "photo01.jpg").OutputPath;

        // "Remove and also delete the downloaded files" deletes what the job downloaded, not what was extracted.
        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        string zipCopy = retried.Files.Single(f => f.FileName == "album.zip").OutputPath!;
        await h.WaitUntilAsync(() => !File.Exists(zipCopy), 10_000, "the removed job's files to be deleted");

        Assert.True(File.Exists(extracted) && !SamePath(extracted, recorded),
            $"photo01.jpg was recorded as \"{recorded}\" after the retry; after Remove + delete files the extracted "
            + $"\"{extracted}\" exists: {File.Exists(extracted)}");
    }

    // ---- crash recovery and the copy of a job cleared from the queue --------------------------------------------

    [Fact]
    public async Task CrashRecoveryDoesNotTakeOverTheCopyOfAJobClearedFromTheQueue()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("lo-twice", "twice.bin", "twice.bin", Posts.RandomData(31021, 30_000), 3);
        server.Add(post);
        string folder = temp.Combine("jobs", "shared");
        Guid secondId;
        string firstOutput, secondOutput;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var a = first.Manager.Enqueue("twice a", new[] { post.ToDownloadFile() }, folder);
            firstOutput = (await first.WaitFinishedAsync(a.Id)).Files[0].OutputPath!;
            first.Manager.ClearFinished(); // the queue no longer knows the first copy
            var b = first.Manager.Enqueue("twice b", new[] { post.ToDownloadFile() }, folder);
            secondOutput = (await first.WaitFinishedAsync(b.Id)).Files[0].OutputPath!;
            Assert.NotEqual(firstOutput, secondOutput, StringComparer.OrdinalIgnoreCase);
            secondId = b.Id;
        }
        // The app ended right after the second copy was moved into the folder (within the save delay).
        MarkUnfinishedInStore(temp, secondId);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(secondId);
        string? recorded = finished.Files[0].OutputPath;

        // "Remove and also delete the downloaded files" deletes what the queue recorded.
        second.Manager.RemoveJob(secondId, deleteFiles: true);
        await second.WaitUntilAsync(() => recorded is null || !File.Exists(recorded), 10_000, "the removed job's file to be deleted");

        string[] left = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).ToArray() : Array.Empty<string>();
        Assert.True(SamePath(secondOutput, recorded) && File.Exists(firstOutput) && !File.Exists(secondOutput),
            $"Recovered as \"{Path.GetFileName(recorded)}\" (its own copy is \"{Path.GetFileName(secondOutput)}\"); after Remove + "
            + $"delete files the folder holds [{string.Join(", ", left)}]");
    }

    // ---- a file finished before a crash that could not be checked at the start ----------------------------------

    [Fact]
    public async Task FileFinishedBeforeACrashThatCouldNotBeCheckedIsCheckedAgainByRetryInsteadOfDownloadedAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("lo-locked", "locked.bin", "locked.bin", Posts.RandomData(31071, 30_000), 3);
        server.Add(post);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("lo-locked", post);
            var done = await first.WaitFinishedAsync(job.Id);
            jobId = job.Id;
            output = done.Files[0].OutputPath!;
        }
        // The app ended right after the file was moved into the job folder (within the save delay).
        MarkUnfinishedInStore(temp, jobId);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        DownloadJobSnapshot atStart;
        using (new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.None)) // another program holds it at the start
        {
            second.Manager.Start();
            atStart = await second.WaitFinishedAsync(jobId);
        }
        Assert.True(atStart.Files[0].Status == FileStatus.Damaged && second.Log.Has("retry the job"), Harness.Describe(atStart));

        // The program is closed; the user does what the log says and retries the job.
        int boundary = server.LogCount;
        second.Manager.RetryJob(jobId);
        var retried = await second.WaitJobAsync(jobId, j => j.IsFinished && j.Files[0].Status == FileStatus.Completed,
            what: "the retried job to finish");

        string[] files = Directory.GetFiles(Path.GetDirectoryName(output)!).Select(f => Path.GetFileName(f)).ToArray();
        Assert.True(server.BodyRequests(boundary).Count == 0 && SamePath(output, retried.Files[0].OutputPath),
            $"The retry fetched {server.BodyRequests(boundary).Count} article(s) again; the job folder holds [{string.Join(", ", files)}]."
            + Environment.NewLine + Harness.Describe(retried));
    }

    // ---- a file PAR2 rebuilt and another failed file of the same size -------------------------------------------

    [Fact]
    public async Task FileRebuiltByPar2IsNotCreditedToAnotherFailedFileOfTheSameSize()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // Two obfuscated volumes of the same size, from two PAR2 sets (CD1 and CD2): neither is on the server any more.
        byte[] cd1 = Posts.RandomData(31031, 30_000);
        byte[] cd2 = Posts.RandomData(31032, 30_000);
        var x = Posts.YEncFile("lo-adopt-x", "7f3a9c1e.bin", "7f3a9c1e.bin", cd1, 3);
        var y = Posts.YEncFile("lo-adopt-y", "b84d02f6.bin", "b84d02f6.bin", cd2, 3);
        var index = Posts.YEncFile("lo-adopt-idx", "movie.par2", "movie.par2", Posts.RandomData(31033, 2_000), 1);
        server.Add(index);
        // PAR2 rebuilds one of the two under its real name; the other set lacks recovery blocks. In the first job it is
        // CD1's volume (x), in the second CD2's (y).
        var post = new FakePostProcessor((request, call) =>
        {
            string rebuilt = Path.Combine(request.Folder, call == 1 ? "movie.cd1.r00" : "movie.cd2.r00");
            File.WriteAllBytes(rebuilt, call == 1 ? cd1 : cd2);
            return new PostProcessResult
            {
                Outcome = PostProcessOutcome.Failed,
                Summary = "Repaired 1 file; 1 set cannot be repaired",
                VerifiedFiles = new[] { rebuilt },
            };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var one = h.Enqueue("lo-adopt-1", x, y, index);
        var firstDone = await h.WaitFinishedAsync(one.Id);
        var two = h.Enqueue("lo-adopt-2", x, y, index);
        var secondDone = await h.WaitFinishedAsync(two.Id);

        // A file marked Completed must hold its own data: the one that was not rebuilt stays Failed.
        var wrong = new List<string>();
        foreach (var (done, label) in new[] { (firstDone, "CD1 rebuilt"), (secondDone, "CD2 rebuilt") })
        {
            foreach (var (posted, data) in new[] { (x, cd1), (y, cd2) })
            {
                var file = done.Files.Single(f => f.FileName == posted.SubjectName);
                if (file.Status != FileStatus.Completed) continue;
                bool own = file.OutputPath is { } path && File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(data);
                if (!own) wrong.Add($"{label}: {file.FileName} is Completed as \"{Path.GetFileName(file.OutputPath)}\", which holds the other volume");
            }
        }
        Assert.True(wrong.Count == 0, string.Join("; ", wrong) + Environment.NewLine + Harness.Describe(firstDone)
            + Environment.NewLine + Harness.Describe(secondDone));
    }

    // ---- a PAR2 file that could not be downloaded when PAR2 verified nothing ------------------------------------

    [Fact]
    public async Task Par2FileThatCouldNotBeDownloadedStillWarnsWhenPar2VerifiedNothing()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var notes = Posts.YEncFile("lo-cnt", "notes.bin", "notes.bin", Posts.RandomData(31041, 30_000), 3);
        var par2 = Posts.YEncFile("lo-cnt-idx", "notes.par2", "notes.par2", Posts.RandomData(31042, 4_000), 1);
        server.Add(notes);
        server.Add(par2, p => false); // the PAR2 index is gone from the server
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Enqueue("lo-cnt", notes, par2);
        var done = await h.WaitFinishedAsync(job.Id);

        // Nothing was verified (there was no PAR2 file to verify with), so the job's only PAR2 file that could not be
        // downloaded is still a problem of the job; a damaged PAR2 file stops counting once PAR2 verified the data.
        Assert.Equal(FileStatus.Failed, done.Files.Single(f => f.FileName == "notes.par2").Status);
        Assert.True(done.Status == JobStatus.CompletedWithWarnings, Harness.Describe(done));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static bool SamePath(string? expected, string? actual) =>
        expected is not null && actual is not null
        && string.Equals(Path.GetFullPath(expected), Path.GetFullPath(actual), StringComparison.OrdinalIgnoreCase);

    /// <summary>The real pipeline (native PAR2 and zip only; no external tools).</summary>
    private static PostProcessor RealPostProcessor() =>
        new(new CaptureLog(), () => new ExtractorTools(null, null));

    /// <summary>What the process leaves when it dies within the save delay after the move into the job folder.</summary>
    private static void MarkUnfinishedInStore(TempFolder temp, Guid jobId)
    {
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
        var file = job.Files.Single();
        Assert.All(file.Segments, s => Assert.Equal(SegmentState.Done, s.State));
        file.Status = FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        store.Save(stored);
    }
}
