using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class Par2RepairTests
{
    private const int Scalar = (int)Gf16Kernel.Scalar;
    private const int Vector = (int)Gf16Kernel.Vector128;
    private const int Avx2 = (int)Gf16Kernel.Avx2;

    /// <summary>seed, slice size, recovery blocks, damaged slices, kernel, small memory budget (forces several passes).</summary>
    public static TheoryData<int, int, int, int, int, bool> Cases => new()
    {
        { 1, 1024, 1, 1, Scalar, false },
        { 2, 1024, 4, 4, Vector, false },
        { 3, 4096, 8, 5, Avx2, false },
        { 4, 16384, 6, 6, Scalar, true },
        { 5, 16384, 6, 6, Vector, true },
        { 6, 16384, 7, 7, Avx2, true },
        { 7, 64, 20, 20, Avx2, false },
        { 8, 512, 40, 33, Vector, false },
        { 9, 4, 18, 18, Scalar, false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task RandomFiles_AreRepairedByteExact(int seed, int sliceSize, int recovery, int bad, int kernelIndex, bool smallBudget)
    {
        var kernel = (Gf16Kernel)kernelIndex;
        if (!Gf16.IsSupported(kernel)) kernel = Gf16Kernel.Scalar;
        var random = new Random(seed);
        using var dir = new TempDir();
        int[] sizes =
        [
            (sliceSize * random.Next(bad + 2, bad + 8)) + random.Next(1, sliceSize),
            1,
            3,
            random.Next(1, sliceSize + 1),
            sliceSize * 3,
            (sliceSize * random.Next(1, 5)) + 2,
        ];
        var (data, par2) = await Par2Fixture.CreateAsync(dir, sizes, sliceSize, recovery, volumes: 2, seed: seed * 100);
        Dictionary<string, byte[]> originals = data.ToDictionary(p => p, File.ReadAllBytes);
        Par2Set set = Par2Set.Load(par2);

        // Damage `bad` distinct slices anywhere in the set; a chosen one-slice file is sometimes deleted instead.
        var slices = new List<(int File, int Block)>();
        for (int i = 0; i < set.Files.Count; i++)
        {
            for (int b = 0; b < set.Files[i].BlockCount; b++) slices.Add((i, b));
        }
        foreach ((int file, int block) in slices.OrderBy(_ => random.Next()).Take(bad).ToList())
        {
            Par2FileDescription f = set.Files[file];
            string path = dir.PathOf(f.Name);
            if (f.BlockCount == 1 && random.Next(2) == 0)
            {
                File.Delete(path);
                continue;
            }
            long start = (long)block * sliceSize;
            TestData.Corrupt(path, start + random.Next(0, (int)Math.Min(sliceSize, f.Length - start)), 1);
        }

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.Equal(bad, verify.MissingBlocks);
        Assert.True(verify.Repairable);

        var options = new RsOptions
        {
            Kernel = kernel,
            MemoryBudget = smallBudget ? 8 * 1024 : 64L << 20,
            BatchSize = smallBudget ? 3 : 16,
            TileSize = smallBudget ? 128 : 16 * 1024,
            MaxDegreeOfParallelism = smallBudget ? 2 : Environment.ProcessorCount,
        };
        var progress = new Collect<double>();
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root, progress, options, CancellationToken.None));

        Assert.True(verify.AllOk);
        foreach ((string path, byte[] content) in originals) Assert.Equal(content, File.ReadAllBytes(path));
        Assert.True(Par2Verifier.Verify(set, dir.Root).AllOk);
        AssertNoLeftovers(dir);
        IReadOnlyList<double> values = progress.Values;
        Assert.Equal(1.0, values[^1]);
        for (int i = 1; i < values.Count; i++) Assert.True(values[i] >= values[i - 1]);
    }

    [Fact]
    public async Task InsufficientRecovery_ReturnsFalse_AndTouchesNothing()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [(10 * 1024) + 5, 3000], 1024, recovery: 2);
        TestData.Corrupt(data[0], 100, 1);
        TestData.Corrupt(data[0], 3000, 1);
        TestData.Corrupt(data[0], 7000, 1);
        File.Move(data[1], dir.PathOf("obfuscated")); // must not be renamed back either
        Dictionary<string, byte[]> before = Par2Fixture.Snapshot(dir);
        Dictionary<string, DateTime> times = Directory.GetFiles(dir.Root).ToDictionary(p => p, File.GetLastWriteTimeUtc);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.Equal(3, verify.MissingBlocks);
        Assert.Equal(2, verify.RecoveryBlocksAvailable);
        Assert.False(verify.Repairable);

        Assert.False(await Par2Repairer.RepairAsync(set, verify, dir.Root));

        Dictionary<string, byte[]> after = Par2Fixture.Snapshot(dir);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach ((string name, byte[] bytes) in before) Assert.Equal(bytes, after[name]);
        foreach ((string path, DateTime time) in times) Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        Assert.Equal(Par2FileState.Damaged, verify.Files.Single(f => f.File.Name == "file0.bin").State);
        Assert.Equal(Par2FileState.Renamed, verify.Files.Single(f => f.File.Name == "file1.bin").State);
    }

    [Fact]
    public async Task MissingRenamedAndDamagedFiles_AreFixedTogether()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [5000, 6000, 7000, 100], 1024, recovery: 12, volumes: 3);
        Dictionary<string, byte[]> originals = data.ToDictionary(p => p, File.ReadAllBytes);
        File.Delete(data[0]);
        File.Move(data[1], dir.PathOf("x1y2z3"));
        TestData.Corrupt(data[2], 10, 1);
        TestData.Corrupt(data[2], 6500, 1);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.Equal(5 + 2, verify.MissingBlocks);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));

        Assert.True(verify.AllOk);
        foreach ((string path, byte[] content) in originals) Assert.Equal(content, File.ReadAllBytes(path));
        Assert.False(File.Exists(dir.PathOf("x1y2z3")));
        AssertNoLeftovers(dir);
    }

    [Fact]
    public async Task ManyMissingSlices_UseTheFullMatrixPath()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [80 * 256, 7 * 256], 256, recovery: 45, volumes: 4);
        Dictionary<string, byte[]> originals = data.ToDictionary(p => p, File.ReadAllBytes);
        File.Delete(data[1]);
        for (int b = 0; b < 80; b += 2) TestData.Corrupt(data[0], (b * 256) + 3, 1);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.Equal(40 + 7, verify.MissingBlocks);
        Assert.False(verify.Repairable);
        Assert.False(await Par2Repairer.RepairAsync(set, verify, dir.Root));

        // Two more blocks are enough to bring back the deleted file; the damaged one keeps 40 bad slices.
        File.WriteAllBytes(data[1], originals[data[1]]);
        verify = Par2Verifier.Verify(set, dir.Root);
        Assert.Equal(40, verify.MissingBlocks);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));
        foreach ((string path, byte[] content) in originals) Assert.Equal(content, File.ReadAllBytes(path));
        AssertNoLeftovers(dir);
    }

    [Fact]
    public async Task UnrelatedFileAtTargetName_IsKept_AndTheRepairedFileGetsAnotherName()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [8 * 1024], 1024, recovery: 8);
        byte[] original = File.ReadAllBytes(data[0]);
        byte[] unrelated = TestData.Random(5000, 999);
        File.WriteAllBytes(data[0], unrelated);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.Equal(8, verify.MissingBlocks);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));

        Par2FileResult file = Assert.Single(verify.Files);
        Assert.Equal(Par2FileState.Renamed, file.State);
        Assert.Equal(dir.PathOf("file0 (1).bin"), file.FoundPath);
        Assert.Equal(original, File.ReadAllBytes(file.FoundPath!));
        Assert.Equal(unrelated, File.ReadAllBytes(data[0]));
        AssertNoLeftovers(dir);
    }

    [Fact]
    public async Task DamagedCopyBesideIntactRenamedCopy_IsReplaced()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [6000], 1024, recovery: 1);
        byte[] original = File.ReadAllBytes(data[0]);
        File.Copy(data[0], dir.PathOf("intact.copy"));
        TestData.Corrupt(data[0], 2000, 1);
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.True(verify.NeedsRenameOnly);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));

        Assert.True(verify.AllOk);
        Assert.Equal(original, File.ReadAllBytes(data[0]));
        Assert.False(File.Exists(dir.PathOf("intact.copy")));
        AssertNoLeftovers(dir);
    }

    [Fact]
    public async Task ExtendedFile_IsTruncated_WithoutRecoveryBlocks()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [3000], 1024, recovery: 0);
        byte[] original = File.ReadAllBytes(data[0]);
        File.AppendAllText(data[0], "junk");
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.False(verify.AllOk);
        Assert.Equal(0, verify.MissingBlocks);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));
        Assert.Equal(original, File.ReadAllBytes(data[0]));
        AssertNoLeftovers(dir);
    }

    [Fact]
    public async Task LargeSlices_AreStreamed()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [2_500_000], 1 << 20, recovery: 2);
        byte[] original = File.ReadAllBytes(data[0]);
        TestData.Corrupt(data[0], (1 << 20) + 12345, 3);
        Par2Set set = Par2Set.Load(par2);
        Assert.Equal(2, set.RecoverySlices.Count); // 1 MiB recovery packets take the streaming read path

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.Equal(new[] { 1 }, Assert.Single(verify.Files).BadBlocks);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));
        Assert.Equal(original, File.ReadAllBytes(data[0]));
    }

    [Fact]
    public async Task Cancellation_Throws_AndLeavesTheFilesAlone()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000], 1024, recovery: 4);
        TestData.Corrupt(data[0], 100, 1);
        TestData.Corrupt(data[0], 5000, 1);
        byte[] damaged = File.ReadAllBytes(data[0]);
        Par2Set set = Par2Set.Load(par2);
        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Par2Repairer.RepairAsync(set, verify, dir.Root, null, cts.Token));
        Assert.Equal(damaged, File.ReadAllBytes(data[0]));
        AssertNoLeftovers(dir);
    }

    [Fact]
    public async Task ResultOfAnotherSet_IsRejected()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [3000], 1024, recovery: 1);
        using var other = new TempDir();
        var (_, otherPar2) = await Par2Fixture.CreateAsync(other, [3000], 1024, recovery: 1, seed: 7);
        Par2Set set = Par2Set.Load(par2);
        Par2VerifyResult foreign = Par2Verifier.Verify(Par2Set.Load(otherPar2), other.Root);
        await Assert.ThrowsAsync<ArgumentException>(() => Par2Repairer.RepairAsync(set, foreign, dir.Root));
    }

    private static void AssertNoLeftovers(TempDir dir) =>
        Assert.DoesNotContain(dir.Names(), n => n.EndsWith(".gleaner-repair", StringComparison.OrdinalIgnoreCase)
            || n.Contains(".damaged", StringComparison.OrdinalIgnoreCase) || n.Contains(".gleaner-rename", StringComparison.OrdinalIgnoreCase));
}
