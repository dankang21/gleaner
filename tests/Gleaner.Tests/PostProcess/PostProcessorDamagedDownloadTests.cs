using Gleaner.Core.Common;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// The rebuilt file (or an intact copy) takes the place of the job's damaged download under its name whatever its length
/// and whatever copy the repair read; a set vouches for the damaged download without a good slice that it took for its
/// file; a damaged download under a name no set knows is taken for a file by its length only when that tells the file, and
/// deleted only when the rebuilt file holds all its data, else the PAR2 files are kept; a set short of blocks is looked at
/// again after a later set repaired its files; the job's file under the name of a file of a set that holds other data is
/// reported and keeps the PAR2 files; and a damaged download under a name that two sets give different files is not taken
/// by name alone for the file of the set that runs first.
/// </summary>
public sealed class PostProcessorDamagedDownloadTests
{
    private static PostProcessor Create(ListLog? log = null) =>
        new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static string Listing(string folder) =>
        string.Join(", ", Directory.GetFiles(folder).Select(f => $"{Path.GetFileName(f)} ({new FileInfo(f).Length} bytes)")
            .Order(StringComparer.OrdinalIgnoreCase));

    private static string State(TempDir dir, PostProcessResult result, ListLog log) =>
        $"{result.Outcome}: \"{result.Summary}\"; the folder holds: {Listing(dir.Root)}{Environment.NewLine}{log.Text}";

    private static bool AnyFileHolds(string folder, byte[] data) =>
        Directory.GetFiles(folder).Any(f => new FileInfo(f).Length == data.Length && File.ReadAllBytes(f).AsSpan().SequenceEqual(data));

    private static bool Warned(ListLog log, string text) =>
        log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(text, StringComparison.Ordinal));

    /// <summary>The folder's files, each named after the data it holds when that is one of <paramref name="known"/>.</summary>
    private static string Who(string folder, params (string Name, byte[] Data)[] known) =>
        string.Join(", ", Directory.GetFiles(folder).Order(StringComparer.OrdinalIgnoreCase).Select(f =>
        {
            byte[] bytes = File.ReadAllBytes(f);
            string? id = known.Where(k => k.Data.AsSpan().SequenceEqual(bytes)).Select(k => k.Name).FirstOrDefault();
            return $"{Path.GetFileName(f)} = {id ?? bytes.Length + " bytes"}";
        }));

    private static string State(TempDir dir, PostProcessResult result, ListLog log, params (string Name, byte[] Data)[] known) =>
        $"{result.Outcome}: \"{result.Summary}\"; verified: [{string.Join(", ", (result.VerifiedFiles ?? []).Select(Path.GetFileName))}]; " +
        $"the folder holds: {Who(dir.Root, known)}{Environment.NewLine}{log.Text}";

    private static bool Holds(string path, params byte[][] data) => data.Any(d => File.ReadAllBytes(path).AsSpan().SequenceEqual(d));

    // ---- a damaged download under its name ------------------------------------------------------------------------------------

    /// <summary>
    /// Two uploads of one name, each with its own set; both arrived damaged. Week 1's download under the name has no good
    /// slice (one slice, hit), week 2's ("show (1).mkv") has. Week 2's set (more recovery blocks: it goes first) must not
    /// replace week 1's download, which week 1's set took for its file, with its own rebuilt file: week 1's set repairs
    /// it in place.
    /// </summary>
    [Fact]
    public async Task TwoSetsNamingOneFile_TheDownloadUnderTheNameWithoutAGoodSlice_IsNotReplacedByTheOtherSetsFile()
    {
        using var dir = new TempDir();
        using var madeA = new TempDir();
        using var madeB = new TempDir();
        byte[] week1 = TestData.Random(3_000, 6_101);
        byte[] week2 = TestData.Random(3_000, 6_102);
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([madeA.Write("show.mkv", week1)], dir.PathOf("show"), 4096, 2);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([madeB.Write("show.mkv", week2)], dir.PathOf("show2"), 1024, 6);
        byte[] damaged1 = (byte[])week1.Clone();
        Array.Clear(damaged1, 1_000, 500);
        string first = dir.Write("show.mkv", damaged1);
        byte[] damaged2 = (byte[])week2.Clone();
        Array.Clear(damaged2, 2_100, 300); // the last of its three slices
        string second = dir.Write("show (1).mkv", damaged2);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, second, .. setA, .. setB],
            DamagedFiles = [first, second],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.ReadAllBytes(first).AsSpan().SequenceEqual(week1), "week 1's download was not repaired in place: " + state);
        Assert.True(AnyFileHolds(dir.Root, week2), "week 2's download was not repaired: " + state);
        Assert.False(AnyFileHolds(dir.Root, damaged2), "week 2's damaged download was left next to the repaired file: " + state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }

    /// <summary>
    /// The job's download under the name was saved damaged and is shorter than the file (parts joined without the first
    /// one: no slice where PAR2 looks for it); an intact copy of the file is under another name. The copy takes the name
    /// in place of the damaged download instead of keeping its other name.
    /// </summary>
    [Fact]
    public async Task ShorterDamagedDownloadUnderTheName_IsReplacedByTheIntactCopyUnderAnotherName()
    {
        using var dir = new TempDir();
        byte[] data = TestData.Random(900, 6_171);
        string nfo = dir.Write("release.nfo", data);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([nfo], dir.PathOf("release"), 1024, 2);
        File.WriteAllBytes(nfo, data.AsSpan(300).ToArray());
        string copy = dir.Write("a1b2c3d4e5f6", data);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [nfo, copy, .. set],
            DamagedFiles = [nfo],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.ReadAllBytes(nfo).AsSpan().SequenceEqual(data), "the damaged download was not replaced by the intact copy: " + state);
        Assert.False(File.Exists(copy), state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.Equal(1 + set.Count, Directory.GetFiles(dir.Root).Length);
    }

    /// <summary>
    /// The PAR2 dialog's way (no job): the file under its name has no good slice, a copy of the same file under another
    /// name has one. The repair reads that copy and puts the rebuilt file under the name, in place of the damaged file,
    /// not next to it as "clip (2).mkv"; the copy is left as it is.
    /// </summary>
    [Fact]
    public async Task Par2Dialog_PutsTheRebuiltFileInPlaceOfTheDamagedFileUnderItsName_WhenTheGoodSliceWasInACopy()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] clip = TestData.Random(8_192, 6_111);
        IReadOnlyList<string> paths = await Par2Creator.CreateAsync([made.Write("clip.mkv", clip)], dir.PathOf("clip"), 4096, 2);
        byte[] ours = (byte[])clip.Clone();
        Array.Clear(ours, 1_000, 1_000);
        Array.Clear(ours, 5_000, 1_000); // both slices hit
        string path = dir.Write("clip.mkv", ours);
        byte[] theirs = (byte[])clip.Clone();
        Array.Clear(theirs, 6_000, 1_000); // only the second slice hit
        string copy = dir.Write("clip (1).mkv", theirs);
        Par2Set set = Assert.Single(Par2Set.LoadAll(paths, null));

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));

        Assert.Equal(clip, File.ReadAllBytes(path));
        Assert.Equal(theirs, File.ReadAllBytes(copy));
        Assert.Equal(2 + paths.Count, Directory.GetFiles(dir.Root).Length);
        Assert.True(Par2Verifier.Verify(set, dir.Root).AllOk);
    }

    // ---- a damaged download under a name no set knows ---------------------------------------------------------------------------

    /// <summary>
    /// An obfuscated post whose two small files of one length both lost an article (no good slice, first 16 KiB hit): the
    /// length cannot tell which download is which file, so neither is taken for one (limitation). Both are left as they
    /// are, and the PAR2 files that could rebuild them are kept although "delete PAR2 files after success" is on.
    /// </summary>
    [Fact]
    public async Task TwoDamagedDownloadsOfOneLength_AreLeftAsTheyAre_AndThePar2FilesAreKept()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(16_384, 6_121);
        byte[] second = TestData.Random(3_000, 6_122);
        byte[] third = TestData.Random(3_000, 6_123);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync(
            [made.Write("holiday.part01.mkv", first), made.Write("holiday.part02.mkv", second), made.Write("holiday.part03.mkv", third)],
            dir.PathOf("holiday"), 4096, 6);
        string copy1 = dir.Write("8d0c4e7f1a2b", first);
        byte[] damaged2 = (byte[])second.Clone();
        Array.Clear(damaged2, 1_000, 1_000);
        string copy2 = dir.Write("3f9e2a6b5c7d", damaged2);
        byte[] damaged3 = (byte[])third.Clone();
        Array.Clear(damaged3, 1_000, 1_000);
        string copy3 = dir.Write("5a1c9d3e7b2f", damaged3);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [copy1, copy2, copy3, .. set],
            DamagedFiles = [copy2, copy3],
            Extract = false,
            DeletePar2AfterSuccess = true,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.True(set.All(File.Exists), "the PAR2 files that could rebuild the damaged files were deleted: " + state);
        Assert.Equal(damaged2, File.ReadAllBytes(copy2));
        Assert.Equal(damaged3, File.ReadAllBytes(copy3));
        Assert.DoesNotContain("PAR2 OK", result.Summary, StringComparison.Ordinal);
        Assert.Contains("2 damaged files not identified by PAR2", result.Summary, StringComparison.Ordinal);
        Assert.True(Warned(log, "3f9e2a6b5c7d") && Warned(log, "5a1c9d3e7b2f"), state);
    }

    /// <summary>
    /// A download saved damaged under an obfuscated name, of the length of the one missing file of the set, is taken for it;
    /// but it holds other data (another file of that size): the set rebuilds its file, and the download, whose data the
    /// rebuilt file does not hold, is kept.
    /// </summary>
    [Fact]
    public async Task DamagedDownloadTakenForAFileByItsLength_IsKept_WhenItHoldsDataTheRebuiltFileDoesNot()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(16_384, 6_131);
        byte[] last = TestData.Random(3_000, 6_132);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync(
            [made.Write("holiday.part01.mkv", first), made.Write("holiday.part02.mkv", last)], dir.PathOf("holiday"), 4096, 4);
        string copy1 = dir.Write("8d0c4e7f1a2b", first);
        byte[] unrelated = TestData.Random(3_000, 6_133);
        Array.Clear(unrelated, 1_000, 1_000);
        string copy2 = dir.Write("3f9e2a6b5c7d", unrelated);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [copy1, copy2, .. set],
            DamagedFiles = [copy2],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.Exists(copy2) && File.ReadAllBytes(copy2).AsSpan().SequenceEqual(unrelated), "the download was deleted: " + state);
        Assert.DoesNotContain(copy2, result.MovedFiles.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(last, File.ReadAllBytes(dir.PathOf("holiday.part02.mkv")));
        Assert.True(Warned(log, "3f9e2a6b5c7d"), state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }

    /// <summary>
    /// A damaged file no set describes (the post's .nfo) next to a set that is intact keeps nothing back: the set verifies
    /// and its PAR2 files are deleted after success.
    /// </summary>
    [Fact]
    public async Task DamagedFileNoSetDescribes_DoesNotKeepThePar2FilesOfAnIntactSet()
    {
        using var dir = new TempDir();
        string movie = dir.Write("movie.mkv", TestData.Random(8_192, 6_141));
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([movie], dir.PathOf("movie"), 4096, 2);
        string nfo = dir.Write("movie.nfo", TestData.Random(900, 6_142));
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [movie, nfo, .. set],
            DamagedFiles = [nfo],
            Extract = false,
            DeletePar2AfterSuccess = true,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.StartsWith("PAR2 OK", result.Summary, StringComparison.Ordinal);
        Assert.False(set.Any(File.Exists), state);
        Assert.True(File.Exists(nfo), state);
    }

    // ---- sets short of recovery blocks --------------------------------------------------------------------------------------------

    /// <summary>
    /// The post's set is short of blocks for the damage of movie.mkv, which a set made again for that file repairs; the
    /// post's set, looked at again, is intact but for a file the job did not pick, which is counted once.
    /// </summary>
    [Fact]
    public async Task SetShortOfBlocks_LookedAtAgainAfterALaterSetRepairedItsFile_CountsItsFilesOnce()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] movie = TestData.Random(8_192, 6_151);
        string moviePath = dir.Write("movie.mkv", movie);
        string nfoPath = dir.Write("movie.nfo", TestData.Random(1_024, 6_152));
        string extra = made.Write("extra.bin", TestData.Random(1_024, 6_153)); // a file of the post the job did not pick
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([moviePath, nfoPath, extra], dir.PathOf("movie"), 1024, 3);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([moviePath], dir.PathOf("movie.fix"), 4096, 2);
        TestData.Corrupt(moviePath, 1_000, 2_500); // 4 slices of the post's set (plus extra.bin's: 5 > 3), 1 of the other
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [moviePath, nfoPath, .. setA, .. setB],
            DamagedFiles = [moviePath],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.Equal(movie, File.ReadAllBytes(moviePath));
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.Equal("Repaired 1 block, 1 file of the set not in this job", result.Summary);
    }

    // ---- a file of the job under the name of a file of a set, with other data --------------------------------------------------

    /// <summary>
    /// The job's movie.mkv, downloaded cleanly, holds other data than the set's movie.mkv (another upload of that name, of
    /// the same size or not): it is left as it is, the job says so instead of "PAR2 OK", and the PAR2 files are kept for a
    /// repair although "delete PAR2 files after success" is on.
    /// </summary>
    [Theory]
    [InlineData(8_192)]
    [InlineData(5_000)]
    public async Task FileOfTheJobUnderTheNameOfAFileOfTheSet_HoldingOtherData_IsReported_AndKeepsThePar2Files(int length)
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([made.Write("movie.mkv", TestData.Random(8_192, 6_161))], dir.PathOf("movie"), 4096, 4);
        byte[] other = TestData.Random(length, 6_162);
        string path = dir.Write("movie.mkv", other);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [path, .. set],
            Extract = false,
            DeletePar2AfterSuccess = true,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.Equal(other, File.ReadAllBytes(path));
        Assert.True(set.All(File.Exists), "the PAR2 files were deleted although the set did not verify: " + state);
        Assert.Equal("movie.mkv does not match its PAR2 set (left as is)", result.Summary);
        Assert.True(Warned(log, "movie.mkv"), state);
    }

    // ---- a damaged download under a name two sets give different files --------------------------------------------------------
    // Two uploads of one name in one job, each with its own set: a damaged download under the name is not taken by name
    // alone for the file of the set that runs first. When it has the length of both files and none of the data of either,
    // both sets take it for their file by its length alone (the verifier's last resort); neither tells whose it is, so the
    // set processed first does not repair it in place with its own file. Two sets of one file (by MD5) leave the name to
    // that file and still repair it in place.

    /// <summary>
    /// Two uploads of one name in one job, each with its own set. Week 1's download under the name was saved damaged and
    /// shorter (parts joined without the missing one: none of its set's data where PAR2 looks for it); week 2's file is
    /// intact under "show (1).mkv". Week 2's set (more recovery blocks) runs first. The damaged download under the name is
    /// week 1's, not week 2's: week 2's copy does not take its place (that would delete week 1's data, and week 1's set,
    /// which can rebuild it, would find week 2's file under the name and rebuild nothing). Week 1's file is rebuilt.
    /// </summary>
    [Fact]
    public async Task TwoSetsNamingOneFile_ShorterDamagedDownloadUnderTheName_IsNotReplacedByTheOtherSetsIntactCopy()
    {
        using var dir = new TempDir();
        using var madeWeek1 = new TempDir();
        using var madeWeek2 = new TempDir();
        byte[] week1 = TestData.Random(3_000, 6_901);
        byte[] week2 = TestData.Random(3_000, 6_902);
        IReadOnlyList<string> set1 = await Par2Creator.CreateAsync([madeWeek1.Write("show.mkv", week1)], dir.PathOf("show"), 4096, 2);
        IReadOnlyList<string> set2 = await Par2Creator.CreateAsync([madeWeek2.Write("show.mkv", week2)], dir.PathOf("show2"), 1024, 6);
        string first = dir.Write("show.mkv", [.. week1.AsSpan(0, 1_000), .. week1.AsSpan(1_500)]);
        string second = dir.Write("show (1).mkv", week2);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, second, .. set1, .. set2],
            DamagedFiles = [first],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(AnyFileHolds(dir.Root, week2), "week 2's file is gone: " + state);
        Assert.True(AnyFileHolds(dir.Root, week1), "week 1's damaged download was replaced by week 2's file and never rebuilt: " + state);
    }

    /// <summary>
    /// The same with week 2's download damaged too (a good slice left): its set rebuilds week 2's file and must not put it
    /// in place of week 1's damaged download under the name (by name alone it cannot tell that file for its own).
    /// </summary>
    [Fact]
    public async Task TwoSetsNamingOneFile_ShorterDamagedDownloadUnderTheName_IsNotReplacedByTheOtherSetsRebuiltFile()
    {
        using var dir = new TempDir();
        using var madeWeek1 = new TempDir();
        using var madeWeek2 = new TempDir();
        byte[] week1 = TestData.Random(3_000, 6_911);
        byte[] week2 = TestData.Random(3_000, 6_912);
        IReadOnlyList<string> set1 = await Par2Creator.CreateAsync([madeWeek1.Write("show.mkv", week1)], dir.PathOf("show"), 4096, 2);
        IReadOnlyList<string> set2 = await Par2Creator.CreateAsync([madeWeek2.Write("show.mkv", week2)], dir.PathOf("show2"), 1024, 6);
        string first = dir.Write("show.mkv", [.. week1.AsSpan(0, 1_000), .. week1.AsSpan(1_500)]);
        byte[] damaged2 = (byte[])week2.Clone();
        Array.Clear(damaged2, 2_100, 300); // the last of its three slices
        string second = dir.Write("show (1).mkv", damaged2);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, second, .. set1, .. set2],
            DamagedFiles = [first, second],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(AnyFileHolds(dir.Root, week2), "week 2's file was not rebuilt: " + state);
        Assert.True(AnyFileHolds(dir.Root, week1), "week 1's damaged download was replaced by week 2's rebuilt file and never rebuilt: " + state);
    }

    /// <summary>
    /// Two sets that name one file of one content (a set made again for it) do not make its name ambiguous: the job's
    /// damaged download under the name, shorter than the file, is still replaced by the intact copy under another name.
    /// </summary>
    [Fact]
    public async Task TwoSetsNamingTheSameFile_ShorterDamagedDownloadUnderTheName_IsReplacedByTheIntactCopy()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] data = TestData.Random(900, 6_921);
        string source = made.Write("release.nfo", data);
        IReadOnlyList<string> set1 = await Par2Creator.CreateAsync([source], dir.PathOf("release"), 1024, 2);
        IReadOnlyList<string> set2 = await Par2Creator.CreateAsync([source], dir.PathOf("release.again"), 512, 3);
        string nfo = dir.Write("release.nfo", data.AsSpan(300).ToArray());
        string copy = dir.Write("a1b2c3d4e5f6", data);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [nfo, copy, .. set1, .. set2],
            DamagedFiles = [nfo],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.ReadAllBytes(nfo).AsSpan().SequenceEqual(data), "the damaged download was not replaced by the intact copy: " + state);
        Assert.False(File.Exists(copy), state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }

    /// <summary>
    /// A job holds week 1's download of show.mkv (one slice, an article missing: no good slice) and the PAR2 sets of two
    /// uploads of that name, of one length (week 2's set came with the pick: its file is not in the job). Week 2's set has
    /// more recovery blocks and goes first. It does not put week 2's file in place of week 1's download (week 1's set would
    /// then find week 2's file there and never rebuild week 1's, and the job would report that file verified).
    /// </summary>
    [Fact]
    public async Task TwoSetsNamingOneFile_SameLengthDownloadWithoutAGoodSliceOfEither_IsNotReplacedByTheOtherSetsFile()
    {
        using var dir = new TempDir();
        using var madeWeek1 = new TempDir();
        using var madeWeek2 = new TempDir();
        byte[] week1 = TestData.Random(3_000, 6_931);
        byte[] week2 = TestData.Random(3_000, 6_932);
        IReadOnlyList<string> set1 = await Par2Creator.CreateAsync([madeWeek1.Write("show.mkv", week1)], dir.PathOf("show"), 4096, 2);
        IReadOnlyList<string> set2 = await Par2Creator.CreateAsync([madeWeek2.Write("show.mkv", week2)], dir.PathOf("show2"), 1024, 6);
        byte[] damaged1 = (byte[])week1.Clone();
        Array.Clear(damaged1, 1_000, 500); // the article that could not be downloaded, zero-filled
        string first = dir.Write("show.mkv", damaged1);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, .. set1, .. set2],
            DamagedFiles = [first],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log, ("week 1", week1), ("week 2", week2), ("week 1 damaged", damaged1));
        Assert.True(Holds(first, damaged1, week1), "week 1's download was replaced by another file: " + state);
        Assert.True(AnyFileHolds(dir.Root, week1), "week 1's file was never rebuilt: " + state);
        Assert.True(Holds(first, week1) || !(result.VerifiedFiles ?? []).Contains(first, StringComparer.OrdinalIgnoreCase),
            "the download is reported verified while it does not hold its file: " + state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }

    /// <summary>
    /// Both uploads are in the job, both saved damaged with no good slice (week 2's as "show (1).mkv", its first 16 KiB hit
    /// too). Both files are rebuilt; the download under the name is not taken for week 2's file.
    /// </summary>
    [Fact]
    public async Task TwoSetsNamingOneFile_BothDownloadsWithoutAGoodSlice_BothFilesAreRebuilt()
    {
        using var dir = new TempDir();
        using var madeWeek1 = new TempDir();
        using var madeWeek2 = new TempDir();
        byte[] week1 = TestData.Random(3_000, 6_941);
        byte[] week2 = TestData.Random(3_000, 6_942);
        IReadOnlyList<string> set1 = await Par2Creator.CreateAsync([madeWeek1.Write("show.mkv", week1)], dir.PathOf("show"), 4096, 2);
        IReadOnlyList<string> set2 = await Par2Creator.CreateAsync([madeWeek2.Write("show.mkv", week2)], dir.PathOf("show2"), 1024, 6);
        byte[] damaged1 = (byte[])week1.Clone();
        Array.Clear(damaged1, 1_000, 500);
        string first = dir.Write("show.mkv", damaged1);
        byte[] damaged2 = (byte[])week2.Clone();
        Array.Clear(damaged2, 100, 10); // every one of its three slices hit
        Array.Clear(damaged2, 1_100, 10);
        Array.Clear(damaged2, 2_100, 10);
        string second = dir.Write("show (1).mkv", damaged2);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, second, .. set1, .. set2],
            DamagedFiles = [first, second],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log, ("week 1", week1), ("week 2", week2), ("week 1 damaged", damaged1), ("week 2 damaged", damaged2));
        Assert.True(AnyFileHolds(dir.Root, week1), "week 1's file was never rebuilt: " + state);
        Assert.True(AnyFileHolds(dir.Root, week2), "week 2's file was not rebuilt: " + state);
        Assert.True(Holds(first, damaged1, week1), "week 1's download was replaced by another file: " + state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }

    /// <summary>
    /// Two sets of one file (a set made again for it, same MD5) both take the job's damaged download under its name, of
    /// its length with no good slice, for that file: that is no doubt about whose it is. It is repaired in place.
    /// </summary>
    [Fact]
    public async Task TwoSetsOfOneFile_BothTakeTheDamagedDownloadUnderItsName_ItIsRepairedInPlace()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] data = TestData.Random(3_000, 6_951);
        string source = made.Write("show.mkv", data);
        IReadOnlyList<string> set1 = await Par2Creator.CreateAsync([source], dir.PathOf("show"), 4096, 2);
        IReadOnlyList<string> set2 = await Par2Creator.CreateAsync([source], dir.PathOf("show.again"), 1024, 6);
        byte[] damaged = (byte[])data.Clone();
        Array.Clear(damaged, 100, 10); // every slice of both sets hit
        Array.Clear(damaged, 1_100, 10);
        Array.Clear(damaged, 2_100, 10);
        string path = dir.Write("show.mkv", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [path, .. set1, .. set2],
            DamagedFiles = [path],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log, ("the file", data), ("damaged", damaged));
        Assert.True(Holds(path, data), "the damaged download was not repaired in place: " + state);
        Assert.Equal(1 + set1.Count + set2.Count, Directory.GetFiles(dir.Root).Length);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.Contains(path, result.VerifiedFiles ?? [], StringComparer.OrdinalIgnoreCase);
    }
}
