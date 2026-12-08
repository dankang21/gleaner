using System.IO.Compression;
using System.Text;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing and the queue around it when a job is post-processed again: a nested archive and
/// DeleteArchivesAfterExtract, a pick of a post set's file that its PAR2 data does not describe, post-processing that runs
/// again after the job's archives were deleted, an extraction stopped at a nested archive, and a stop during extraction
/// after PAR2 repaired an obfuscated file.
/// </summary>
public sealed class PostProcessorRunAgainTests
{
    private static PostProcessor Create() => new(new ListLog(), () => new ExtractorTools(null, null));

    private static byte[] ZipBytes(params (string Name, byte[] Data)[] entries)
    {
        using var work = new TempDir();
        string path = work.PathOf("made.zip");
        TestData.MakeZip(path, CompressionLevel.NoCompression, entries);
        return File.ReadAllBytes(path);
    }

    /// <summary>Moves the recovery volumes of a PAR2 set out of the folder ("held back" on the server); returns their names.</summary>
    private static List<string> HoldBack(IEnumerable<string> volumes, TempDir server)
    {
        var held = new List<string>();
        foreach (string volume in volumes)
        {
            File.Move(volume, server.PathOf(Path.GetFileName(volume)));
            held.Add(Path.GetFileName(volume));
        }
        return held;
    }

    private static PostedFile Post(string id, string path, int parts)
    {
        string name = Path.GetFileName(path);
        return Posts.YEncFile($"{id}-{name}", name, name, File.ReadAllBytes(path), parts);
    }

    // ---- a nested archive and DeleteArchivesAfterExtract ----------------------------------------------------------------

    [Fact]
    public async Task DeleteArchivesAfterExtract_AlsoDeletesTheNestedArchiveItExtracted()
    {
        using var dir = new TempDir();
        string outer = dir.PathOf("outer.zip");
        TestData.MakeZip(outer, CompressionLevel.NoCompression, ("inner.zip", ZipBytes(("a.txt", TestData.Random(5_000, 201)))));

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [outer], DeleteArchivesAfterExtract = true }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.True(File.Exists(dir.PathOf("a.txt")), result.Summary);
        Assert.False(File.Exists(outer), result.Summary);
        Assert.False(File.Exists(dir.PathOf("inner.zip")),
            $"inner.zip was extracted (\"{result.Summary}\") but kept; the folder holds: {string.Join(", ", dir.Names())}");
    }

    // ---- a pick of a file that the set's PAR2 data does not describe ----------------------------------------------------

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    public async Task NfoOfAPostSetPickedAlone_WithTheSetsPar2AddedAutomatically_NeitherFailsNorFetchesRecoveryForTheWholeSet(int recovery)
    {
        using var dir = new TempDir();
        using var server = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [4096, 4096, 4096], 1024, recovery, volumes: 2);
        foreach (string file in data) File.Delete(file); // the set's data files were not picked
        List<string> held = HoldBack(par2.Skip(1), server);
        string nfo = dir.Write("set.nfo", Encoding.ASCII.GetBytes("Release notes"));

        // What the queue asks for after "download" of the set's .nfo: AutoAddPar2ForSets added the set's PAR2 index (and
        // its volumes, held back) to the job.
        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [nfo, par2[0]],
            RecoveryBlocksOnServer = held.Sum(PostProcessor.RecoveryBlocksFromName),
            HeldBackVolumes = held,
        }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success && result.VolumesToFetch.Count == 0,
            $"{result.Outcome}: {result.Summary}; volumes to fetch: [{string.Join(", ", result.VolumesToFetch)}]");
        Assert.Equal(new[] { "set.nfo", "set.par2" }, dir.Names());
    }

    // ---- post-processing that runs again after the job's archives were deleted ------------------------------------------

    [Fact]
    public async Task RunAgainAfterTheJobsArchiveWasDeletedAfterExtraction_NeitherFailsNorAsksForBlocks()
    {
        using var dir = new TempDir();
        using var server = new TempDir();
        string zip = dir.PathOf("release.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("movie.bin", TestData.Random(20_000, 204)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], dir.PathOf("release"), 1024, 4, volumes: 2);
        List<string> held = HoldBack(par2.Skip(1), server);
        int onServer = held.Sum(PostProcessor.RecoveryBlocksFromName);
        PostProcessor processor = Create();

        PostProcessResult first = await processor.ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [zip, par2[0]],
            DeleteArchivesAfterExtract = true,
            RecoveryBlocksOnServer = onServer,
            HeldBackVolumes = held,
        }, null, CancellationToken.None);
        Assert.True(first.Outcome == PostProcessOutcome.Success, first.Summary);
        Assert.False(File.Exists(zip));

        // A file of the same post set is added to the finished job: the queue runs post-processing again with every file
        // of the job (the deleted archive among them) and the archives extracted before.
        string nfo = dir.Write("release.nfo", Encoding.ASCII.GetBytes("Release notes"));
        PostProcessResult again = await processor.ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [zip, par2[0], nfo],
            DeleteArchivesAfterExtract = true,
            RecoveryBlocksOnServer = onServer,
            HeldBackVolumes = held,
            AlreadyExtracted = first.ExtractedArchives,
        }, null, CancellationToken.None);

        Assert.True(again.Outcome == PostProcessOutcome.Success && again.VolumesToFetch.Count == 0,
            $"{again.Outcome}: {again.Summary}; volumes to fetch: [{string.Join(", ", again.VolumesToFetch)}]");
        Assert.False(File.Exists(zip));
    }

    [Fact]
    public async Task FileAddedToAFinishedJobWhoseArchiveWasDeletedAfterExtraction_LeavesTheJobCompleted()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        string zip = made.PathOf("release.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("movie.bin", TestData.Random(30_000, 205)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], made.PathOf("release"), 1024, 4, volumes: 2);
        var posted = new List<PostedFile> { Post("added", zip, 3) };
        foreach (string file in par2) posted.Add(Post("added", file, 1));
        PostedFile nfo = Posts.YEncFile("added-nfo", "release.nfo", "release.nfo", Encoding.ASCII.GetBytes("Release notes for the release."), 1);
        await using var server = new TestServer();
        foreach (PostedFile file in posted) server.Add(file);
        server.Add(nfo);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: Create(),
            configure: s => s.DeleteArchivesAfterExtract = true);
        h.Manager.Start();

        DownloadJob job = h.Enqueue("release", posted.ToArray());
        DownloadJobSnapshot first = await h.WaitFinishedAsync(job.Id);
        string folder = h.JobFolder("release");
        Assert.True(first.Status == JobStatus.Completed, Harness.Describe(first));
        Assert.True(File.Exists(Path.Combine(folder, "movie.bin")), Harness.Describe(first));
        Assert.False(File.Exists(Path.Combine(folder, "release.zip")), Harness.Describe(first));

        // Later the release's .nfo (another file of the same post set) is added to the finished job.
        Assert.True(h.Manager.AddFiles(job.Id, new[] { nfo.ToDownloadFile() }));
        DownloadJobSnapshot second = await h.WaitFinishedAsync(job.Id);

        Assert.True(second.Status == JobStatus.Completed, Harness.Describe(second));
        Assert.False(File.Exists(Path.Combine(folder, "release.zip")), "the deleted archive was rebuilt");
    }

    // ---- an extraction stopped at a nested archive ----------------------------------------------------------------------

    [Fact]
    public async Task ExtractionStoppedAtTheNestedArchive_ExtractsItWhenPostProcessingRunsAgain()
    {
        using var dir = new TempDir();
        string outer = dir.PathOf("outer.zip");
        TestData.MakeZip(outer, CompressionLevel.NoCompression,
            ("inner.zip", ZipBytes(("a.txt", TestData.Random(5_000, 202)))), ("readme.txt", TestData.Random(300, 203)));
        var request = new PostProcessRequest { Folder = dir.Root, Files = [outer] };
        using var cts = new CancellationTokenSource();
        var stopAtNested = new OnReport<string>(s =>
        {
            if (s == "Extracting inner.zip") cts.Cancel(); // Stop (or exit) while the nested archive is being extracted
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create().ProcessAsync(request, stopAtNested, cts.Token));
        Assert.True(File.Exists(dir.PathOf("inner.zip")), "the outer archive was extracted before the stop");
        Assert.False(File.Exists(dir.PathOf("a.txt")));

        // A cancelled run reports nothing (the queue records no extracted archive): post-processing simply runs again.
        PostProcessResult again = await Create().ProcessAsync(request, null, CancellationToken.None);

        Assert.True(again.Outcome == PostProcessOutcome.Success, again.Summary);
        Assert.True(File.Exists(dir.PathOf("a.txt")),
            $"inner.zip was never extracted (\"{again.Summary}\"); the folder holds: {string.Join(", ", dir.Names())}");
    }

    [Fact]
    public async Task NestedArchiveThatCouldNotBeExtracted_IsExtractedWhenTheJobIsPostProcessedAgain()
    {
        using var dir = new TempDir();
        string outer = dir.PathOf("outer.zip");
        TestData.MakeZip(outer, CompressionLevel.NoCompression, ("inner.7z", TestData.Random(2_000, 207)), ("readme.txt", TestData.Random(300, 208)));
        var request = new PostProcessRequest { Folder = dir.Root, Files = [outer] };

        // No 7-Zip yet: the outer zip is extracted natively, the 7z archive inside it cannot be.
        PostProcessResult first = await new PostProcessor(new ListLog(), () => new ExtractorTools(null, null))
            .ProcessAsync(request, null, CancellationToken.None);
        Assert.Equal(PostProcessOutcome.Failed, first.Outcome);
        Assert.Contains("inner.7z", first.Summary, StringComparison.Ordinal);

        // The user installs 7-Zip (here cmd.exe, which exits with 0) as the message says and runs post-processing again
        // (ReprocessJob, or Retry of a job with nothing to download): the queue passes the archives the first run extracted.
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        PostProcessResult again = await new PostProcessor(new ListLog(), () => new ExtractorTools(cmd, null)).ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [outer], AlreadyExtracted = first.ExtractedArchives }, null, CancellationToken.None);

        Assert.True(again.ExtractedArchives.Contains(dir.PathOf("inner.7z"), StringComparer.OrdinalIgnoreCase),
            $"{again.Outcome}: \"{again.Summary}\" without trying inner.7z again (the first run said \"{first.Summary}\")");
    }

    // ---- what a crash during a repair leaves behind ----------------------------------------------------------------------

    [Fact]
    public async Task RepairInterruptedByACrash_ItsPreallocatedTempFileIsRemovedWhenTheJobIsPostProcessedAgain()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 20_000], 1024, recovery: 24);
        byte[] second = File.ReadAllBytes(data[1]);
        File.Delete(data[1]); // could not be downloaded: PAR2 rebuilds it
        // The process died while rebuilding it: the temporary file of that run (created at full size) is still there.
        string leftover = dir.Write("file1.bin" + Par2Repairer.TempSuffix, new byte[20_000]);

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [data[0], .. par2], FailedFiles = ["file1.bin"] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(second, File.ReadAllBytes(data[1]));
        Assert.False(File.Exists(leftover), $"left behind for good: [{string.Join(", ", dir.Names())}]");
    }

    // ---- a stop during extraction after PAR2 repaired an obfuscated file -------------------------------------------------

    /// <summary>Runs the real post-processor and runs <see cref="Act"/> the first time a status starts with the prefix.</summary>
    private sealed class ActOnFirstStatus(IPostProcessor inner, string prefix) : IPostProcessor
    {
        private int _calls;
        private int _acted;
        private volatile Task? _acting;

        public Func<Task>? Act { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        /// <summary>The task <see cref="Act"/> returned; null until the status was seen.</summary>
        public Task? Acting => _acting;

        public Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            var watched = new OnReport<string>(s =>
            {
                status?.Report(s);
                if (s.StartsWith(prefix, StringComparison.Ordinal) && Interlocked.Exchange(ref _acted, 1) == 0) _acting = Act!();
            });
            return inner.ProcessAsync(request, watched, ct);
        }
    }

    [Fact]
    public async Task StopDuringExtraction_AfterPar2RepairedAnObfuscatedFile_TheJobEndsCompletedAndTheQueueFindsTheFile()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        string zip = made.PathOf("release.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("movie.bin", TestData.Random(30_000, 206)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], made.PathOf("release"), 1024, 16); // index + vol00+16
        // An obfuscated post of release.zip; one of its articles is gone from the server, so it is Damaged.
        PostedFile obfuscated = Posts.YEncFile("stopped-data", "a8f3e1c9d27b", "a8f3e1c9d27b", File.ReadAllBytes(zip), 3);
        var posted = new List<PostedFile> { obfuscated };
        foreach (string file in par2) posted.Add(Post("stopped", file, 1));
        await using var server = new TestServer();
        server.Add(obfuscated, p => p != obfuscated.Parts[1]);
        foreach (PostedFile file in posted.Skip(1)) server.Add(file);
        var stopper = new ActOnFirstStatus(Create(), "Extracting");
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: stopper);
        stopper.Act = () => h.Manager.StopAsync();
        h.Manager.Start();

        // Post-processing asks for the held-back volume, repairs the damaged copy under its PAR2 name (deleting the
        // obfuscated copy), starts extracting, and the user stops (or quits) right then.
        DownloadJob job = h.Enqueue("obfuscated", posted.ToArray());
        await h.WaitUntilAsync(() => stopper.Acting is not null, what: "the extraction to start");
        await stopper.Acting!;
        string folder = h.JobFolder("obfuscated");
        Assert.True(File.Exists(Path.Combine(folder, "release.zip")), Harness.Describe(h.Job(job.Id)));
        Assert.False(File.Exists(Path.Combine(folder, "a8f3e1c9d27b")), Harness.Describe(h.Job(job.Id)));
        Assert.False(h.Job(job.Id)!.IsFinished, Harness.Describe(h.Job(job.Id)));

        h.Manager.Start(); // the next start post-processes the job again
        DownloadJobSnapshot done = await h.WaitFinishedAsync(job.Id);

        Assert.True(File.Exists(Path.Combine(folder, "movie.bin")), Harness.Describe(done));
        DownloadFileSnapshot data = done.Files[0];
        Assert.True(done.Status == JobStatus.Completed && data.Status == FileStatus.Completed
                && data.OutputPath is not null && File.Exists(data.OutputPath),
            $"PAR2 repaired the file before the stop, yet: {Harness.Describe(done)}");
    }

    [Fact]
    public async Task JobRemovedWithItsFilesDuringExtraction_AfterPar2RenamedAnObfuscatedFile_LeavesNothingBehind()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        string zip = made.PathOf("release.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("movie.bin", TestData.Random(30_000, 209)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], made.PathOf("release"), 1024, 2);
        PostedFile obfuscated = Posts.YEncFile("removed-data", "c0ffee1234ab", "c0ffee1234ab", File.ReadAllBytes(zip), 3);
        PostedFile index = Post("removed", par2[0], 1);
        await using var server = new TestServer();
        server.Add(obfuscated);
        server.Add(index);
        var remover = new ActOnFirstStatus(Create(), "Extracting");
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: remover);
        // The user removes the job with "delete files" while it is being extracted (PAR2 already renamed the obfuscated file).
        remover.Act = () =>
        {
            h.Manager.RemoveJob(h.Manager.GetSnapshot().Single(j => j.Name == "removed").Id, deleteFiles: true);
            return Task.CompletedTask;
        };
        h.Manager.Start();

        h.Enqueue("removed", obfuscated, index);
        await h.WaitUntilAsync(() => remover.Acting is not null, what: "the extraction to start");
        string folder = h.JobFolder("removed");
        await h.WaitUntilAsync(() => !File.Exists(Path.Combine(folder, "release.par2")), what: "the removed job's files to be deleted");

        string[] left;
        try
        {
            left = Directory.GetFiles(folder).Select(p => Path.GetFileName(p)).ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            left = []; // the cleanup removes the job folder once it is empty, also while this looks
        }
        Assert.True(left.Length == 0, $"\"Remove and delete files\" left [{string.Join(", ", left)}] in {folder}");
    }

    // ---- what PAR2 rebuilt in a run whose result the queue does not apply -----------------------------------------------

    [Fact]
    public async Task FileRebuiltByPar2WhileAnotherFileOfTheSetJoinedTheJob_EndsCompleted()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        string a1 = made.Write("a1.bin", TestData.Random(20_000, 210));
        string a2 = made.Write("a2.bin", TestData.Random(20_000, 211));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([a1, a2], made.PathOf("a"), 1024, 24); // a.par2 + a.vol00+24.par2
        PostedFile lost = Post("rebuilt", a2, 2); // none of its articles is on the server: it cannot be downloaded
        var posted = new List<PostedFile> { Post("rebuilt", a1, 2), lost };
        foreach (string file in par2) posted.Add(Post("rebuilt", file, 1));
        PostedFile nfo = Posts.YEncFile("rebuilt-nfo", "a.nfo", "a.nfo", Encoding.ASCII.GetBytes("Release notes"), 1);
        await using var server = new TestServer();
        foreach (PostedFile file in posted.Where(f => f != lost)) server.Add(file);
        server.Add(nfo);
        var adder = new ActOnFirstStatus(Create(), "Repairing");
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: adder);
        // While PAR2 rebuilds a2.bin (after the held-back volume came), the user picks the set's .nfo: it joins the job.
        adder.Act = () =>
        {
            h.Manager.AddFiles(h.Manager.GetSnapshot().Single(j => j.Name == "rebuilt").Id, new[] { nfo.ToDownloadFile() });
            return Task.CompletedTask;
        };
        h.Manager.Start();

        DownloadJob job = h.Enqueue("rebuilt", posted.ToArray());
        DownloadJobSnapshot done = await h.WaitFinishedAsync(job.Id);

        Assert.True(adder.Acting is not null, Harness.Describe(done));
        Assert.Equal(File.ReadAllBytes(a2), File.ReadAllBytes(Path.Combine(h.JobFolder("rebuilt"), "a2.bin")));
        Assert.True(done.Status == JobStatus.Completed && done.Files[1].Status == FileStatus.Completed,
            $"PAR2 rebuilt a2.bin, yet: {Harness.Describe(done)}");
    }
}
