using System.IO.Compression;
using System.Text;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing keeps data it did not create and reports data it moved: archives and nested archives extracted before,
/// a failed file that no PAR2 set describes, a repair that renamed files and then failed, and an intact file under the
/// name of a failed one after a restart.
/// </summary>
public sealed class PostProcessorDataSafetyTests
{
    private static PostProcessor Create(ListLog? log = null) => new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static byte[] ZipBytes(params (string Name, byte[] Data)[] entries)
    {
        using var work = new TempDir();
        string path = work.PathOf("made.zip");
        TestData.MakeZip(path, CompressionLevel.NoCompression, entries);
        return File.ReadAllBytes(path);
    }

    // ---- a nested archive with the name of one an earlier run extracted ---------------------------------------------------

    /// <summary>
    /// A post set of albums, each with its own "covers.zip" inside. The user downloads the first album; the job extracts it
    /// and (DeleteArchivesAfterExtract) deletes album1.zip and the nested covers.zip. Later the user downloads the second
    /// album of the same set: it is added to the finished job, which is post-processed again with the archives it
    /// extracted before. album2.zip holds another covers.zip, put in the free name of the first one: it must be extracted
    /// (it is new data), and never deleted unread.
    /// </summary>
    [Fact]
    public async Task NestedArchiveOfAFileAddedLater_UnderTheNameOfANestedArchiveExtractedAndDeletedBefore_IsExtractedNotDeletedUnread()
    {
        using var dir = new TempDir();
        string album1 = dir.PathOf("album1.zip");
        TestData.MakeZip(album1, CompressionLevel.NoCompression,
            ("covers.zip", ZipBytes(("front1.jpg", TestData.Random(3_000, 401)))), ("track1.flac", TestData.Random(5_000, 402)));

        PostProcessResult first = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [album1], DeleteArchivesAfterExtract = true }, null, CancellationToken.None);
        Assert.True(first.Outcome == PostProcessOutcome.Success, first.Summary);
        Assert.True(File.Exists(dir.PathOf("front1.jpg")));
        Assert.Equal(new[] { "front1.jpg", "track1.flac" }, dir.Names());
        Assert.Contains(dir.PathOf("covers.zip"), first.ExtractedArchives, StringComparer.OrdinalIgnoreCase);

        // The second album of the set joins the finished job; the queue runs post-processing again with every file of the
        // job and the archives extracted before.
        string album2 = dir.PathOf("album2.zip");
        byte[] front2 = TestData.Random(3_000, 403);
        TestData.MakeZip(album2, CompressionLevel.NoCompression,
            ("covers.zip", ZipBytes(("front2.jpg", front2))), ("track2.flac", TestData.Random(5_000, 404)));

        PostProcessResult second = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [album1, album2],
            DeleteArchivesAfterExtract = true,
            AlreadyExtracted = first.ExtractedArchives,
        }, null, CancellationToken.None);

        Assert.True(second.Outcome == PostProcessOutcome.Success, second.Summary);
        Assert.True(File.Exists(dir.PathOf("track2.flac")), second.Summary);
        Assert.True(File.Exists(dir.PathOf("front2.jpg")),
            $"album2's covers.zip was neither extracted nor kept (\"{second.Summary}\"); the folder holds: {string.Join(", ", dir.Names())}");
        Assert.Equal(front2, File.ReadAllBytes(dir.PathOf("front2.jpg")));
    }

    /// <summary>
    /// The same without nesting: the job's "photos.zip" was extracted and deleted (DeleteArchivesAfterExtract). Later
    /// another "photos.zip" joins the finished job (a set posted in parts, added by SourceKey); the queue moves it into
    /// the job folder under its name, which is free again (MoveIntoFolder only avoids files that exist). The queue stops
    /// listing that path as extracted before once a new file is saved there, so the new archive is extracted (through the
    /// queue: PostProcessorRepairTests.NewArchiveAddedToAFinishedJob_UnderTheNameOfOneExtractedAndDeletedBefore_IsExtractedAndDeleted).
    /// A request that still lists the path says the file there was extracted already, which post-processing cannot tell
    /// from a new file: it does not extract it again, and it never deletes it unread (only what a run extracts is deleted).
    /// </summary>
    [Fact]
    public async Task NewArchiveUnderTheNameOfAnArchiveTheRequestListsAsExtractedBefore_IsNotDeletedUnread()
    {
        using var dir = new TempDir();
        string photos = dir.PathOf("photos.zip");
        TestData.MakeZip(photos, CompressionLevel.NoCompression, ("week1.jpg", TestData.Random(4_000, 421)));

        PostProcessResult first = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [photos], DeleteArchivesAfterExtract = true }, null, CancellationToken.None);
        Assert.True(first.Outcome == PostProcessOutcome.Success, first.Summary);
        Assert.Equal(new[] { "week1.jpg" }, dir.Names());
        Assert.Contains(photos, first.ExtractedArchives, StringComparer.OrdinalIgnoreCase);

        TestData.MakeZip(photos, CompressionLevel.NoCompression, ("week2.jpg", TestData.Random(4_000, 422))); // the new download, same name
        byte[] newArchive = File.ReadAllBytes(photos);

        PostProcessResult second = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [photos, photos], // the old file's output and the new one's: the same path
            DeleteArchivesAfterExtract = true,
            AlreadyExtracted = first.ExtractedArchives,
        }, null, CancellationToken.None);

        Assert.True(second.Outcome == PostProcessOutcome.Success, second.Summary);
        Assert.True(File.Exists(photos),
            $"the new photos.zip was deleted without being extracted ({second.Outcome}: \"{second.Summary}\"); the folder holds: {string.Join(", ", dir.Names())}");
        Assert.Equal(newArchive, File.ReadAllBytes(photos));
        Assert.Empty(second.ExtractedArchives);
    }

    // ---- a failed file that no PAR2 set describes --------------------------------------------------------------------------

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

    /// <summary>
    /// A release: two archive volumes and a sample, protected by one PAR2 set, plus an .nfo that the set does not protect.
    /// The user downloads the volumes and the .nfo but not the sample (AutoAddPar2ForSets adds the PAR2 index and holds the
    /// recovery volumes back). The .nfo's only article is gone from the server: it fails. The volumes are intact, so
    /// nothing the user picked needs repair: the sample the user left out is neither rebuilt nor waited for (a file of a
    /// set that is neither among PostProcessRequest.Files nor among its FailedFiles was not picked). The failed .nfo has a
    /// plain name, not an obfuscated one.
    /// </summary>
    [Theory]
    [InlineData(20)] // enough recovery blocks on the server to rebuild the sample
    [InlineData(4)] // not enough to rebuild the sample
    public async Task FailedNfoThatTheSetDoesNotDescribe_DoesNotMakeTheJobRebuildOrWaitForTheSampleTheUserLeftOut(int recovery)
    {
        using var dir = new TempDir();
        using var server = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [8_192, 8_192, 16_384], 1024, recovery, volumes: 2);
        File.Delete(data[2]); // the sample: not picked
        List<string> held = HoldBack(par2.Skip(1), server);

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [data[0], data[1], par2[0]],
            FailedFiles = ["release.nfo"],
            RecoveryBlocksOnServer = held.Sum(PostProcessor.RecoveryBlocksFromName),
            HeldBackVolumes = held,
        }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success && result.VolumesToFetch.Count == 0,
            $"{result.Outcome}: {result.Summary}; volumes to fetch: [{string.Join(", ", result.VolumesToFetch)}]");
        Assert.False(File.Exists(data[2]));
    }

    // ---- a repair that renamed files and then failed ------------------------------------------------------------------------

    /// <summary>
    /// file1.bin was posted under an obfuscated name and file0.bin arrived damaged. The repair gives file1.bin its real
    /// name (RestoreRenamedFiles inside RepairAsync), then cannot move the damaged file0.bin aside: the user has it open in
    /// a player that does not share delete access. The run fails, but file1.bin's data is under another path now:
    /// PostProcessResult.MovedFiles ("Set whatever the outcome") says so, and the queue follows the file to its new path
    /// instead of pointing at a file that is gone.
    /// </summary>
    [Fact]
    public async Task FileRenamedByARepairThatThenFails_IsReportedInMovedFiles()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [8_192, 8_192], 1024, 8);
        string obfuscated = dir.PathOf("a8f3c2d1e5.bin");
        File.Move(data[1], obfuscated);
        TestData.Corrupt(data[0], 2_000);
        var requested = new List<string> { data[0], obfuscated };
        requested.AddRange(par2);

        PostProcessResult result;
        using (new FileStream(data[0], FileMode.Open, FileAccess.Read, FileShare.Read)) // open in a player
        {
            result = await Create().ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = requested }, null, CancellationToken.None);
        }

        Assert.True(File.Exists(data[1]) && !File.Exists(obfuscated), $"{result.Outcome}: {result.Summary}; the folder holds: {string.Join(", ", dir.Names())}");
        Assert.True(result.MovedFiles.TryGetValue(obfuscated, out string? to) && string.Equals(to, data[1], StringComparison.OrdinalIgnoreCase),
            $"{Path.GetFileName(obfuscated)} is {Path.GetFileName(data[1])} now, but the result does not say so ({result.Outcome}: \"{result.Summary}\"; " +
            $"moved files: [{string.Join(", ", result.MovedFiles.Select(m => $"{Path.GetFileName(m.Key)} -> {Path.GetFileName(m.Value)}"))}])");
    }

    /// <summary>The first run holds a file open the way a media player does (read, no delete sharing); later runs do not.</summary>
    private sealed class LockOnFirstRun(IPostProcessor inner, string path) : IPostProcessor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) > 1) return await inner.ProcessAsync(request, status, ct);
            using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await inner.ProcessAsync(request, status, ct);
        }
    }

    /// <summary>
    /// The same through the queue, without a crash: one file of the job could not be downloaded (its articles are gone),
    /// another arrived damaged. The repair rebuilds both and places the missing one under its name, then cannot move the
    /// damaged one aside (the user has it open): the run fails. The user closes the player and runs post-processing
    /// again; PAR2 repairs the damaged file and finds the rebuilt one intact under its name. The job must end Completed
    /// with every file Completed, not "1 file(s) could not be downloaded" with an intact file the queue never takes.
    /// </summary>
    [Fact]
    public async Task FileRebuiltByARepairThatThenFailed_IsCompletedWhenTheJobIsPostProcessedAgain()
    {
        using var temp = new Gleaner.Tests.Download.TempFolder();
        using var made = new TempDir();
        string[] names = ["locked-a.bin", "locked-b.bin", "locked-c.bin"];
        byte[][] data = names.Select((_, i) => TestData.Random(20_000, 431 + i)).ToArray();
        List<string> sources = names.Select((n, i) => made.Write(n, data[i])).ToList();
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync(sources, made.PathOf("set"), 1024, 48);
        // The repair places the files in the set's order: the one that could not be downloaded comes first.
        List<string> order = Par2Set.Load(par2).Files.Select(f => f.Name).ToList();
        int failed = Array.IndexOf(names, order[0]);
        int damaged = Array.IndexOf(names, order[1]);
        int intact = Array.IndexOf(names, order[2]);
        var posts = names.Select((n, i) => Gleaner.Tests.Download.Posts.YEncFile($"locked-{i}", n, n, data[i], 2)).ToArray();
        var postIndex = Gleaner.Tests.Download.Posts.YEncFile("locked-p", "set.par2", "set.par2", File.ReadAllBytes(par2[0]), 1);
        string volumeName = Path.GetFileName(par2[1]);
        var postVolume = Gleaner.Tests.Download.Posts.YEncFile("locked-v", volumeName, volumeName, File.ReadAllBytes(par2[1]), 1);
        await using var server = new Gleaner.Tests.Download.TestServer();
        server.Add(posts[intact]);
        server.Add(posts[damaged], part => part.Offset == 0); // its second article is gone: the file arrives damaged
        server.Add(postIndex);
        server.Add(postVolume);

        string folder = temp.Combine("jobs", "locked");
        var processor = new LockOnFirstRun(Create(), Path.Combine(folder, names[damaged]));
        await using var harness = new Gleaner.Tests.Download.Harness(temp, new[] { server.Config("main", 2) }, postProcessor: processor,
            configure: s => s.DownloadPar2VolumesOnDemand = false);
        harness.Manager.Start();
        Guid jobId = harness.Enqueue("locked", posts[0], posts[1], posts[2], postIndex, postVolume).Id;
        var first = await harness.WaitFinishedAsync(jobId);
        Assert.True(File.Exists(Path.Combine(folder, names[failed])),
            $"the first run did not place the rebuilt file: {Gleaner.Tests.Download.Harness.Describe(first)}");

        // Post-processing again (the player is closed).
        for (int attempt = 0; attempt < 200 && processor.Calls < 2; attempt++)
        {
            harness.Manager.ReprocessJob(jobId);
            if (harness.Job(jobId) is { IsFinished: false }) break;
            await Task.Delay(25);
        }
        var done = await harness.WaitJobAsync(jobId, j => j.IsFinished && processor.Calls >= 2, 30_000, "the second run to finish");

        var rebuilt = done.Files.Single(f => f.FileName == names[failed]);
        Assert.True(done.Status == Gleaner.Core.Model.JobStatus.Completed && rebuilt.Status == Gleaner.Core.Model.FileStatus.Completed,
            "first run: " + Gleaner.Tests.Download.Harness.Describe(first) + Environment.NewLine + "second run: " + Gleaner.Tests.Download.Harness.Describe(done));
        Assert.Equal(data[failed], File.ReadAllBytes(Path.Combine(folder, names[failed])));
        Assert.Equal(data[damaged], File.ReadAllBytes(Path.Combine(folder, names[damaged])));
    }

    // ---- an intact file under the name of a failed one, after a restart --------------------------------------------------

    /// <summary>
    /// b.bin could not be downloaded (its articles are gone). After an app restart the job is post-processed again, and an
    /// intact b.bin is in the job folder under its name. PAR2 may have rebuilt it in a run that the end of the app cut
    /// short, before the queue learnt of it; but another download or the user may as well have put it there
    /// (PostProcessorJobFilesTests.VerifiedFiles_AreOnlyTheJobs), and the run cannot tell: it did not create the file and
    /// the queue does not list it. So the file is left alone: the job keeps its warning, does not take b.bin for its own
    /// output, and removing the job with its files keeps it.
    /// </summary>
    [Fact]
    public async Task IntactFileUnderTheNameOfAFailedFile_ThatTheRunDidNotCreate_IsLeftAloneAfterARestart()
    {
        using var temp = new Gleaner.Tests.Download.TempFolder();
        using var made = new TempDir();
        byte[] a = TestData.Random(20_000, 411);
        byte[] b = TestData.Random(20_000, 412);
        string aPath = made.Write("a.bin", a);
        string bPath = made.Write("b.bin", b);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([aPath, bPath], made.PathOf("set"), 1024, 24);
        var postA = Gleaner.Tests.Download.Posts.YEncFile("crash-a", "a.bin", "a.bin", a, 2);
        var postB = Gleaner.Tests.Download.Posts.YEncFile("crash-b", "b.bin", "b.bin", b, 2); // gone from the server
        var postIndex = Gleaner.Tests.Download.Posts.YEncFile("crash-p", "set.par2", "set.par2", File.ReadAllBytes(par2[0]), 1);
        var postVolume = Gleaner.Tests.Download.Posts.YEncFile("crash-v", "set.vol00+24.par2", "set.vol00+24.par2", File.ReadAllBytes(par2[1]), 1);
        await using var server = new Gleaner.Tests.Download.TestServer();
        server.Add(postA);
        server.Add(postIndex);
        server.Add(postVolume);
        void Configure(Gleaner.Core.Model.AppSettings s) => s.DownloadPar2VolumesOnDemand = false;

        Guid jobId;
        string folder;
        await using (var first = new Gleaner.Tests.Download.Harness(temp, new[] { server.Config("main", 2) }, withStore: true, configure: Configure))
        {
            first.Manager.Start();
            jobId = first.Enqueue("crash", postA, postB, postIndex, postVolume).Id;
            await first.WaitFinishedAsync(jobId);
            folder = first.JobFolder("crash");
        }

        // An intact b.bin under its name (a run the crash cut short may have rebuilt it, or not). The queue as saved before.
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), b);
        var store = new Gleaner.Core.Storage.QueueStore(new Gleaner.Core.Storage.AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var storedJob = stored.Single();
        Assert.Equal(Gleaner.Core.Model.FileStatus.Failed, storedJob.Files.Single(f => f.FileName == "b.bin").Status);
        storedJob.Status = Gleaner.Core.Model.JobStatus.Extracting;
        storedJob.CompletedUtc = null;
        storedJob.Message = null;
        storedJob.PostProcessed = false;
        store.Save(stored);

        await using var second = new Gleaner.Tests.Download.Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: Create(),
            configure: Configure);
        second.Manager.Start();
        var done = await second.WaitFinishedAsync(jobId);

        var failedFile = done.Files.Single(f => f.FileName == "b.bin");
        Assert.True(failedFile.OutputPath is null, "b.bin was taken for the job's output: " + Gleaner.Tests.Download.Harness.Describe(done));
        second.Manager.RemoveJob(jobId, deleteFiles: true);
        await second.Manager.StopAsync(); // waits for the removed job's cleanup
        Assert.Equal(b, File.ReadAllBytes(Path.Combine(folder, "b.bin")));
    }
}
