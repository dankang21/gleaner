using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Downloads saved damaged without a good slice: an obfuscated download is rebuilt by its set (also through the queue, from
/// a held-back volume, and when only its first 16 KiB came through), a damaged download under its own name is repaired in
/// place rather than into another download's copy, a second post's damaged download is rebuilt by its own set, and a set
/// short of blocks whose file a later set repairs neither fails the job nor fetches volumes.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class PostProcessorNoGoodSliceTests
{
    private static PostProcessor Create(ListLog? log = null) =>
        new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static string Listing(string folder) =>
        string.Join(", ", Directory.GetFiles(folder).Select(f => $"{Path.GetFileName(f)} ({new FileInfo(f).Length} bytes)")
            .Order(StringComparer.OrdinalIgnoreCase));

    private static string State(string folder, PostProcessResult result, ListLog log) =>
        $"{result.Outcome}: \"{result.Summary}\"; volumes to fetch: [{string.Join(", ", result.VolumesToFetch)}]; the folder holds: " +
        $"{Listing(folder)}{Environment.NewLine}{log.Text}";

    private static bool AnyFileHolds(string folder, byte[] data) =>
        Directory.GetFiles(folder).Any(f => new FileInfo(f).Length == data.Length && File.ReadAllBytes(f).AsSpan().SequenceEqual(data));

    // ---- an obfuscated download saved damaged with no good slice -------------------------------------------------------------

    /// <summary>
    /// An obfuscated post (random names; only the PAR2 files carry the real names): its small last file (one PAR2 slice)
    /// lost an article and was saved damaged (zero-filled, DamagedFiles). No slice of it matches, but its length tells which
    /// file of the set it is: the set rebuilds that file from its recovery blocks, as it rebuilds a file of the post that
    /// could not be downloaded at all (its name among FailedFiles).
    /// </summary>
    [Fact]
    public async Task ObfuscatedDownloadSavedDamagedWithoutAGoodSlice_IsRebuiltByItsSet()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(16_384, 6_001);
        byte[] last = TestData.Random(3_000, 6_002);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync(
            [made.Write("holiday.part01.mkv", first), made.Write("holiday.part02.mkv", last)], dir.PathOf("holiday"), 4096, 4);
        string copy1 = dir.Write("8d0c4e7f1a2b", first);
        byte[] damaged = (byte[])last.Clone();
        Array.Clear(damaged, 1_000, 1_000); // one of its three articles missing, zero-filled at its place
        string copy2 = dir.Write("3f9e2a6b5c7d", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [copy1, copy2, .. set],
            DamagedFiles = [copy2],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir.Root, result, log);
        Assert.True(AnyFileHolds(dir.Root, last), "the set did not rebuild its damaged file although its recovery blocks cover it: " + state);
        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.DoesNotContain("not in this job", result.Summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same through the queue, with the recovery volume held back on demand (the default): an obfuscated post of two
    /// files and its PAR2 index and volume. The small second file (3 articles, one PAR2 slice) lost one article on the
    /// server and is saved Damaged. Post-processing fetches the volume and rebuilds the file, and the job ends Completed.
    /// </summary>
    [Fact]
    public async Task ObfuscatedPostWhoseSmallFileLostAnArticle_IsRepairedFromTheHeldBackVolume_ThroughTheQueue()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] first = Posts.RandomData(6_011, 16_384);
        byte[] last = Posts.RandomData(6_012, 3_000);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync(
            [made.Write("holiday.part01.mkv", first), made.Write("holiday.part02.mkv", last)], made.PathOf("holiday"), 4096, 4);
        Assert.Equal(2, par2.Count);
        var a = Posts.YEncFile("obfuscated1", "8d0c4e7f1a2b", "8d0c4e7f1a2b", first, 4);
        var b = Posts.YEncFile("obfuscated2", "3f9e2a6b5c7d", "3f9e2a6b5c7d", last, 3);
        var index = Posts.YEncFile("index", Path.GetFileName(par2[0]), Path.GetFileName(par2[0]), File.ReadAllBytes(par2[0]), 1);
        var volume = Posts.YEncFile("volume", Path.GetFileName(par2[1]), Path.GetFileName(par2[1]), File.ReadAllBytes(par2[1]), 1);
        await using var server = new TestServer();
        server.Add(a);
        server.Add(b, p => p != b.Parts[1]); // the second article of the small file is gone from the server
        server.Add(index);
        server.Add(volume);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log));
        h.Manager.Start();
        string folder = h.JobFolder("holiday");

        var job = h.Enqueue("holiday", a, b, index, volume);
        var done = await h.WaitFinishedAsync(job.Id, 60_000);

        string state = $"{Harness.Describe(done)}; the folder holds: {Listing(folder)}{Environment.NewLine}{log.Text}";
        Assert.True(AnyFileHolds(folder, last), "the damaged file was not rebuilt: " + state);
        Assert.True(done.Status == JobStatus.Completed, state);
    }

    /// <summary>
    /// The usual shape of it: the slices are larger than an article (1 MiB slices, 700 KiB articles), a small file of the
    /// obfuscated post (a sample, a subtitle, the last archive volume) fits in one slice, and a later article of it is
    /// missing, so its first 16 KiB came through. A matching 16 KiB hash of data that is not all zeros identifies a damaged
    /// copy without a good slice (FindDamagedCopies): the copy is taken for the set's file, which is rebuilt.
    /// </summary>
    [Fact]
    public async Task ObfuscatedDamagedDownloadWhoseFirst16KiBCameThrough_IsRebuiltByItsSet()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(131_072, 6_031);
        byte[] last = TestData.Random(40_000, 6_032);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync(
            [made.Write("holiday.part01.mkv", first), made.Write("holiday.part02.mkv", last)], dir.PathOf("holiday"), 65_536, 2);
        string copy1 = dir.Write("8d0c4e7f1a2b", first);
        byte[] damaged = (byte[])last.Clone();
        Array.Clear(damaged, 20_000, 10_000); // a later article missing, zero-filled: the first 16 KiB are intact
        string copy2 = dir.Write("3f9e2a6b5c7d", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [copy1, copy2, .. set],
            DamagedFiles = [copy2],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir.Root, result, log);
        Assert.True(AnyFileHolds(dir.Root, last), "the copy whose first 16 KiB are the set file's was not taken for its damaged copy: " + state);
        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
    }

    /// <summary>
    /// With "delete PAR2 files after success" on (a setting users turn on to save space), the damaged download of the
    /// obfuscated post is rebuilt, or the PAR2 files that could rebuild it are kept: a run never leaves the damaged file
    /// without the recovery data.
    /// </summary>
    [Fact]
    public async Task ObfuscatedDamagedDownloadLeftUnrepaired_DoesNotLoseThePar2FilesThatCouldRebuildIt()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(16_384, 6_041);
        byte[] last = TestData.Random(3_000, 6_042);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync(
            [made.Write("holiday.part01.mkv", first), made.Write("holiday.part02.mkv", last)], dir.PathOf("holiday"), 4096, 4);
        string copy1 = dir.Write("8d0c4e7f1a2b", first);
        byte[] damaged = (byte[])last.Clone();
        Array.Clear(damaged, 1_000, 1_000);
        string copy2 = dir.Write("3f9e2a6b5c7d", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [copy1, copy2, .. set],
            DamagedFiles = [copy2],
            Extract = false,
            DeletePar2AfterSuccess = true,
        }, null, CancellationToken.None);

        string state = State(dir.Root, result, log);
        Assert.True(AnyFileHolds(dir.Root, last) || set.All(File.Exists),
            "the damaged file was neither rebuilt nor were the PAR2 files that could rebuild it kept: " + state);
    }

    // ---- a damaged download under its own name ---------------------------------------------------------------------------------

    /// <summary>
    /// An ordinary single-set job whose download under its own name was saved damaged without a good slice (a small file:
    /// both of its slices hit), in a folder where another download that is not the job's (a second job of the same name
    /// shares the folder) left a damaged copy of the same file with a good slice as "clip (1).mkv". The job's own download
    /// is the copy repaired: the file under the name is rebuilt in place (not placed as "clip (2).mkv"), and the other
    /// download's copy is left as it is.
    /// </summary>
    [Fact]
    public async Task DamagedDownloadUnderItsNameWithoutAGoodSlice_IsRepairedInPlace_NotIntoACopy()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] clip = TestData.Random(8_192, 6_061);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([made.Write("clip.mkv", clip)], dir.PathOf("clip"), 4096, 2);
        byte[] ours = (byte[])clip.Clone();
        Array.Clear(ours, 1_000, 1_000);
        Array.Clear(ours, 5_000, 1_000); // both slices hit
        string own = dir.Write("clip.mkv", ours);
        byte[] theirs = (byte[])clip.Clone();
        Array.Clear(theirs, 6_000, 1_000); // only the second slice hit
        string other = dir.Write("clip (1).mkv", theirs);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [own, .. set],
            DamagedFiles = [own],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir.Root, result, log);
        Assert.True(File.ReadAllBytes(other).AsSpan().SequenceEqual(theirs), "the other download's file was changed: " + state);
        Assert.True(File.ReadAllBytes(own).AsSpan().SequenceEqual(clip), "the job's file under its name was not repaired in place: " + state);
        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
    }

    // ---- two PAR2 sets covering the same file ---------------------------------------------------------------------------------

    /// <summary>
    /// A show posted again under the same names: the first post's intact file holds the name, the second post's download
    /// got "show (1).mkv" and its PAR2 files "show (1).par2", and the second download was saved damaged without a good slice
    /// (a small file, one slice, a later article missing). The second set rebuilds its file from its recovery blocks, and
    /// the first post's file is left as it is.
    /// </summary>
    [Fact]
    public async Task SecondPostsDamagedDownloadWithoutAGoodSlice_IsRebuiltByItsOwnSet()
    {
        using var dir = new TempDir();
        using var madeA = new TempDir();
        using var madeB = new TempDir();
        byte[] week1 = TestData.Random(3_000, 6_051);
        byte[] week2 = TestData.Random(3_000, 6_052);
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([madeA.Write("show.mkv", week1)], dir.PathOf("show"), 4096, 2);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([madeB.Write("show.mkv", week2)], dir.PathOf("show (1)"), 4096, 2);
        string first = dir.Write("show.mkv", week1);
        byte[] damaged = (byte[])week2.Clone();
        Array.Clear(damaged, 1_000, 1_000);
        string second = dir.Write("show (1).mkv", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, second, .. setA, .. setB],
            DamagedFiles = [second],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir.Root, result, log);
        Assert.True(File.ReadAllBytes(first).AsSpan().SequenceEqual(week1), "the first post's file was changed: " + state);
        Assert.True(AnyFileHolds(dir.Root, week2), "the second post's damaged download was not rebuilt by its own set: " + state);
        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
    }

    /// <summary>
    /// Two PAR2 sets of one job cover the same file (the post's own set, and a set re-created for one file by another
    /// poster with a larger slice size). The first set processed (it covers more files) is short of blocks for the damage;
    /// the second repairs the file. The first set no longer counts as short after that: without volumes on the server the
    /// job does not fail, and with volumes held back none of the first set's volumes is fetched.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetShortOfBlocks_WhoseFileALaterSetRepairs_NeitherFailsTheJobNorFetchesVolumes(bool volumesHeldBack)
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] movie = TestData.Random(8_192, 6_021);
        byte[] nfo = TestData.Random(4_096, 6_022);
        string moviePath = dir.Write("movie.mkv", movie);
        string nfoPath = dir.Write("movie.nfo", nfo);
        // The post's set: both files, slices of 1 KiB. Without volumes on the server: 2 recovery blocks, all at hand. With
        // them: 1 block at hand and 9 in a volume held back on the server.
        IReadOnlyList<string> setA = volumesHeldBack
            ? await Par2Creator.CreateAsync([moviePath, nfoPath], dir.PathOf("movie"), 1024, 10, 2)
            : await Par2Creator.CreateAsync([moviePath, nfoPath], dir.PathOf("movie"), 1024, 2);
        // The re-created set for movie.mkv alone: slices of 4 KiB, 2 recovery blocks.
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([moviePath], dir.PathOf("movie.fix"), 4096, 2);
        // 2,500 bytes of one article damaged: 4 bad slices of the first set, 1 of the second.
        TestData.Corrupt(moviePath, 1_000, 2_500);
        var given = new List<string> { moviePath, nfoPath };
        string? held = null;
        if (volumesHeldBack)
        {
            Assert.Equal(3, setA.Count);
            held = setA[^1];
            File.Move(held, made.PathOf(Path.GetFileName(held)));
            given.AddRange(setA.Take(2));
        }
        else
        {
            given.AddRange(setA);
        }
        given.AddRange(setB);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = given,
            DamagedFiles = [moviePath],
            Extract = false,
            RecoveryBlocksOnServer = volumesHeldBack ? 9 : 0,
            HeldBackVolumes = held is null ? [] : [Path.GetFileName(held)],
        }, null, CancellationToken.None);

        string state = State(dir.Root, result, log);
        Assert.True(File.ReadAllBytes(moviePath).AsSpan().SequenceEqual(movie), "movie.mkv was not repaired: " + state);
        Assert.Empty(result.VolumesToFetch);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }
}
