using System.Text;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Download;

/// <summary>
/// RetryJob takes the data already downloaded back from the output (checked against the recorded part CRCs), also
/// after a restart, and never makes a file worse.
/// </summary>
public sealed class DownloadRetryTests
{
    private static PostedFile ThirtyParts(string id, int seed) =>
        Posts.YEncFile(id, $"{id} subject.bin", $"{id}.bin", Posts.RandomData(seed, 150_000), 30);

    private static IEnumerable<string> Ids(PostedFile post, IEnumerable<int> parts) =>
        parts.Select(i => post.Parts[i].MessageId).Order(StringComparer.Ordinal);

    /// <summary>Old posters: "=ybegin part=" without "=ypart" (no offsets), so the parts are spooled and joined in order.</summary>
    private static PostedFile WithoutPartLines(PostedFile post)
    {
        foreach (var part in post.Parts)
        {
            string text = Encoding.Latin1.GetString(part.Body);
            int start = text.IndexOf("=ypart ", StringComparison.Ordinal);
            int end = text.IndexOf('\n', start) + 1;
            part.Body = Encoding.Latin1.GetBytes(text.Remove(start, end - start));
        }
        return post;
    }

    /// <summary>
    /// Downloads a 30-part file whose parts 2, 17 and 29 are missing, so it finishes Damaged, then restarts the manager
    /// (the queue is saved on stop and loaded again on Start).
    /// </summary>
    private static async Task<(PostedFile Post, int[] Missing, Guid JobId)> DownloadDamagedThenRestartAsync(
        TestServer server, Harness h, string name, int seed)
    {
        var post = ThirtyParts(name, seed);
        int[] missing = { 2, 17, 29 };
        server.Add(post, p => !missing.Contains(post.Parts.IndexOf(p)));
        h.Manager.Start();

        var job = h.Enqueue(name, post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.CompletedWithWarnings, damaged.Status);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        Assert.Equal(3, damaged.SegmentsMissing);
        Assert.True(File.Exists(damaged.Files[0].OutputPath), "the damaged output is kept");

        await h.RestartAsync(); // saves the queue on stop, reloads it on Start
        h.Manager.Start();
        var reloaded = h.Job(job.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(FileStatus.Damaged, reloaded!.Files[0].Status);
        Assert.Equal(27, reloaded.Files[0].SegmentsDone);
        return (post, missing, job.Id);
    }

    [Fact]
    public async Task RetryAfterRestartFetchesOnlyTheSegmentsThatAreNotDone()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) }, withStore: true);
        var (post, missing, jobId) = await DownloadDamagedThenRestartAsync(server, h, "rt-retry", 9101);

        foreach (int i in missing) server.AddArticle(post.Parts[i].MessageId, post.Parts[i].Body);
        int boundary = server.LogCount;
        h.Manager.RetryJob(jobId);
        Assert.False(h.Job(jobId)!.IsFinished);
        var done = await h.WaitFinishedAsync(jobId);

        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        // As within one session: the 27 Done segments are not downloaded again.
        Assert.Equal(missing.Select(i => post.Parts[i].MessageId).Order(StringComparer.Ordinal),
            server.BodyRequests(boundary).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RetryAfterRestartKeepsTheDownloadedDataWhenTheOldArticlesExpired()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) }, withStore: true);
        var (post, missing, jobId) = await DownloadDamagedThenRestartAsync(server, h, "rt-expired", 9102);

        // The 27 articles already downloaded have expired since; the 3 missing ones were reposted.
        server.SetMissing(post.Parts.Where((_, i) => !missing.Contains(i)).Select(p => p.MessageId));
        foreach (int i in missing) server.AddArticle(post.Parts[i].MessageId, post.Parts[i].Body);
        h.Manager.RetryJob(jobId);
        var done = await h.WaitFinishedAsync(jobId);

        // Retrying must never make a file worse: the 27 good segments of the damaged output are reused.
        Assert.Equal(FileStatus.Completed, done.Files[0].Status);
        Assert.Equal(0, done.Files[0].SegmentsMissing);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
    }

    [Theory]
    [InlineData("uu")]
    [InlineData("noypart")]
    public async Task RetryAfterRestartKeepsTheDataOfASpooledFile(string kind)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        string name = "rt-spool-" + kind;
        var post = kind == "uu"
            ? Posts.UUFile(name, name + " subject.bin", name + ".bin", Posts.RandomData(9301, 40_000), 6)
            : WithoutPartLines(Posts.YEncFile(name, name + " subject.bin", name + ".bin", Posts.RandomData(9302, 50_000), 6));
        int[] missing = { 2, 5 }; // a part in the middle and the last one (the joined output got shorter)
        server.Add(post, p => !missing.Contains(post.Parts.IndexOf(p)));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 3) }, withStore: true);
        h.Manager.Start();

        var job = h.Enqueue(name, post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        Assert.Equal(2, damaged.Files[0].SegmentsMissing);

        await h.RestartAsync();
        h.Manager.Start();
        // The articles downloaded before have expired since; the missing ones were reposted.
        server.SetMissing(post.Parts.Where((_, i) => !missing.Contains(i)).Select(p => p.MessageId));
        foreach (int i in missing) server.AddArticle(post.Parts[i].MessageId, post.Parts[i].Body);
        int boundary = server.LogCount;
        h.Manager.RetryJob(job.Id);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(FileStatus.Completed, done.Files[0].Status);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.Equal(Ids(post, missing), server.BodyRequests(boundary).Order(StringComparer.Ordinal));
        Assert.Single(Directory.EnumerateFiles(h.JobFolder(name)));
    }

    [Fact]
    public async Task SegmentKeptWithErrorsIsFetchedAgainAfterARestart()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var backup = new TestServer();
        var post = ThirtyParts("rt-kept", 9311);
        var corrupt = post.Parts[7];
        primary.Add(post, p => p != corrupt);
        primary.AddArticle(corrupt.MessageId, Posts.CorruptYEnc(corrupt.Body));
        backup.Add(post);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 4, 0) }, withStore: true);
        h.Manager.Start();

        var job = h.Enqueue("rt-kept", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        Assert.Equal(30, damaged.Files[0].SegmentsDone);
        Assert.Equal(0, damaged.Files[0].SegmentsMissing);

        // After a restart the queue still knows which segment was kept with errors; a backup has a good copy.
        await h.RestartAsync();
        h.Settings.Servers.Add(backup.Config("backup", 2, 1));
        h.Manager.Start();
        int primaryLog = primary.LogCount;
        h.Manager.RetryJob(job.Id);
        Assert.False(h.Job(job.Id)!.IsFinished);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(FileStatus.Completed, done.Files[0].Status);
        Assert.Null(done.Files[0].Error);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.Equal(new[] { corrupt.MessageId }, backup.BodyRequests());
        Assert.All(primary.BodyRequests(primaryLog), id => Assert.Equal(corrupt.MessageId, id));
    }

    [Fact]
    public async Task SegmentKeptWithErrorsKeepsItsDataWhenNoServerHasItAnyMore()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = ThirtyParts("rt-reserve", 9321);
        var corrupt = post.Parts[12];
        server.Add(post, p => p != corrupt);
        server.AddArticle(corrupt.MessageId, Posts.CorruptYEnc(corrupt.Body));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) }, withStore: true);
        h.Manager.Start();

        var job = h.Enqueue("rt-reserve", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        string output = damaged.Files[0].OutputPath!;
        byte[] before = File.ReadAllBytes(output);

        await h.RestartAsync();
        h.Manager.Start();
        server.SetMissing(new[] { corrupt.MessageId });
        int boundary = server.LogCount;
        h.Manager.RetryJob(job.Id);
        Assert.False(h.Job(job.Id)!.IsFinished);
        var again = await h.WaitFinishedAsync(job.Id);

        // The article is gone now: the part keeps the data it had, instead of becoming a zero-filled hole.
        var file = again.Files[0];
        Assert.Equal(FileStatus.Damaged, file.Status);
        Assert.Equal(30, file.SegmentsDone);
        Assert.Equal(0, file.SegmentsMissing);
        Assert.Contains("CRC", file.Error);
        Assert.Equal(output, file.OutputPath);
        FileAssert.Content(before, output);
        Assert.Equal(new[] { corrupt.MessageId }, server.BodyRequests(boundary));
    }

    [Fact]
    public async Task SegmentKeptWithErrorsKeepsItsDataWhenTheRetryIsInterrupted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = ThirtyParts("rt-pause", 9325);
        var corrupt = post.Parts[7];
        server.Add(post, p => p != corrupt);
        server.AddArticle(corrupt.MessageId, Posts.CorruptYEnc(corrupt.Body));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) }, withStore: true);
        h.Manager.Start();

        var job = h.Enqueue("rt-pause", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        string output = damaged.Files[0].OutputPath!;
        byte[] before = File.ReadAllBytes(output);

        // Without a server the retried segment waits; the app ends meanwhile.
        h.Settings.Servers.Clear();
        h.Manager.ApplySettings();
        h.Manager.RetryJob(job.Id);
        await h.WaitJobAsync(job.Id, j => j.Files[0].SegmentsDone == 29, what: "the data to be taken back");
        await h.RestartAsync();

        // The segment comes back with the data it had (kept with errors), not as a hole to fill.
        h.Settings.Servers.Add(server.Config("main", connections: 4));
        server.SetMissing(new[] { corrupt.MessageId });
        int boundary = server.LogCount;
        h.Manager.Start();
        var done = await h.WaitFinishedAsync(job.Id);

        var file = done.Files[0];
        Assert.Equal(FileStatus.Damaged, file.Status);
        Assert.Equal(30, file.SegmentsDone);
        Assert.Equal(0, file.SegmentsMissing);
        Assert.Contains("CRC", file.Error);
        Assert.Equal(output, file.OutputPath);
        FileAssert.Content(before, output);
        Assert.Empty(server.BodyRequests(boundary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedRetryIsCompletedAfterTheNextStart(bool outputMoved)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        string name = outputMoved ? "rt-moved" : "rt-stored";
        var post = ThirtyParts(name, outputMoved ? 9331 : 9332);
        int[] missing = { 0, 11, 29 };
        server.Add(post, p => !missing.Contains(post.Parts.IndexOf(p)));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) }, withStore: true);
        h.Manager.Start();

        var job = h.Enqueue(name, post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(FileStatus.Damaged, damaged.Files[0].Status);
        string output = damaged.Files[0].OutputPath!;

        // The state RetryJob stores before it touches the disk: the file is open again but still has its output.
        // The app then ended before (or after) the output was moved back to the incomplete folder.
        await h.RestartAsync();
        var jobs = h.Store!.Load();
        var stored = jobs.Single(j => j.Id == job.Id);
        stored.Status = JobStatus.Queued;
        stored.PostProcessed = false;
        stored.CompletedUtc = null;
        stored.Message = null;
        var storedFile = Assert.Single(stored.Files);
        Assert.Equal(output, storedFile.OutputPath);
        storedFile.Status = FileStatus.Queued;
        h.Store.Save(jobs);
        if (outputMoved)
        {
            string incomplete = Path.Combine(h.JobFolder(name), DownloadManager.IncompleteFolderName);
            Directory.CreateDirectory(incomplete);
            File.Move(output, Path.Combine(incomplete, storedFile.Id.ToString("D") + ".part"));
        }

        foreach (int i in missing) server.AddArticle(post.Parts[i].MessageId, post.Parts[i].Body);
        int boundary = server.LogCount;
        h.Manager.Start();
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(output, done.Files[0].OutputPath);
        FileAssert.Content(post.Data, output);
        Assert.Equal(Ids(post, missing), server.BodyRequests(boundary).Order(StringComparer.Ordinal));
        Assert.Single(Directory.EnumerateFiles(h.JobFolder(name)));
    }

    [Fact]
    public async Task RetryLeavesAnOutputThatIsInUseAsItWas()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = ThirtyParts("rt-busy", 9341);
        int[] missing = { 4, 21 };
        server.Add(post, p => !missing.Contains(post.Parts.IndexOf(p)));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) });
        h.Manager.Start();

        var job = h.Enqueue("rt-busy", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        string output = damaged.Files[0].OutputPath!;
        byte[] before = File.ReadAllBytes(output);
        foreach (int i in missing) server.AddArticle(post.Parts[i].MessageId, post.Parts[i].Body);

        int boundary = server.LogCount;
        using (new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read)) // open in another program
        {
            h.Manager.RetryJob(job.Id);
            await h.WaitUntilAsync(() => h.Log.Has("Could not retry"), what: "the retry to give up");
            var again = await h.WaitFinishedAsync(job.Id);
            Assert.Equal(JobStatus.CompletedWithWarnings, again.Status);
            Assert.Equal(FileStatus.Damaged, again.Files[0].Status);
            Assert.Equal(2, again.Files[0].SegmentsMissing);
            Assert.Equal(output, again.Files[0].OutputPath);
        }
        FileAssert.Content(before, output);
        Assert.Empty(server.BodyRequests(boundary));

        // Once the program has closed it, the retry works.
        h.Manager.RetryJob(job.Id);
        Assert.False(h.Job(job.Id)!.IsFinished);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(output, done.Files[0].OutputPath);
        FileAssert.Content(post.Data, output);
        Assert.Equal(Ids(post, missing), server.BodyRequests(boundary).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// An output that no longer holds exactly the data downloaded for it may not be the job's file any more (another
    /// download or the user saved a file under the name, which shares parts with it): the retry leaves it alone and
    /// downloads the file again under another name.
    /// </summary>
    [Fact]
    public async Task RetryLeavesAnOutputThatNoLongerHoldsTheDownloadedDataAloneAndDownloadsTheFileAgain()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = ThirtyParts("rt-changed", 9351);
        int[] missing = { 3, 18 };
        server.Add(post, p => !missing.Contains(post.Parts.IndexOf(p)));
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) });
        h.Manager.Start();

        var job = h.Enqueue("rt-changed", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        string output = damaged.Files[0].OutputPath!;

        // Something changed the output meanwhile (one byte in two downloaded parts).
        int[] changed = { 9, 25 };
        using (var stream = new FileStream(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            foreach (int i in changed)
            {
                stream.Position = post.Parts[i].Offset + 7;
                int value = stream.ReadByte();
                stream.Position--;
                stream.WriteByte((byte)(value ^ 0xFF));
            }
        }
        byte[] before = File.ReadAllBytes(output);
        foreach (int i in missing) server.AddArticle(post.Parts[i].MessageId, post.Parts[i].Body);
        int boundary = server.LogCount;
        h.Manager.RetryJob(job.Id);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        string again = done.Files[0].OutputPath!;
        Assert.NotEqual(output, again, StringComparer.OrdinalIgnoreCase);
        FileAssert.Content(post.Data, again);
        FileAssert.Content(before, output);
        Assert.Equal(Ids(post, Enumerable.Range(0, post.Parts.Count)), server.BodyRequests(boundary).Order(StringComparer.Ordinal));
        Assert.True(h.Log.Has("no longer holds exactly the data downloaded for it"), h.Log.ToString());
    }

    [Fact]
    public async Task RetryLeavesAFileWithNothingToFetchAsItIs()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        // Every part is fine, but the declared whole-file CRC is wrong: fetching the same parts again cannot help.
        var data = Posts.RandomData(9361, 60_000);
        uint wrongCrc = Crc32.Compute(data) ^ 0x5A5A5A5Au;
        var parts = new List<PostedPart>();
        for (int p = 0; p < 6; p++)
        {
            int start = data.Length * p / 6, end = data.Length * (p + 1) / 6;
            byte[] body = YEnc.Encode(data.AsSpan(start, end - start), "rt-same.bin", data.Length, p + 1, 6, start, 128, wrongCrc);
            parts.Add(new PostedPart { MessageId = $"rt-same.p{p + 1}.{Guid.NewGuid():N}@test.invalid", Body = body, Offset = start, Length = end - start });
        }
        var post = new PostedFile { SubjectName = "rt-same subject.bin", EncodedName = "rt-same.bin", Data = data, Parts = parts };
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();

        var job = h.Enqueue("rt-same", post);
        var damaged = await h.WaitFinishedAsync(job.Id);
        var file = damaged.Files[0];
        Assert.Equal(FileStatus.Damaged, file.Status);
        Assert.Contains("CRC mismatch", file.Error);
        Assert.Equal(0, file.SegmentsMissing);

        h.Manager.RetryJob(job.Id);
        var after = h.Job(job.Id)!;
        Assert.True(after.IsFinished);
        Assert.Equal(JobStatus.CompletedWithWarnings, after.Status);
        Assert.Equal(FileStatus.Damaged, after.Files[0].Status);
        Assert.Equal(file.OutputPath, after.Files[0].OutputPath);
        FileAssert.Content(data, file.OutputPath);
    }
}
