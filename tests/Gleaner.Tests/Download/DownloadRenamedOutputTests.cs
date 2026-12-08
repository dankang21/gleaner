using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// Files that PAR2 or post-processing rebuilt or renamed, followed through a retry, a removal and a stop; also a
/// damaged recovery volume of a repaired job, and files finished right before a crash (saved under a unique name, or in
/// use at the next start).
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadRenamedOutputTests
{
    // ---- PAR2 rebuilt a file of an obfuscated post that could not be downloaded ------------------------------

    [Fact]
    public async Task ObfuscatedFileThatPar2RebuiltAfterItCouldNotBeDownloadedIsCompleted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        string source = temp.Combine("source-ro-obf");
        Directory.CreateDirectory(source);
        byte[] first = Posts.RandomData(9101, 40_000);
        byte[] second = Posts.RandomData(9102, 40_000);
        string firstPath = Path.Combine(source, "movie.cd1.bin");
        string secondPath = Path.Combine(source, "movie.cd2.bin");
        File.WriteAllBytes(firstPath, first);
        File.WriteAllBytes(secondPath, second);
        var par2 = Par2Creator.Create(new[] { firstPath, secondPath }, Path.Combine(source, "movie"), 4096, 12, 1);

        // The uploader hid the real names of the data files (subject and yEnc name); the PAR2 files carry them.
        var a = Posts.YEncFile("ro-obf-a", "a8f3e1c9d2b7.bin", "a8f3e1c9d2b7.bin", first, 4);
        var b = Posts.YEncFile("ro-obf-b", "f0e9d8c7b6a5.bin", "f0e9d8c7b6a5.bin", second, 4);
        var par2Posts = par2.Select(p => Posts.YEncFile("ro-obf-" + Path.GetFileName(p), Path.GetFileName(p), Path.GetFileName(p),
            File.ReadAllBytes(p), 1)).ToList();
        server.Add(a);
        foreach (var p in par2Posts) server.Add(p);
        // b is not on the server at all: PAR2 has to rebuild it.
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Manager.Enqueue("ro-obf", new[] { a, b }.Concat(par2Posts).Select(f => f.ToDownloadFile()).ToList(), h.JobFolder("ro-obf"));
        var done = await h.WaitFinishedAsync(job.Id, 60_000);

        FileAssert.Content(second, Path.Combine(done.Folder, "movie.cd2.bin")); // PAR2 did rebuild the missing file
        var lost = done.Files.Single(f => f.FileName == "f0e9d8c7b6a5.bin");
        Assert.True(lost.Status == FileStatus.Completed && done.Status == JobStatus.Completed,
            "PAR2 rebuilt the file that could not be downloaded (movie.cd2.bin, byte for byte), yet the queue still reports it "
            + $"lost: {Harness.Describe(done)}");
    }

    // ---- a damaged PAR2 volume of a job whose data PAR2 verified ------------------------------------------

    [Fact]
    public async Task DamagedRecoveryVolumeDoesNotKeepARepairedJobFromCompleting()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var set = PostWithPar2(temp, "ro-vol", "show.bin", Posts.RandomData(9201, 40_000), parts: 4, slice: 4096, recovery: 8, volumes: 1,
            par2Parts: 4);
        var data = set.Single(f => f.SubjectName == "show.bin");
        var volume = set.Single(f => DownloadFile.IsPar2VolumeName(f.SubjectName));
        // One article of the data file and one of the recovery volume never made it to the server (a typical incomplete
        // post); the volume's other packets still hold more recovery blocks than the data needs.
        foreach (var file in set)
        {
            if (file == data) server.Add(file, p => p != data.Parts[1]);
            else if (file == volume) server.Add(file, p => p != volume.Parts[1]);
            else server.Add(file);
        }
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: RealPostProcessor());
        h.Manager.Start();

        var job = h.Manager.Enqueue("ro-vol", set.Select(f => f.ToDownloadFile()).ToList(), h.JobFolder("ro-vol"));
        var done = await h.WaitFinishedAsync(job.Id, 60_000);

        var repaired = done.Files.Single(f => f.FileName == "show.bin");
        Assert.Equal(FileStatus.Completed, repaired.Status);
        FileAssert.Content(data.Data, repaired.OutputPath); // PAR2 rebuilt the data file
        Assert.True(done.Status == JobStatus.Completed,
            "Every data file of the job was verified (and repaired) by PAR2, yet the job does not complete cleanly because the "
            + $"recovery volume it took the blocks from lost an article: {Harness.Describe(done)}");
    }

    // ---- a retried file that post-processing had renamed, then the job is removed (files kept) ---------------

    [Fact]
    public async Task RemovingAJobWhoseRetryTookBackARenamedFileKeepsItUnderTheNameTheUserHad()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("ro-ren", "a8f3e1c9.bin", "a8f3e1c9.bin", Posts.RandomData(9301, 40_000), 4);
        server.Add(posted, p => p != posted.Parts[2]);
        string? real = null;
        var post = new FakePostProcessor((request, call) =>
        {
            if (call > 1) return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" };
            string from = request.Files.Single();
            real = Path.Combine(request.Folder, "movie.mkv");
            File.Move(from, real); // PAR2 gave the obfuscated file its real name
            return new PostProcessResult
            {
                Outcome = PostProcessOutcome.Success,
                Summary = "Renamed 1 file",
                MovedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [from] = real },
            };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ro-ren", posted);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        Assert.NotNull(real);
        Assert.Equal(real, damaged.Files[0].OutputPath);
        byte[] downloaded = File.ReadAllBytes(real!);

        // The user retries the damaged job (the queue is paused), then removes it and keeps its files.
        h.Manager.PauseJob(job.Id);
        h.Manager.RetryJob(job.Id);
        await h.WaitJobAsync(job.Id, j => j.Files[0].OutputPath is null, what: "the retry to take the data back");
        h.Manager.RemoveJob(job.Id, deleteFiles: false);

        string folder = h.JobFolder("ro-ren");
        await h.WaitUntilAsync(() => !Directory.Exists(Path.Combine(folder, "_incomplete")), 10_000, "the removed job's cleanup");
        string[] left = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).ToArray() : Array.Empty<string>();
        Assert.True(File.Exists(real) && File.ReadAllBytes(real!).AsSpan().SequenceEqual(downloaded),
            "Before the retry the user had the data as movie.mkv (the name post-processing restored); after removing the job "
            + $"without deleting its files the job folder holds [{string.Join(", ", left)}]");
    }

    // ---- "remove and delete files" while post-processing (which had already renamed files) runs ------------

    [Fact]
    public async Task FilesRenamedByPostProcessingAreDeletedWhenTheJobIsRemovedWhileItRuns()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("ro-rmpp", "b7c1d9e3.bin", "b7c1d9e3.bin", Posts.RandomData(9501, 40_000), 4);
        server.Add(posted);
        var post = new RenameThenWorkPostProcessor("movie.mkv");
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ro-rmpp", posted);
        string renamed = await post.Renamed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(File.Exists(renamed));
        // Post-processing gave the obfuscated file its real name and is still busy (repairing, extracting) when the user
        // removes the job together with its files.
        h.Manager.RemoveJob(job.Id, deleteFiles: true);

        await PollAsync(() => post.Cancelled && !File.Exists(renamed), 5_000);
        string folder = h.JobFolder("ro-rmpp");
        string[] left = Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)).ToArray()
            : Array.Empty<string>();
        Assert.True(post.Cancelled, "post-processing was not cancelled by the removal");
        Assert.True(!File.Exists(renamed),
            "The job was removed with \"delete files\" while post-processing ran; the file it had already renamed is left in the "
            + $"job folder: [{string.Join(", ", left)}]");
    }

    [Fact]
    public async Task OutputRenamedByPostProcessingIsFollowedWhenAStopInterruptsIt()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("ro-stop", "c4d2e8f1.bin", "c4d2e8f1.bin", Posts.RandomData(9511, 40_000), 4);
        server.Add(posted);
        var post = new RenameThenWorkPostProcessor("movie.mkv");
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("ro-stop", posted);
        string renamed = await post.Renamed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The app is closed (or downloading stopped) while post-processing is busy after giving the file its real name;
        // post-processing runs again after the next start.
        await h.Manager.StopAsync();
        Assert.True(post.Cancelled, "post-processing was not cancelled by Stop");
        h.Manager.Start();
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.True(File.Exists(renamed));
        string? output = done.Files[0].OutputPath;
        Assert.True(output is not null && File.Exists(output),
            $"The file is {renamed} on disk, but after the interrupted post-processing the queue points to \"{output}\", which "
            + $"does not exist (\"delete files\" and the queue's file actions miss the real file): {Harness.Describe(done)}");
    }

    // ---- a crash right after a file was saved under a unique name (its name was taken) --------------------

    [Fact]
    public async Task CrashRightAfterAFileWasSavedUnderAUniqueNameDoesNotDownloadItAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("ro-uniq", "ro-uniq.bin", "ro-uniq.bin", Posts.RandomData(9601, 40_000), 4);
        server.Add(post);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            // Another download left a file of that name in the folder: this one is saved under a unique name.
            Directory.CreateDirectory(first.JobFolder("ro-uniq"));
            File.WriteAllBytes(Path.Combine(first.JobFolder("ro-uniq"), "ro-uniq.bin"), Posts.RandomData(9602, 40_000));
            first.Manager.Start();
            var job = first.Enqueue("ro-uniq", post);
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.Equal(FileStatus.Completed, done.Files[0].Status);
            output = done.Files[0].OutputPath!;
            Assert.NotEqual("ro-uniq.bin", Path.GetFileName(output));
            jobId = job.Id;
        }

        // What the process leaves when it dies within the save delay after the move into the job folder.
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
        var finished = await second.WaitFinishedAsync(jobId);

        var refetched = server.BodyRequests(boundary);
        string[] files = Directory.GetFiles(second.JobFolder("ro-uniq")).Select(f => Path.GetFileName(f))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(refetched.Count == 0 && files.Length == 2,
            $"{Path.GetFileName(output)} was finished right before the crash, yet the restart fetched {refetched.Count} of its 4 "
            + $"segments again and the folder holds [{string.Join(", ", files)}]: {Harness.Describe(finished)}");
    }

    // ---- a file finished right before a crash whose output is in use at the next start ----------------------

    [Fact]
    public async Task FileFinishedBeforeACrashIsNotMarkedDamagedWhenItsOutputIsInUseAtTheNextStart()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("ro-lock", "ro-lock.bin", "ro-lock.bin", Posts.RandomData(9401, 40_000), 4);
        server.Add(post);
        Guid jobId;
        string output;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true))
        {
            first.Manager.Start();
            var job = first.Enqueue("ro-lock", post);
            var done = await first.WaitFinishedAsync(job.Id);
            Assert.Equal(FileStatus.Completed, done.Files[0].Status);
            jobId = job.Id;
            output = done.Files[0].OutputPath!;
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

        DownloadJobSnapshot finished;
        // The user opened the finished file (a media player, without delete sharing) before the app was started again.
        using (var player = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
            second.Manager.Start();
            finished = await second.WaitFinishedAsync(jobId);
        }

        FileAssert.Content(post.Data, output);
        Assert.True(finished.Files[0].Status == FileStatus.Completed && finished.Status == JobStatus.Completed,
            "Every segment of ro-lock.bin is Done and the file in the job folder is complete, yet after the restart it is "
            + $"reported as: {Harness.Describe(finished)}");
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    /// <summary>
    /// Post-processing as the real pipeline does it for an obfuscated post: PAR2 restores the file's real name first, then
    /// the long part (repair, extraction) runs; cancellation throws (as <see cref="PostProcessor"/> does).
    /// </summary>
    private sealed class RenameThenWorkPostProcessor : IPostProcessor
    {
        private readonly string _realName;
        private int _cancelled;

        public RenameThenWorkPostProcessor(string realName) => _realName = realName;

        public TaskCompletionSource<string> Renamed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Cancelled => Volatile.Read(ref _cancelled) != 0;

        public async Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct)
        {
            // Run again after the interruption: the real name is in place already, nothing more to do.
            if (Renamed.Task.IsCompleted) return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" };
            string from = request.Files.Single();
            string to = Path.Combine(request.Folder, _realName);
            File.Move(from, to);
            Renamed.TrySetResult(to);
            status?.Report("Repairing 1 block");
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _cancelled, 1);
                throw;
            }
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired 1 block" };
        }
    }

    private static async Task PollAsync(Func<bool> condition, int timeoutMs)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < timeoutMs) await Task.Delay(20);
    }

    /// <summary>The real pipeline (native PAR2 and zip only; no external tools).</summary>
    private static PostProcessor RealPostProcessor() =>
        new(new CaptureLog(), () => new ExtractorTools(null, null));

    /// <summary>The data file posted in <paramref name="parts"/> parts plus its PAR2 index and volumes (<paramref name="par2Parts"/> parts each, at most).</summary>
    private static List<PostedFile> PostWithPar2(TempFolder temp, string id, string name, byte[] data, int parts, long slice, int recovery,
        int volumes, int par2Parts)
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
            byte[] bytes = File.ReadAllBytes(par2);
            int count = DownloadFile.IsPar2VolumeName(fileName) ? Math.Min(par2Parts, bytes.Length) : 1;
            result.Add(Posts.YEncFile($"{id}-{fileName}", fileName, fileName, bytes, count));
        }
        return result;
    }
}
