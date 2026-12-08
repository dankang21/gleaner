using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.Download;

/// <summary>
/// An output another job of the queue still records is left out of post-processing and not taken back by a retry, but
/// not the file a job saved there itself (complete or damaged) after the user moved the other job's file away; the file
/// saved or moved there last is the one there.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadSharedOutputNameTests
{
    /// <summary>
    /// The default flat layout (single files go straight into the download folder): a finished job's file was moved away
    /// by the user, the job stays in the queue, and a later job (the same post downloaded again, or another post with the
    /// same name) saves its file under the freed name. That job's own post-processing gets its file: it holds exactly the
    /// data the job downloaded, every part of it. Only an output that may still be the other job's data is left out.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileSavedUnderANameAFinishedJobStillRecords_IsPostProcessedByItsOwnJob(bool samePost)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Posts.YEncFile("shr-flat-a", "shr-flat.bin", "shr-flat.bin", Posts.RandomData(43_001, 20_000), 2);
        server.Add(first);
        var second = samePost ? first : Posts.YEncFile("shr-flat-b", "shr-flat.bin", "shr-flat.bin", Posts.RandomData(43_002, 20_000), 2);
        if (!samePost) server.Add(second);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "shr-flat.bin");
        h.Manager.Start();

        var a = h.Manager.Enqueue("first", new[] { first.ToDownloadFile() }, folder);
        var aDone = await h.WaitFinishedAsync(a.Id);
        Assert.Equal(output, aDone.Files[0].OutputPath);
        // The user moves the finished file to the library; the job stays in the queue.
        File.Move(output, temp.Combine("library.bin"));

        var b = h.Manager.Enqueue("again", new[] { second.ToDownloadFile() }, folder);
        var bDone = await h.WaitFinishedAsync(b.Id);
        Assert.Equal(output, bDone.Files[0].OutputPath);
        FileAssert.Content(second.Data, output);

        Assert.Equal(2, post.Requests.Count);
        Assert.True(post.Requests[1].Files.Contains(output, StringComparer.OrdinalIgnoreCase),
            $"the job's own file \"{output}\" was left out of its post-processing: [{string.Join(", ", post.Requests[1].Files)}]; {h.Log}");
    }

    /// <summary>
    /// The other direction stays safe: the old job is post-processed again while the name holds the later download (the
    /// fixed re-release: same size, one part differs). The old job's data is not all there, so the file is left out.
    /// </summary>
    [Fact]
    public async Task OldJobPostProcessedAgain_StillLeavesOutTheLaterDownloadUnderItsName()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] original = Posts.RandomData(43_011, 20_000);
        byte[] fixedRelease = (byte[])original.Clone();
        for (int i = 15_000; i < 15_016; i++) fixedRelease[i] ^= 0x5A; // in the second of two parts
        var old = Posts.YEncFile("shr-old", "shr-movie.bin", "shr-movie.bin", original, 2);
        var newer = Posts.YEncFile("shr-new", "shr-movie.bin", "shr-movie.bin", fixedRelease, 2);
        server.Add(old);
        server.Add(newer);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "shr-movie.bin");
        h.Manager.Start();

        var oldJob = h.Manager.Enqueue("old", new[] { old.ToDownloadFile() }, folder);
        var oldDone = await h.WaitFinishedAsync(oldJob.Id);
        File.Move(output, temp.Combine("library.bin"));
        var newJob = h.Manager.Enqueue("new", new[] { newer.ToDownloadFile() }, folder);
        await h.WaitFinishedAsync(newJob.Id);
        Assert.Equal(2, post.Requests.Count);

        h.Manager.ReprocessJob(oldJob.Id);
        await h.WaitUntilAsync(() => post.Requests.Count == 3, what: "the old job's second run");
        await h.WaitJobAsync(oldJob.Id, j => j.IsFinished && j.CompletedUtc > oldDone.CompletedUtc, 30_000, "the old job's second run to finish");

        Assert.DoesNotContain(output, post.Requests[2].Files, StringComparer.OrdinalIgnoreCase);
        FileAssert.Content(fixedRelease, output);
    }

    /// <summary>
    /// The same with a damaged download (an article of the re-download is gone from the server): the job saved its file
    /// there after the user moved the other job's file away, so the file there is its own, a part missing or not. Its
    /// post-processing (PAR2) is what can still make it whole.
    /// </summary>
    [Fact]
    public async Task DamagedFileSavedUnderANameAFinishedJobStillRecords_IsPostProcessedByItsOwnJob()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Posts.YEncFile("shr-dmg-a", "shr-dmg.bin", "shr-dmg.bin", Posts.RandomData(43_021, 30_000), 3);
        var second = Posts.YEncFile("shr-dmg-b", "shr-dmg.bin", "shr-dmg.bin", Posts.RandomData(43_022, 30_000), 3);
        server.Add(first);
        server.Add(second, p => p != second.Parts[1]);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "shr-dmg.bin");
        h.Manager.Start();

        var a = h.Manager.Enqueue("first", new[] { first.ToDownloadFile() }, folder);
        var aDone = await h.WaitFinishedAsync(a.Id);
        Assert.Equal(output, aDone.Files[0].OutputPath);
        File.Move(output, temp.Combine("library.bin"));

        var b = h.Manager.Enqueue("again", new[] { second.ToDownloadFile() }, folder);
        var bDone = await h.WaitFinishedAsync(b.Id);
        Assert.Equal(FileStatus.Damaged, bDone.Files[0].Status);
        Assert.Equal(output, bDone.Files[0].OutputPath);

        Assert.Equal(2, post.Requests.Count);
        Assert.True(post.Requests[1].Files.Contains(output, StringComparer.OrdinalIgnoreCase),
            $"the job's own damaged file \"{output}\" was left out of its post-processing: [{string.Join(", ", post.Requests[1].Files)}]; {h.Log}");
        Assert.Contains(output, post.Requests[1].DamagedFiles, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// And the other direction again: a damaged old download is post-processed again while its name holds the complete
    /// re-post the user downloaded after moving the damaged file away (the same data but for the part that was missing).
    /// The old job saved there first, so the file is not its own.
    /// </summary>
    [Fact]
    public async Task DamagedOldJobPostProcessedAgain_StillLeavesOutTheLaterDownloadUnderItsName()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] original = Posts.RandomData(43_023, 30_000);
        byte[] repost = (byte[])original.Clone();
        for (int i = 12_000; i < 12_016; i++) repost[i] ^= 0x5A; // in the part the old download lacks
        var old = Posts.YEncFile("shr-dold", "shr-show.bin", "shr-show.bin", original, 3);
        var newer = Posts.YEncFile("shr-dnew", "shr-show.bin", "shr-show.bin", repost, 3);
        server.Add(old, p => p != old.Parts[1]);
        server.Add(newer);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "shr-show.bin");
        h.Manager.Start();

        var oldJob = h.Manager.Enqueue("old", new[] { old.ToDownloadFile() }, folder);
        var oldDone = await h.WaitFinishedAsync(oldJob.Id);
        Assert.Equal(FileStatus.Damaged, oldDone.Files[0].Status);
        File.Move(output, temp.Combine("damaged.bin"));
        var newJob = h.Manager.Enqueue("new", new[] { newer.ToDownloadFile() }, folder);
        var newDone = await h.WaitFinishedAsync(newJob.Id);
        Assert.Equal(output, newDone.Files[0].OutputPath);
        Assert.Equal(2, post.Requests.Count);

        h.Manager.ReprocessJob(oldJob.Id);
        await h.WaitUntilAsync(() => post.Requests.Count == 3, what: "the old job's second run");
        await h.WaitJobAsync(oldJob.Id, j => j.IsFinished && j.CompletedUtc > oldDone.CompletedUtc, 30_000, "the old job's second run to finish");

        Assert.DoesNotContain(output, post.Requests[2].Files, StringComparer.OrdinalIgnoreCase);
        FileAssert.Content(repost, output);
    }

    /// <summary>
    /// Retry takes back the job's own damaged file the same way: the job saved it there after the user moved the other
    /// job's file away. Taken back, it gets the part that was missing (on the server now); left alone, the whole file
    /// would be downloaded again as a second copy under another name.
    /// </summary>
    [Fact]
    public async Task RetryOfTheJobsOwnDamagedFileUnderANameAFinishedJobStillRecords_TakesItBack()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var first = Posts.YEncFile("shr-rt-a", "shr-retry.bin", "shr-retry.bin", Posts.RandomData(43_041, 20_000), 4);
        var second = Posts.YEncFile("shr-rt-b", "shr-retry.bin", "shr-retry.bin", Posts.RandomData(43_042, 20_000), 4);
        server.Add(first);
        server.Add(second, p => p != second.Parts[3]);
        var post = new FakePostProcessor((request, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "shr-retry.bin");
        h.Manager.Start();

        var a = h.Manager.Enqueue("first", new[] { first.ToDownloadFile() }, folder);
        await h.WaitFinishedAsync(a.Id);
        File.Move(output, temp.Combine("library.bin"));
        var b = h.Manager.Enqueue("again", new[] { second.ToDownloadFile() }, folder);
        var bDone = await h.WaitFinishedAsync(b.Id);
        Assert.Equal(FileStatus.Damaged, bDone.Files[0].Status);
        Assert.Equal(output, bDone.Files[0].OutputPath);

        // The missing article shows up and the user retries the damaged job.
        server.Add(second, p => p == second.Parts[3]);
        h.Manager.RetryJob(b.Id);
        var again = await h.WaitJobAsync(b.Id, j => j.IsFinished && j.CompletedUtc > bDone.CompletedUtc, 30_000, "the retry to finish");

        Assert.True(again.Files[0].Status == FileStatus.Completed && string.Equals(again.Files[0].OutputPath, output, StringComparison.OrdinalIgnoreCase),
            $"the retry did not take back the job's own file: {Harness.Describe(again)}; the folder holds [{string.Join(", ", Directory.GetFiles(folder).Select(f => Path.GetFileName(f)))}]; {h.Log}");
        FileAssert.Content(second.Data, output);
        Assert.Single(Directory.GetFiles(folder));
    }

    /// <summary>
    /// A file post-processing moved (PAR2 restored the real name of an obfuscated download) is there from then on: a job
    /// that saved its own file under that name before (the user moved it away since) does not get it when it is
    /// post-processed again, though the parts it samples match (the two releases differ in another part).
    /// </summary>
    [Fact]
    public async Task FileMovedByPostProcessingUnderANameAnOlderJobSavedBefore_IsLeftOutOfThatJob()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] show = Posts.RandomData(43_031, 50_000);
        byte[] other = (byte[])show.Clone();
        for (int i = 12_000; i < 12_016; i++) other[i] ^= 0x5A; // the second of five parts: not among the sampled ones
        var obfuscated = Posts.YEncFile("shr-obf", "shr-x7q.bin", "shr-x7q.bin", other, 5);
        var named = Posts.YEncFile("shr-named", "shr-episode.bin", "shr-episode.bin", show, 5);
        server.Add(obfuscated);
        server.Add(named);
        string folder = "";
        var post = new FakePostProcessor((request, call) =>
        {
            if (call != 3) return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done" };
            // The obfuscated job's second run: PAR2 gives its file the real name, free since the user moved the file away.
            string from = Path.Combine(folder, "shr-x7q.bin"), to = Path.Combine(folder, "shr-episode.bin");
            File.Move(from, to);
            return new PostProcessResult
            {
                Outcome = PostProcessOutcome.Success,
                Summary = "Renamed",
                MovedFiles = new Dictionary<string, string>(StringComparer.Ordinal) { [from] = to },
            };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string episode = Path.Combine(folder, "shr-episode.bin");
        h.Manager.Start();

        var first = h.Manager.Enqueue("obfuscated", new[] { obfuscated.ToDownloadFile() }, folder);
        var firstDone = await h.WaitFinishedAsync(first.Id);
        var second = h.Manager.Enqueue("named", new[] { named.ToDownloadFile() }, folder);
        var secondDone = await h.WaitFinishedAsync(second.Id);
        Assert.Equal(episode, secondDone.Files[0].OutputPath);
        File.Move(episode, temp.Combine("library.bin"));

        h.Manager.ReprocessJob(first.Id);
        var firstAgain = await h.WaitJobAsync(first.Id, j => j.IsFinished && j.CompletedUtc > firstDone.CompletedUtc, 30_000, "the obfuscated job's second run");
        Assert.Equal(3, post.Requests.Count);
        Assert.Equal(episode, firstAgain.Files[0].OutputPath);

        h.Manager.ReprocessJob(second.Id);
        await h.WaitUntilAsync(() => post.Requests.Count == 4, what: "the named job's second run");
        await h.WaitJobAsync(second.Id, j => j.IsFinished && j.CompletedUtc > secondDone.CompletedUtc, 30_000, "the named job's second run to finish");

        Assert.DoesNotContain(episode, post.Requests[3].Files, StringComparer.OrdinalIgnoreCase);
        FileAssert.Content(other, episode);
    }
}
