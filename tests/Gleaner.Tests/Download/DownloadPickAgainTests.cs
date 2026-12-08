using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// A Damaged file picked again from a header list that gained the parts it lacked gets them and is finished in place
/// (also its last part, and together with a later part kept with errors that is fetched again); also, a job of nothing
/// but PAR2 files shares its default folder with the job whose files it checks, and a file finished right before the
/// app ended is still finished in place when a normal exit came before it was compared.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadPickAgainTests
{
    // ---- default folders -------------------------------------------------------------------------------------------

    /// <summary>
    /// PAR2 files picked after the archive they check (a release posted without file counters), or a PAR2 fill another
    /// poster posted later, make a job of nothing but PAR2 files named like the archive's job: it saves into that job's
    /// folder, where its set's files are. A job with a data file of that name still gets "name (2)".
    /// </summary>
    [Fact]
    public async Task JobOfNothingButPar2FilesSharesTheDefaultFolderOfTheJobWhoseFilesItChecks()
    {
        using var temp = new TempFolder();
        await using var h = new Harness(temp, Array.Empty<ServerConfig>());
        string Default(string name) => Path.GetFullPath(Path.Combine(h.Settings.DownloadFolder, name));

        var archive = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.zip", "pck-a@x") });
        var par2 = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.par2", "pck-b@x"), OneSegmentFile("show.vol00+01.par2", "pck-c@x") });
        var fill = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.vol01+02.par2", "pck-d@x") });
        var repost = h.Manager.Enqueue("Show", new[] { OneSegmentFile("show.zip", "pck-e@x"), OneSegmentFile("show.par2", "pck-f@x") });

        Assert.Equal(Default("Show"), archive.Folder);
        Assert.Equal(Default("Show"), par2.Folder);
        Assert.Equal(Default("Show"), fill.Folder);
        Assert.Equal(Default("Show (2)"), repost.Folder);
    }

    // ---- a Damaged file picked again after the header list gained its parts -----------------------------------------

    /// <summary>
    /// The header list lacked the third of four articles when the set was queued (not propagated yet, or the header
    /// download ended early): the file is saved Damaged ("1 of 4 parts missing (not in the header list)"). The headers
    /// are read again, the post is complete now and the user picks it again (Space: AppSession routes a pick of a set to
    /// its job with DownloadManager.AddOrRequeueFiles). That part is downloaded and the file is finished whole, in place.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PickingADamagedFileAgainAfterTheHeaderListGainedItsMissingPartDownloadsThatPart(bool uu)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        string name = uu ? "pck-gain-uu.bin" : "pck-gain.bin";
        var data = Posts.RandomData(uu ? 77_102 : 77_101, uu ? 24_000 : 40_000);
        var posted = uu ? Posts.UUFile("pck-gain-uu", name, name, data, 4) : Posts.YEncFile("pck-gain", name, name, data, 4);
        server.Add(posted);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        string folder = h.JobFolder("pck-gain");
        h.Manager.Start();

        // The header list had parts 1, 2 and 4.
        var listed = posted.ToDownloadFile();
        listed.Segments.RemoveAt(2);
        var job = h.Manager.Enqueue("pck-gain", new[] { listed }, folder);
        var first = await h.WaitFinishedAsync(job.Id);
        var damaged = first.Files.Single();
        Assert.True(damaged.Status == FileStatus.Damaged && damaged.OutputPath is not null
            && (damaged.Error ?? "").Contains("not in the header list", StringComparison.Ordinal), Harness.Describe(first));
        string output = damaged.OutputPath!;

        // The header list has all four parts now: the user picks the post again.
        int boundary = server.LogCount;
        Assert.True(h.Manager.AddOrRequeueFiles(job.Id, new[] { posted.ToDownloadFile() }, out int added, out int requeued));
        Assert.True(added + requeued > 0,
            $"Picking the file again after the header list gained its missing part queued nothing (added {added}, requeued {requeued}): "
            + $"the session reports the selected file as \"in the queue already\" and the file stays damaged.{Environment.NewLine}"
            + $"{Harness.Describe(h.Job(job.Id))}{Environment.NewLine}{h.Log}");

        var again = await h.WaitFinishedAsync(job.Id);
        var file = again.Files.FirstOrDefault(f => f.Status == FileStatus.Completed);
        Assert.True(file is not null && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase)
            && FileNamesIn(folder).SequenceEqual([name], StringComparer.OrdinalIgnoreCase),
            $"{Harness.Describe(again)}; the folder holds [{string.Join(", ", FileNamesIn(folder))}]; "
            + $"BODY requests after the pick: {server.BodyRequests(boundary).Count}{Environment.NewLine}{h.Log}");
        FileAssert.Content(data, output);
    }

    /// <summary>
    /// The header list lacked the last of four parts: the file is saved Damaged. Picked again from the same header list
    /// it stays as it is (nothing is queued, nothing downloaded); picked from the header list that has the last part
    /// now, only that part is downloaded and the file is finished whole where it was.
    /// </summary>
    [Fact]
    public async Task DamagedFileWhoseLastPartTheHeaderListLackedIsFinishedInPlaceWhenPickedWithIt()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("pck-last", "pck-last.bin", "pck-last.bin", Posts.RandomData(77_301, 40_000), 4);
        server.Add(posted);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) });
        string folder = h.JobFolder("pck-last");
        h.Manager.Start();

        var listed = posted.ToDownloadFile();
        listed.Segments.RemoveAt(3);
        var job = h.Manager.Enqueue("pck-last", new[] { listed }, folder);
        var first = await h.WaitFinishedAsync(job.Id);
        var damaged = first.Files.Single();
        Assert.True(damaged.Status == FileStatus.Damaged && damaged.OutputPath is not null
            && (damaged.Error ?? "").Contains("not in the header list", StringComparison.Ordinal), Harness.Describe(first));
        string output = damaged.OutputPath!;

        // The same header list: nothing to fetch, the file stays as it is.
        int boundary = server.LogCount;
        var same = posted.ToDownloadFile();
        same.Segments.RemoveAt(3);
        Assert.True(h.Manager.AddOrRequeueFiles(job.Id, new[] { same }, out int added, out int requeued));
        Assert.True(added == 0 && requeued == 0, $"added {added}, requeued {requeued}: {Harness.Describe(h.Job(job.Id))}");
        Assert.True(h.Job(job.Id) is { IsFinished: true } still && still.Files.Single().Status == FileStatus.Damaged, Harness.Describe(h.Job(job.Id)));

        // The header list has the last part now.
        Assert.True(h.Manager.AddOrRequeueFiles(job.Id, new[] { posted.ToDownloadFile() }, out added, out requeued));
        Assert.True(added == 0 && requeued == 1, $"added {added}, requeued {requeued}: {Harness.Describe(h.Job(job.Id))}");
        var again = await h.WaitFinishedAsync(job.Id);
        var file = again.Files.Single();
        Assert.True(file.Status == FileStatus.Completed && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase),
            $"{Harness.Describe(again)}{Environment.NewLine}{h.Log}");
        FileAssert.Content(posted.Data, output);
        Assert.Equal(new[] { posted.Parts[3].MessageId }, server.BodyRequests(boundary));
        Assert.Equal(new[] { "pck-last.bin" }, Directory.GetFiles(folder).Select(f => Path.GetFileName(f)));
    }

    /// <summary>
    /// The header list lacked the third of four parts and the fourth came corrupted (kept with errors): the file is saved
    /// Damaged. After a restart (the queue keeps which part was kept with errors) a backup server with a good copy is
    /// added and the file is picked from the header list that has the third part now: the third part takes its place
    /// before the fourth, and the fourth, kept with errors, is fetched again. The file is finished whole in place.
    /// </summary>
    [Fact]
    public async Task PickingADamagedFileWithItsMissingPartAlsoFetchesItsLaterPartKeptWithErrorsAgain()
    {
        using var temp = new TempFolder();
        await using var primary = new TestServer();
        await using var backup = new TestServer();
        var posted = Posts.YEncFile("pck-kept", "pck-kept.bin", "pck-kept.bin", Posts.RandomData(77_401, 40_000), 4);
        var corrupt = posted.Parts[3];
        primary.Add(posted, p => p != corrupt);
        primary.AddArticle(corrupt.MessageId, Posts.CorruptYEnc(corrupt.Body));
        backup.Add(posted);
        await using var h = new Harness(temp, new[] { primary.Config("primary", 2, 0) }, withStore: true);
        string folder = h.JobFolder("pck-kept");
        h.Manager.Start();

        var listed = posted.ToDownloadFile();
        listed.Segments.RemoveAt(2);
        var job = h.Manager.Enqueue("pck-kept", new[] { listed }, folder);
        var first = await h.WaitFinishedAsync(job.Id);
        var damaged = first.Files.Single();
        Assert.True(damaged.Status == FileStatus.Damaged && damaged.OutputPath is not null && damaged.SegmentsDone == 3
            && damaged.SegmentsMissing == 0 && (damaged.Error ?? "").Contains("not in the header list", StringComparison.Ordinal),
            Harness.Describe(first));
        string output = damaged.OutputPath!;

        await h.RestartAsync();
        h.Settings.Servers.Add(backup.Config("backup", 2, 1));
        h.Manager.Start();
        await h.WaitUntilAsync(() => h.Job(job.Id) is not null, what: "the queue to load");
        Assert.True(h.Manager.AddOrRequeueFiles(job.Id, new[] { posted.ToDownloadFile() }, out int added, out int requeued));
        Assert.True(added == 0 && requeued == 1, $"added {added}, requeued {requeued}: {Harness.Describe(h.Job(job.Id))}");
        var again = await h.WaitFinishedAsync(job.Id);

        var file = again.Files.Single();
        Assert.True(file.Status == FileStatus.Completed && file.Error is null && file.SegmentsDone == 4
            && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase),
            $"{Harness.Describe(again)}{Environment.NewLine}{h.Log}");
        FileAssert.Content(posted.Data, output);
        Assert.Equal(new[] { corrupt.MessageId }, backup.BodyRequests());
        Assert.Equal(new[] { "pck-kept.bin" }, Directory.GetFiles(folder).Select(f => Path.GetFileName(f)));
    }

    // ---- a normal exit before a file finished before a crash was compared -------------------------------------------

    /// <summary>
    /// The app ended (crash, power loss) right after a file was moved into the job folder, before the queue saved any of
    /// its parts. The next start finds the file and downloads its segments to compare them with it; the user closes the
    /// app before the first of them is in (a slow server), or before the job got its turn (downloads paused). The start
    /// after that still finishes the file where it is: it is not downloaded a second time as "name (1).ext" next to it
    /// (that copy would be the job's file and the first one an orphan Remove and Delete Files keeps).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalExitBeforeAFileFinishedBeforeACrashWasComparedDoesNotDownloadItAgainUnderAnotherName(bool paused)
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        string id = paused ? "pck-exit-p" : "pck-exit";
        var posted = Posts.YEncFile(id, id + ".bin", id + ".bin", Posts.RandomData(paused ? 77_202 : 77_201, 30_000), 3);
        server.Add(posted);
        var (jobId, output) = await FinishAsync(temp, server, id, posted);
        string folder = Path.GetDirectoryName(output)!;
        StoreUnfinished(temp, jobId);

        string session;
        await using (var h = new Harness(temp, new[] { server.Config("main", 1) }, withStore: true))
        {
            if (paused) h.Manager.Pause();
            else server.Options.ResponseDelayMs = 3_000;
            h.Manager.Start();
            await h.WaitUntilAsync(() => h.Log.Has("before the queue saved any of its parts"), what: "the restore to find the file");
            if (!paused) await h.WaitJobAsync(jobId, j => j.Status == JobStatus.Downloading, what: "the comparison to start");
            var before = h.Job(jobId);
            Assert.True(before is not null && before.Files[0].SegmentsDone == 0 && before.Files[0].OutputPath is null, Harness.Describe(before));
            session = $"at the exit: {Harness.Describe(before)}";
        }
        server.Options.ResponseDelayMs = 0;
        var stored = new QueueStore(new AppPaths(temp.Combine("data"))).Load().Single(j => j.Id == jobId);
        string storedState = $"stored: job {stored.Status}, file {stored.Files[0].Status}, "
            + $"{stored.Files[0].Segments.Count(s => s.State == SegmentState.Done)} part(s) recorded, output {stored.Files[0].OutputPath ?? "(none)"}";

        await using var next = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        next.Manager.Start();
        var done = await next.WaitFinishedAsync(jobId);
        var file = done.Files.Single();
        Assert.True(file.Status == FileStatus.Completed && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase)
            && FileNamesIn(folder).SequenceEqual([Path.GetFileName(output)], StringComparer.OrdinalIgnoreCase),
            $"{Harness.Describe(done)}; the folder holds [{string.Join(", ", FileNamesIn(folder))}]{Environment.NewLine}{session}"
            + $"{Environment.NewLine}{storedState}{Environment.NewLine}{next.Log}");
        FileAssert.Content(posted.Data, output);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static DownloadFile OneSegmentFile(string name, string messageId) => new()
    {
        Subject = $"\"{name}\" yEnc (1/1)",
        FileName = name,
        Segments = { new DownloadSegment { Number = 1, Bytes = 1_000, MessageId = messageId } },
    };

    private static async Task<(Guid JobId, string Output)> FinishAsync(TempFolder temp, TestServer server, string name, PostedFile posted)
    {
        await using var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        first.Manager.Start();
        var job = first.Enqueue(name, posted);
        var done = await first.WaitFinishedAsync(job.Id);
        Assert.True(done.Files[0].Status == FileStatus.Completed && done.Files[0].OutputPath is not null, Harness.Describe(done));
        return (job.Id, done.Files[0].OutputPath!);
    }

    /// <summary>
    /// What the process leaves when it dies within the save delay after the move into the job folder, before any part of
    /// the file was recorded: the job is stored as downloading, the file is not finished, has no output and no part, and
    /// nothing learned from its parts.
    /// </summary>
    private static void StoreUnfinished(TempFolder temp, Guid jobId)
    {
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var job = stored.Single(j => j.Id == jobId);
        job.Status = JobStatus.Downloading;
        job.CompletedUtc = null;
        job.Message = null;
        job.PostProcessed = false;
        var file = job.Files.Single();
        file.Status = FileStatus.Downloading;
        file.OutputPath = null;
        file.Error = null;
        file.FileSize = 0;
        file.FileCrc = null;
        foreach (var segment in file.Segments)
        {
            segment.State = SegmentState.Pending;
            segment.Attempts = 0;
            segment.MissingOn = null;
            segment.DecodedOffset = -1;
            segment.DecodedSize = 0;
            segment.DecodedCrc = 0;
        }
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());
    }

    private static string[] FileNamesIn(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
}
