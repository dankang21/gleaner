using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class Par2VerifyTests
{
    private const int Slice = 1024;

    [Fact]
    public async Task IntactFiles_VerifyOk()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [10 * Slice + 7, 1, 3 * Slice], Slice, recovery: 5, volumes: 2);
        Par2Set set = Par2Set.Load(par2);
        var progress = new Collect<double>();

        Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root, progress);

        Assert.True(result.AllOk);
        Assert.False(result.NeedsRenameOnly);
        Assert.True(result.Repairable);
        Assert.Equal(0, result.MissingBlocks);
        Assert.Equal(11 + 1 + 3, result.TotalBlocks);
        Assert.Equal(5, result.RecoveryBlocksAvailable);
        Assert.All(result.Files, f => Assert.Equal(Par2FileState.Ok, f.State));
        Assert.Equal(data.Order(StringComparer.OrdinalIgnoreCase), result.Files.Select(f => f.FoundPath!).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(1.0, progress.Values[^1]);
    }

    [Fact]
    public async Task MissingFile_CountsAllItsBlocks()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [5 * Slice + 1, 2 * Slice], Slice, recovery: 6);
        File.Delete(data[0]);

        Par2VerifyResult result = Par2Verifier.Verify(Par2Set.Load(par2), dir.Root);

        Par2FileResult missing = result.Files.Single(f => f.File.Name == "file0.bin");
        Assert.Equal(Par2FileState.Missing, missing.State);
        Assert.Null(missing.FoundPath);
        Assert.Equal(6, result.MissingBlocks);
        Assert.True(result.Repairable);
        Assert.False(result.AllOk);
        Assert.False(result.NeedsRenameOnly);
    }

    [Fact]
    public async Task DamagedMiddle_ReportsExactlyTheBadBlocks()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [9 * Slice + 100, 2 * Slice], Slice, recovery: 2);
        TestData.Corrupt(data[0], (2 * Slice) + 17, 1);
        TestData.Corrupt(data[0], (5 * Slice) + Slice - 1, 1);
        TestData.Corrupt(data[0], (9 * Slice) + 99, 1); // the last, partial slice

        Par2VerifyResult result = Par2Verifier.Verify(Par2Set.Load(par2), dir.Root);

        Par2FileResult damaged = result.Files.Single(f => f.File.Name == "file0.bin");
        Assert.Equal(Par2FileState.Damaged, damaged.State);
        Assert.Equal(data[0], damaged.FoundPath);
        Assert.Equal(new[] { 2, 5, 9 }, damaged.BadBlocks);
        Assert.Equal(3, result.MissingBlocks);
        Assert.False(result.Repairable);
        Assert.Equal(Par2FileState.Ok, result.Files.Single(f => f.File.Name == "file1.bin").State);
    }

    [Fact]
    public async Task TruncatedAndExtendedFiles_AreDamagedFromTheChangePoint()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [6 * Slice, 3 * Slice + 5], Slice, recovery: 2);
        using (var stream = new FileStream(data[0], FileMode.Open)) stream.SetLength((3 * Slice) + 10);
        File.AppendAllText(data[1], "trailing garbage");

        Par2VerifyResult result = Par2Verifier.Verify(Par2Set.Load(par2), dir.Root);

        Assert.Equal(new[] { 3, 4, 5 }, result.Files.Single(f => f.File.Name == "file0.bin").BadBlocks);
        // Only bytes past the end are wrong: every slice is intact, so the repair just truncates (no recovery block needed).
        Par2FileResult longer = result.Files.Single(f => f.File.Name == "file1.bin");
        Assert.Equal(Par2FileState.Damaged, longer.State);
        Assert.Empty(longer.BadBlocks);
        Assert.Equal(3, result.MissingBlocks);
    }

    [Fact]
    public async Task RenamedFile_IsFoundBy16KHash_AndRestored()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [40_000, 3000], Slice, recovery: 2);
        string obfuscated = dir.PathOf("a8f7e6d5c4b3");
        File.Move(data[0], obfuscated);
        byte[] expected = File.ReadAllBytes(obfuscated);
        // A decoy of the same length that shares the first 16 KiB but differs afterwards is not taken for the file.
        byte[] decoy = (byte[])expected.Clone();
        decoy[^1] ^= 1;
        dir.Write("decoy.bin", decoy);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root);

        Par2FileResult renamed = result.Files.Single(f => f.File.Name == "file0.bin");
        Assert.Equal(Par2FileState.Renamed, renamed.State);
        Assert.Equal(obfuscated, renamed.FoundPath);
        Assert.True(result.NeedsRenameOnly);
        Assert.Equal(0, result.MissingBlocks);

        Assert.Equal(1, Par2Verifier.RestoreRenamedFiles(result, dir.Root));
        Assert.True(result.AllOk);
        Assert.Equal(data[0], renamed.FoundPath);
        Assert.Equal(expected, File.ReadAllBytes(data[0]));
        Assert.False(File.Exists(obfuscated));
        Assert.Equal(decoy, File.ReadAllBytes(dir.PathOf("decoy.bin")));
        Assert.True(Par2Verifier.Verify(set, dir.Root).AllOk);
    }

    [Fact]
    public async Task DamagedCopyUnderAnotherName_ProvidesItsGoodSlices()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [40_000], Slice, recovery: 50);
        byte[] original = File.ReadAllBytes(data[0]);
        byte[] copy = (byte[])original.Clone();
        copy[30_000] ^= 1; // slice 29; the length and the first 16 KiB are those of the file
        File.Delete(data[0]);
        string obfuscated = dir.Write("decoy.bin", copy);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root);

        Par2FileResult file = Assert.Single(result.Files);
        Assert.Equal(Par2FileState.Damaged, file.State);
        Assert.Equal(obfuscated, file.FoundPath);
        Assert.Equal(new[] { 29 }, file.BadBlocks);
        Assert.Equal(1, result.MissingBlocks);

        // The repair rebuilds the file under its PAR2 name from the copy's good slices and leaves the copy alone.
        Assert.True(await Par2Repairer.RepairAsync(set, result, dir.Root));
        Assert.Equal(original, File.ReadAllBytes(data[0]));
        Assert.Equal(copy, File.ReadAllBytes(obfuscated));
        Assert.Equal(Par2FileState.Ok, file.State);
        Assert.Equal(data[0], file.FoundPath);
    }

    [Fact]
    public async Task DamagedCopyWithABadFirstSlice_IsFoundByItsSlices()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [40_000, 5000], Slice, recovery: 3);
        string obfuscated = dir.PathOf("x9y8z7");
        File.Move(data[0], obfuscated);
        TestData.Corrupt(obfuscated, 100, 1); // inside the first 16 KiB: the 16k hash no longer matches
        dir.Write("unrelated.bin", TestData.Random(40_000, 7)); // the same length, nothing in common
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root);

        Par2FileResult file = result.Files.Single(f => f.File.Name == "file0.bin");
        Assert.Equal(Par2FileState.Damaged, file.State);
        Assert.Equal(obfuscated, file.FoundPath);
        Assert.Equal(new[] { 0 }, file.BadBlocks);
        Assert.Equal(1, result.MissingBlocks);
        Assert.True(await Par2Repairer.RepairAsync(set, result, dir.Root));
        Assert.True(Par2Verifier.Verify(set, dir.Root).AllOk);
    }

    [Fact]
    public async Task DamagedCopiesOfTwoFilesOfTheSameLength_EachServeTheirFile()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 20_000], Slice, recovery: 4);
        byte[][] contents = data.Select(File.ReadAllBytes).ToArray();
        string first = dir.PathOf("bbbb");
        string second = dir.PathOf("aaaa");
        File.Move(data[0], first);
        File.Move(data[1], second);
        TestData.Corrupt(first, 3000, 1); // slice 2, inside the first 16 KiB
        TestData.Corrupt(second, 18_000, 1); // slice 17
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root);

        Par2FileResult f0 = result.Files.Single(f => f.File.Name == "file0.bin");
        Par2FileResult f1 = result.Files.Single(f => f.File.Name == "file1.bin");
        Assert.Equal((Par2FileState.Damaged, first), (f0.State, f0.FoundPath));
        Assert.Equal(new[] { 2 }, f0.BadBlocks);
        Assert.Equal((Par2FileState.Damaged, second), (f1.State, f1.FoundPath));
        Assert.Equal(new[] { 17 }, f1.BadBlocks);
        Assert.True(await Par2Repairer.RepairAsync(set, result, dir.Root));
        for (int i = 0; i < 2; i++) Assert.Equal(contents[i], File.ReadAllBytes(data[i]));
    }

    [Fact]
    public async Task SameLengthFiles_WithoutAnIdentifyingSlice_AreNotTakenForCopies()
    {
        using var dir = new TempDir();
        // A disk-image-like file: the first 16 KiB and slices 18-21 are zeros, slices 16-17 and 22-23 random.
        var content = new byte[24 * Slice];
        TestData.Random(2 * Slice, 1).CopyTo(content, 16 * Slice);
        TestData.Random(2 * Slice, 2).CopyTo(content, 22 * Slice);
        string path = dir.Write("image.bin", content);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([path], dir.PathOf("set"), Slice, 24);
        File.Delete(path);
        dir.Write("zeros.bin", new byte[24 * Slice]); // matches the 16k hash and every zero slice, nothing else
        dir.Write("random.bin", TestData.Random(24 * Slice, 3)); // matches nothing

        Par2VerifyResult result = Par2Verifier.Verify(Par2Set.Load(par2), dir.Root);

        Par2FileResult file = Assert.Single(result.Files);
        Assert.Equal(Par2FileState.Missing, file.State);
        Assert.Null(file.FoundPath);
        Assert.Equal(24, result.MissingBlocks);
    }

    [Fact]
    public async Task SwappedNames_AreRestored()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [5000, 7000, 9000], Slice, recovery: 1);
        byte[][] contents = data.Select(File.ReadAllBytes).ToArray();
        string temp = dir.PathOf("swap.tmp");
        File.Move(data[0], temp);
        File.Move(data[1], data[0]);
        File.Move(temp, data[1]);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root);
        Assert.True(result.NeedsRenameOnly);
        Assert.Equal(2, result.Files.Count(f => f.State == Par2FileState.Renamed));

        Assert.Equal(2, Par2Verifier.RestoreRenamedFiles(result, dir.Root));
        Assert.True(result.AllOk);
        for (int i = 0; i < 3; i++) Assert.Equal(contents[i], File.ReadAllBytes(data[i]));
        Assert.True(Par2Verifier.Verify(set, dir.Root).AllOk);
        Assert.Equal(new[] { "file0.bin", "file1.bin", "file2.bin", "set.par2", "set.vol00+01.par2" }, dir.Names());
    }

    [Fact]
    public async Task UnrelatedFileAtTargetName_IsNotTakenForADamagedCopy()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [8 * Slice], Slice, recovery: 8);
        byte[] unrelated = TestData.Random(5000, 999);
        File.WriteAllBytes(data[0], unrelated);

        Par2VerifyResult result = Par2Verifier.Verify(Par2Set.Load(par2), dir.Root);

        Par2FileResult file = Assert.Single(result.Files);
        Assert.Equal(Par2FileState.Missing, file.State);
        Assert.Null(file.FoundPath);
        Assert.Equal(8, result.MissingBlocks);
    }

    [Fact]
    public async Task PublicRestore_NeverReplacesAnExistingFile()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [4000], Slice, recovery: 1);
        string moved = dir.PathOf("renamed.bin");
        File.Move(data[0], moved);
        byte[] occupant = TestData.Random(4000, 5);
        File.WriteAllBytes(data[0], occupant);

        Par2VerifyResult result = Par2Verifier.Verify(Par2Set.Load(par2), dir.Root);
        Assert.Equal(Par2FileState.Renamed, Assert.Single(result.Files).State);

        Assert.Equal(0, Par2Verifier.RestoreRenamedFiles(result, dir.Root));
        Assert.Equal(occupant, File.ReadAllBytes(data[0]));
        Assert.True(File.Exists(moved));
        Assert.Equal(Par2FileState.Renamed, result.Files[0].State);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(100)]
    [InlineData(4096)]
    [InlineData(65537)]
    [InlineData(1_000_003)]
    public void ZeroPaddingCrc_MatchesADirectComputation(int length)
    {
        Assert.Equal(NaivePar2.Crc32(new byte[Math.Min(length, 4096)]), Par2Verifier.ZeroCrc(Math.Min(length, 4096)));
        Assert.Equal(Gleaner.Core.Decoding.Crc32.Compute(new byte[length]), Par2Verifier.ZeroCrc(length));
        Assert.Equal(0u, Par2Verifier.ZeroCrc(0));
    }

    [Fact]
    public async Task Verify_IsCancellable()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [4000], Slice, recovery: 1);
        Par2Set set = Par2Set.Load(par2);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Par2Verifier.Verify(set, dir.Root, null, cts.Token));
    }
}
