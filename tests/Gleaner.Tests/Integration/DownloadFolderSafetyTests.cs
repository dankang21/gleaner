using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Data safety in the download folder, in both directions: what belongs to a job is treated as its own (to finish,
/// repair, take back or delete), and nothing else is touched (other downloads under a freed name, the user's own
/// content, another instance's extraction folders), across post-processing, Retry, restarts and Remove with its files.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadFolderSafetyTests
{
    // ---- post-processing a job again, after another download took the name of its output ---------------------------

    /// <summary>
    /// The default flat layout (single files go straight into the download folder): the user moved a finished job's
    /// file away, a later download (the fixed re-release: same name, same size, a few bytes differ) was saved under the
    /// freed name, and the old job is post-processed again (Post-process Again; Retry Failed does the same for a job
    /// with nothing to fetch, and so does a file added to the job). The file under the old output name is the other
    /// download's: post-processing the old job again must not hand it to PAR2 as its own file.
    /// </summary>
    [Fact]
    public async Task PostProcessAgain_LeavesAnotherDownloadThatTookTheFreedNameAlone()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] original = Posts.RandomData(41_001, 20_000);
        byte[] fixedRelease = (byte[])original.Clone();
        for (int i = 5_000; i < 5_016; i++) fixedRelease[i] ^= 0x5A; // one PAR2 slice differs
        var oldSet = PostWithPar2(temp, "movie-old", "movie.mkv", original, parts: 4, slice: 4096, recovery: 2);
        foreach (var file in oldSet) server.Add(file);
        var newer = Posts.YEncFile("movie-new", "movie.mkv", "movie.mkv", fixedRelease, 4);
        server.Add(newer);

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "movie.mkv");
        h.Manager.Start();

        var oldJob = h.Manager.Enqueue("movie", oldSet.Select(f => f.ToDownloadFile()).ToList(), folder);
        var oldDone = await h.WaitFinishedAsync(oldJob.Id, 60_000);
        Assert.Equal(JobStatus.Completed, oldDone.Status);
        FileAssert.Content(original, oldDone.Files.Single(f => f.FileName == "movie.mkv").OutputPath);
        Assert.Equal(output, oldDone.Files.Single(f => f.FileName == "movie.mkv").OutputPath);

        // The user moves the finished file to the library; the job stays in the queue.
        string library = temp.Combine("library");
        Directory.CreateDirectory(library);
        File.Move(output, Path.Combine(library, "movie.mkv"));

        // A later download is saved under the freed name; it is still in the queue, with that file as its output.
        var newJob = h.Manager.Enqueue("movie (fixed)", new[] { newer.ToDownloadFile() }, folder);
        var newDone = await h.WaitFinishedAsync(newJob.Id, 60_000);
        Assert.Equal(output, newDone.Files[0].OutputPath);
        FileAssert.Content(fixedRelease, output);

        // Post-process Again on the old job.
        h.Manager.ReprocessJob(oldJob.Id);
        var again = await h.WaitJobAsync(oldJob.Id, j => j.IsFinished && j.CompletedUtc > oldDone.CompletedUtc, 60_000,
            "the old job to be post-processed again");

        byte[] now = File.Exists(output) ? File.ReadAllBytes(output) : Array.Empty<byte>();
        Assert.True(now.AsSpan().SequenceEqual(fixedRelease),
            $"\"{output}\" is the output of \"{newDone.Name}\" (still in the queue), saved after the user had moved the old job's "
            + "file away; post-processing the old job again replaced it with the old job's data "
            + $"(now {(now.AsSpan().SequenceEqual(original) ? "the old job's content" : $"{now.Length} other bytes")}). "
            + $"Old job: {Harness.Describe(again)}{Environment.NewLine}New job: {Harness.Describe(h.Job(newJob.Id))}");
    }

    // ---- Retry Failed of a damaged job, after another download took the name of its output -------------------------

    /// <summary>
    /// A damaged download (one article missing, no PAR2) finished with warnings; the user deleted its broken file and
    /// downloaded the fixed re-release (same name and size, a few bytes differ), which was saved under the freed name
    /// and is in the queue with it as its output. "Retry Failed" (for instance after adding a fill server) then retries
    /// the old job. One recorded part of the old job that matches the file at its old output name must not make the
    /// retry take that file back as the old job's data: the other download's file stays under its name with its own
    /// content.
    /// </summary>
    [Fact]
    public async Task RetryOfADamagedJob_LeavesAnotherDownloadThatTookTheFreedNameAlone()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] original = Posts.RandomData(41_201, 20_000);
        byte[] fixedRelease = (byte[])original.Clone();
        for (int i = 5_000; i < 5_016; i++) fixedRelease[i] ^= 0x5A; // inside the second of four parts
        var old = Posts.YEncFile("retry-old", "movie.mkv", "movie.mkv", original, 4);
        server.Add(old, p => p != old.Parts[3]); // the last article never made it to the server
        var newer = Posts.YEncFile("retry-new", "movie.mkv", "movie.mkv", fixedRelease, 4);
        server.Add(newer);

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "movie.mkv");
        h.Manager.Start();

        var oldJob = h.Manager.Enqueue("movie", new[] { old.ToDownloadFile() }, folder);
        var oldDone = await h.WaitFinishedAsync(oldJob.Id, 60_000);
        Assert.Equal(FileStatus.Damaged, oldDone.Files[0].Status);
        Assert.Equal(output, oldDone.Files[0].OutputPath);

        // The user deletes the broken file and downloads the fixed re-release, saved under the freed name.
        File.Delete(output);
        var newJob = h.Manager.Enqueue("movie (fixed)", new[] { newer.ToDownloadFile() }, folder);
        var newDone = await h.WaitFinishedAsync(newJob.Id, 60_000);
        Assert.Equal(output, newDone.Files[0].OutputPath);
        FileAssert.Content(fixedRelease, output);

        // Retry Failed: the old job is retried (its article is still missing).
        h.Manager.RetryJob(oldJob.Id);
        var again = await h.WaitJobAsync(oldJob.Id, j => j.IsFinished && j.CompletedUtc > oldDone.CompletedUtc, 60_000,
            "the old job's retry to finish");

        byte[] now = File.Exists(output) ? File.ReadAllBytes(output) : Array.Empty<byte>();
        string[] incomplete = Directory.Exists(Path.Combine(folder, "_incomplete"))
            ? Directory.GetFiles(Path.Combine(folder, "_incomplete"), "*", SearchOption.AllDirectories)
            : Array.Empty<string>();
        Assert.True(now.AsSpan().SequenceEqual(fixedRelease),
            $"\"{output}\" is the output of \"{newDone.Name}\" (still in the queue); retrying the old damaged job took it as its own data "
            + $"and wrote the old job's parts over it (now {(File.Exists(output) ? $"{now.Length} bytes, {(now.AsSpan(0, Math.Min(now.Length, 5_016)).SequenceEqual(original.AsSpan(0, Math.Min(now.Length, 5_016))) ? "with the old job's bytes where the fix was" : "other bytes")}" : "missing")}; "
            + $"_incomplete holds {incomplete.Length} file(s)). Old job: {Harness.Describe(again)}{Environment.NewLine}New job: {Harness.Describe(h.Job(newJob.Id))}");
    }

    // ---- the private extraction folders of another Gleaner using the same download folder --------------------------

    /// <summary>
    /// Two Gleaner instances (two data folders) share one download folder; single files are saved flat in it, so both
    /// extract there. An extraction removes the "_gleaner-unpack-xxxxxxxx" folders that crashes left behind, but not
    /// the private folder of the other instance's extraction that is running right now (one file done, the next one
    /// being written and held open by the extractor): the files it already holds stay.
    /// </summary>
    [Fact]
    public async Task Extraction_DoesNotEmptyThePrivateFolderOfAnExtractionThatAnotherProcessIsRunning()
    {
        using var temp = new TempFolder();
        string folder = temp.Combine("downloads");
        Directory.CreateDirectory(folder);
        string zip = Path.Combine(folder, "pics.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("pic001.jpg");
            using var stream = entry.Open();
            stream.Write(Posts.RandomData(41_301, 3_000));
        }

        // The other instance's extraction in progress: one file extracted, the next one being written.
        string other = Path.Combine(folder, "_gleaner-unpack-0a1b2c3d");
        Directory.CreateDirectory(other);
        string done = Path.Combine(other, "episode01.mkv");
        File.WriteAllBytes(done, Posts.RandomData(41_302, 50_000));
        string writing = Path.Combine(other, "episode02.mkv");
        using (var held = new FileStream(writing, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            held.Write(Posts.RandomData(41_303, 10_000));
            held.Flush();

            var result = await RealPostProcessor().ProcessAsync(new PostProcessRequest
            {
                Folder = folder,
                Files = new[] { zip },
                Verify = false,
                Extract = true,
            }, null, CancellationToken.None);
            Assert.Equal(PostProcessOutcome.Success, result.Outcome);
            Assert.True(File.Exists(Path.Combine(folder, "pic001.jpg")));

            Assert.True(File.Exists(done),
                "Extracting this job's archive deleted \"episode01.mkv\" from \"_gleaner-unpack-0a1b2c3d\", the private folder of an "
                + "extraction that another process is running in the same folder (it still holds episode02.mkv open)");
        }
    }

    // ---- the pending-tail take-back of a file joined from parts ----------------------------------------------------

    /// <summary>
    /// A UU-encoded file (spool mode) was finished and moved into the job folder; the app ended before the queue saved
    /// its last part, and by the next start that article is gone (taken down meanwhile, or the next start uses another
    /// server). The restart must not take the complete file apart to fetch the last part again: the job keeps the
    /// complete file as its output.
    /// </summary>
    [Fact]
    public async Task PendingTailTakeBack_DoesNotDestroyTheCompleteJoinedFileWhenTheLastPartIsGoneNow()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.UUFile("joined", "joined.bin", "joined.bin", Posts.RandomData(41_401, 6_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("joined", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.Equal(FileStatus.Completed, done.Files[0].Status);
            output = done.Files[0].OutputPath!;
        }
        FileAssert.Content(posted.Data, output); // the complete file is on disk
        // The process died within the save delay after the move; the last save came before the last part was in.
        MarkUnfinishedInStore(temp, jobId, pendingTail: 1);
        // The last article is gone from the server by the next start (a takedown).
        server.SetMissing(new[] { posted.Parts[2].MessageId });

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);
        await second.Manager.StopAsync();

        string? now = finished.Files[0].OutputPath;
        byte[] content = now is not null && File.Exists(now) ? File.ReadAllBytes(now) : Array.Empty<byte>();
        string[] left = Directory.GetFiles(Path.GetDirectoryName(output)!, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Path.GetDirectoryName(output)!, f)).ToArray();
        Assert.True(content.AsSpan().SequenceEqual(posted.Data),
            $"Before the restart \"{Path.GetFileName(output)}\" held the complete file ({posted.Data.Length} bytes); after the restart the job has "
            + $"{(now is null ? "no output" : $"{content.Length} bytes at \"{Path.GetFileName(now)}\"")}. "
            + $"Files: [{string.Join(", ", left)}]. Job: {Harness.Describe(finished)}");
    }

    // ---- Remove + delete and a file PAR2 rebuilt from nothing ------------------------------------------------------

    /// <summary>
    /// An obfuscated post whose second file was not on the server: PAR2 rebuilt it under its real name and the queue
    /// adopted it. The user then saved their own content over that file (an edited or replaced version of another
    /// length, written in place: the creation time stays). "Remove and also delete the downloaded files" must keep it,
    /// as it keeps a downloaded file the user changed: an unchanged creation time alone does not show that a file PAR2
    /// rebuilt from nothing is still the job's.
    /// </summary>
    [Fact]
    public async Task RemoveAndDelete_KeepsTheUsersOwnContentSavedOverAFilePar2RebuiltFromNothing()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        string source = temp.Combine("source-obfuscated");
        Directory.CreateDirectory(source);
        byte[] first = Posts.RandomData(41_501, 40_000);
        byte[] second = Posts.RandomData(41_502, 40_000);
        string firstPath = Path.Combine(source, "movie.cd1.bin");
        string secondPath = Path.Combine(source, "movie.cd2.bin");
        File.WriteAllBytes(firstPath, first);
        File.WriteAllBytes(secondPath, second);
        var par2 = Par2Creator.Create(new[] { firstPath, secondPath }, Path.Combine(source, "movie"), 4096, 12, 1);
        var a = Posts.YEncFile("obfuscated-a", "a8f3e1c9d2b7.bin", "a8f3e1c9d2b7.bin", first, 4);
        var b = Posts.YEncFile("obfuscated-b", "f0e9d8c7b6a5.bin", "f0e9d8c7b6a5.bin", second, 4);
        var par2Posts = par2.Select(p => Posts.YEncFile("obfuscated-" + Path.GetFileName(p), Path.GetFileName(p), Path.GetFileName(p),
            File.ReadAllBytes(p), 1)).ToList();
        server.Add(a);
        foreach (var p in par2Posts) server.Add(p);
        // b is not on the server at all: PAR2 rebuilds it.

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();
        var job = h.Manager.Enqueue("obfuscated", new[] { a, b }.Concat(par2Posts).Select(f => f.ToDownloadFile()).ToList(), h.JobFolder("obfuscated"));
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        var rebuilt = done.Files.Single(f => f.FileName == "f0e9d8c7b6a5.bin");
        Assert.True(rebuilt.Status == FileStatus.Completed && rebuilt.OutputPath is not null, Harness.Describe(done));
        string output = rebuilt.OutputPath!;
        FileAssert.Content(second, output);

        // The user saves their own version over it, in place (another length; the creation time stays).
        byte[] users = Posts.RandomData(41_503, 12_345);
        DateTime createdBefore = File.GetCreationTimeUtc(output);
        using (var stream = new FileStream(output, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.Write(users);
            stream.SetLength(users.Length);
        }
        Assert.Equal(createdBefore, File.GetCreationTimeUtc(output));

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        await h.WaitUntilAsync(() => !File.Exists(output) || h.Log.Has("was not deleted"), 10_000, "the removed job's cleanup");
        await h.Manager.StopAsync();

        Assert.True(File.Exists(output) && File.ReadAllBytes(output).AsSpan().SequenceEqual(users),
            $"\"{Path.GetFileName(output)}\" held the user's own content ({users.Length} bytes; PAR2 had rebuilt it with {second.Length}), yet "
            + "Remove + 'also delete the downloaded files' deleted it.");
    }

    // ---- Remove + delete after PAR2 repaired a file joined from parts (spool mode) ---------------------------------

    /// <summary>
    /// A UU-encoded post (spool mode: the parts are joined in order, the size is not known) lost a middle article; the
    /// job's PAR2 files repair the joined file in place. Remove and also delete the downloaded files must then delete
    /// it: it is the job's own file, although it no longer matches the parts as they were joined (shorter, later parts
    /// at shifted places).
    /// </summary>
    [Fact]
    public async Task RemoveAndDelete_DeletesTheJobsFileThatPar2RepairedAfterItWasJoinedWithoutAMissingPart()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] data = Posts.RandomData(41_101, 40_000);
        string source = temp.Combine("source-uu-repaired");
        Directory.CreateDirectory(source);
        string sourcePath = Path.Combine(source, "scan.bin");
        File.WriteAllBytes(sourcePath, data);
        var par2 = Par2Creator.Create(new[] { sourcePath }, Path.Combine(source, "scan"), 4096, 12, 1);
        var uu = Posts.UUFile("uu-repaired", "scan.bin", "scan.bin", data, 4);
        server.Add(uu, p => p != uu.Parts[2]); // the third article never made it to the server
        var par2Posts = par2.Select(p => Posts.YEncFile("uu-repaired-" + Path.GetFileName(p), Path.GetFileName(p), Path.GetFileName(p),
            File.ReadAllBytes(p), 1)).ToList();
        foreach (var p in par2Posts) server.Add(p);

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();
        var job = h.Manager.Enqueue("uu-repaired", new[] { uu }.Concat(par2Posts).Select(f => f.ToDownloadFile()).ToList(), h.JobFolder("uu-repaired"));
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        var repaired = done.Files.Single(f => f.FileName == "scan.bin");
        Assert.True(repaired.Status == FileStatus.Completed, $"PAR2 did not repair the joined file: {Harness.Describe(done)}");
        FileAssert.Content(data, repaired.OutputPath);
        string output = repaired.OutputPath!;

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        string folder = h.JobFolder("uu-repaired");
        await h.WaitUntilAsync(() => !File.Exists(output) || h.Log.Has("was not deleted"), 10_000, "the removed job's cleanup");
        await h.Manager.StopAsync();

        string[] left = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).ToArray() : Array.Empty<string>();
        Assert.False(File.Exists(output),
            $"Remove + 'also delete the downloaded files' kept the job's own file \"{Path.GetFileName(output)}\" (PAR2 repaired it in this "
            + $"job's own run); the job folder still holds [{string.Join(", ", left)}]. Log:{Environment.NewLine}"
            + string.Join(Environment.NewLine, h.Log.Entries.Where(e => e.Message.Contains("not deleted", StringComparison.OrdinalIgnoreCase)).Select(e => e.Message)));
    }

    // ---- a file that was downloaded whole between two queue saves, then the app ended --------------------------------

    /// <summary>
    /// The queue is saved at most once per save delay (2 s). A small file (an .nfo, an .sfv, a PAR2 index, or on a fast
    /// line any file of a few dozen MB) is often fetched whole and moved into the job folder between two saves. When
    /// the app ends right then (power loss, crash, killed), the stored queue has the file with no part done. The
    /// restart must find the complete file and keep it as the job's output instead of downloading it again as a second
    /// copy ("name (1).ext"), and Remove and Delete Files then leaves nothing of the job behind.
    /// </summary>
    [Fact]
    public async Task FileDownloadedWholeBetweenTwoQueueSaves_IsNotDownloadedAgainAsASecondCopy()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("notes", "notes.nfo", "notes.nfo", Posts.RandomData(51_001, 9_000), 3);
        server.Add(posted);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("notes", posted);
            jobId = job.Id;
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.Equal(FileStatus.Completed, done.Files[0].Status);
            output = done.Files[0].OutputPath!;
        }
        FileAssert.Content(posted.Data, output); // the job's complete file is in the job folder
        // The app ended within the save delay: the last save came before the first of the file's parts was in.
        MarkUnfinishedInStore(temp, jobId, pendingTail: posted.Parts.Count);

        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(jobId);
        string folder = Path.GetDirectoryName(output)!;
        string[] afterRestart = FilesIn(folder);
        string? recorded = finished.Files[0].OutputPath;

        // Remove and Delete Files must then leave nothing of the job behind.
        second.Manager.RemoveJob(jobId, deleteFiles: true);
        await second.WaitUntilAsync(() => second.Job(jobId) is null && (recorded is null || !File.Exists(recorded)) || second.Log.Has("was not deleted"),
            10_000, "the removed job's cleanup");
        await second.Manager.StopAsync();
        string[] afterRemove = FilesIn(folder);

        Assert.True(afterRestart.Length == 1 && string.Equals(recorded, output, StringComparison.OrdinalIgnoreCase) && afterRemove.Length == 0,
            $"The job's complete \"{Path.GetFileName(output)}\" was in the job folder when the app ended (the queue had saved none of its parts). "
            + $"After the restart the job folder holds [{string.Join(", ", afterRestart)}] and the queue records \"{(recorded is null ? "(none)" : Path.GetFileName(recorded))}\"; "
            + $"after Remove and Delete Files it still holds [{string.Join(", ", afterRemove)}]. Job: {Harness.Describe(finished)}");
    }

    // ---- Remove + delete after PAR2 repaired a joined file that the download had marked complete --------------------

    /// <summary>
    /// A UU-encoded post (spool mode: parts joined in order; UU has neither a part count nor a CRC) whose third article
    /// never made it into the header list: the queue has parts 1, 2 and 4, all of them come in, and the file is
    /// Completed (nothing tells a part is missing). The job's PAR2 set repairs it in place. "Remove and also delete the
    /// downloaded files" must delete the repaired file as the job's own, although the download had saved it Completed.
    /// </summary>
    [Fact]
    public async Task RemoveAndDelete_DeletesTheJobsJoinedFileThatPar2RepairedAfterItWasCompletedWithoutAPartNotInTheHeaderList()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] data = Posts.RandomData(51_101, 40_000);
        string source = temp.Combine("source-uu-unlisted");
        Directory.CreateDirectory(source);
        string sourcePath = Path.Combine(source, "scan.bin");
        File.WriteAllBytes(sourcePath, data);
        var par2 = Par2Creator.Create(new[] { sourcePath }, Path.Combine(source, "scan"), 4096, 12, 1);
        var uu = Posts.UUFile("uu-unlisted", "scan.bin", "scan.bin", data, 4);
        server.Add(uu);
        var par2Posts = par2.Select(p => Posts.YEncFile("uu-unlisted-" + Path.GetFileName(p), Path.GetFileName(p), Path.GetFileName(p),
            File.ReadAllBytes(p), 1)).ToList();
        foreach (var p in par2Posts) server.Add(p);
        var queued = uu.ToDownloadFile();
        queued.Segments.RemoveAll(s => s.Number == 3); // the third article is not in the header list

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();
        var job = h.Manager.Enqueue("uu-unlisted", new[] { queued }.Concat(par2Posts.Select(f => f.ToDownloadFile())).ToList(), h.JobFolder("uu-unlisted"));
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        var repaired = done.Files.Single(f => f.FileName == "scan.bin");
        Assert.True(repaired.Status == FileStatus.Completed && repaired.OutputPath is not null, Harness.Describe(done));
        FileAssert.Content(data, repaired.OutputPath); // PAR2 repaired it: the job's file is whole
        string output = repaired.OutputPath!;

        h.Manager.RemoveJob(job.Id, deleteFiles: true);
        string folder = h.JobFolder("uu-unlisted");
        await h.WaitUntilAsync(() => !File.Exists(output) || h.Log.Has("was not deleted"), 10_000, "the removed job's cleanup");
        await h.Manager.StopAsync();

        Assert.False(File.Exists(output),
            $"Remove + 'also delete the downloaded files' kept the job's own file \"{Path.GetFileName(output)}\" (downloaded Completed from the "
            + $"three parts in the header list, then repaired in place by the job's PAR2 set); the job folder still holds [{string.Join(", ", FilesIn(folder))}]. "
            + "Log:" + Environment.NewLine
            + string.Join(Environment.NewLine, h.Log.Entries.Where(e => e.Message.Contains("not deleted", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("repair", StringComparison.OrdinalIgnoreCase)).Select(e => e.Message)));
    }

    // ---- a normal exit during a job's first pass, with the files of a cleared job in its folder -------------------

    /// <summary>
    /// A normal stop saves the queue in full: after it, no file can have been finished without the queue recording it.
    /// The same release queued twice into one folder: the first job finishes and is cleared (its files are the user's
    /// now); the second one has just started when the user closes the app normally. After the restart the second job
    /// must not adopt the first job's identical files as its own output, and "Remove and Delete Files" on that
    /// duplicate job must leave them alone.
    /// </summary>
    [Fact]
    public async Task NormalExitDuringTheFirstPass_DoesNotMakeTheFileAClearedJobSavedTheJobsOwn()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var head = Posts.YEncFile("head", "head.bin", "head.bin", Posts.RandomData(61_001, 40_000), 4);
        var tail = Posts.YEncFile("tail", "tail.bin", "tail.bin", Posts.RandomData(61_002, 30_000), 3);
        server.Add(head);
        server.Add(tail);
        string folder = temp.Combine("jobs", "release");
        Guid duplicate;
        string firstHead, firstTail;
        await using (var h = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true))
        {
            h.Manager.Pause();
            h.Manager.Start();
            // The release queued twice (its NZB opened twice): both jobs get its folder, the second one waits.
            var earlier = h.Manager.Enqueue("release", new[] { head.ToDownloadFile(), tail.ToDownloadFile() }, folder);
            var later = h.Manager.Enqueue("release", new[] { head.ToDownloadFile(), tail.ToDownloadFile() }, folder, paused: true);
            duplicate = later.Id;
            h.Manager.Resume();
            var done = await h.WaitFinishedAsync(earlier.Id);
            Assert.True(done.Files.All(f => f.Status == FileStatus.Completed && f.OutputPath is not null), Harness.Describe(done));
            firstHead = done.Files.Single(f => f.FileName == "head.bin").OutputPath!;
            firstTail = done.Files.Single(f => f.FileName == "tail.bin").OutputPath!;
            // Clear Finished: the first job's files are the user's now.
            await h.WaitUntilAsync(() =>
            {
                h.Manager.ClearFinished();
                return h.Job(earlier.Id) is null;
            }, what: "the first job to be cleared");

            // The second job starts (the server is slow to answer) and the user closes the app normally before its first
            // pass gets to the second file.
            server.Options.ResponseDelayMs = 1_500;
            int log = server.LogCount;
            h.Manager.ResumeJob(duplicate);
            await h.WaitJobAsync(duplicate, j => j.Status == JobStatus.Downloading, what: "the second job to start");
            h.Manager.Pause();
            await h.Manager.StopAsync();
            Assert.DoesNotContain(tail.Parts[0].MessageId, server.BodyRequests(log)); // the second file was not reached
        }
        server.Options.ResponseDelayMs = 0;
        var stored = new QueueStore(new AppPaths(temp.Combine("data"))).Load().Single(j => j.Id == duplicate);
        Assert.All(stored.Files.Single(f => f.FileName == "tail.bin").Segments, s => Assert.Equal(SegmentState.Pending, s.State));
        byte[] tailBefore = File.ReadAllBytes(firstTail);

        await using var second = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(duplicate);
        string[] own = finished.Files.Select(f => f.OutputPath).OfType<string>().ToArray();
        string[] afterRestart = FilesIn(folder);
        second.Manager.RemoveJob(duplicate, deleteFiles: true); // the duplicate job, with its downloaded files
        await second.Manager.StopAsync(); // waits for the removed job's cleanup

        string context = $"The stored job was {stored.Status} after a normal stop. {Harness.Describe(finished)}{Environment.NewLine}"
            + $"after the restart the folder held [{string.Join(", ", afterRestart)}], after Remove and Delete Files [{string.Join(", ", FilesIn(folder))}]"
            + Environment.NewLine + string.Join(Environment.NewLine, second.Log.Entries.Where(e => e.Message.Contains("before the app ended", StringComparison.Ordinal)
                || e.Message.Contains("deleted", StringComparison.OrdinalIgnoreCase)).Select(e => e.Message));
        Assert.True(File.Exists(firstHead) && File.Exists(firstTail),
            "Remove and Delete Files on the second job deleted files the first job (cleared from the queue: the user's) had saved. " + context);
        Assert.True(!own.Contains(firstHead, StringComparer.OrdinalIgnoreCase) && !own.Contains(firstTail, StringComparer.OrdinalIgnoreCase),
            "After a normal exit, the second job took the files the first job saved for its own. " + context);
        Assert.True(tailBefore.AsSpan().SequenceEqual(File.ReadAllBytes(firstTail)), "The first job's file was changed. " + context);
    }

    // ---- a normal exit while a file finished right before a crash is compared -----------------------------------------

    /// <summary>
    /// The app ended (a crash, a power cut) right after a file was moved into the job folder, before the queue saved
    /// any of its parts. The next start finds the file and keeps it as it is: its parts are downloaded only to be
    /// compared with it. When the user closes the app normally before the first compared part is in (a slow server, or
    /// other files of the job are fetched first), the start after that must still treat the file as the job's: no
    /// second copy ("name (1).ext") is downloaded, and Remove and Delete Files leaves nothing of the job behind.
    /// </summary>
    [Fact]
    public async Task NormalExitDuringTheCompareOfAFileFinishedBeforeACrash_DoesNotSaveItASecondTime()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("compared", "compared.bin", "compared.bin", Posts.RandomData(71_001, 30_000), 3);
        server.Add(posted);
        var paths = new AppPaths(temp.Combine("data"));
        Guid jobId;
        string folder, output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("compared", posted);
            jobId = job.Id;
            folder = first.JobFolder("compared");
            var done = await first.WaitFinishedAsync(jobId);
            Assert.True(done.Files.Single() is { Status: FileStatus.Completed, OutputPath: not null }, Harness.Describe(done));
            output = done.Files.Single().OutputPath!;
        }
        // The crash: the file was in the job folder, the last queue save came before any of its parts was in.
        EditStoredJob(paths, jobId, job =>
        {
            job.Status = JobStatus.Downloading;
            job.CompletedUtc = null;
            job.Message = null;
            job.PostProcessed = false;
            var file = job.Files.Single();
            file.Status = FileStatus.Queued;
            file.OutputPath = null;
            file.Error = null;
            file.FileSize = 0;
            file.FileCrc = null;
            foreach (var segment in file.Segments)
            {
                segment.State = SegmentState.Pending;
                segment.Attempts = 0;
                segment.MissingOn = null;
                segment.DecodedOffset = -1;
                segment.DecodedSize = 0;
                segment.DecodedCrc = 0;
            }
        });

        // The next start keeps the file and fetches its parts to compare them with it; the server is slow to answer, and
        // the user closes the app normally before the first part to compare is in.
        server.Options.ResponseDelayMs = 2_000;
        await using (var second = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true))
        {
            int log = server.LogCount;
            second.Manager.Start();
            await second.WaitUntilAsync(() => server.BodyRequests(log).Count > 0, what: "the first part to be fetched for the compare");
            Assert.True(second.Log.Has("before the queue saved any of its parts"),
                "The restart did not keep the file to compare it (test premise)." + Environment.NewLine + second.Log);
            await second.Manager.StopAsync();
        }
        server.Options.ResponseDelayMs = 0;
        var stored = new QueueStore(paths).Load().Single(j => j.Id == jobId);

        await using var third = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true);
        third.Manager.Start();
        var finished = await third.WaitFinishedAsync(jobId);
        string[] afterRestart = FilesIn(folder);
        string? recorded = finished.Files.Single().OutputPath;
        third.Manager.RemoveJob(jobId, deleteFiles: true);
        await third.Manager.StopAsync(); // waits for the removed job's cleanup
        string[] afterRemove = FilesIn(folder);

        string context = $"After the normal exit the stored job was {stored.Status}. {Harness.Describe(finished)}{Environment.NewLine}"
            + $"After the next start the job folder held [{string.Join(", ", afterRestart)}], after Remove and Delete Files "
            + $"[{string.Join(", ", afterRemove)}].";
        Assert.True(afterRestart.SequenceEqual(new[] { "compared.bin" }) && string.Equals(recorded, output, StringComparison.OrdinalIgnoreCase),
            "The file finished before the crash was downloaded again and saved a second time after a normal exit during its compare. " + context);
        Assert.True(afterRemove.Length == 0, "Remove and Delete Files left a file the job saved. " + context);
    }

    // ---- Remove and Delete Files: a job file that cannot be deleted -------------------------------------------------

    /// <summary>
    /// Remove and Delete Files deletes the job's files that are still the files it saved, and "a file kept is logged"
    /// (DESIGN.md; UI.md). A file the delete fails on (open in a media player that does not share delete access, or
    /// made read-only by the user) is kept, and a warning names it: the job is gone from the queue, so without one the
    /// user would believe the file deleted while it still takes its space in the download folder.
    /// </summary>
    [Fact]
    public async Task RemoveAndDeleteFiles_ReportsAJobFileItCouldNotDelete()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("in-use", "in-use.bin", "in-use.bin", Posts.RandomData(71_002, 20_000), 2);
        server.Add(posted);
        await using var h = new Harness(temp, new[] { server.Config("main", 1) });
        h.Manager.Start();
        var job = h.Enqueue("in-use", posted);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.True(done.Files.Single() is { Status: FileStatus.Completed, OutputPath: not null }, Harness.Describe(done));
        string output = done.Files.Single().OutputPath!;

        string[] afterRemove;
        int from;
        // A player has the file open (reading, sharing read access only) while the user removes the job with its files.
        using (var player = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            from = h.Log.Entries.Count;
            h.Manager.RemoveJob(job.Id, deleteFiles: true);
            await h.Manager.StopAsync(); // waits for the removed job's cleanup
            afterRemove = FilesIn(h.JobFolder("in-use"));
        }
        Assert.True(afterRemove.Contains("in-use.bin"), "The open file was deleted (test premise).");
        var said = h.Log.Entries.Skip(from)
            .Where(e => e.Level >= LogLevel.Warning && e.Message.Contains("in-use.bin", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Message).ToList();
        Assert.True(said.Count > 0,
            $"Remove and Delete Files kept \"{output}\" (it could not be deleted: another program has it open) and said nothing. "
            + $"Log after the removal:{Environment.NewLine}"
            + string.Join(Environment.NewLine, h.Log.Entries.Skip(from).Select(e => $"{e.Level} {e.Source}: {e.Message}")));
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    /// <summary>The real pipeline (native PAR2 and zip only; no external tools).</summary>
    private static PostProcessor RealPostProcessor() =>
        new(new CaptureLog(), () => new ExtractorTools(null, null));

    /// <summary>The files under <paramref name="folder"/> (relative paths), none when it is gone.</summary>
    private static string[] FilesIn(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).OrderBy(f => f, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    /// <summary>
    /// What the process leaves when it dies within the save delay after the move into the job folder: the last save came
    /// before the last <paramref name="pendingTail"/> parts of the job's only file were in (all of them: before any was).
    /// </summary>
    private static void MarkUnfinishedInStore(TempFolder temp, Guid jobId, int pendingTail)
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
        file.Status = pendingTail >= file.Segments.Count ? FileStatus.Queued : FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        if (pendingTail >= file.Segments.Count)
        {
            // Saved before any part was in: nothing was learned from the parts yet.
            file.FileSize = 0;
            file.FileCrc = null;
        }
        foreach (var segment in file.Segments.OrderBy(s => s.Number).TakeLast(pendingTail))
        {
            segment.State = SegmentState.Pending;
            segment.Attempts = 0;
            segment.MissingOn = null;
            segment.DecodedOffset = -1;
            segment.DecodedSize = 0;
            segment.DecodedCrc = 0;
        }
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    /// <summary>Loads the stored queue, edits the job and stores it again (what the next start begins with).</summary>
    private static void EditStoredJob(AppPaths paths, Guid jobId, Action<DownloadJob> edit)
    {
        var store = new QueueStore(paths);
        var stored = store.Load();
        edit(stored.Single(j => j.Id == jobId));
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    /// <summary>The data file posted in <paramref name="parts"/> parts plus its PAR2 index and one recovery volume.</summary>
    private static List<PostedFile> PostWithPar2(TempFolder temp, string id, string name, byte[] data, int parts, long slice, int recovery)
    {
        string source = temp.Combine("source-" + id);
        Directory.CreateDirectory(source);
        string path = Path.Combine(source, name);
        File.WriteAllBytes(path, data);
        var written = Par2Creator.Create(new[] { path }, Path.Combine(source, Path.GetFileNameWithoutExtension(name)), slice, recovery, 1);
        var result = new List<PostedFile> { Posts.YEncFile(id, name, name, data, parts) };
        foreach (string par2 in written)
        {
            string fileName = Path.GetFileName(par2);
            result.Add(Posts.YEncFile($"{id}-{fileName}", fileName, fileName, File.ReadAllBytes(par2), 1));
        }
        return result;
    }
}
