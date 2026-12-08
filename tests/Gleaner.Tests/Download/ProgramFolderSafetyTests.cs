using System.Collections.Concurrent;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Download;

/// <summary>
/// Nothing is downloaded into Gleaner's program folder or a folder above it: a DLL saved next to Gleaner.exe would be
/// loaded the next time Gleaner starts. Such a job fails at once, saying which folder that is and how to pick another
/// (Tools > Options or Download To), and nothing is written there. A folder inside the program folder is fine. The
/// default download folder is never such a folder: Windows' Extract All proposes "Downloads\Gleaner" for a Gleaner.zip
/// in Downloads, the very folder that would otherwise be the default.
/// </summary>
public sealed class ProgramFolderSafetyTests
{
    private static readonly string Downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Every file and folder below <paramref name="root"/> (relative paths, sorted).</summary>
    private static string[] Tree(string root) =>
        Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>A stand-in for the program folder ("Gleaner" inside <paramref name="area"/>) with a Gleaner.exe in it.</summary>
    private static string CreateProgramFolder(TempFolder area)
    {
        string program = area.Combine("Gleaner");
        Directory.CreateDirectory(program);
        File.WriteAllBytes(Path.Combine(program, "Gleaner.exe"), [0x4D, 0x5A]);
        return program;
    }

    [Fact]
    public void ProgramFolder_IsTheFolderOrAFolderAboveIt()
    {
        const string program = @"C:\Apps\Gleaner";

        Assert.True(ProgramFolder.IsOrContains(@"C:\Apps\Gleaner", program));
        Assert.True(ProgramFolder.IsOrContains(@"c:\apps\GLEANER\", program));
        Assert.True(ProgramFolder.IsOrContains(@"C:\Apps\Gleaner", program + @"\"));
        Assert.True(ProgramFolder.IsOrContains("C:/Apps/Gleaner/", program));
        Assert.True(ProgramFolder.IsOrContains(@"C:\Apps\Gleaner\sub\..", program));
        Assert.True(ProgramFolder.IsOrContains(@"C:\Apps", program));
        Assert.True(ProgramFolder.IsOrContains(@"c:\apps\", program));
        Assert.True(ProgramFolder.IsOrContains(@"C:\", program));

        Assert.False(ProgramFolder.IsOrContains(@"C:\Apps\Gleaner\Downloads", program)); // inside it: fine
        Assert.False(ProgramFolder.IsOrContains(@"C:\Apps\Gleaner2", program));
        Assert.False(ProgramFolder.IsOrContains(@"C:\Apps\Glean", program));
        Assert.False(ProgramFolder.IsOrContains(@"D:\Apps\Gleaner", program));
        Assert.False(ProgramFolder.IsOrContains(null, program));
        Assert.False(ProgramFolder.IsOrContains("", program));
        Assert.False(ProgramFolder.IsOrContains("   ", program));
        Assert.False(ProgramFolder.IsOrContains("bad\0path", program));
    }

    [Fact]
    public void ProgramFolder_IsWhereGleanerRunsFrom()
    {
        string own = AppContext.BaseDirectory;

        Assert.True(ProgramFolder.IsOrContains(own));
        Assert.True(ProgramFolder.IsOrContains(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(own))));
        Assert.False(ProgramFolder.IsOrContains(Path.Combine(own, "Downloads")));
        Assert.Equal(own, new DownloadTuning().ProgramFolder);
    }

    public enum Where
    {
        /// <summary>The job's folder given (Download To, or the flat download folder of single files).</summary>
        Itself,
        AFolderAboveIt,
        SpelledOtherwise,
        /// <summary>The job's own folder: the download folder itself (no folder per job).</summary>
        DownloadFolder,
        /// <summary>The job's own folder: a folder per job, the job named like the program folder.</summary>
        JobNamedLikeIt,
    }

    [Theory]
    [InlineData(Where.Itself)]
    [InlineData(Where.AFolderAboveIt)]
    [InlineData(Where.SpelledOtherwise)]
    [InlineData(Where.DownloadFolder)]
    [InlineData(Where.JobNamedLikeIt)]
    public async Task JobForTheProgramFolder_FailsWithTheReason_AndNothingIsWrittenThere(Where where)
    {
        using var temp = new TempFolder();
        using var area = new TempFolder();
        string program = CreateProgramFolder(area);
        await using var server = new TestServer();
        var dll = Posts.YEncFile("dll", "hostfxr.dll", "hostfxr.dll", Posts.RandomData(401, 20_000), 4);
        var other = Posts.YEncFile("other", "other.bin", "other.bin", Posts.RandomData(402, 20_000), 4);
        server.Add(dll);
        server.Add(other);
        await using var h = new Harness(temp, [server.Config("main")], configure: s =>
        {
            if (where == Where.DownloadFolder)
            {
                s.DownloadFolder = program;
                s.SubfolderPerJob = false;
            }
            else if (where == Where.JobNamedLikeIt)
            {
                s.DownloadFolder = area.Root;
                s.SubfolderPerJob = true;
            }
        }, tune: t => t.ProgramFolder = program);
        var finished = new ConcurrentQueue<DownloadJobSnapshot>();
        h.Manager.JobFinished += (_, snapshot) => finished.Enqueue(snapshot);
        string[] before = Tree(area.Root);
        h.Manager.Start();

        string? folder = where switch
        {
            Where.Itself => program,
            Where.AFolderAboveIt => area.Root,
            Where.SpelledOtherwise => program.ToUpperInvariant() + Path.DirectorySeparatorChar,
            _ => null,
        };
        var job = h.Manager.Enqueue("Gleaner", [dll.ToDownloadFile()], folder);
        var control = h.Enqueue("other", other); // proves the workers ran meanwhile
        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(control.Id)).Status);

        var refused = h.Job(job.Id)!;
        Assert.True(ProgramFolder.IsOrContains(refused.Folder, program));
        Assert.Equal(JobStatus.Failed, refused.Status);
        Assert.True(refused.InProgramFolder); // the queue offers no Retry for it (JobRetry.CanRetry)
        Assert.False(Assert.Single(h.Manager.GetSnapshot(), j => j.Id == control.Id).InProgramFolder);
        Assert.Equal(DownloadManager.ProgramFolderError, refused.Message);
        Assert.Contains("Tools > Options", refused.Message, StringComparison.Ordinal);
        var file = Assert.Single(refused.Files);
        Assert.Equal(FileStatus.Failed, file.Status);
        Assert.Equal(DownloadManager.ProgramFolderError, file.Error);
        Assert.Null(file.OutputPath);
        Assert.Equal(1, h.Log.Count(LogLevel.Warning, "\"Gleaner\" is not downloaded: its folder"));
        Assert.False(h.Log.Has("Queued \"Gleaner\""));
        var ids = dll.MessageIds.ToHashSet();
        Assert.DoesNotContain(server.BodyRequests(), ids.Contains);
        Assert.Equal(before, Tree(area.Root));
        await h.WaitUntilAsync(() => finished.Any(j => j.Id == job.Id && j.Status == JobStatus.Failed
            && j.Message == DownloadManager.ProgramFolderError && j.InProgramFolder), what: "JobFinished of the refused job");
    }

    [Fact]
    public async Task RefusedJob_IsNotReopened_ByRetryReprocessResumeOrAddingFiles()
    {
        using var temp = new TempFolder();
        using var area = new TempFolder();
        string program = CreateProgramFolder(area);
        await using var server = new TestServer();
        var dll = Posts.YEncFile("dll", "hostfxr.dll", "hostfxr.dll", Posts.RandomData(411, 20_000), 4);
        var extra = Posts.YEncFile("extra", "version.dll", "version.dll", Posts.RandomData(412, 20_000), 4);
        var other = Posts.YEncFile("other", "other.bin", "other.bin", Posts.RandomData(413, 20_000), 4);
        server.Add(dll);
        server.Add(extra);
        server.Add(other);
        await using var h = new Harness(temp, [server.Config("main")], tune: t => t.ProgramFolder = program);
        string[] before = Tree(area.Root);
        h.Manager.Start();

        var job = h.Manager.Enqueue("dll", [dll.ToDownloadFile()], program);
        Assert.Equal(JobStatus.Failed, job.Status);
        h.Manager.RetryJob(job.Id);
        h.Manager.ReprocessJob(job.Id);
        h.Manager.PauseJob(job.Id);
        h.Manager.ResumeJob(job.Id);
        Assert.False(h.Manager.AddFiles(job.Id, [extra.ToDownloadFile()]));
        Assert.False(h.Manager.AddOrRequeueFiles(job.Id, [dll.ToDownloadFile(), extra.ToDownloadFile()], out int added, out int requeued));
        Assert.Equal((0, 0), (added, requeued));

        var control = h.Enqueue("other", other);
        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(control.Id)).Status);
        var refused = h.Job(job.Id)!;
        Assert.Equal(JobStatus.Failed, refused.Status);
        Assert.Equal(DownloadManager.ProgramFolderError, refused.Message);
        Assert.Equal(FileStatus.Failed, Assert.Single(refused.Files).Status);
        // Enqueue, RetryJob and ReprocessJob each say why.
        Assert.Equal(3, h.Log.Count(LogLevel.Warning, "\"dll\" is not downloaded: its folder"));
        var ids = dll.MessageIds.Concat(extra.MessageIds).ToHashSet();
        Assert.DoesNotContain(server.BodyRequests(), ids.Contains);
        Assert.Equal(before, Tree(area.Root));
    }

    [Fact]
    public async Task StoredJobForTheProgramFolder_FailsAtStart_WithoutFinishingItsFileThere()
    {
        using var temp = new TempFolder();
        using var area = new TempFolder();
        string program = CreateProgramFolder(area);
        await using var server = new TestServer();
        var dll = Posts.YEncFile("stored", "hostfxr.dll", "hostfxr.dll", Posts.RandomData(421, 20_000), 4);
        var other = Posts.YEncFile("other", "other.bin", "other.bin", Posts.RandomData(422, 20_000), 4);
        server.Add(dll);
        server.Add(other);

        // Queued by a version that did not refuse the folder, every part downloaded: only finishing the file is left,
        // which would put its .part file into the job folder as hostfxr.dll.
        var file = dll.ToDownloadFile();
        file.FileName = "hostfxr.dll";
        file.FileSize = dll.Data.Length;
        for (int i = 0; i < file.Segments.Count; i++)
        {
            file.Segments[i].State = SegmentState.Done;
            file.Segments[i].DecodedOffset = dll.Parts[i].Offset;
            file.Segments[i].DecodedSize = dll.Parts[i].Length;
        }
        string part = Path.Combine(program, DownloadManager.IncompleteFolderName, file.Id.ToString("D") + ".part");
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllBytes(part, dll.Data);
        var store = new QueueStore(new AppPaths(temp.Combine("data")));
        store.Save(new[] { new DownloadJob { Name = "stored", Folder = program, Status = JobStatus.Downloading, Files = { file } } });
        string[] before = Tree(area.Root);

        await using var h = new Harness(temp, [server.Config("main")], withStore: true, tune: t => t.ProgramFolder = program);
        h.Manager.Start();
        var stored = Assert.Single(h.Manager.GetSnapshot());
        var control = h.Enqueue("other", other);
        Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(control.Id)).Status);

        var refused = h.Job(stored.Id)!;
        Assert.Equal(JobStatus.Failed, refused.Status);
        Assert.True(refused.InProgramFolder);
        Assert.Equal(DownloadManager.ProgramFolderError, refused.Message);
        var refusedFile = Assert.Single(refused.Files);
        Assert.Equal(FileStatus.Failed, refusedFile.Status);
        Assert.Equal(DownloadManager.ProgramFolderError, refusedFile.Error);
        Assert.Equal(1, h.Log.Count(LogLevel.Warning, "\"stored\" is not downloaded: its folder"));
        Assert.False(File.Exists(Path.Combine(program, "hostfxr.dll")));
        Assert.Equal(before, Tree(area.Root));
        Assert.Equal(dll.Data, File.ReadAllBytes(part));
        var ids = dll.MessageIds.ToHashSet();
        Assert.DoesNotContain(server.BodyRequests(), ids.Contains);
        await h.WaitUntilAsync(() => h.Store!.Load().FirstOrDefault(j => j.Id == stored.Id)?.Status == JobStatus.Failed,
            what: "the saved failed state");
    }

    [Fact]
    public async Task FolderInsideTheProgramFolder_IsDownloadedTo()
    {
        using var temp = new TempFolder();
        using var area = new TempFolder();
        string program = CreateProgramFolder(area);
        await using var server = new TestServer();
        var post = Posts.YEncFile("inside", "inside.bin", "inside.bin", Posts.RandomData(431, 20_000), 4);
        server.Add(post);
        await using var h = new Harness(temp, [server.Config("main")], configure: s =>
        {
            s.DownloadFolder = program;
            s.SubfolderPerJob = true;
        }, tune: t => t.ProgramFolder = program);
        h.Manager.Start();

        var job = h.Manager.Enqueue("inside", [post.ToDownloadFile()]);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.False(done.InProgramFolder);
        Assert.Equal(Path.Combine(program, "inside"), done.Folder);
        FileAssert.Content(post.Data, done.Files[0].OutputPath);
        Assert.False(h.Log.Has("is not downloaded"));
    }

    [Theory]
    [InlineData("Gleaner")]
    [InlineData(@"Gleaner\")]
    [InlineData(@"GLEANER\Gleaner-0.1.0-win-x64")]
    public void DefaultDownloadFolder_IsAnother_WhenGleanerRunsFromDownloadsGleaner(string programFolder)
    {
        Assert.Equal(Path.Combine(Downloads, "Gleaner Downloads"), AppSettings.DefaultDownloadFolder(Path.Combine(Downloads, programFolder)));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Gleaner")]
    [InlineData(@"D:\Tools\Gleaner\")]
    public void DefaultDownloadFolder_IsDownloadsGleaner_Otherwise(string programFolder)
    {
        Assert.Equal(Path.Combine(Downloads, "Gleaner"), AppSettings.DefaultDownloadFolder(programFolder));
        Assert.Equal(Path.Combine(Downloads, "Gleaner"), AppSettings.DefaultDownloadFolder(Path.Combine(Downloads, "Gleaner-0.1.0")));
        // The same rule for the folder the tests run from, which is inside Downloads\Gleaner in a clone there.
        bool runFromThere = ProgramFolder.IsOrContains(Path.Combine(Downloads, "Gleaner"));
        Assert.Equal(Path.Combine(Downloads, runFromThere ? "Gleaner Downloads" : "Gleaner"), new AppSettings().DownloadFolder);
    }

    [Fact]
    public async Task RefusedJob_NamesTheProgramFolder_AndHowToPickAnother()
    {
        using var temp = new TempFolder();
        using var area = new TempFolder();
        string program = area.Combine("Gleaner");
        Directory.CreateDirectory(program);
        await using var server = new TestServer();
        var dll = Posts.YEncFile("dll", "hostfxr.dll", "hostfxr.dll", Posts.RandomData(441, 20_000), 4);
        server.Add(dll);
        await using var h = new Harness(temp, [server.Config("main")], tune: t => t.ProgramFolder = program + Path.DirectorySeparatorChar);
        h.Manager.Start();

        var job = h.Manager.Enqueue("dll", [dll.ToDownloadFile()], area.Root);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("Download To", DownloadManager.ProgramFolderError, StringComparison.Ordinal);
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning
            && e.Message.StartsWith($"\"dll\" is not downloaded: its folder \"{job.Folder}\" is or contains Gleaner's program folder \"{program}\", ",
                StringComparison.Ordinal)
            && e.Message.Contains("Tools > Options, or another folder with Download To", StringComparison.Ordinal));
    }
}
