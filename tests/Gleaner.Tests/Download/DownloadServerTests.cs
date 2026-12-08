using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

public sealed class DownloadServerTests
{
    private static readonly int[] MissingParts = { 0, 13, 29 };

    private static PostedFile ThirtyParts(string id, int seed) =>
        Posts.YEncFile(id, $"{id} subject.bin", $"{id}.bin", Posts.RandomData(seed, 300_000), 30);

    [Fact]
    public async Task FillServerProvidesOnlyWhatThePrimaryLacks()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var backup = new TestServer();
        var post = ThirtyParts("fill", 61);
        primary.Add(post);
        backup.Add(post);
        var missingIds = MissingParts.Select(i => post.Parts[i].MessageId).ToArray();
        primary.SetMissing(missingIds);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 4, priority: 0), backup.Config("backup", 4, priority: 1) });
        h.Manager.Start();

        var job = h.Enqueue("fill", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Completed, file.Status);
        Assert.Equal(0, file.SegmentsMissing);
        FileAssert.Content(post.Data, file.OutputPath);
        // The backup was asked exactly for the three articles the primary lacks.
        Assert.Equal(missingIds.Order(StringComparer.Ordinal), backup.BodyRequests().Order(StringComparer.Ordinal));
        Assert.Equal(post.MessageIds.Order(StringComparer.Ordinal), primary.BodyRequests().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task WithoutBackupMissingSegmentsAreZeroFilled()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = ThirtyParts("holes", 62);
        server.Add(post);
        server.SetMissing(MissingParts.Select(i => post.Parts[i].MessageId));
        await using var h = new Harness(temp, new[] { server.Config("only", 4) });
        h.Manager.Start();

        var job = h.Enqueue("holes", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        Assert.Equal(3, done.SegmentsMissing);
        Assert.Equal(done.TotalBytes, done.DoneBytes);
        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Damaged, file.Status);
        Assert.Equal(3, file.SegmentsMissing);
        Assert.Equal(27, file.SegmentsDone);
        Assert.Equal("holes.bin", file.FileName);
        Assert.Contains("3 of 30 segment(s) missing, zero-filled", file.Error);

        var expected = (byte[])post.Data.Clone();
        foreach (int i in MissingParts) Array.Clear(expected, (int)post.Parts[i].Offset, post.Parts[i].Length);
        FileAssert.Content(expected, file.OutputPath);
        Assert.Equal(30, server.BodyRequests().Count);
    }

    [Fact]
    public async Task CorruptPartOnThePrimaryIsTakenFromTheBackup()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var backup = new TestServer();
        var post = ThirtyParts("crc", 63);
        var corrupt = post.Parts[5];
        primary.Add(post, p => p != corrupt);
        primary.AddArticle(corrupt.MessageId, Posts.CorruptYEnc(corrupt.Body));
        backup.Add(post);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 4, 0), backup.Config("backup", 2, 1) });
        h.Manager.Start();

        var job = h.Enqueue("crc", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Completed, file.Status);
        Assert.Null(file.Error);
        FileAssert.Content(post.Data, file.OutputPath);
        Assert.Equal(new[] { corrupt.MessageId }, backup.BodyRequests());
    }

    [Fact]
    public async Task CorruptEverywhereKeepsTheDataAndEndsDamaged()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var backup = new TestServer();
        var post = ThirtyParts("crc2", 64);
        var corrupt = post.Parts[5];
        byte[] bad = Posts.CorruptYEnc(corrupt.Body);
        primary.Add(post, p => p != corrupt);
        primary.AddArticle(corrupt.MessageId, bad);
        backup.AddArticle(corrupt.MessageId, bad);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 4, 0), backup.Config("backup", 2, 1) });
        h.Manager.Start();

        var job = h.Enqueue("crc2", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Damaged, file.Status);
        Assert.Equal(30, file.SegmentsDone);
        Assert.Equal(0, file.SegmentsMissing);
        Assert.Contains("CRC", file.Error);
        Assert.Equal(new[] { corrupt.MessageId }, backup.BodyRequests());

        // Everything outside the corrupt part is intact; the part's (wrong) data was kept at its place.
        byte[] actual = File.ReadAllBytes(file.OutputPath!);
        Assert.Equal(post.Data.Length, actual.Length);
        int start = (int)corrupt.Offset, end = start + corrupt.Length;
        Assert.True(actual.AsSpan(0, start).SequenceEqual(post.Data.AsSpan(0, start)));
        Assert.True(actual.AsSpan(end).SequenceEqual(post.Data.AsSpan(end)));
        Assert.False(actual.AsSpan(start, corrupt.Length).SequenceEqual(post.Data.AsSpan(start, corrupt.Length)));
    }

    [Fact]
    public async Task DroppedConnectionsAreRetriedUntilTheFileIsComplete()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { DropAfterBodies = 3 });
        var post = ThirtyParts("drops", 65);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("flaky", 4) }, configure: s => s.SegmentRetries = 10);
        h.Manager.Start();

        var job = h.Enqueue("drops", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        var file = Assert.Single(done.Files);
        FileAssert.Content(post.Data, file.OutputPath);
        Assert.True(server.Server.TotalConnections > 4, "connections were dropped and replaced");
        Assert.True(server.BodyRequests().Count > 30, "dropped requests were sent again");
    }

    [Fact]
    public async Task RejectedLoginMarksNothingMissingAndResumesWithNewCredentials()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { Username = "reader", Password = "secret" });
        var post = ThirtyParts("auth", 66);
        server.Add(post);
        var config = server.Config("locked", 3);
        config.Username = "reader";
        config.SetPassword("wrong");
        await using var h = new Harness(temp, new[] { config });
        h.Manager.Start();

        var job = h.Enqueue("auth", post);
        await h.WaitUntilAsync(() => h.Log.Has("was rejected"), what: "the login error");
        await Task.Delay(700); // several more attempts after the 300 ms rest

        var snapshot = h.Job(job.Id)!;
        Assert.False(snapshot.IsFinished);
        Assert.Equal(0, snapshot.SegmentsMissing);
        var file = Assert.Single(snapshot.Files);
        Assert.Equal(0, file.SegmentsDone);
        Assert.Equal(0, file.SegmentsMissing);
        Assert.Equal(FileStatus.Queued, file.Status);
        Assert.Empty(server.BodyRequests());
        Assert.Equal(1, h.Log.Count(LogLevel.Error, "was rejected"));

        // Fixed credentials: the caller syncs the pools, then the manager.
        h.Settings.Servers[0].SetPassword("secret");
        h.Pools.Sync(h.Settings.Servers);
        h.Manager.ApplySettings();
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task PoolCapacityIsNeverExceededAndBrowsingIsServedFirst()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { MaxConnections = 4, ResponseDelayMs = 3 });
        var first = ThirtyParts("cap1", 67);
        var second = ThirtyParts("cap2", 68);
        server.Add(first);
        server.Add(second);
        await using var h = new Harness(temp, new[] { server.Config("limited", 4) });
        h.Manager.Start();

        var job1 = h.Enqueue("cap1", first);
        var job2 = h.Enqueue("cap2", second);
        await h.WaitJobAsync(job1.Id, j => j.Files[0].SegmentsDone >= 3, what: "downloading");

        // An interactive request (header fetch, article view) gets a connection while downloads keep the pool busy.
        var pool = h.Pools.GetPool(h.Settings.Servers[0]);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (var lease = await pool.AcquireAsync(priority: true).WaitAsync(TestTiming.Limit(10_000)))
        {
            Assert.True(lease.Client.IsConnected);
        }
        Assert.True(watch.Elapsed < TestTiming.Limit(5_000), $"the interactive request waited {watch.Elapsed}");

        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(job1.Id)).Status);
        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(job2.Id)).Status);
        Assert.InRange(server.Server.PeakConnections, 1, 4);
        Assert.InRange(server.Server.TotalConnections, 1, 4);
        Assert.False(h.Log.Has("refused a connection"), h.Log.ToString());
        Assert.False(h.Log.Has("Too many connections"), h.Log.ToString());
        Assert.Equal(0, h.Manager.GetStats().ActiveConnections);
    }

    [Fact]
    public async Task WithoutServersNothingIsMissingUntilOneIsAdded()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("noserver", "noserver.bin", "noserver.bin", Posts.RandomData(69, 40_000), 4);
        server.Add(post);
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        h.Manager.Start();

        var job = h.Enqueue("noserver", post);
        await Task.Delay(300);
        var waiting = h.Job(job.Id)!;
        Assert.False(waiting.IsFinished);
        Assert.Equal(0, waiting.SegmentsMissing);
        Assert.Equal(0, waiting.DoneBytes);
        Assert.Equal(waiting.TotalBytes, h.Manager.GetStats().RemainingBytes);

        h.Settings.Servers.Add(server.Config("added", 2));
        h.Pools.Sync(h.Settings.Servers);
        h.Manager.ApplySettings();
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
    }

    [Fact]
    public async Task DisabledServersDoNotBlockOthers()
    {
        using var temp = new TempFolder();
        await using var disabled = new TestServer();
        await using var backup = new TestServer();
        var post = Posts.YEncFile("disabled", "disabled.bin", "disabled.bin", Posts.RandomData(70, 40_000), 4);
        disabled.Add(post);
        backup.Add(post);
        var off = disabled.Config("off", 2, priority: 0);
        off.Enabled = false;
        await using var h = new Harness(temp, new[] { off, backup.Config("backup", 2, priority: 5) });
        h.Manager.Start();

        var job = h.Enqueue("disabled", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.Empty(disabled.BodyRequests());
        Assert.Equal(4, backup.BodyRequests().Count);
    }

    [Fact]
    public async Task ConnectionCountChangesApplyAtRuntime()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { ResponseDelayMs = 20 });
        var post = Posts.YEncFile("grow", "grow.bin", "grow.bin", Posts.RandomData(72, 80_000), 40);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 1) });
        h.Manager.Start();

        var job = h.Enqueue("grow", post);
        await h.WaitJobAsync(job.Id, j => j.Files[0].SegmentsDone >= 3, what: "progress");
        Assert.Equal(1, server.Server.PeakConnections);

        h.Settings.Servers[0].Connections = 4;
        h.Pools.Sync(h.Settings.Servers);
        h.Manager.ApplySettings();
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.InRange(server.Server.PeakConnections, 2, 4);
    }

    [Fact]
    public async Task DisabledServerStopsAfterItsCurrentSegment()
    {
        using var temp = new TempFolder();
        await using var first = new TestServer(new DemoServerOptions { ResponseDelayMs = 20 });
        await using var second = new TestServer(new DemoServerOptions { ResponseDelayMs = 20 });
        var post = Posts.YEncFile("disable", "disable.bin", "disable.bin", Posts.RandomData(73, 80_000), 40);
        first.Add(post);
        second.Add(post);
        await using var h = new Harness(temp, new[] { first.Config("first", 2, 0), second.Config("second", 2, 0) });
        h.Manager.Start();

        var job = h.Enqueue("disable", post);
        await h.WaitUntilAsync(() => first.BodyRequests().Count >= 2 && second.BodyRequests().Count >= 2, what: "both servers working");
        h.Settings.Servers[1].Enabled = false;
        h.Pools.Sync(h.Settings.Servers);
        h.Manager.ApplySettings();
        int atDisable = second.BodyRequests().Count;

        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        // The disabled server gets only the segments its connections had taken: at most one per connection.
        Assert.InRange(second.BodyRequests().Count - atDisable, 0, 2);
        Assert.Equal(40, first.BodyRequests().Count + second.BodyRequests().Count);
    }

    [Fact]
    public async Task BodiesWithoutBinaryDataCountAsNotFound()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var backup = new TestServer();
        var post = ThirtyParts("garbage", 74);
        var replaced = post.Parts[4];
        primary.Add(post, p => p != replaced);
        primary.AddArticle(replaced.MessageId, "Hello,\r\nthis article has no binary data at all.\r\n-- \r\nsig\r\n"u8.ToArray());
        backup.Add(post);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 4, 0), backup.Config("backup", 1, 1) });
        h.Manager.Start();

        var job = h.Enqueue("garbage", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.Equal(new[] { replaced.MessageId }, backup.BodyRequests());
    }

    [Fact]
    public async Task RetryAfterAddingAServerFetchesOnlyTheMissingSegments()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var backup = new TestServer();
        var post = ThirtyParts("later", 71);
        primary.Add(post, p => !MissingParts.Contains(post.Parts.IndexOf(p)));
        backup.Add(post);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 4, 0) });
        h.Manager.Start();

        var job = h.Enqueue("later", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);

        h.Settings.Servers.Add(backup.Config("backup", 2, 1));
        h.Pools.Sync(h.Settings.Servers);
        h.Manager.ApplySettings();
        int primaryLog = primary.LogCount;
        h.Manager.RetryJob(job.Id);
        var done = await h.WaitJobAsync(job.Id, j => j.IsFinished && j.Files[0].Status == FileStatus.Completed, what: "the retried job");

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(0, done.SegmentsMissing);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.Equal("later.bin", Path.GetFileName(done.Files[0].OutputPath));
        var missingIds = MissingParts.Select(i => post.Parts[i].MessageId).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(missingIds, backup.BodyRequests().Order(StringComparer.Ordinal));
        Assert.Equal(missingIds, primary.BodyRequests(primaryLog).Order(StringComparer.Ordinal));
    }
}
