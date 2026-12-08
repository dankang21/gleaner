using System.Diagnostics;
using Gleaner.DemoServer;

namespace Gleaner.Tests.DemoServer;

/// <summary>Timing tests run alone, after the parallel tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DemoPerformanceCollection
{
    public const string Name = "Demo content timing";
}

/// <summary>The demo content is quick to create: "--demo" starts without a noticeable delay.</summary>
[Collection(DemoPerformanceCollection.Name)]
public sealed class DemoPerformanceTests
{
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void EverythingFromScratchIncludingPar2TakesUnderTwoSeconds()
    {
        _ = DemoContent.CreateGroups(DemoData.Now, 100); // JIT and the shared assets
        var best = BestOf(2, () =>
        {
            var assets = DemoAssets.Build(); // zip, PAR2, pictures and random data, not cached
            var groups = DemoContent.CreateGroups(DemoData.Now);
            GC.KeepAlive(assets);
            GC.KeepAlive(groups);
        });
        Assert.True(best < TestTiming.Limit(2_000), $"Creating the demo content without cached assets took {best.TotalMilliseconds:0} ms.");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void AllGroupsWithCachedAssetsTakeUnderOneSecond()
    {
        _ = DemoContent.CreateGroups(DemoData.Now, 100);
        var best = BestOf(3, () => GC.KeepAlive(DemoContent.CreateGroups(DemoData.Now)));
        Assert.True(best < TestTiming.Limit(1_000), $"Creating the demo groups took {best.TotalMilliseconds:0} ms.");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void FiveThousandBulkPostsTakeUnderOneSecond()
    {
        _ = DemoBulkGroup.Create(DemoData.Now, 100);
        var best = BestOf(3, () => GC.KeepAlive(DemoBulkGroup.Create(DemoData.Now, 5000)));
        Assert.True(best < TestTiming.Limit(1_000), $"Creating 5000 bulk posts took {best.TotalMilliseconds:0} ms.");
    }

    private static TimeSpan BestOf(int attempts, Action action)
    {
        var best = TimeSpan.MaxValue;
        for (int i = 0; i < attempts; i++)
        {
            var watch = Stopwatch.StartNew();
            action();
            watch.Stop();
            if (watch.Elapsed < best) best = watch.Elapsed;
        }
        return best;
    }
}
