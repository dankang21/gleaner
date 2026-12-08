using System.Diagnostics;
using System.IO.Compression;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing changes only the job's files and rebuilds only the files the job picked, counts recovery blocks per
/// PAR2 set, reports the files PAR2 moved to the queue, checks the disk space of archives that a program extracts, and
/// removes what a crash during an extraction left behind.
/// </summary>
public class PostProcessorJobFilesTests
{
    private static PostProcessor Create(ListLog? log = null) => new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    // ---- only the job's files are changed ------------------------------------------------------------------------------

    [Fact]
    public async Task DamagedFileThatIsNotTheJobs_IsNeverRepairedInPlace_TheRepairedCopyGetsAnotherName()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000], 1024, recovery: 4);
        byte[] original = File.ReadAllBytes(data[0]);
        TestData.Corrupt(data[0], 5_000, 1); // file0.bin: an earlier download's damaged copy, not a file of this job
        byte[] before = File.ReadAllBytes(data[0]);

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = par2.ToList() }, null,
            CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(before, File.ReadAllBytes(data[0]));
        Assert.Equal(original, File.ReadAllBytes(dir.PathOf("file0 (1).bin")));
        Assert.Contains("kept another name", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisguisedPar2DescribingNoFileOfTheJob_IsIgnored_AndNotDeletedAsAPar2File()
    {
        using var dir = new TempDir();
        using var poster = new TempDir();
        byte[] original = TestData.Random(10_000, 51);
        dir.Write("tool.exe", original);
        poster.Write("tool.exe", TestData.Random(10_000, 52));
        IReadOnlyList<string> made = await Par2Creator.CreateAsync([poster.PathOf("tool.exe")], poster.PathOf("x"), 10_000, 1);
        string cat = dir.Write("cute-cat.jpg", File.ReadAllBytes(made[^1]));
        // A real set of the job, so the job verifies and its PAR2 files are deleted after success.
        string real = dir.Write("real.bin", TestData.Random(5_000, 53));
        IReadOnlyList<string> realPar2 = await Par2Creator.CreateAsync([real], dir.PathOf("real"), 1024, 1);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [cat, real, .. realPar2], DeletePar2AfterSuccess = true }, null,
            CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal("PAR2 OK, ignored PAR2 data that describes no file of this job, deleted 2 files", result.Summary);
        Assert.Equal(original, File.ReadAllBytes(dir.PathOf("tool.exe")));
        Assert.Equal(new[] { "cute-cat.jpg", "real.bin", "tool.exe" }, dir.Names());
        Assert.Contains("describes no file of this job", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArchiveThatIsNotTheJobs_IsExtractedButNotDeleted()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("other.zip"); // downloaded by another job into the shared folder
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("inside.txt", TestData.Random(10_000, 54)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], dir.PathOf("other"), 1024, 2); // the PAR2 files are this job's

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = par2.ToList(), DeleteArchivesAfterExtract = true }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal("PAR2 OK, extracted 1 archive", result.Summary);
        Assert.True(File.Exists(zip));
        Assert.True(File.Exists(dir.PathOf("inside.txt")));
    }

    [Fact]
    public async Task VerifiedFiles_AreOnlyTheJobs()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [4096, 4096], 1024, recovery: 2);
        // file1.bin failed to download in this job; an intact file1.bin of an earlier download is in the shared folder.

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [data[0], .. par2], FailedFiles = ["file1.bin"] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(new[] { data[0] }, result.VerifiedFiles);
        Assert.True(File.Exists(data[1]));
    }

    // ---- a partial pick of a PAR2 set ----------------------------------------------------------------------------------

    [Fact]
    public async Task FileThatFailedToDownload_IsRebuilt_AFileThatWasNotPickedIsNot()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [4096, 4096, 4096], 1024, recovery: 8);
        byte[] second = File.ReadAllBytes(data[1]);
        File.Delete(data[1]); // picked, but its download failed
        File.Delete(data[2]); // not picked
        PostProcessor processor = Create();

        PostProcessResult unknown = await processor.ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [data[0], .. par2] }, null, CancellationToken.None);
        Assert.True(unknown.Outcome == PostProcessOutcome.Success, unknown.Summary);
        Assert.Contains("2 files of the sets not in this job", unknown.Summary, StringComparison.Ordinal);
        Assert.False(File.Exists(data[1]));

        PostProcessResult result = await processor.ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [data[0], .. par2], FailedFiles = ["file1.bin"] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(second, File.ReadAllBytes(data[1]));
        Assert.False(File.Exists(data[2]));
        Assert.Equal("Repaired 4 blocks, 1 file of the set not in this job", result.Summary);
    }

    // ---- recovery blocks per set -----------------------------------------------------------------------------------------

    [Fact]
    public async Task SetShortOfBlocks_IsGivenVolumesOfItsOwnSet_NotCheaperOnesOfAnotherSet()
    {
        using var dir = new TempDir();
        using var server = new TempDir();
        string a = dir.Write("a.bin", TestData.Random(20_000, 4));
        string b = dir.Write("b.bin", TestData.Random(20_000, 5));
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([a], dir.PathOf("a"), 1024, 4); // one volume of 4 blocks
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([b], dir.PathOf("b"), 1024, 15, volumes: 4); // 1 + 2 + 4 + 8 blocks
        var held = new List<string>();
        foreach (string volume in setA.Skip(1).Concat(setB.Skip(1)))
        {
            File.Move(volume, server.PathOf(Path.GetFileName(volume)));
            held.Add(Path.GetFileName(volume));
        }
        int onServer = held.Sum(PostProcessor.RecoveryBlocksFromName);
        foreach (int k in new[] { 0, 5, 10 }) TestData.Corrupt(a, (k * 1024) + 7, 1); // a.bin: 3 bad blocks; b.bin intact
        PostProcessor processor = Create();
        List<string> files = [a, b, setA[0], setB[0]];

        PostProcessResult need = await processor.ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = files, RecoveryBlocksOnServer = onServer, HeldBackVolumes = held }, null,
            CancellationToken.None);

        Assert.Equal(PostProcessOutcome.NeedRecoveryBlocks, need.Outcome);
        Assert.Equal(3, need.AdditionalBlocksNeeded);
        // Set b's volumes of 1 and 2 blocks would be cheaper, but their blocks cannot repair a.bin.
        Assert.Equal(new[] { Path.GetFileName(setA[1]) }, need.VolumesToFetch);

        foreach (string volume in need.VolumesToFetch)
        {
            string back = dir.PathOf(volume);
            File.Move(server.PathOf(volume), back);
            files.Add(back);
        }
        PostProcessResult done = await processor.ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = files }, null, CancellationToken.None);
        Assert.True(done.Outcome == PostProcessOutcome.Success, done.Summary);
        Assert.Equal("Repaired 3 blocks", done.Summary);
    }

    [Fact]
    public async Task VolumesNamedAfterNoSetOfTheJob_ServeAnySet()
    {
        using var dir = new TempDir();
        string a = dir.Write("a.bin", TestData.Random(20_000, 6));
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([a], dir.PathOf("a"), 1024, 7, volumes: 3); // 1 + 2 + 4 blocks
        foreach (string volume in setA.Skip(1)) File.Delete(volume);
        foreach (int k in new[] { 1, 2 }) TestData.Corrupt(a, (k * 1024) + 7, 1); // 2 bad blocks
        string[] held = ["q7x2.vol00+01.par2", "q7x2.vol01+02.par2", "q7x2.vol03+04.par2"]; // an obfuscated post

        PostProcessResult need = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [a, setA[0]], RecoveryBlocksOnServer = 7, HeldBackVolumes = held }, null,
            CancellationToken.None);

        Assert.Equal(PostProcessOutcome.NeedRecoveryBlocks, need.Outcome);
        Assert.Equal(2, need.AdditionalBlocksNeeded);
        Assert.Equal(new[] { "q7x2.vol01+02.par2" }, need.VolumesToFetch);
    }

    [Fact]
    public async Task SetThatCannotBeRepaired_DoesNotKeepTheOtherSetsArchiveFromBeingExtracted()
    {
        using var dir = new TempDir();
        string good = dir.PathOf("good.zip");
        string bad = dir.PathOf("bad.zip");
        TestData.MakeZip(good, CompressionLevel.NoCompression, ("good.txt", TestData.Random(10_000, 31)));
        TestData.MakeZip(bad, CompressionLevel.NoCompression, ("bad.txt", TestData.Random(10_000, 32)));
        IReadOnlyList<string> goodPar2 = await Par2Creator.CreateAsync([good], dir.PathOf("good"), 1024, 2);
        IReadOnlyList<string> badPar2 = await Par2Creator.CreateAsync([bad], dir.PathOf("bad"), 1024, 1);
        for (int k = 0; k < 3; k++) TestData.Corrupt(bad, (k * 1024) + 100, 1); // 3 bad blocks, 1 recovery block

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [good, bad, .. goodPar2, .. badPar2], DeleteArchivesAfterExtract = true }, null,
            CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Failed, result.Outcome);
        Assert.Equal("bad.par2: 3 blocks damaged, 1 recovery block available, extracted 1 archive", result.Summary);
        Assert.True(File.Exists(dir.PathOf("good.txt")));
        Assert.False(File.Exists(dir.PathOf("bad.txt")));
        Assert.True(File.Exists(good), "nothing is deleted when the job failed");
    }

    [Theory]
    [InlineData(new[] { 1, 2, 4, 8 }, 4, new[] { 2 })]
    [InlineData(new[] { 1, 2, 4, 8 }, 5, new[] { 0, 2 })]
    [InlineData(new[] { 1, 2, 4, 8 }, 3, new[] { 0, 1 })]
    [InlineData(new[] { 8, 1, 2, 4 }, 15, new[] { 0, 1, 2, 3 })]
    [InlineData(new[] { 4, 4, 1 }, 5, new[] { 0, 2 })]
    [InlineData(new[] { 1, 2, 4, 8 }, 16, null)]
    public void ChooseVolumes_TakesTheFewestBlocks_ThenTheFewestVolumes(int[] blocks, int need, int[]? expected) =>
        Assert.Equal(expected, PostProcessor.ChooseVolumes(blocks, need));

    [Fact]
    public void ChooseVolumes_ManyVolumes_CoversTheNeedGreedily()
    {
        int[] blocks = Enumerable.Repeat(3, 20).Append(10).ToArray();
        Assert.Equal(new[] { 20 }, PostProcessor.ChooseVolumes(blocks, 10));

        int[] small = Enumerable.Repeat(3, 20).ToArray();
        List<int> chosen = PostProcessor.ChooseVolumes(small, 7)!;
        Assert.Equal(3, chosen.Count);
        Assert.Null(PostProcessor.ChooseVolumes(small, 61));
    }

    [Theory]
    [InlineData("x.vol07+08.par2", "x")]
    [InlineData("x.par2", "x")]
    [InlineData("x (1).par2", "x")]
    [InlineData("Some.Movie.2024.vol015+16.PAR2", "Some.Movie.2024")]
    [InlineData("x.vol20-29.par2", "x")]
    [InlineData("a8f3e1c9", "a8f3e1c9")]
    public void Par2BaseName_IsWhatTheFilesOfASetShare(string name, string expected) =>
        Assert.Equal(expected, PostProcessor.Par2BaseName(name));

    // ---- files PAR2 moved are reported ------------------------------------------------------------------------------------

    [Fact]
    public async Task MovedFiles_TellWhereTheDataOfEachRequestedFileIsNow()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 20_000], 1024, recovery: 4);
        string intact = dir.PathOf("a1b2c3");
        string damaged = dir.PathOf("d4e5f6");
        File.Move(data[0], intact);
        File.Move(data[1], damaged);
        TestData.Corrupt(damaged, 18_000, 1);

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [intact, damaged, .. par2] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(2, result.MovedFiles.Count);
        Assert.Equal(data[0], result.MovedFiles[intact]);
        Assert.Equal(data[1], result.MovedFiles[damaged.ToUpperInvariant()]); // paths compare case-insensitively
        Assert.False(File.Exists(intact) || File.Exists(damaged));
    }

    [Fact]
    public async Task MovedFiles_FollowSwappedNames()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 20_000], 1024, recovery: 2);
        byte[] first = File.ReadAllBytes(data[0]);
        byte[] second = File.ReadAllBytes(data[1]);
        string swap = dir.PathOf("swap.tmp");
        File.Move(data[0], swap);
        File.Move(data[1], data[0]);
        File.Move(swap, data[1]);

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [data[0], data[1], .. par2] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal("Renamed 2 files", result.Summary);
        Assert.Equal(first, File.ReadAllBytes(data[0]));
        Assert.Equal(second, File.ReadAllBytes(data[1]));
        Assert.Equal(data[1], result.MovedFiles[data[0]]); // the file saved as file0.bin held file1's data
        Assert.Equal(data[0], result.MovedFiles[data[1]]);
    }

    // ---- disk space for archives a program extracts ---------------------------------------------------------------------

    [Fact]
    public async Task ArchiveDeclaringMoreThanTheSpaceToSpare_IsRefusedBeforeAnythingIsWritten()
    {
        using var dir = new TempDir();
        TestData.MakeZip(dir.PathOf("pack.zip"), ("a.bin", TestData.Random(20_000, 41)));
        var tight = new ExtractLimits { FreeSpace = _ => 30_000 }; // half of it stays free: 15,000 bytes to spare
        var roomy = new ExtractLimits { FreeSpace = _ => 1L << 40 };

        ExtractResult refused = await ArchiveExtractor.ExtractAsync(dir.Root, null, null, new ExtractorTools(null, null), null, tight, new ListLog(),
            null, CancellationToken.None);
        Assert.False(refused.Success);
        Assert.Contains("not enough disk space", refused.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "pack.zip" }, dir.Names());

        ExtractResult extracted = await ArchiveExtractor.ExtractAsync(dir.Root, null, null, new ExtractorTools(null, null), null, roomy, new ListLog(),
            null, CancellationToken.None);
        Assert.True(extracted.Success, extracted.Message);
        Assert.True(File.Exists(dir.PathOf("a.bin")));
    }

    [Fact]
    public async Task ZipThatGoesToSevenZip_IsCheckedWithTheSizesOfAllItsEntries()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("lzma.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("a.bin", TestData.Random(20_000, 42)), ("b.bin", TestData.Random(20_000, 43)));
        TestData.SetZipMethod(zip, 14); // LZMA: System.IO.Compression cannot decode it, 7-Zip (here cmd.exe, exiting with 0) can
        var tools = new ExtractorTools(Cmd, null);

        ExtractResult refused = await ArchiveExtractor.ExtractAsync(dir.Root, null, null, tools, null, new ExtractLimits { FreeSpace = _ => 60_000 },
            new ListLog(), null, CancellationToken.None);
        Assert.False(refused.Success);
        Assert.Contains("not enough disk space", refused.Message, StringComparison.Ordinal);

        ExtractResult handedOn = await ArchiveExtractor.ExtractAsync(dir.Root, null, null, tools, null, new ExtractLimits { FreeSpace = _ => 1L << 40 },
            new ListLog(), null, CancellationToken.None);
        Assert.True(handedOn.Success, handedOn.Message);
    }

    [Fact]
    public void ListedSizes_AreReadFromTheTechnicalListingsOfSevenZipAndUnrar()
    {
        string sevenZip = string.Join("\r\n",
            "7-Zip 23.01 (x64)", "", "Listing archive: x.7z", "", "--", "Path = x.7z", "Type = 7z",
            "Comment = release notes", "Size = 999999999999", "Physical Size = 1234", "", "----------", "Path = a.txt", "Size = 100",
            "Packed Size = 50", "", "Path = folder", "Folder = +", "Size = 0", "", "Path = b.bin", "Size = 2000", "", "Path = b.bin", "Size = 2000", "");
        Assert.Equal(2100, ArchiveExtractor.ListedSizeSevenZip(sevenZip));

        string unrar = string.Join("\n",
            "UNRAR 6.24 freeware", "", "Archive: x.part1.rar", "Details: RAR 5, volume", "",
            "        Name: a.txt", "        Type: File", "        Size: 100", " Packed size: 50", "",
            "        Name: big.bin", "        Type: File", "        Size: 5000", " Packed size: 2500", "",
            "Archive: x.part2.rar", "", "        Name: big.bin", "        Type: File", "        Size: 5000", " Packed size: 2500");
        Assert.Equal(5100, ArchiveExtractor.ListedSizeUnrar(unrar));

        Assert.Equal(0, ArchiveExtractor.ListedSizeSevenZip("Microsoft Windows [Version 10.0]\r\nC:\\>"));
        Assert.Equal(0, ArchiveExtractor.ListedSizeUnrar(""));
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task ProgramFillingTheDisk_IsStopped()
    {
        var watch = Stopwatch.StartNew();

        ToolRun run = await ExternalTools.RunAsync(Cmd, ["/d", "/c", "ping -n 30 127.0.0.1"], Path.GetTempPath(),
            () => watch.ElapsedMilliseconds > 300, CancellationToken.None);

        Assert.True(run.Aborted);
        Assert.True(watch.Elapsed < TestTiming.Limit(15_000), $"took {watch.Elapsed}");

        ToolRun quick = await ExternalTools.RunAsync(Cmd, ["/d", "/c", "exit 3"], Path.GetTempPath(), () => false, CancellationToken.None);
        Assert.False(quick.Aborted);
        Assert.Equal(3, quick.ExitCode);
    }

    // ---- what a crash during an extraction leaves behind --------------------------------------------------------------------

    [Fact]
    public void LeftoverPrivateFolders_AreRemoved_OtherFoldersAndLinksAreNot()
    {
        using var dir = new TempDir();
        using var outside = new TempDir();
        outside.Write("victim.txt", [9]);
        string leftover = dir.PathOf("_gleaner-unpack-0badf00d");
        dir.Write(Path.Combine("_gleaner-unpack-0badf00d", "sub", "part.bin"), [1, 2, 3]);
        dir.Write(Path.Combine("_gleaner-unpack-photos", "keep.jpg"), [4]);
        Directory.CreateDirectory(dir.PathOf("_gleaner-unpack-0badf00d1"));
        TestData.MakeJunction(dir.PathOf("_gleaner-unpack-deadbeef"), outside.Root);
        var log = new ListLog();

        ArchiveExtractor.RemoveLeftoverStagingFolders(dir.Root, log);

        Assert.False(Directory.Exists(leftover));
        Assert.True(File.Exists(dir.PathOf(Path.Combine("_gleaner-unpack-photos", "keep.jpg"))));
        Assert.True(Directory.Exists(dir.PathOf("_gleaner-unpack-0badf00d1")));
        Assert.True(Directory.Exists(dir.PathOf("_gleaner-unpack-deadbeef")));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(outside.PathOf("victim.txt")));
        Assert.Contains("interrupted extraction", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void FileAlreadyInPlaceWithTheSameContent_IsNotAddedTwice_ADifferentOneIs()
    {
        using var staging = new TempDir();
        using var destination = new TempDir();
        destination.Write("same.txt", [1, 2, 3]);
        destination.Write("other.txt", [7]);
        staging.Write("same.txt", [1, 2, 3]);
        staging.Write("other.txt", [8]);
        var moved = new List<string>();

        string? error = ArchiveExtractor.MoveContents(staging.Root, destination.Root, moved);

        Assert.Null(error);
        Assert.Equal(new[] { "other (1).txt", "other.txt", "same.txt" }, destination.Names());
        Assert.Equal(new[] { destination.PathOf("other (1).txt") }, moved);
        Assert.Empty(Directory.GetFiles(staging.Root));
    }
}
