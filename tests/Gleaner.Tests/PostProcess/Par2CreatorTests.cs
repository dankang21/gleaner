using System.Security.Cryptography;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class Par2CreatorTests
{
    private const int SliceSize = 4096;

    /// <summary>Sizes chosen to hit every edge: partial last slice, tiny file, just over 16 KiB, exact multiple.</summary>
    private static NaivePar2.Source[] Sources() =>
    [
        new("alpha.bin", TestData.Random(50_000, 1)),
        new("b.txt", TestData.Random(5, 2)),
        new("gamma dat.iso", TestData.Random((16 * 1024) + 3, 3)),
        new("delta.bin", TestData.Random(8192, 4)),
    ];

    private static List<string> WriteSources(TempDir dir, IEnumerable<NaivePar2.Source> sources) =>
        sources.Select(s => dir.Write(s.Name, s.Data)).ToList();

    [Fact]
    public async Task Creator_MatchesNaiveReference_ByteForByte()
    {
        using var dir = new TempDir();
        NaivePar2.Source[] sources = Sources();
        List<string> paths = WriteSources(dir, sources);

        IReadOnlyList<string> written = await Par2Creator.CreateAsync(paths, dir.PathOf("set"), SliceSize, recoveryBlocks: 7, volumes: 3);

        Assert.Equal(
            new[] { dir.PathOf("set.par2"), dir.PathOf("set.vol00+01.par2"), dir.PathOf("set.vol01+02.par2"), dir.PathOf("set.vol03+04.par2") },
            written);
        List<NaivePar2.Source> sorted = NaivePar2.Sorted(sources);
        Assert.Equal(NaivePar2.IndexFile(sorted, SliceSize, Par2Creator.CreatorText), File.ReadAllBytes(written[0]));
        Assert.Equal(NaivePar2.VolumeFile(sorted, SliceSize, Par2Creator.CreatorText, 0, 1), File.ReadAllBytes(written[1]));
        Assert.Equal(NaivePar2.VolumeFile(sorted, SliceSize, Par2Creator.CreatorText, 1, 2), File.ReadAllBytes(written[2]));
        Assert.Equal(NaivePar2.VolumeFile(sorted, SliceSize, Par2Creator.CreatorText, 3, 4), File.ReadAllBytes(written[3]));
    }

    [Fact]
    public async Task CreatedSet_LoadsBackWithEveryField()
    {
        using var dir = new TempDir();
        NaivePar2.Source[] sources = Sources();
        List<string> paths = WriteSources(dir, sources);
        IReadOnlyList<string> written = await Par2Creator.CreateAsync(paths, dir.PathOf("set.par2"), SliceSize, recoveryBlocks: 5, volumes: 2);

        Par2Set set = Par2Set.Load(written);
        List<NaivePar2.Source> sorted = NaivePar2.Sorted(sources);

        Assert.Equal(NaivePar2.SetId(sorted, SliceSize), set.RecoverySetId);
        Assert.Equal(SliceSize, set.SliceSize);
        Assert.True(set.IsComplete);
        Assert.Empty(set.NonRecoverableFiles);
        Assert.Equal(Par2Creator.CreatorText, set.Creator);
        Assert.Equal(written.Order(StringComparer.OrdinalIgnoreCase), set.Par2Files.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(sorted.Count, set.Files.Count);

        List<byte[]> inputs = NaivePar2.InputSlices(sorted, SliceSize);
        Assert.Equal(inputs.Count, set.TotalBlocks);
        for (int i = 0; i < sorted.Count; i++)
        {
            NaivePar2.Source expected = sorted[i];
            Par2FileDescription actual = set.Files[i];
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.Data.Length, actual.Length);
            Assert.Equal(expected.FileId, actual.FileId);
            Assert.Equal(expected.Md5, actual.Md5);
            Assert.Equal(expected.Md5First16K, actual.Md5First16K);
            List<byte[]> slices = expected.Slices(SliceSize);
            Assert.Equal(slices.Count, actual.BlockCount);
            Assert.NotNull(actual.Blocks);
            Assert.Equal(slices.Count, actual.Blocks.Length);
            for (int b = 0; b < slices.Count; b++)
            {
                Assert.Equal(MD5.HashData(slices[b]), actual.Blocks[b].Md5);
                Assert.Equal(NaivePar2.Crc32(slices[b]), actual.Blocks[b].Crc32);
            }
        }

        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, set.RecoverySlices.Select(r => r.Exponent));
        foreach (Par2RecoverySlice slice in set.RecoverySlices)
        {
            byte[] data = new byte[SliceSize];
            using (var stream = File.OpenRead(slice.Path))
            {
                stream.Position = slice.DataOffset;
                stream.ReadExactly(data);
            }
            Assert.Equal(NaivePar2.RecoverySlice(inputs, SliceSize, slice.Exponent), data);
        }
    }

    [Fact]
    public async Task MultiPassAndEveryKernel_ProduceIdenticalOutput()
    {
        using var dir = new TempDir();
        List<string> paths = WriteSources(dir, Sources());
        const int slice = 16 * 1024; // larger than the engine's minimum chunk, so a small budget forces several passes
        IReadOnlyList<string> reference = await Par2Creator.CreateAsync(paths, dir.PathOf("ref"), slice, recoveryBlocks: 6, volumes: 1);

        for (int k = 0; k <= 2; k++)
        {
            var kernel = (Gf16Kernel)k;
            if (!Gf16.IsSupported(kernel)) continue;
            var options = new RsOptions { MemoryBudget = 8 * 1024, BatchSize = 2, TileSize = 64, MaxDegreeOfParallelism = 3, Kernel = kernel };
            IReadOnlyList<string> other = await Par2Creator.CreateCoreAsync(paths, dir.PathOf($"k{k}"), slice, 6, 1, options, CancellationToken.None);
            Assert.Equal(reference.Count, other.Count);
            for (int i = 0; i < reference.Count; i++) Assert.Equal(File.ReadAllBytes(reference[i]), File.ReadAllBytes(other[i]));
        }

        // A tiny slice size skips the lookup tables (direct log/antilog path).
        using var tiny = new TempDir();
        NaivePar2.Source[] small = [new("one.bin", TestData.Random(1000, 9)), new("two.bin", TestData.Random(333, 10))];
        List<string> smallPaths = WriteSources(tiny, small);
        IReadOnlyList<string> tinySet = await Par2Creator.CreateAsync(smallPaths, tiny.PathOf("t"), 64, recoveryBlocks: 3);
        Assert.Equal(NaivePar2.VolumeFile(NaivePar2.Sorted(small), 64, Par2Creator.CreatorText, 0, 3), File.ReadAllBytes(tinySet[1]));
    }

    [Theory]
    [InlineData(10, 4, new[] { 0, 1, 1, 2, 3, 4, 7, 3 })]
    [InlineData(3, 5, new[] { 0, 1, 1, 1, 2, 1 })]
    [InlineData(1, 1, new[] { 0, 1 })]
    [InlineData(100, 3, new[] { 0, 1, 1, 2, 3, 97 })]
    [InlineData(0, 3, new int[0])]
    public void PlanVolumes_DoublesSizesAndCoversEveryBlock(int blocks, int volumes, int[] expectedPairs)
    {
        IReadOnlyList<(int Start, int Count)> plan = Par2Creator.PlanVolumes(blocks, volumes);
        Assert.Equal(expectedPairs, plan.SelectMany(p => new[] { p.Start, p.Count }));
        Assert.Equal(blocks, plan.Sum(p => p.Count));
    }

    [Fact]
    public async Task VolumeNames_FollowTheConvention_AndCountTheirBlocks()
    {
        using var dir = new TempDir();
        List<string> paths = WriteSources(dir, [new NaivePar2.Source("x.bin", TestData.Random(30_000, 5))]);
        IReadOnlyList<string> written = await Par2Creator.CreateAsync(paths, dir.PathOf("x"), 1024, recoveryBlocks: 10, volumes: 4);
        Assert.Equal(new[] { "x.par2", "x.vol00+01.par2", "x.vol01+02.par2", "x.vol03+04.par2", "x.vol07+03.par2" }, written.Select(p => Path.GetFileName(p)));
        Assert.Equal(new[] { 0, 1, 2, 4, 3 }, written.Select(p => PostProcessor.RecoveryBlocksFromName(Path.GetFileName(p))));

        // Each volume holds exactly the blocks its name announces.
        foreach (string volume in written.Skip(1))
        {
            Par2Set set = Par2Set.Load([volume]);
            Assert.Equal(PostProcessor.RecoveryBlocksFromName(Path.GetFileName(volume)), set.RecoverySlices.Count);
            Assert.True(set.IsComplete);
        }
    }

    [Fact]
    public async Task Create_WithoutRecoveryBlocks_WritesOnlyTheIndex_AndSkipsEmptyFiles()
    {
        using var dir = new TempDir();
        string data = dir.Write("data.bin", TestData.Random(10_000, 6));
        string empty = dir.Write("empty.txt", []);
        IReadOnlyList<string> written = await Par2Creator.CreateAsync([data, empty], dir.PathOf("only"), 4096, recoveryBlocks: 0);
        Assert.Equal(new[] { dir.PathOf("only.par2") }, written);
        Par2Set set = Par2Set.Load(written);
        Assert.Equal(new[] { "data.bin" }, set.Files.Select(f => f.Name));
        Assert.Empty(set.RecoverySlices);

        IReadOnlyList<string> sync = Par2Creator.Create([data], dir.PathOf("sync"), 4096, recoveryBlocks: 2);
        Assert.Equal(2, sync.Count);
        Assert.Equal(File.ReadAllBytes(written[0]).Length, File.ReadAllBytes(sync[0]).Length);
    }

    [Fact]
    public async Task Create_RejectsInvalidArguments()
    {
        using var dir = new TempDir();
        string a = dir.Write("a.bin", TestData.Random(100, 7));
        string empty = dir.Write("e.bin", []);
        Directory.CreateDirectory(dir.PathOf("sub"));
        string sameName = dir.Write(Path.Combine("sub", "a.bin"), TestData.Random(100, 8));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Par2Creator.CreateAsync([a], dir.PathOf("p"), 0, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Par2Creator.CreateAsync([a], dir.PathOf("p"), 6, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Par2Creator.CreateAsync([a], dir.PathOf("p"), 4096, 65535));
        await Assert.ThrowsAsync<ArgumentException>(() => Par2Creator.CreateAsync([a, sameName], dir.PathOf("p"), 4096, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Par2Creator.CreateAsync([empty], dir.PathOf("p"), 4096, 1));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Par2Creator.CreateAsync([dir.PathOf("missing.bin")], dir.PathOf("p"), 4096, 1));
        Assert.DoesNotContain(dir.Names(), n => n.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Create_TooManySlices_IsRejected()
    {
        using var dir = new TempDir();
        string big = dir.Write("big.bin", new byte[(32768 * 4) + 4]);
        await Assert.ThrowsAsync<ArgumentException>(() => Par2Creator.CreateAsync([big], dir.PathOf("p"), 4, 1));
        Assert.DoesNotContain(dir.Names(), n => n.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
    }
}
