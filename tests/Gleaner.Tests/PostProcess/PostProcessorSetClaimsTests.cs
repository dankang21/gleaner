using System.Diagnostics;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// PAR2 sets that name the same file: which set vouches for a file (Par2Claims, the OwnName rule, DamagedFiles) stays
/// cheap for a set of thousands of files, a set is verified again only when a file it found or one under the name of one
/// of its files changed, a joined download that lacks a part (its data shifted, so no slice is where PAR2 looks for it)
/// is still the job's download of the set's file, and a damaged copy of one set is repaired when another set verified the
/// file of the same name and size intact.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class PostProcessorSetClaimsTests
{
    private static PostProcessor Create(ListLog? log = null) =>
        new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static string FolderState(string folder, PostProcessResult result, ListLog log) =>
        $"{result.Outcome}: \"{result.Summary}\"; the folder holds: " +
        $"{string.Join(", ", Directory.GetFiles(folder).Select(f => $"{Path.GetFileName(f)} ({new FileInfo(f).Length} bytes)"))}" +
        $"{Environment.NewLine}{log.Text}";

    private static bool AnyFileHolds(string folder, byte[] data) =>
        Directory.GetFiles(folder).Any(f => new FileInfo(f).Length == data.Length && File.ReadAllBytes(f).AsSpan().SequenceEqual(data));

    /// <summary>
    /// One PAR2 set of 3,000 small files, all intact (an album posted with one set). Whether another set vouches for a
    /// file more than this one is asked several times per file; each answer must not go through every file of every set
    /// again (with Path.GetFullPath twice per file), or the run takes the square of the files' number.
    /// </summary>
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task SetOfThousandsOfFiles_IsDoneInTimeThatGrowsWithTheFilesNotTheirSquare()
    {
        using var dir = new TempDir();
        const int count = 3_000;
        var data = new List<string>(count);
        for (int i = 0; i < count; i++) data.Add(dir.Write($"img{i:D5}.jpg", TestData.Random(8, 4_310_000 + i)));
        IReadOnlyList<string> set = await Par2Creator.CreateAsync(data, dir.PathOf("album"), 8, 0);
        var log = new ListLog();

        var watch = Stopwatch.StartNew();
        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [.. data, .. set],
            Extract = false,
        }, null, CancellationToken.None);
        watch.Stop();

        Assert.True(result.Outcome == PostProcessOutcome.Success, $"{result.Outcome}: {result.Summary}");
        Assert.Equal(count, result.VerifiedFiles?.Count);
        Assert.True(watch.Elapsed < TestTiming.Limit(2_500), $"post-processing {count} files of one set took {watch.Elapsed}");
    }

    /// <summary>
    /// Two sets of an obfuscated post (each file under a random name). Every set is verified before any file changes; giving
    /// the first set's file its name changes no file of the second (neither one it found nor one under the name of one of
    /// its files), so the second is not read once more: a multi-set post of many gigabytes is not read twice.
    /// </summary>
    [Fact]
    public async Task SetNoneOfWhoseFilesChanged_IsNotVerifiedAgain_AfterAnotherSetRenamedItsFile()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        string a = made.Write("a.bin", TestData.Random(20_000, 4_320_001));
        string b = made.Write("b.bin", TestData.Random(20_000, 4_320_002));
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([a], dir.PathOf("a"), 1024, 2);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([b], dir.PathOf("b"), 1024, 2);
        string first = dir.Write("7f3a9c1e5d", File.ReadAllBytes(a));
        string second = dir.Write("0b5d2e8f4c", File.ReadAllBytes(b));
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, second, .. setA, .. setB],
        }, null, CancellationToken.None);

        string state = $"{result.Outcome}: \"{result.Summary}\"; the folder holds: {string.Join(", ", dir.Names())}{Environment.NewLine}{log.Text}";
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.True(File.Exists(dir.PathOf("a.bin")) && File.Exists(dir.PathOf("b.bin")), state);
        Assert.Single(log.Entries, e => e.Message.StartsWith("a.par2: 1 file(s):", StringComparison.Ordinal));
        Assert.Single(log.Entries, e => e.Message.StartsWith("b.par2: 1 file(s):", StringComparison.Ordinal));
    }

    /// <summary>
    /// A UU post (small parts) whose second article never made it to the server: the downloader joins the other parts
    /// without it, so the data after the gap is shifted and the first slice spans the gap. PAR2 finds none of its slices
    /// where it looks for them, and the file is shorter than the set says. It is still the job's download of the set's
    /// file (the queue knows it is damaged): the set rebuilds it, and the rebuilt file takes its name (the queue's file is
    /// Completed).
    /// </summary>
    [Fact]
    public async Task JoinedDownloadLackingAPartOfItsFirstSlice_IsRebuiltByItsPar2Set()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] data = Posts.RandomData(43_101, 40_000);
        string source = temp.Combine("source-uu");
        Directory.CreateDirectory(source);
        string sourcePath = Path.Combine(source, "scan.bin");
        File.WriteAllBytes(sourcePath, data);
        IReadOnlyList<string> par2 = Par2Creator.Create([sourcePath], Path.Combine(source, "scan"), 8192, 6, 1);
        var uu = Posts.UUFile("uu-scan", "scan.bin", "scan.bin", data, 8);
        server.Add(uu, p => p != uu.Parts[1]); // the second article never made it to the server
        var par2Posts = par2.Select(p => Posts.YEncFile("uu-scan-" + Path.GetFileName(p), Path.GetFileName(p), Path.GetFileName(p),
            File.ReadAllBytes(p), 1)).ToList();
        foreach (var p in par2Posts) server.Add(p);

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create());
        h.Manager.Start();
        string folder = h.JobFolder("uu-scan");
        var job = h.Manager.Enqueue("uu-scan", new[] { uu }.Concat(par2Posts).Select(f => f.ToDownloadFile()).ToList(), folder);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);

        string[] files = Directory.GetFiles(folder);
        Assert.True(files.Any(f => File.ReadAllBytes(f).AsSpan().SequenceEqual(data)),
            $"no file of the job holds the posted data: {Harness.Describe(done)}; the folder holds [{string.Join(", ", files.Select(f => Path.GetFileName(f)))}]");
        Assert.DoesNotContain("PAR2 OK", done.Message ?? "", StringComparison.Ordinal);
        // Rebuilt under its own name, in place of the damaged download, which the queue takes as made whole.
        string scan = Path.Combine(folder, "scan.bin");
        Assert.True(File.Exists(scan) && File.ReadAllBytes(scan).AsSpan().SequenceEqual(data),
            $"scan.bin does not hold the posted data: {Harness.Describe(done)}; the folder holds [{string.Join(", ", Directory.GetFiles(folder).Select(f => Path.GetFileName(f)))}]");
        var download = done.Files.Single(f => f.FileName == "scan.bin");
        Assert.Equal(FileStatus.Completed, download.Status);
        Assert.Equal(scan, download.OutputPath, ignoreCase: true);
        Assert.DoesNotContain("damaged", done.Message ?? "", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A UU post (or any post saved in spool mode) whose second part never made it into the header list (or the NZB): the
    /// queue joins the parts it was given, and as their part numbers skip the missing one it saves the file Damaged and lists
    /// it in the request's DamagedFiles (see UUPostWhoseSecondPartIsNotInTheHeaderList_IsRebuiltByItsPar2Set). The joined
    /// file holds the set's data shifted (no slice where PAR2 looks for it) and is shorter; as the job's damaged download
    /// under the set's name (OwnName: FoundPath == target, a free name or a DamagedFiles entry) it is rebuilt from the set's
    /// recovery blocks. Without DamagedFiles a shorter file under the name, holding none of the set's data, is left alone on
    /// purpose (it may be another download's file).
    /// </summary>
    [Fact]
    public async Task JoinedDownloadLackingAPartTheQueueNeverListed_IsRebuiltByItsPar2Set_NotReportedPar2Ok()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] data = TestData.Random(40_000, 5_010_001);
        string source = made.Write("scan.bin", data);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([source], dir.PathOf("scan"), 8192, 6);
        // Parts 1 and 3-8 of eight, joined: the second (bytes 5,000-9,999) was not in the header list.
        byte[] joined = [.. data.AsSpan(0, 5_000).ToArray(), .. data.AsSpan(10_000).ToArray()];
        string download = dir.Write("scan.bin", joined);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [download, .. set],
            DamagedFiles = [download],
            Extract = false,
        }, null, CancellationToken.None);

        string state = FolderState(dir.Root, result, log);
        Assert.True(AnyFileHolds(dir.Root, data), "the set did not rebuild its file although its recovery blocks cover it: " + state);
        Assert.DoesNotContain("PAR2 OK", result.Summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same through the queue: a UU post of eight parts whose second article is not in the header list (never posted, or
    /// expired before the headers were read), queued with its PAR2 index and a recovery volume (on demand). The part numbers
    /// skip the missing part, so the queue saves scan.bin damaged, and post-processing rebuilds it from the recovery volume.
    /// </summary>
    [Fact]
    public async Task UUPostWhoseSecondPartIsNotInTheHeaderList_IsRebuiltByItsPar2Set()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        byte[] data = Posts.RandomData(53_101, 40_000);
        string source = temp.Combine("source-uu");
        Directory.CreateDirectory(source);
        string sourcePath = Path.Combine(source, "scan.bin");
        File.WriteAllBytes(sourcePath, data);
        IReadOnlyList<string> par2 = Par2Creator.Create([sourcePath], Path.Combine(source, "scan"), 8192, 6, 1);
        var uu = Posts.UUFile("uu-unlisted", "scan.bin", "scan.bin", data, 8);
        server.Add(uu, p => p != uu.Parts[1]); // the second article never made it to the server
        var par2Posts = par2.Select(p => Posts.YEncFile("uu-unlisted-" + Path.GetFileName(p), Path.GetFileName(p), Path.GetFileName(p),
            File.ReadAllBytes(p), 1)).ToList();
        foreach (var p in par2Posts) server.Add(p);

        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create());
        h.Manager.Start();
        string folder = h.JobFolder("uu-unlisted");
        DownloadFile scan = uu.ToDownloadFile();
        scan.Segments.RemoveAt(1); // nor into the header list: the queue gets parts 1 and 3-8
        var job = h.Manager.Enqueue("uu-unlisted", new[] { scan }.Concat(par2Posts.Select(f => f.ToDownloadFile())).ToList(), folder);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);

        string state = $"{Harness.Describe(done)}; the folder holds [{string.Join(", ", Directory.GetFiles(folder).Select(f => $"{Path.GetFileName(f)} ({new FileInfo(f).Length} bytes)"))}]";
        Assert.True(AnyFileHolds(folder, data), "no file of the job holds the posted data: " + state);
        Assert.DoesNotContain("PAR2 OK", done.Message ?? "", StringComparison.Ordinal);
    }

    /// <summary>
    /// Two posts of one job name the same volume at the same size (week 2's files added to week 1's job), each with a PAR2
    /// set of its own. Week 1's show.part01.rar is intact; week 2's arrived with a bad article and was saved as
    /// "show.part01 (1).rar" (the queue reports it in DamagedFiles). Week 2's set first takes week 1's file under the name
    /// for its own damaged file (same length, every slice bad); as week 1's set vouches for that file (Par2Claims), week 2's
    /// set looks for its copy again among the files that are its own, and repairs its real damaged copy.
    /// </summary>
    [Fact]
    public async Task DamagedCopyOfOneSet_IsRepaired_WhenAnotherSetVerifiedTheFileOfTheSameNameAndSizeIntact()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(12_288, 5_020_001);
        byte[] second = TestData.Random(12_288, 5_020_002);
        string volume = dir.Write("show.part01.rar", first);
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([volume], dir.PathOf("show"), 1024, 4);
        string staged = made.Write("show.part01.rar", second);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([staged], dir.PathOf("show2"), 1024, 4);
        byte[] damaged = (byte[])second.Clone();
        Array.Clear(damaged, 3_000, 1_500); // one article missing, zero-filled at its place
        string copy = dir.Write("show.part01 (1).rar", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [volume, .. setA, copy, .. setB],
            DamagedFiles = [copy],
            Extract = false,
        }, null, CancellationToken.None);

        string state = FolderState(dir.Root, result, log);
        Assert.True(File.ReadAllBytes(volume).AsSpan().SequenceEqual(first), "week 1's volume changed: " + state);
        Assert.True(AnyFileHolds(dir.Root, second), "week 2's damaged volume was not repaired by its own set: " + state);
        Assert.DoesNotContain("PAR2 OK", result.Summary, StringComparison.Ordinal);
    }
}
