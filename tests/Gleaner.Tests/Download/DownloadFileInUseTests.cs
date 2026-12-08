using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;
using Gleaner.Tests.PostProcess;

namespace Gleaner.Tests.Download;

/// <summary>
/// Files another program holds open: a post-processing run that finds the job's PAR2 files gone vouches only for the
/// files it was given (not for a file that could not be checked after the app ended because another program held it),
/// and a Damaged file picked again with the part it lacked while it is open stays as it was until a retry.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class DownloadFileInUseTests
{
    /// <summary>
    /// The job verified its data with PAR2 and deleted its PAR2 files (DeletePar2AfterSuccess). Later a file of it was
    /// finished right before the app ended, and at the next start another program held that file, so it could not be
    /// checked: it is Damaged, without an output. The run that follows finds the PAR2 files gone and verifies nothing; it
    /// cannot vouch for a file it was not given, so the job ends with warnings, not Completed.
    /// </summary>
    [Fact]
    public async Task FileThatCouldNotBeCheckedAfterACrash_LeavesAJobWhosePar2FilesAreGoneCompletedWithWarnings()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] d1 = Posts.RandomData(7_301, 90_000);
        byte[] d2 = Posts.RandomData(7_302, 60_000);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([made.Write("busy.part1.bin", d1), made.Write("busy.part2.bin", d2)],
            made.PathOf("busy"), 16_384, 4, 2);
        var f1 = Posts.YEncFile("busya", "busy.part1.bin", "busy.part1.bin", d1, 3);
        var f2 = Posts.YEncFile("busyb", "busy.part2.bin", "busy.part2.bin", d2, 2);
        var posts = par2.Select((p, i) => Posts.YEncFile("busyp" + i, Path.GetFileName(p), Path.GetFileName(p), File.ReadAllBytes(p), 1)).ToArray();
        await using var server = new TestServer();
        server.Add(f1);
        server.Add(f2);
        foreach (var p in posts) server.Add(p);
        var log = new ListLog();
        Action<AppSettings> settings = s => s.DeletePar2AfterSuccess = true;

        Guid jobId;
        string output2;
        string firstState;
        await using (var first = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: CreatePostProcessor(log),
            configure: settings))
        {
            first.Manager.Start();
            var job = first.Enqueue("busy", [f1, f2, .. posts]);
            var done = await first.WaitFinishedAsync(job.Id, 60_000);
            firstState = $"{Harness.Describe(done)}{Environment.NewLine}{log.Text}";
            var file2 = done.Files.Single(f => f.FileName == "busy.part2.bin");
            Assert.True(done.Status == JobStatus.Completed && file2.Status == FileStatus.Completed && file2.OutputPath is not null
                && !File.Exists(Path.Combine(first.JobFolder("busy"), "busy.par2")), firstState);
            jobId = job.Id;
            output2 = file2.OutputPath!;
        }

        // The app ended right after the second file was finished again, before the queue recorded its output.
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        var stored = store.Load();
        var storedJob = stored.Single(j => j.Id == jobId);
        storedJob.Status = JobStatus.Downloading;
        storedJob.CompletedUtc = null;
        storedJob.Message = null;
        storedJob.PostProcessed = false;
        var storedFile = storedJob.Files.Single(f => f.FileName == "busy.part2.bin");
        storedFile.Status = FileStatus.Downloading;
        storedFile.OutputPath = null;
        storedFile.Error = null;
        store.SaveChanged(stored, stored.Select(j => j.Id).ToHashSet());

        // Another program holds the file at the next start.
        using var holder = new FileStream(output2, FileMode.Open, FileAccess.Read, FileShare.None);
        await using var next = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true, postProcessor: CreatePostProcessor(log),
            configure: settings);
        next.Manager.Start();
        var again = await next.WaitFinishedAsync(jobId, 60_000);
        string state = $"{Harness.Describe(again)}{Environment.NewLine}first run: {firstState}{Environment.NewLine}{next.Log}{Environment.NewLine}{log.Text}";
        var unchecked2 = again.Files.Single(f => f.FileName == "busy.part2.bin");
        Assert.True(unchecked2.Status == FileStatus.Damaged && unchecked2.OutputPath is null
            && (unchecked2.Error ?? "").Contains("could not be checked", StringComparison.Ordinal), state);
        Assert.True(again.Status == JobStatus.CompletedWithWarnings, state);
    }

    /// <summary>
    /// The header list lacked the third of four parts: the file is saved Damaged. It is picked again from the header list
    /// that has that part while a program holds the file open (no delete sharing): its data cannot be taken back, so it
    /// stays as it was, nothing is downloaded. After a restart, with the program closed, Retry finishes it in place with
    /// only the part it lacked.
    /// </summary>
    [Fact]
    public async Task DamagedFilePickedWithItsMissingPartWhileItIsOpen_StaysAsItWas_AndARetryAfterARestartFinishesItInPlace()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var posted = Posts.YEncFile("busy-open", "busy-open.bin", "busy-open.bin", Posts.RandomData(77_501, 40_000), 4);
        server.Add(posted);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, withStore: true);
        string folder = h.JobFolder("busy-open");
        h.Manager.Start();

        var listed = posted.ToDownloadFile();
        listed.Segments.RemoveAt(2);
        var job = h.Manager.Enqueue("busy-open", new[] { listed }, folder);
        var first = await h.WaitFinishedAsync(job.Id);
        var damaged = first.Files.Single();
        Assert.True(damaged.Status == FileStatus.Damaged && damaged.OutputPath is not null, Harness.Describe(first));
        string output = damaged.OutputPath!;
        byte[] before = File.ReadAllBytes(output);
        int boundary = server.LogCount;

        using (var player = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(h.Manager.AddOrRequeueFiles(job.Id, new[] { posted.ToDownloadFile() }, out int added, out int requeued));
            Assert.True(added == 0 && requeued == 1, $"added {added}, requeued {requeued}: {Harness.Describe(h.Job(job.Id))}");
            var stays = await h.WaitFinishedAsync(job.Id);
            var file = stays.Files.Single();
            Assert.True(file.Status == FileStatus.Damaged && string.Equals(file.OutputPath, output, StringComparison.OrdinalIgnoreCase),
                $"{Harness.Describe(stays)}{Environment.NewLine}{h.Log}");
        }
        Assert.Equal(before, File.ReadAllBytes(output));
        Assert.Empty(server.BodyRequests(boundary));

        await h.RestartAsync();
        h.Manager.Start();
        await h.WaitUntilAsync(() => h.Job(job.Id) is { IsFinished: true }, what: "the queue to load");
        h.Manager.RetryJob(job.Id);
        var done = await h.WaitFinishedAsync(job.Id);
        var whole = done.Files.Single();
        Assert.True(whole.Status == FileStatus.Completed && string.Equals(whole.OutputPath, output, StringComparison.OrdinalIgnoreCase),
            $"{Harness.Describe(done)}{Environment.NewLine}{h.Log}");
        FileAssert.Content(posted.Data, output);
        Assert.Equal(new[] { posted.Parts[2].MessageId }, server.BodyRequests(boundary));
        Assert.Equal(new[] { "busy-open.bin" }, Directory.GetFiles(folder).Select(f => Path.GetFileName(f)));
    }

    private static PostProcessor CreatePostProcessor(ListLog log) => new(log, () => new ExtractorTools(null, null));
}
