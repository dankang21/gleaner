using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Jobs with "Delete PAR2 files after success" on, end to end through the queue: Post-process Again of a job whose PAR2
/// files were deleted after success downloads nothing, a run that finds the PAR2 files gone fetches a held-back recovery
/// volume only for a damaged or missing file, and the ordinary flows (a PAR2 index that could not be downloaded, an
/// obfuscated release, extra files next to a set) still verify and repair.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class PostProcessorDeletedPar2FilesTests
{
    private const string NotVerifiedAgain = "PAR2 files gone, not verified again";

    private static PostProcessor Create(ListLog? log = null) =>
        new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static string Listing(string folder) =>
        Directory.Exists(folder)
            ? string.Join(", ", Directory.GetFiles(folder).Select(f => $"{Path.GetFileName(f)} ({new FileInfo(f).Length} bytes)")
                .Order(StringComparer.OrdinalIgnoreCase))
            : "(no folder)";

    private static string State(string folder, PostProcessResult result, ListLog log) =>
        $"{result.Outcome}: \"{result.Summary}\"; volumes to fetch: [{string.Join(", ", result.VolumesToFetch)}]; the folder holds: " +
        $"{Listing(folder)}{Environment.NewLine}{log.Text}";

    private static string JobState(DownloadJobSnapshot job, string folder, ListLog log) =>
        $"{Harness.Describe(job)}{Environment.NewLine}the folder holds: {Listing(folder)}{Environment.NewLine}post-processing log:{Environment.NewLine}{log.Text}";

    /// <summary>How many post-processing runs the log shows (each starts with "Post-processing &lt;folder&gt;").</summary>
    private static int Runs(ListLog log) => log.Entries.Count(e => e.Message.StartsWith("Post-processing ", StringComparison.Ordinal));

    /// <summary>Runs the job's "Post-process Again" command and waits until that run (and whatever it started) is finished.</summary>
    private static async Task<DownloadJobSnapshot> PostProcessAgainAsync(Harness h, Guid id, ListLog log)
    {
        int runs = Runs(log);
        h.Manager.ReprocessJob(id);
        await h.WaitUntilAsync(() => Runs(log) > runs && h.Job(id) is { IsFinished: true }, 60_000, "Post-process Again to finish");
        return h.Job(id)!;
    }

    private static PostedFile Post(string id, string name, byte[] data, int parts) => Posts.YEncFile(id, name, name, data, parts);

    private static PostedFile PostOf(string id, string path) => Posts.YEncFile(id, Path.GetFileName(path), Path.GetFileName(path), File.ReadAllBytes(path), 1);

    /// <summary>
    /// A release of three data files with an index and two recovery volumes ("rel.vol00+01.par2", "rel.vol01+07.par2"),
    /// posted to a loopback server; <paramref name="missingArticle"/> leaves out the second article of rel.part2.bin.
    /// </summary>
    private static async Task<(byte[][] Data, PostedFile[] Files)> PostReleaseAsync(TestServer server, TempDir made, string id, bool missingArticle)
    {
        byte[][] data = [Posts.RandomData(7_001, 200_000), Posts.RandomData(7_002, 200_000), Posts.RandomData(7_003, 120_000)];
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync(
            [made.Write("rel.part1.bin", data[0]), made.Write("rel.part2.bin", data[1]), made.Write("rel.part3.bin", data[2])], made.PathOf("rel"),
            16_384, 8, 2);
        var f1 = Post(id + "a", "rel.part1.bin", data[0], 4);
        var f2 = Post(id + "b", "rel.part2.bin", data[1], 4);
        var f3 = Post(id + "c", "rel.part3.bin", data[2], 3);
        server.Add(f1);
        if (missingArticle) server.Add(f2, p => p != f2.Parts[1]);
        else server.Add(f2);
        server.Add(f3);
        var posts = par2.Select((p, i) => PostOf(id + "p" + i, p)).ToArray();
        foreach (var p in posts) server.Add(p);
        return (data, [f1, f2, f3, .. posts]);
    }

    // ---- Post-process Again after "Delete PAR2 files after success" downloads nothing ----------------------------------------

    [Fact]
    public async Task PostProcessAgain_OfAnOrdinaryJobWhosePar2FilesWereDeletedAfterSuccess_DownloadsNothing()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        await using var server = new TestServer();
        (byte[][] data, PostedFile[] files) = await PostReleaseAsync(server, made, "verified-", missingArticle: false);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeletePar2AfterSuccess = true);
        h.Manager.Start();
        string folder = h.JobFolder("rel");

        var job = h.Enqueue("rel", files);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        string state = JobState(done, folder, log);
        // Nothing was damaged: both recovery volumes stayed on the server, the index verified the data and was deleted.
        Assert.True(done.Status == JobStatus.Completed && done.Message is { } first && first.StartsWith("PAR2 OK", StringComparison.Ordinal), state);
        Assert.True(Directory.GetFiles(folder).Length == 3, state);
        int requests = server.BodyRequests().Count;

        var again = await PostProcessAgainAsync(h, job.Id, log);
        state = JobState(again, folder, log);
        List<string> fetched = server.BodyRequests().Skip(requests).ToList();
        Assert.True(fetched.Count == 0,
            $"Post-process Again of a verified job downloaded {fetched.Count} article(s) [{string.Join(", ", fetched)}]:{Environment.NewLine}{state}");
        Assert.Equal(JobStatus.Completed, again.Status);
        for (int i = 0; i < 3; i++) FileAssert.Content(data[i], Path.Combine(folder, $"rel.part{i + 1}.bin"));
    }

    [Fact]
    public async Task PostProcessAgain_AfterARepairThatDeletedThePar2Files_DownloadsNothing_AndSaysItVerifiedNothing()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        await using var server = new TestServer();
        (byte[][] data, PostedFile[] files) = await PostReleaseAsync(server, made, "repaired-", missingArticle: true);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeletePar2AfterSuccess = true);
        h.Manager.Start();
        string folder = h.JobFolder("rel");

        var job = h.Enqueue("rel", files);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        string state = JobState(done, folder, log);
        // rel.vol01+07.par2 was fetched for the repair; rel.vol00+01.par2 stayed on the server.
        Assert.True(done.Status == JobStatus.Completed, state);
        FileAssert.Content(data[1], Path.Combine(folder, "rel.part2.bin"));
        Assert.True(Directory.GetFiles(folder).Length == 3, state);
        string? message = done.Message;
        int requests = server.BodyRequests().Count;

        var again = await PostProcessAgainAsync(h, job.Id, log);
        state = JobState(again, folder, log);
        List<string> fetched = server.BodyRequests().Skip(requests).ToList();
        Assert.True(fetched.Count == 0,
            $"Post-process Again of a repaired job downloaded {fetched.Count} article(s) [{string.Join(", ", fetched)}]; the message was " +
            $"\"{message}\":{Environment.NewLine}{state}");
        // The job's message tells what its latest run did (the queue replaces it on every run): this run verified and
        // repaired nothing, so it claims neither.
        Assert.True(again.Status == JobStatus.Completed && again.Message == NotVerifiedAgain, state);
        FileAssert.Content(data[1], Path.Combine(folder, "rel.part2.bin"));
    }

    // ---- a run that finds the job's PAR2 files gone ----------------------------------------------------------------------------
    // A run that finds the job's PAR2 files gone (deleted after an earlier run verified its data) while none of its files is
    // damaged or missing verifies nothing and fetches no held-back recovery volume, and the job stays Completed; a damaged
    // or missing file still fetches one, as does a job whose PAR2 index could not be downloaded.

    [Theory]
    [InlineData("nothing damaged or missing", false)]
    [InlineData("a damaged file", true)]
    [InlineData("a file that could not be downloaded", true)]
    [InlineData("no PAR2 file downloaded", true)]
    public async Task RunWhosePar2FilesAreGone_FetchesAVolumeOnlyForADamagedOrMissingFile(string variant, bool fetches)
    {
        using var dir = new TempDir();
        byte[] d1 = TestData.Random(100_000, 7_201);
        byte[] d2 = TestData.Random(100_000, 7_202);
        string p1 = dir.Write("rel.part1.bin", d1);
        string p2 = dir.Write("rel.part2.bin", d2);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([p1, p2], dir.PathOf("rel"), 16_384, 8, 2);
        // An earlier run verified the data and deleted the PAR2 files (DeletePar2AfterSuccess); the volumes are held back.
        foreach (string path in set) File.Delete(path);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = variant == "no PAR2 file downloaded" ? new[] { p1, p2 } : new[] { p1, p2, set[0] },
            DamagedFiles = variant == "a damaged file" ? new[] { p2 } : Array.Empty<string>(),
            FailedFiles = variant == "a file that could not be downloaded" ? new[] { "rel.part3.bin" } : Array.Empty<string>(),
            RecoveryBlocksOnServer = 8,
            HeldBackVolumes = set.Skip(1).Select(p => Path.GetFileName(p)).ToArray(),
            DeletePar2AfterSuccess = true,
        }, null, CancellationToken.None);

        string state = $"{result.Outcome}: \"{result.Summary}\"; the folder holds: {Listing(dir.Root)}{Environment.NewLine}{log.Text}";
        if (fetches)
        {
            Assert.True(result.Outcome == PostProcessOutcome.NeedRecoveryBlocks && result.AdditionalBlocksNeeded == 1, state);
        }
        else
        {
            Assert.True(result.Outcome == PostProcessOutcome.Success && result.Summary == NotVerifiedAgain, state);
            // No PAR2 verification ran: the queue keeps what the earlier run verified.
            Assert.True(result.VerifiedFiles is null && result.VolumesToFetch.Count == 0, state);
        }
        Assert.Equal(d1, File.ReadAllBytes(p1));
        Assert.Equal(d2, File.ReadAllBytes(p2));
        Assert.True(Directory.GetFiles(dir.Root).Length == 2, state);
    }

    /// <summary>
    /// The PAR2 index could not be downloaded: the job fetched a held-back volume to verify its data, then deleted it after
    /// success. Post-process Again fetches nothing, and the index it never had does not make the job "completed with
    /// warnings".
    /// </summary>
    [Fact]
    public async Task PostProcessAgain_AfterTheVolumeThatStoodInForAMissingIndexWasDeleted_FetchesNothing_AndStaysCompleted()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] d1 = Posts.RandomData(7_211, 200_000);
        byte[] d2 = Posts.RandomData(7_212, 120_000);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([made.Write("idx.part1.bin", d1), made.Write("idx.part2.bin", d2)],
            made.PathOf("idx"), 16_384, 4, 2);
        var f1 = Posts.YEncFile("idx-part1", "idx.part1.bin", "idx.part1.bin", d1, 4);
        var f2 = Posts.YEncFile("idx-part2", "idx.part2.bin", "idx.part2.bin", d2, 3);
        var posts = par2.Select((p, i) => PostOf("idx-par2-" + i, p)).ToArray();
        await using var server = new TestServer();
        server.Add(f1);
        server.Add(f2);
        server.Add(posts[0], _ => false); // the index: every article missing
        foreach (var p in posts.Skip(1)) server.Add(p);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeletePar2AfterSuccess = true);
        h.Manager.Start();
        string folder = h.JobFolder("idx");

        var job = h.Enqueue("idx", [f1, f2, .. posts]);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        string state = JobState(done, folder, log);
        Assert.True(done.Status == JobStatus.Completed && done.Message is { } first && first.StartsWith("PAR2 OK", StringComparison.Ordinal), state);
        Assert.True(done.Files.Any(f => f.FileName == "idx.par2" && f.Status == FileStatus.Failed), state);
        Assert.True(Directory.GetFiles(folder).Length == 2, state);
        int requests = server.BodyRequests().Count;

        var again = await PostProcessAgainAsync(h, job.Id, log);
        state = JobState(again, folder, log);
        List<string> fetched = server.BodyRequests().Skip(requests).ToList();
        Assert.True(fetched.Count == 0,
            $"Post-process Again downloaded {fetched.Count} article(s) [{string.Join(", ", fetched)}]:{Environment.NewLine}{state}");
        Assert.True(again.Status == JobStatus.Completed && again.Message == NotVerifiedAgain, state);
        FileAssert.Content(d1, Path.Combine(folder, "idx.part1.bin"));
        FileAssert.Content(d2, Path.Combine(folder, "idx.part2.bin"));
    }

    /// <summary>
    /// The job verified its data and deleted its PAR2 index; a file of the set picked later joins the finished job and
    /// comes damaged: a held-back volume brings the file descriptions back and the file is repaired.
    /// </summary>
    [Fact]
    public async Task FileAddedDamagedAfterThePar2FilesWereDeleted_IsRepairedWithTheHeldBackVolumes()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[][] data = [Posts.RandomData(7_221, 200_000), Posts.RandomData(7_222, 200_000), Posts.RandomData(7_223, 120_000)];
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync(
            [made.Write("rel.part1.bin", data[0]), made.Write("rel.part2.bin", data[1]), made.Write("rel.part3.bin", data[2])], made.PathOf("rel"),
            16_384, 8, 2);
        var f1 = Posts.YEncFile("rel-part1", "rel.part1.bin", "rel.part1.bin", data[0], 4);
        var f2 = Posts.YEncFile("rel-part2", "rel.part2.bin", "rel.part2.bin", data[1], 4);
        var f3 = Posts.YEncFile("rel-part3", "rel.part3.bin", "rel.part3.bin", data[2], 3);
        var posts = par2.Select((p, i) => PostOf("rel-par2-" + i, p)).ToArray();
        await using var server = new TestServer();
        server.Add(f1);
        server.Add(f2);
        server.Add(f3, p => p != f3.Parts[1]); // its second article is missing
        foreach (var p in posts) server.Add(p);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeletePar2AfterSuccess = true);
        h.Manager.Start();
        string folder = h.JobFolder("rel");

        var job = h.Enqueue("rel", [f1, f2, .. posts]);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        string state = JobState(done, folder, log);
        Assert.True(done.Status == JobStatus.Completed && Directory.GetFiles(folder).Length == 2, state);

        Assert.True(h.Manager.AddFiles(job.Id, [f3.ToDownloadFile()]), state);
        var again = await h.WaitJobAsync(job.Id, j => j.IsFinished, 60_000, "the job to finish again");
        state = JobState(again, folder, log);
        Assert.True(again.Status == JobStatus.Completed, state);
        FileAssert.Content(data[0], Path.Combine(folder, "rel.part1.bin"));
        FileAssert.Content(data[1], Path.Combine(folder, "rel.part2.bin"));
        FileAssert.Content(data[2], Path.Combine(folder, "rel.part3.bin"));
    }

    // ---- ordinary jobs ---------------------------------------------------------------------------------------------------------

    /// <summary>The index could not be downloaded at all (it is not among the job's files): a recovery volume is fetched to verify.</summary>
    [Fact]
    public async Task JobWhosePar2IndexCouldNotBeDownloaded_FetchesARecoveryVolumeAndVerifies()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] d1 = Posts.RandomData(7_021, 200_000);
        byte[] d2 = Posts.RandomData(7_022, 120_000);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([made.Write("idx.part1.bin", d1), made.Write("idx.part2.bin", d2)],
            made.PathOf("idx"), 16_384, 4, 2);
        var f1 = Post("idx-part1", "idx.part1.bin", d1, 4);
        var f2 = Post("idx-part2", "idx.part2.bin", d2, 3);
        var posts = par2.Select((p, i) => PostOf("idx-par2-" + i, p)).ToArray();
        await using var server = new TestServer();
        server.Add(f1);
        server.Add(f2);
        server.Add(posts[0], _ => false); // the index: every article missing
        foreach (var p in posts.Skip(1)) server.Add(p);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeletePar2AfterSuccess = true);
        h.Manager.Start();
        string folder = h.JobFolder("idx");

        var job = h.Enqueue("idx", [f1, f2, .. posts]);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        string state = JobState(done, folder, log);
        Assert.True(done.Status == JobStatus.Completed, state);
        // A held-back volume was downloaded, and the data verified with it.
        var volumes = posts.Skip(1).SelectMany(p => p.MessageIds).ToHashSet(StringComparer.Ordinal);
        Assert.True(server.BodyRequests().Any(volumes.Contains), state);
        Assert.True(done.Message is { } m && m.StartsWith("PAR2 OK", StringComparison.Ordinal), state);
        FileAssert.Content(d1, Path.Combine(folder, "idx.part1.bin"));
        FileAssert.Content(d2, Path.Combine(folder, "idx.part2.bin"));
    }

    /// <summary>An obfuscated release: a damaged and a failed file are rebuilt under their PAR2 names, nothing is left behind.</summary>
    [Fact]
    public async Task ObfuscatedJob_DamagedAndFailedFilesAreRebuiltUnderTheirNames_NothingLeftBehind()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] d1 = Posts.RandomData(7_011, 200_000);
        byte[] d2 = Posts.RandomData(7_012, 200_000);
        byte[] d3 = Posts.RandomData(7_013, 120_000);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync(
            [made.Write("rel.part1.rar", d1), made.Write("rel.part2.rar", d2), made.Write("rel.part3.rar", d3)], made.PathOf("rel"), 16_384, 20, 2);
        var f1 = Post("obfuscated-a", "a1f0c9e8d7b6", d1, 4);
        var f2 = Post("obfuscated-b", "b2e1d0c9f8a7", d2, 4);
        var f3 = Post("obfuscated-c", "c3d2e1f0a9b8", d3, 3);
        var posts = par2.Select((p, i) => PostOf("obfuscated-p" + i, p)).ToArray();
        await using var server = new TestServer();
        server.Add(f1);
        server.Add(f2, p => p != f2.Parts[1]);
        server.Add(f3, _ => false);
        foreach (var p in posts) server.Add(p);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => { s.DeletePar2AfterSuccess = true; s.AutoExtract = false; });
        h.Manager.Start();
        string folder = h.JobFolder("rel");

        var job = h.Enqueue("rel", [f1, f2, f3, .. posts]);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);
        string state = JobState(done, folder, log);
        FileAssert.Content(d1, Path.Combine(folder, "rel.part1.rar"));
        FileAssert.Content(d2, Path.Combine(folder, "rel.part2.rar"));
        FileAssert.Content(d3, Path.Combine(folder, "rel.part3.rar"));
        Assert.True(Directory.GetFiles(folder).Length == 3, state);
        Assert.True(done.Status == JobStatus.Completed, state);
    }

    /// <summary>One set, a damaged file of it and extra files that are not in it (.nfo, .sfv, a damaged .jpg): repaired in place.</summary>
    [Fact]
    public async Task SingleSet_DamagedFileAndExtraFilesNotInTheSet_RepairedInPlace_Par2Deleted()
    {
        using var dir = new TempDir();
        byte[] d1 = TestData.Random(200_000, 7_101);
        byte[] d2 = TestData.Random(200_000, 7_102);
        string p1 = dir.Write("rel.part1.bin", d1);
        string p2 = dir.Write("rel.part2.bin", d2);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([p1, p2], dir.PathOf("rel"), 16_384, 8, 2);
        string nfo = dir.Write("rel.nfo", TestData.Random(900, 7_103));
        string sfv = dir.Write("rel.sfv", TestData.Random(120, 7_104));
        string jpg = dir.Write("rel.jpg", TestData.Random(40_000, 7_105));
        byte[] damaged = (byte[])d2.Clone();
        Array.Clear(damaged, 60_000, 50_000);
        File.WriteAllBytes(p2, damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [p1, p2, nfo, sfv, jpg, .. set],
            DamagedFiles = [p2, jpg],
            DeletePar2AfterSuccess = true,
        }, null, CancellationToken.None);

        string state = State(dir.Root, result, log);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.Equal(d2, File.ReadAllBytes(p2));
        Assert.True(Directory.GetFiles(dir.Root).Length == 5, state);
        Assert.True(result.Summary.StartsWith("Repaired", StringComparison.Ordinal), state);
    }
}
