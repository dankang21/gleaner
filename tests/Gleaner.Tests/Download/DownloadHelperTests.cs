using Gleaner.Core.Decoding;
using Gleaner.Core.Download;

namespace Gleaner.Tests.Download;

/// <summary>Deterministic clock for the speed limiter and meter (TimeSpan ticks).</summary>
internal sealed class FakeClock
{
    private long _ticks;

    public FakeClock(long start = 0) => _ticks = start;

    public long Now() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);

    public TimeSpan Elapsed(long since) => TimeSpan.FromTicks(Now() - since);

    /// <summary>A delay that completes at once and moves the clock instead (counting the calls).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay(Action<TimeSpan>? onDelay = null) => (delay, ct) =>
    {
        ct.ThrowIfCancellationRequested();
        onDelay?.Invoke(delay);
        Advance(delay);
        return Task.CompletedTask;
    };
}

public sealed class CrcCombinerTests
{
    [Fact]
    public void CombinesPartCrcsLikeTheWholeFile()
    {
        var data = Posts.RandomData(7, 100_000);
        var random = new Random(8);
        for (int round = 0; round < 20; round++)
        {
            var cuts = Enumerable.Range(0, random.Next(1, 12)).Select(_ => random.Next(0, data.Length)).Append(0).Append(data.Length)
                .Distinct().OrderBy(x => x).ToArray();
            var combiner = new CrcCombiner();
            uint crc = 0;
            for (int i = 0; i + 1 < cuts.Length; i++)
            {
                var part = data.AsSpan(cuts[i], cuts[i + 1] - cuts[i]);
                crc = combiner.Combine(crc, Crc32.Compute(part), part.Length);
            }
            Assert.Equal(Crc32.Compute(data), crc);
        }
    }

    [Fact]
    public void MatchesCrc32CombineForAnyLength()
    {
        var combiner = new CrcCombiner();
        long[] lengths = { 0, 1, 2, 3, 7, 8, 1000, 1000, 65_536, 768_000, 768_000, 1L << 33, (1L << 40) + 12345 };
        uint a = 0x12345678, b = 0x9ABCDEF0;
        foreach (long length in lengths)
        {
            Assert.Equal(Crc32.Combine(a, b, length), combiner.Combine(a, b, length));
            a = a * 31 + 17;
            b ^= a;
        }
    }
}

public sealed class RecoveryVolumeChoiceTests
{
    private static long Bytes(IReadOnlyList<(int Blocks, long Bytes)> volumes, int[] choice) => choice.Sum(i => volumes[i].Bytes);

    private static long Blocks(IReadOnlyList<(int Blocks, long Bytes)> volumes, int[] choice) => choice.Sum(i => (long)volumes[i].Blocks);

    [Fact]
    public void PicksTheCheapestSufficientCombination()
    {
        var volumes = new List<(int, long)> { (1, 4_100), (2, 8_150), (4, 16_300), (8, 32_500) };
        Assert.Equal(new[] { 0, 1 }, DownloadManager.ChooseRecoveryVolumes(volumes, 3));
        Assert.Equal(new[] { 0 }, DownloadManager.ChooseRecoveryVolumes(volumes, 1));
        Assert.Equal(new[] { 2 }, DownloadManager.ChooseRecoveryVolumes(volumes, 4));
        Assert.Equal(new[] { 0, 2 }, DownloadManager.ChooseRecoveryVolumes(volumes, 5));
        Assert.Equal(new[] { 0, 1, 2, 3 }, DownloadManager.ChooseRecoveryVolumes(volumes, 15));
        Assert.Null(DownloadManager.ChooseRecoveryVolumes(volumes, 16));
        Assert.Empty(DownloadManager.ChooseRecoveryVolumes(volumes, 0)!);
        Assert.Empty(DownloadManager.ChooseRecoveryVolumes(new List<(int, long)>(), 0)!);
        Assert.Null(DownloadManager.ChooseRecoveryVolumes(new List<(int, long)>(), 1));
    }

    [Fact]
    public void PrefersExactFitsAndIgnoresEmptyVolumes()
    {
        // Same bytes: the exact fit wins.
        Assert.Equal(new[] { 1 }, DownloadManager.ChooseRecoveryVolumes(new List<(int, long)> { (4, 100), (3, 100) }, 3));
        // Fewer bytes beat an exact fit.
        Assert.Equal(new[] { 0 }, DownloadManager.ChooseRecoveryVolumes(new List<(int, long)> { (5, 90), (3, 100) }, 3));
        // Volumes without blocks (unparsable names) never count.
        Assert.Equal(new[] { 1 }, DownloadManager.ChooseRecoveryVolumes(new List<(int, long)> { (0, 1), (2, 50) }, 2));
        Assert.Null(DownloadManager.ChooseRecoveryVolumes(new List<(int, long)> { (0, 1), (0, 1) }, 1));
    }

    [Fact]
    public void DynamicProgrammingFindsTheOptimumForManyVolumes()
    {
        var random = new Random(42);
        for (int round = 0; round < 3; round++)
        {
            var volumes = Enumerable.Range(0, 18)
                .Select(_ =>
                {
                    int blocks = random.Next(1, 40);
                    return (blocks, (long)(blocks * 1000) + random.Next(0, 3000));
                })
                .ToList();
            int needed = random.Next(20, 120);
            var choice = DownloadManager.ChooseRecoveryVolumes(volumes, needed);
            Assert.NotNull(choice);
            Assert.True(Blocks(volumes, choice) >= needed);
            Assert.Equal(choice.Length, choice.Distinct().Count());

            long best = long.MaxValue;
            for (int mask = 1; mask < 1 << volumes.Count; mask++)
            {
                long blocks = 0, bytes = 0;
                for (int i = 0; i < volumes.Count; i++)
                {
                    if ((mask & (1 << i)) == 0) continue;
                    blocks += volumes[i].Item1;
                    bytes += volumes[i].Item2;
                }
                if (blocks >= needed && bytes < best) best = bytes;
            }
            Assert.Equal(best, Bytes(volumes, choice));
        }
    }

    [Fact]
    public void GreedyChoiceForHugeInputsIsSufficientAndMinimal()
    {
        var random = new Random(5);
        var volumes = Enumerable.Range(0, 3000).Select(_ =>
        {
            int blocks = random.Next(1, 64);
            return (blocks, (long)blocks * 10_000 + random.Next(0, 5000));
        }).ToList();
        int needed = 5000; // 3000 * 5001 > 1,000,000: greedy
        var choice = DownloadManager.ChooseRecoveryVolumes(volumes, needed);
        Assert.NotNull(choice);
        long blocks = Blocks(volumes, choice);
        Assert.True(blocks >= needed);
        foreach (int i in choice) Assert.True(blocks - volumes[i].Item1 < needed, "every chosen volume is needed");
    }
}

public sealed class SpeedLimiterTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public void UnlimitedNeverWaits()
    {
        var clock = new FakeClock();
        var limiter = new SpeedLimiter(clock.Now, clock.Delay());
        limiter.Charge(1_000_000_000);
        Assert.Equal(TimeSpan.Zero, limiter.GetWait());
        Assert.Equal(0, limiter.BytesPerSecond);
    }

    [Fact]
    public void TokenBucketWaitsForTheDebt()
    {
        var clock = new FakeClock(TimeSpan.FromHours(3).Ticks);
        var limiter = new SpeedLimiter(clock.Now, clock.Delay());
        limiter.SetRate(1000);
        Assert.Equal(1000, limiter.BytesPerSecond);
        Assert.Equal(TimeSpan.Zero, limiter.GetWait()); // starts with one second of burst

        limiter.Charge(3000);
        Assert.Equal(2 * Second, limiter.GetWait());
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        Assert.Equal(TimeSpan.FromMilliseconds(500), limiter.GetWait());
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(TimeSpan.Zero, limiter.GetWait());

        // Idle time refills at most one second of burst.
        clock.Advance(TimeSpan.FromMinutes(10));
        limiter.Charge(1000);
        Assert.Equal(TimeSpan.Zero, limiter.GetWait());
        limiter.Charge(250);
        Assert.Equal(TimeSpan.FromMilliseconds(250), limiter.GetWait());
    }

    [Fact]
    public void RateChangesTakeEffectImmediately()
    {
        var clock = new FakeClock();
        var limiter = new SpeedLimiter(clock.Now, clock.Delay());
        limiter.SetRate(1000);
        limiter.Charge(3000);
        Assert.Equal(2 * Second, limiter.GetWait());
        limiter.SetRate(10_000); // the debt stays, but is paid back ten times faster
        Assert.Equal(TimeSpan.FromMilliseconds(200), limiter.GetWait());
        limiter.SetRate(0);
        Assert.Equal(TimeSpan.Zero, limiter.GetWait());
        limiter.SetRate(-5);
        Assert.Equal(0, limiter.BytesPerSecond);
    }

    [Fact]
    public async Task WaitAsyncSleepsInShortStepsUntilTokensAreBack()
    {
        var clock = new FakeClock();
        var delays = new List<TimeSpan>();
        var limiter = new SpeedLimiter(clock.Now, clock.Delay(d => delays.Add(d)));
        limiter.SetRate(1000);
        await limiter.WaitAsync(CancellationToken.None);
        Assert.Empty(delays);

        long start = clock.Now();
        limiter.Charge(5000);
        await limiter.WaitAsync(CancellationToken.None);
        Assert.Equal(4 * Second, clock.Elapsed(start));
        Assert.All(delays, d => Assert.True(d <= TimeSpan.FromMilliseconds(500)));
        Assert.True(delays.Count >= 8);

        limiter.Charge(5000);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.WaitAsync(cts.Token));
    }
}

public sealed class SpeedMeterTests
{
    [Fact]
    public void AveragesOverTheRecentWindow()
    {
        var clock = new FakeClock();
        var meter = new SpeedMeter(clock.Now);
        Assert.Equal(0, meter.BytesPerSecond());

        meter.Add(1000);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        meter.Add(1000);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2000, meter.BytesPerSecond(), 3); // never divides by less than one second
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1000, meter.BytesPerSecond(), 3);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(0, meter.BytesPerSecond());

        meter.Add(0);
        meter.Add(-5);
        Assert.Equal(0, meter.BytesPerSecond());
    }
}
