using System.Diagnostics;
using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Download;

[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadTimingTests
{
    private const long MB = 1024 * 1024;

    [Fact]
    public async Task SpeedLimitChargesEveryBodyToTheTokenBucket()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("limit", "limit.bin", "limit.bin", Posts.RandomData(180, 300_000), 30);
        server.Add(post);
        var clock = new FakeClock(TimeSpan.FromDays(3).Ticks);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 1) },
            configure: s => s.SpeedLimitKBps = 50,
            tune: t =>
            {
                t.Clock = clock.Now;
                t.Delay = clock.Delay();
            });
        long start = clock.Now();
        h.Manager.Start();

        var job = h.Enqueue("limit", post);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);

        // One connection fetches the parts in order and waits before each request until the bucket (one second of
        // burst, 51,200 bytes/s) is out of debt: the waits add up to (all bodies but the last - burst) / rate.
        const double rate = 50 * 1024;
        double charged = post.Parts.Take(post.Parts.Count - 1).Sum(p => (double)p.Body.Length);
        var expected = TimeSpan.FromSeconds((charged - rate) / rate);
        var waited = clock.Elapsed(start);
        Assert.InRange(waited.TotalMilliseconds, expected.TotalMilliseconds - 50, expected.TotalMilliseconds + 50);
        Assert.InRange(h.Manager.GetStats().BytesPerSecond, 0.5 * rate, 2 * rate);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task SpeedLimitHoldsInRealTime()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("realtime", "realtime.bin", "realtime.bin", Posts.RandomData(181, 300_000), 30);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) }, configure: s => s.SpeedLimitKBps = 100);
        h.Manager.Start();

        var watch = Stopwatch.StartNew();
        var job = h.Enqueue("realtime", post);
        var done = await h.WaitFinishedAsync(job.Id, TestTiming.Ms(30_000));
        watch.Stop();

        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        // About 310 KB at 100 KB/s with a 100 KB burst: at least ~1.6 s; generous margins either way.
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.0, TestTiming.Limit(20_000).TotalSeconds);
    }

    [Fact]
    public async Task LowDiskSpacePausesAndResumesAutomatically()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("disk", "disk.bin", "disk.bin", Posts.RandomData(182, 40_000), 8);
        server.Add(post);
        long free = 100 * MB;
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) },
            configure: s => s.MinFreeDiskMB = 500,
            tune: t => t.FreeSpace = _ => Interlocked.Read(ref free));
        string drive = Path.GetPathRoot(temp.Root)!.TrimEnd('\\');
        h.Manager.Start();

        // Checked before any work is handed out.
        var stats = h.Manager.GetStats();
        Assert.True(stats.Paused);
        Assert.False(h.Manager.IsPaused);
        Assert.Equal($"Low disk space: 100 MB free on {drive}", stats.AutoPauseReason);
        Assert.Equal(1, h.Log.Count(LogLevel.Warning, "Low disk space: 100 MB"));

        var job = h.Enqueue("disk", post);
        await Task.Delay(300);
        Assert.Empty(server.BodyRequests());

        // Above the minimum but not by 100 MB: still paused (no flapping), with the current figure.
        Interlocked.Exchange(ref free, 550 * MB);
        await h.WaitUntilAsync(() => h.Manager.GetStats().AutoPauseReason == $"Low disk space: 550 MB free on {drive}",
            what: "the updated reason");
        Assert.Empty(server.BodyRequests());

        Interlocked.Exchange(ref free, 10_000 * MB);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Null(h.Manager.GetStats().AutoPauseReason);
        Assert.False(h.Manager.GetStats().Paused);
        Assert.True(h.Log.Has("Free disk space is back"), h.Log.ToString());
    }

    [Fact]
    public async Task DiskFillingUpDuringADownloadStopsNewRequests()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new Gleaner.DemoServer.DemoServerOptions { ResponseDelayMs = 15 });
        var post = Posts.YEncFile("filling", "filling.bin", "filling.bin", Posts.RandomData(183, 120_000), 40);
        server.Add(post);
        long free = 10_000 * MB;
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) },
            tune: t => t.FreeSpace = _ => Interlocked.Read(ref free));
        h.Manager.Start();

        var job = h.Enqueue("filling", post);
        await h.WaitJobAsync(job.Id, j => j.Files[0].SegmentsDone >= 4, what: "progress");
        Interlocked.Exchange(ref free, 10 * MB);
        await h.WaitUntilAsync(() => h.Manager.GetStats().AutoPauseReason is not null, what: "the automatic pause");
        int atPause = server.BodyRequests().Count;
        await h.WaitUntilAsync(() => h.Manager.GetStats().ActiveConnections == 0, what: "the requests in flight");
        await Task.Delay(300);
        // Only the segments taken before the pause are requested after it: at most one per connection.
        Assert.InRange(server.BodyRequests().Count - atPause, 0, 2);
        Assert.False(h.Job(job.Id)!.IsFinished);
        Assert.Null(h.Manager.GetStats().Eta);

        Interlocked.Exchange(ref free, 10_000 * MB);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
    }
}

[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadPerformanceTests
{
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task TwentyThousandSegmentJobKeepsSnapshotsAndStatsCheap()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Posts.YEncFile("perf1", "perf1.bin", "perf1.bin", Posts.RandomData(190, 500_000), 10_000);
        var second = Posts.YEncFile("perf2", "perf2.bin", "perf2.bin", Posts.RandomData(191, 500_000), 10_000);
        server.Add(first);
        server.Add(second);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 8) });

        var enqueueWatch = Stopwatch.StartNew();
        var job = h.Enqueue("perf", first, second);
        enqueueWatch.Stop();
        Assert.True(enqueueWatch.Elapsed < TestTiming.Limit(2_000), $"Enqueue took {enqueueWatch.Elapsed}");

        h.Manager.Start();
        await h.WaitJobAsync(job.Id, j => j.DoneBytes > 0, what: "progress");

        // While the workers run: 1,000 snapshots and statistics.
        var watch = Stopwatch.StartNew();
        long total = 0;
        for (int i = 0; i < 1000; i++)
        {
            var snapshot = h.Manager.GetSnapshot();
            var stats = h.Manager.GetStats();
            total += snapshot[0].Files.Count + (stats.RemainingBytes > 0 ? 1 : 0);
        }
        watch.Stop();
        Assert.True(total >= 2000);
        Assert.True(watch.Elapsed < TestTiming.Limit(1_500), $"1,000 GetSnapshot + GetStats calls took {watch.Elapsed}");

        var done = await h.WaitFinishedAsync(job.Id, timeoutMs: 90_000);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(20_000, done.Files.Sum(f => f.SegmentsDone));
        FileAssert.Content(first.Data, done.Files[0].OutputPath);
        FileAssert.Content(second.Data, done.Files[1].OutputPath);

        watch.Restart();
        for (int i = 0; i < 1000; i++)
        {
            _ = h.Manager.GetSnapshot();
            _ = h.Manager.GetStats();
            _ = h.Manager.GetFileStatesByMessageId();
        }
        watch.Stop();
        Assert.True(watch.Elapsed < TestTiming.Limit(1_500), $"1,000 rounds on the finished queue took {watch.Elapsed}");
    }
}
