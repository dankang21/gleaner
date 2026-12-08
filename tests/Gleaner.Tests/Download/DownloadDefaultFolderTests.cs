using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// A normal stop stores no job as downloading, the record of a file PAR2 made whole keeps a path only while that whole
/// file is there, and a job given no folder does not share its default folder with another job in the queue, unless
/// that job has finished and its files are gone.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadDefaultFolderTests
{
    // ---- a normal stop -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Stop (every normal exit) saves the queue in full: a job it stopped in the middle of its download is stored as
    /// queued, so the next start does not take it for one the app ended (crashed) in the middle of.
    /// </summary>
    [Fact]
    public async Task NormalStopStoresADownloadingJobAsQueued()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("dfl-stop", "dfl-stop.bin", "dfl-stop.bin", Posts.RandomData(66_301, 40_000), 4);
        server.Add(posted);
        server.Options.ResponseDelayMs = 1_000;
        Guid jobId;
        await using (var h = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true))
        {
            h.Manager.Start();
            jobId = h.Enqueue("dfl-stop", posted).Id;
            await h.WaitJobAsync(jobId, j => j.Status == JobStatus.Downloading, what: "the job to start");
            await h.Manager.StopAsync();
            Assert.Equal(JobStatus.Queued, h.Job(jobId)!.Status);
        }
        var stored = new QueueStore(new AppPaths(temp.Combine("data"))).Load().Single(j => j.Id == jobId);
        Assert.Equal(JobStatus.Queued, stored.Status);
    }

    // ---- the same release downloaded again after the first download was moved away ----------------------------------

    /// <summary>
    /// The production path of the release downloaded again in <see cref="DownloadSameReleaseAgainTests"/>: the
    /// post-processor names the files PAR2 verified (the queue records the length and CRC it reads from them). The
    /// first job's file, made whole, is moved to the library; the same release downloaded again is saved under the
    /// freed name, damaged at the same article. Its own run is given it and repairs it there; the first job's file in
    /// the library is untouched.
    /// </summary>
    [Fact]
    public async Task ReleaseDownloadedAgainAfterTheFirstWasMovedAwayIsRepairedByItsOwnRun()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var data = Posts.YEncFile("dfl-again", "dfl-again.bin", "dfl-again.bin", Posts.RandomData(66_401, 30_000), 3);
        var index = Posts.YEncFile("dfl-again-idx", "dfl-again.par2", "dfl-again.par2", Posts.RandomData(66_402, 2_000), 1);
        server.Add(data);
        server.Add(index);
        server.SetMissing([data.Parts[1].MessageId]);
        // PAR2 rebuilds the damaged file in place and names it among the files it verified.
        var post = new FakePostProcessor((request, call) =>
        {
            foreach (string damaged in request.DamagedFiles) File.WriteAllBytes(damaged, data.Data);
            return new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Done", VerifiedFiles = request.Files.ToList() };
        });
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: post);
        string folder = h.Settings.DownloadFolder;
        Directory.CreateDirectory(folder);
        string output = Path.Combine(folder, "dfl-again.bin");
        h.Manager.Start();
        var first = h.Manager.Enqueue("dfl-again", new[] { data.ToDownloadFile(), index.ToDownloadFile() }, folder);
        var firstDone = await h.WaitFinishedAsync(first.Id);
        Assert.True(firstDone.Files.Single(f => f.FileName == "dfl-again.bin") is { Status: FileStatus.Completed } rebuilt
            && string.Equals(rebuilt.OutputPath, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(firstDone));
        string library = temp.Combine("library-dfl-again.bin");
        File.Move(output, library);
        File.Move(Path.Combine(folder, "dfl-again.par2"), temp.Combine("library-dfl-again.par2"));

        var again = h.Manager.Enqueue("dfl-again", new[] { data.ToDownloadFile(), index.ToDownloadFile() }, folder);
        var againDone = await h.WaitFinishedAsync(again.Id);

        var file = againDone.Files.Single(f => f.FileName == "dfl-again.bin");
        Assert.True(post.Requests.Count == 2 && post.Requests[1].DamagedFiles.Contains(output, StringComparer.OrdinalIgnoreCase)
            && file.Status == FileStatus.Completed && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase),
            $"{Harness.Describe(againDone)} ({post.Requests.Count} run(s)){Environment.NewLine}{h.Log}");
        FileAssert.Content(data.Data, output);
        FileAssert.Content(data.Data, library);
    }

    // ---- default folders -------------------------------------------------------------------------------------------

    /// <summary>
    /// A job given no folder goes to the download folder plus its name; another job of that name in the queue (a repost
    /// by another poster, the same NZB imported twice) gets "name (2)", "name (3)", ...: its files keep their real names.
    /// A folder the caller picks is used as it is, and once the jobs have left the queue the default folder is free again.
    /// </summary>
    [Fact]
    public async Task JobGivenNoFolderDoesNotShareItsDefaultFolderWithAnotherJobInTheQueue()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        string Default(string name) => Path.GetFullPath(Path.Combine(h.Settings.DownloadFolder, name));

        var first = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-a@x") });
        var repost = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-b@x") });
        var third = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-c@x") });
        var picked = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-d@x") }, first.Folder);
        var other = h.Manager.Enqueue("Other", new[] { OneSegmentFile("other.mkv", "dfl-e@x") });

        Assert.Equal(Default("Show"), first.Folder);
        Assert.Equal(Default("Show (2)"), repost.Folder);
        Assert.Equal(Default("Show (3)"), third.Folder);
        Assert.Equal(first.Folder, picked.Folder);
        Assert.Equal(Default("Other"), other.Folder);

        h.Manager.RemoveJob(first.Id, deleteFiles: false);
        h.Manager.RemoveJob(picked.Id, deleteFiles: false);
        var later = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-f@x") });
        Assert.Equal(Default("Show"), later.Folder);
        var next = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-g@x") });
        Assert.Equal(Default("Show (4)"), next.Folder);
    }

    /// <summary>
    /// A finished job keeps its default folder from a new job of its name while a file it saved is there; once the user
    /// moved its files away, the release downloaded again goes where the first download went, under its real name.
    /// </summary>
    [Fact]
    public async Task FinishedJobSharesItsDefaultFolderOnlyOnceItsFilesAreGone()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("dfl-left", "dfl-left.bin", "dfl-left.bin", Posts.RandomData(66_501, 5_000), 1);
        server.Add(posted);
        await using var h = new Harness(temp, new[] { server.Config("main", 1) });
        string Default(string name) => Path.GetFullPath(Path.Combine(h.Settings.DownloadFolder, name));
        string output = Path.Combine(Default("Left"), "dfl-left.bin");
        h.Manager.Start();
        var first = h.Manager.Enqueue("Left", new[] { posted.ToDownloadFile() });
        var firstDone = await h.WaitFinishedAsync(first.Id);
        Assert.True(firstDone.Files[0].Status == FileStatus.Completed && File.Exists(output), Harness.Describe(firstDone));

        // Its file is there: the same release queued again gets a folder of its own.
        var again = h.Manager.Enqueue("Left", new[] { posted.ToDownloadFile() }, paused: true);
        Assert.Equal(Default("Left (2)"), again.Folder);
        h.Manager.RemoveJob(again.Id, deleteFiles: false);

        // The user moved the file away: the release downloaded again goes into the first job's folder, under its name.
        File.Move(output, temp.Combine("library-dfl-left.bin"));
        var once = h.Manager.Enqueue("Left", new[] { posted.ToDownloadFile() });
        Assert.Equal(Default("Left"), once.Folder);
        var onceDone = await h.WaitFinishedAsync(once.Id);
        Assert.True(onceDone.Files[0] is { Status: FileStatus.Completed, OutputPath: { } saved }
            && string.Equals(saved, output, StringComparison.OrdinalIgnoreCase), Harness.Describe(onceDone) + Environment.NewLine + h.Log);
        FileAssert.Content(posted.Data, output);
    }

    /// <summary>Without a folder per job every job given no folder saves into the download folder.</summary>
    [Fact]
    public async Task FlatLayoutKeepsSharingTheDownloadFolder()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>(), configure: s => s.SubfolderPerJob = false);

        var first = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-h@x") });
        var repost = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.mkv", "dfl-i@x") });

        string root = Path.GetFullPath(h.Settings.DownloadFolder);
        Assert.Equal(root, first.Folder);
        Assert.Equal(root, repost.Folder);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static DownloadFile OneSegmentFile(string name, string messageId) => new()
    {
        Subject = $"\"{name}\" yEnc (1/1)",
        FileName = name,
        Segments = { new DownloadSegment { Number = 1, Bytes = 1_000, MessageId = messageId } },
    };
}
