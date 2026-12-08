using System.IO.Compression;
using Gleaner.Core.PostProcess;
using Gleaner.DemoServer;

namespace Gleaner.Tests.DemoServer;

/// <summary>The demo pack's PAR2 files repair the zip after the article the server does not have.</summary>
public sealed class DemoPar2Tests
{
    private const string ZipName = "gleaner-demo.zip";
    private const string IndexName = "gleaner-demo.par2";

    private static IEnumerable<DecodedFile> Par2Files =>
        DemoData.BinaryFiles.Where(f => f.Name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase));

    /// <summary>Slices of the zip covered by the missing article.</summary>
    private static int[] LostSlices
    {
        get
        {
            var part = DemoData.BinaryFile(ZipName).Parts
                .Single(p => DemoContent.MissingMessageIds.Contains(p.Article.MessageId));
            int first = (int)(part.Decoded.Offset / DemoAssets.SliceSize);
            return Enumerable.Range(first, part.Decoded.DataLength / DemoAssets.SliceSize).ToArray();
        }
    }

    [Fact]
    public void VolumesAreNamedLikePar2CreatorNamesThem()
    {
        string[] names = [IndexName, "gleaner-demo.vol00+01.par2", "gleaner-demo.vol01+02.par2", "gleaner-demo.vol03+04.par2", "gleaner-demo.vol07+01.par2"];
        Assert.Equal(names, Par2Files.Select(f => f.Name));
        Assert.All(Par2Files, f => Assert.True(f.IsComplete, f.Name));
    }

    [Fact]
    public async Task ZeroFilledMissingArticleFailsVerificationAndIsRepaired()
    {
        using var folder = new DemoTempFolder();
        var zip = DemoData.BinaryFile(ZipName);
        string zipPath = folder.Write(ZipName, zip.Assemble(skip: DemoContent.MissingMessageIds));
        var par2Paths = Par2Files.Select(f => folder.Write(f.Name, f.Assemble())).ToList();

        var set = Par2Set.Load(par2Paths);
        Assert.Equal(DemoAssets.SliceSize, set.SliceSize);
        var described = Assert.Single(set.Files);
        Assert.Equal(ZipName, described.Name);
        Assert.Equal(zip.Last.FileSize, described.Length);
        Assert.Equal(DemoAssets.RecoveryBlocks, set.RecoverySlices.Count);

        var verify = Par2Verifier.Verify(set, folder.Root);
        Assert.False(verify.AllOk);
        var result = Assert.Single(verify.Files);
        Assert.Equal(Par2FileState.Damaged, result.State);
        Assert.Equal(LostSlices, result.BadBlocks.Order());
        Assert.Equal(4, verify.MissingBlocks);
        Assert.Equal(DemoAssets.RecoveryBlocks, verify.RecoveryBlocksAvailable);
        Assert.True(verify.Repairable);

        Assert.True(await Par2Repairer.RepairAsync(set, verify, folder.Root));
        Assert.True(File.ReadAllBytes(zipPath).AsSpan().SequenceEqual(zip.Assemble()), "The repaired zip differs from the posted one.");
        Assert.True(Par2Verifier.Verify(set, folder.Root).AllOk);

        string extracted = folder.PathOf("extracted");
        ZipFile.ExtractToDirectory(zipPath, extracted);
        string[] names = ["aurora.bmp", "mandelbrot.bmp", "plasma.bmp", "readme.txt", "test-card.bmp"];
        Assert.Equal(names, Directory.GetFiles(extracted).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal));
        foreach (string bitmap in Directory.GetFiles(extracted, "*.bmp")) DemoAssert.Bitmap(File.ReadAllBytes(bitmap), bitmap);
        Assert.StartsWith("Gleaner demo pack", File.ReadAllText(Path.Combine(extracted, "readme.txt")));
    }

    [Fact]
    public void TheIndexAloneCannotRepair()
    {
        using var folder = new DemoTempFolder();
        folder.Write(ZipName, DemoData.BinaryFile(ZipName).Assemble(skip: DemoContent.MissingMessageIds));
        string index = folder.Write(IndexName, DemoData.BinaryFile(IndexName).Assemble());

        var set = Par2Set.Load([index]);
        Assert.Empty(set.RecoverySlices);
        var verify = Par2Verifier.Verify(set, folder.Root);
        Assert.Equal(4, verify.MissingBlocks);
        Assert.Equal(0, verify.RecoveryBlocksAvailable);
        Assert.False(verify.Repairable);
    }

    [Fact]
    public async Task TheVolumeWithFourSlicesIsEnough()
    {
        using var folder = new DemoTempFolder();
        var zip = DemoData.BinaryFile(ZipName);
        string zipPath = folder.Write(ZipName, zip.Assemble(skip: DemoContent.MissingMessageIds));
        string index = folder.Write(IndexName, DemoData.BinaryFile(IndexName).Assemble());
        string volume = folder.Write("gleaner-demo.vol03+04.par2", DemoData.BinaryFile("gleaner-demo.vol03+04.par2").Assemble());

        var set = Par2Set.Load([index, volume]);
        var verify = Par2Verifier.Verify(set, folder.Root);
        Assert.Equal(4, verify.MissingBlocks);
        Assert.Equal(4, verify.RecoveryBlocksAvailable);
        Assert.True(verify.Repairable);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, folder.Root));
        Assert.True(File.ReadAllBytes(zipPath).AsSpan().SequenceEqual(zip.Assemble()), "The repaired zip differs from the posted one.");
    }
}
