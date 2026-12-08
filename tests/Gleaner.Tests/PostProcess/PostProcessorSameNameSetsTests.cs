using System.IO.Compression;
using Gleaner.Core.Common;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing of PAR2 sets of one job that name the same file (two downloads under one name, each with a PAR2 set of
/// its own), and the private extraction folders of another Gleaner extracting into the same folder.
/// </summary>
public sealed class PostProcessorSameNameSetsTests
{
    private static PostProcessor Create(ListLog? log = null) => new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    /// <summary>Week 1's photos.zip and a PAR2 set for it in <paramref name="dir"/> (the archive itself only in <paramref name="made"/>).</summary>
    private static async Task<IReadOnlyList<string>> OldArchiveSetAsync(TempDir dir, TempDir made, int size, int seed, int recovery)
    {
        string old = made.PathOf("photos.zip");
        TestData.MakeZip(old, CompressionLevel.NoCompression, ("week1.jpg", TestData.Random(size, seed)));
        return await Par2Creator.CreateAsync([old], dir.PathOf("photos"), 1024, recovery);
    }

    // ---- two PAR2 sets of the job name the same file ---------------------------------------------------------------------

    /// <summary>
    /// Week 2's photos.zip, with a PAR2 set of its own, arrived with a bad article. Week 1's set names the same file, finds
    /// none of its data in it (same size) and has recovery blocks enough to rebuild its whole archive. Week 2's set repairs
    /// its file; week 1's set neither rebuilds its archive over it nor next to it.
    /// </summary>
    [Fact]
    public async Task FileDamagedForItsOwnSet_IsRepairedByThatSet_NotRebuiltIntoTheFileOfAnotherSetOfTheSameName()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        IReadOnlyList<string> setA = await OldArchiveSetAsync(dir, made, 6_000, 4901, 10);
        string photos = dir.PathOf("photos.zip");
        TestData.MakeZip(photos, CompressionLevel.NoCompression, ("week2.jpg", TestData.Random(6_000, 4902)));
        byte[] week2 = File.ReadAllBytes(photos);
        Assert.Equal(new FileInfo(made.PathOf("photos.zip")).Length, week2.Length);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([photos], dir.PathOf("photos2"), 1024, 2);
        TestData.Corrupt(photos, 3_000);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [photos, .. setA, .. setB],
        }, null, CancellationToken.None);

        string state = $"{result.Outcome}: \"{result.Summary}\"; the folder holds: {string.Join(", ", dir.Names())}{Environment.NewLine}{log.Text}";
        Assert.True(File.ReadAllBytes(photos).AsSpan().SequenceEqual(week2), "photos.zip is not week 2's archive: " + state);
        Assert.False(File.Exists(dir.PathOf("photos (1).zip")), "week 1's set rebuilt its archive next to week 2's: " + state);
        Assert.True(File.Exists(dir.PathOf("week2.jpg")), state);
        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
    }

    /// <summary>
    /// Week 2's photos.zip without a PAR2 set of its own: week 1's set names photos.zip, which now holds week 2's archive
    /// (another size, none of week 1's data). It is not taken for week 1's download, so the set has nothing to rebuild or
    /// fetch, and the archive is extracted.
    /// </summary>
    [Fact]
    public async Task OtherFileUnderTheNameOfAFileOfASet_IsNotTakenForThatFile_AndItsArchiveIsExtracted()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        IReadOnlyList<string> setA = await OldArchiveSetAsync(dir, made, 6_000, 4911, 0);
        string photos = dir.PathOf("photos.zip");
        TestData.MakeZip(photos, CompressionLevel.NoCompression, ("week2.jpg", TestData.Random(7_000, 4912)));
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [photos, .. setA],
            RecoveryBlocksOnServer = 2,
            HeldBackVolumes = ["photos.vol00+02.par2"],
        }, null, CancellationToken.None);

        Assert.True(File.Exists(dir.PathOf("week2.jpg")),
            $"{result.Outcome}: \"{result.Summary}\"; the folder holds: {string.Join(", ", dir.Names())}{Environment.NewLine}{log.Text}");
        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
    }

    /// <summary>
    /// A set that cannot be repaired names a file that another set of the job verified intact (week 1's photos.zip could
    /// not be downloaded, week 2's is in place): the job fails for week 1's archive, but week 2's is not marked damaged
    /// and is extracted.
    /// </summary>
    [Fact]
    public async Task ArchiveAnotherSetVerified_IsExtracted_WhenASetThatCannotBeRepairedNamesTheSameFile()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        IReadOnlyList<string> setA = await OldArchiveSetAsync(dir, made, 6_000, 4921, 0);
        string photos = dir.PathOf("photos.zip");
        TestData.MakeZip(photos, CompressionLevel.NoCompression, ("week2.jpg", TestData.Random(7_000, 4922)));
        byte[] week2 = File.ReadAllBytes(photos);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([photos], dir.PathOf("photos2"), 1024, 0);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [photos, .. setA, .. setB],
            FailedFiles = ["photos.zip"],
        }, null, CancellationToken.None);

        string state = $"{result.Outcome}: \"{result.Summary}\"; the folder holds: {string.Join(", ", dir.Names())}{Environment.NewLine}{log.Text}";
        Assert.True(File.Exists(dir.PathOf("week2.jpg")), state);
        Assert.True(File.ReadAllBytes(photos).AsSpan().SequenceEqual(week2), state);
        Assert.Equal(PostProcessOutcome.Failed, result.Outcome);
        Assert.Contains("photos.par2", result.Summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// Two sets name show.part01.rar, which the first verifies intact; the second's copy, saved as "show.part01 (1).rar",
    /// keeps its name, and both files are reported verified.
    /// </summary>
    [Fact]
    public async Task IntactCopyOfOneSet_KeepsItsNameWhenAnotherSetVerifiedTheFileUnderIt()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(12_288, 4931);
        byte[] second = TestData.Random(12_288, 4932);
        string volume = dir.Write("show.part01.rar", first);
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([volume], dir.PathOf("show"), 1024, 4);
        string staged = made.Write("show.part01.rar", second);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([staged], dir.PathOf("show2"), 1024, 0);
        string copy = dir.Write("show.part01 (1).rar", second);

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [volume, .. setA, copy, .. setB],
            Extract = false,
        }, null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.Equal(first, File.ReadAllBytes(volume));
        Assert.Equal(second, File.ReadAllBytes(copy));
        Assert.Contains("kept another name", result.Summary, StringComparison.Ordinal);
        Assert.Equal(new[] { copy, volume }.Order(StringComparer.OrdinalIgnoreCase),
            (result.VerifiedFiles ?? []).Order(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every set is verified before any file changes; a set that found all its files intact is not verified again (read
    /// in full) after another set repaired its file: no set changes a file another one vouches for.
    /// </summary>
    [Fact]
    public async Task SetFoundIntact_IsNotVerifiedAgain_AfterAnotherSetRepairedItsFile()
    {
        using var dir = new TempDir();
        string a = dir.Write("a.bin", TestData.Random(20_000, 4951));
        string b = dir.Write("b.bin", TestData.Random(20_000, 4952));
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([a], dir.PathOf("a"), 1024, 4); // more blocks: processed first
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([b], dir.PathOf("b"), 1024, 2);
        TestData.Corrupt(a, 3_000, 1);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = [a, b, .. setA, .. setB] },
            null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal("Repaired 1 block", result.Summary);
        Assert.Single(log.Entries, e => e.Message.StartsWith("a.par2: 1 file(s):", StringComparison.Ordinal));
        Assert.Single(log.Entries, e => e.Message.StartsWith("b.par2: 1 file(s): 1 ok", StringComparison.Ordinal));
    }

    // ---- the private extraction folders of another process ---------------------------------------------------------------

    /// <summary>
    /// A private folder whose owner file another process holds open belongs to a running extraction, also between two
    /// files (nothing else open): it is left alone. One whose owner file is closed, or that has no owner file and nothing
    /// open (what a crash leaves), is removed.
    /// </summary>
    [Fact]
    public void PrivateFolderWhoseOwnerFileIsOpen_IsLeftAlone_ALeftoverIsRemoved()
    {
        using var dir = new TempDir();
        string running = dir.PathOf("_gleaner-unpack-1a2b3c4d");
        string done = dir.Write(Path.Combine("_gleaner-unpack-1a2b3c4d", "episode01.mkv"), TestData.Random(5_000, 4941));
        string stale = dir.PathOf("_gleaner-unpack-5e6f7a8b");
        dir.Write(Path.Combine("_gleaner-unpack-5e6f7a8b", ArchiveExtractor.OwnerFile), []);
        dir.Write(Path.Combine("_gleaner-unpack-5e6f7a8b", "part.bin"), [1, 2, 3]);
        string crashed = dir.PathOf("_gleaner-unpack-9c0d1e2f");
        dir.Write(Path.Combine("_gleaner-unpack-9c0d1e2f", "sub", "part.bin"), [4, 5, 6]);
        var log = new ListLog();

        using (new FileStream(Path.Combine(running, ArchiveExtractor.OwnerFile), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                   FileOptions.DeleteOnClose))
        {
            ArchiveExtractor.RemoveLeftoverStagingFolders(dir.Root, log);

            Assert.True(File.Exists(done), "the private folder of a running extraction was emptied");
            Assert.False(Directory.Exists(stale), "a folder whose owner file nothing holds is a leftover");
            Assert.False(Directory.Exists(crashed), "a folder without an owner file and with nothing open is a leftover");
        }

        // The extraction ended without removing its folder (it crashed): now it is a leftover.
        ArchiveExtractor.RemoveLeftoverStagingFolders(dir.Root, log);
        Assert.False(Directory.Exists(running));
    }

    /// <summary>
    /// An extraction holds the owner file of its private folder open from start to end, also while it starts over with
    /// the other program (the folder is emptied but stays marked), and the owner file is not moved into place.
    /// </summary>
    [Fact]
    public async Task RunningExtraction_HoldsTheOwnerFileOfItsPrivateFolderOpen_AndLeavesNothingBehind()
    {
        using var dir = new TempDir();
        dir.Write("movie.rar", TestData.Random(64, 4951));
        var seen = new List<string>();
        var log = new WatchingLog(message =>
        {
            if (!message.Contains("trying 7-Zip", StringComparison.Ordinal)) return;
            foreach (string staging in Directory.GetDirectories(dir.Root, "_gleaner-unpack-*"))
                seen.Add($"{Path.GetFileName(staging)}: {OwnerState(Path.Combine(staging, ArchiveExtractor.OwnerFile))}");
        });
        // Stand-ins: where.exe fails as UnRAR (exit code 2), cmd.exe exits with 0 as 7-Zip.
        var tools = new ExtractorTools(System32("cmd.exe"), System32("where.exe"));

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, tools, log, null, CancellationToken.None);

        Assert.True(result.Success, result.Message + Environment.NewLine + log.Inner.Text);
        string only = Assert.Single(seen);
        Assert.EndsWith(": open", only, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(dir.Root, "_gleaner-unpack-*"));
        Assert.Equal(new[] { "movie.rar" }, dir.Names());
    }

    private static string OwnerState(string owner)
    {
        if (!File.Exists(owner)) return "none";
        try
        {
            using var probe = new FileStream(owner, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return "closed";
        }
        catch (IOException)
        {
            return "open";
        }
    }

    /// <summary>A log that also hands every message to a callback, synchronously (the extraction is at that point).</summary>
    private sealed class WatchingLog(Action<string> onMessage) : ILog
    {
        public ListLog Inner { get; } = new();

        public void Write(LogLevel level, string source, string message)
        {
            Inner.Write(level, source, message);
            onMessage(message);
        }
    }
}
