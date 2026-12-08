using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// A file of which the stored queue recorded no part is looked for in the job folder (it may have been downloaded whole
/// between two queue saves) only when the job was downloading when the app ended and nothing of the file was recorded:
/// a job that waited for its turn, a file held back, or a file whose first article was recorded missing has no file
/// there that the job wrote. A file under its name is then another job's (the same post queued twice into one folder)
/// or one the user saved, and it never becomes the job's file: "Remove and Delete Files" of the job would delete it.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadSamePostQueuedTwiceTests
{
    private const string Name = "dup-twice.bin";

    /// <summary>
    /// The same post queued twice into one folder (its NZB imported twice). The first job finishes and is cleared from
    /// the queue; the second one waits for its turn when the app ends. After the restart it downloads its own copy: the
    /// first job's file stays as it is, and removing the second job with its files leaves it.
    /// </summary>
    [Fact]
    public async Task JobThatWaitedForItsTurnDoesNotTakeTheSameFileAnotherJobSaved()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("dup-a", Name, Name, Posts.RandomData(57_001, 30_000), 3);
        server.Add(posted);
        string folder = temp.Combine("jobs", "dup-a");
        var (waiting, first) = await QueueTwiceAndFinishTheFirstAsync(temp, server, folder, posted, null);
        EditStoredJob(temp, waiting, job =>
        {
            job.Paused = false;
            job.Status = JobStatus.Queued;
        });

        await AssertTheFirstFileIsKeptAsync(temp, server, folder, waiting, first, posted.Data, null);
    }

    /// <summary>
    /// The same, but the second job was downloading when the app ended: the first article of the file was recorded
    /// missing, and the rest of the file had not been reached yet. Nothing of the file was written: the file under its
    /// name is not its file.
    /// </summary>
    [Fact]
    public async Task FileWhoseFirstArticleWasRecordedMissingDoesNotTakeTheSameFileAnotherJobSaved()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("dup-b", Name, Name, Posts.RandomData(57_101, 30_000), 3);
        server.Add(posted);
        string folder = temp.Combine("jobs", "dup-b");
        var (waiting, first) = await QueueTwiceAndFinishTheFirstAsync(temp, server, folder, posted, null);
        EditStoredJob(temp, waiting, job =>
        {
            job.Paused = false;
            job.Status = JobStatus.Downloading;
            var segment = job.Files.Single().Segments.OrderBy(s => s.Number).First();
            segment.State = SegmentState.Missing;
            segment.Attempts = 1;
        });
        server.SetMissing([posted.Parts[0].MessageId]);

        await AssertTheFirstFileIsKeptAsync(temp, server, folder, waiting, first, null, null);
    }

    /// <summary>
    /// The same with a file of the second job that is held back (as PAR2 volumes are) while the job was downloading its
    /// other file: picked again later, it downloads its own copy.
    /// </summary>
    [Fact]
    public async Task HeldBackFileDoesNotTakeTheSameFileAnotherJobSaved()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("dup-c", Name, Name, Posts.RandomData(57_201, 30_000), 3);
        var other = Posts.YEncFile("dup-c-other", "dup-other.bin", "dup-other.bin", Posts.RandomData(57_202, 20_000), 2);
        server.Add(posted);
        server.Add(other);
        string folder = temp.Combine("jobs", "dup-c");
        var (waiting, first) = await QueueTwiceAndFinishTheFirstAsync(temp, server, folder, posted, other);
        EditStoredJob(temp, waiting, job =>
        {
            job.Paused = false;
            job.Status = JobStatus.Downloading;
            var held = job.Files.Single(f => f.FileName == Name);
            held.Paused = true;
            held.Status = FileStatus.Skipped;
        });

        await AssertTheFirstFileIsKeptAsync(temp, server, folder, waiting, first, posted.Data, posted);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Queues the post twice into <paramref name="folder"/> (the second job paused so that it waits, with
    /// <paramref name="other"/> first when given), lets the first job finish, clears it from the queue and ends the app.
    /// </summary>
    private static async Task<(Guid Waiting, string First)> QueueTwiceAndFinishTheFirstAsync(TempFolder temp, TestServer server,
        string folder, PostedFile posted, PostedFile? other)
    {
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        h.Manager.Pause();
        h.Manager.Start();
        var earlier = h.Manager.Enqueue("dup-first", new[] { posted.ToDownloadFile() }, folder);
        var files = other is null ? new[] { posted.ToDownloadFile() } : new[] { other.ToDownloadFile(), posted.ToDownloadFile() };
        var later = h.Manager.Enqueue("dup-second", files, folder, paused: true);
        h.Manager.Resume();
        var done = await h.WaitFinishedAsync(earlier.Id);
        Assert.True(done.Files[0].Status == FileStatus.Completed && done.Files[0].OutputPath is not null, Harness.Describe(done));
        await h.WaitUntilAsync(() =>
        {
            h.Manager.ClearFinished();
            return h.Job(earlier.Id) is null;
        }, what: "the first job to be cleared");
        Assert.True(await h.Manager.SaveNowAsync());
        Assert.NotNull(h.Job(later.Id));
        return (later.Id, done.Files[0].OutputPath!);
    }

    /// <summary>
    /// Restarts, lets the second job finish (picking <paramref name="heldBack"/> again once it has), removes it with its
    /// files and checks that the first job's file is still there, untouched, and was never the second job's.
    /// </summary>
    private static async Task AssertTheFirstFileIsKeptAsync(TempFolder temp, TestServer server, string folder, Guid waiting,
        string first, byte[]? data, PostedFile? heldBack)
    {
        byte[] before = File.ReadAllBytes(first);
        await using var second = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        second.Manager.Start();
        var finished = await second.WaitFinishedAsync(waiting);
        if (heldBack is not null)
        {
            Assert.True(second.Manager.AddOrRequeueFiles(waiting, new[] { heldBack.ToDownloadFile() }, out _, out int requeued) && requeued == 1,
                Harness.Describe(finished) + Environment.NewLine + second.Log);
            finished = await second.WaitJobAsync(waiting,
                j => j.IsFinished && j.Files.Single(f => f.FileName == Name) is { Paused: false, OutputPath: not null },
                what: "the held-back file to be downloaded");
        }
        var file = finished.Files.Single(f => f.FileName == Name);
        string? own = file.OutputPath;
        string[] afterRestart = FileNamesIn(folder);
        second.Manager.RemoveJob(waiting, deleteFiles: true);
        await second.Manager.StopAsync(); // waits for the removed job's cleanup

        string context = $"{Harness.Describe(finished)}{Environment.NewLine}after the restart the folder held [{string.Join(", ", afterRestart)}], "
            + $"after Remove and Delete Files [{string.Join(", ", FileNamesIn(folder))}]{Environment.NewLine}{second.Log}";
        Assert.True(File.Exists(first), "The file the first job saved (since cleared from the queue) was deleted with the second job. " + context);
        Assert.True(own is not null && !string.Equals(own, first, StringComparison.OrdinalIgnoreCase),
            "The second job took the file the first job saved for its own. " + context);
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(first)), "The first job's file was changed. " + context);
        if (data is not null) FileAssert.Content(data, first);
        Assert.Equal(new[] { Path.GetFileName(first) }, FileNamesIn(folder));
    }

    private static void EditStoredJob(TempFolder temp, Guid jobId, Action<DownloadJob> edit)
    {
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        edit(stored.Single(j => j.Id == jobId));
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    private static string[] FileNamesIn(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
}
