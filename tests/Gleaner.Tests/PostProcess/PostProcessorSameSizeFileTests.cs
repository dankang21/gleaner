using System.IO.Compression;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// A file under the name of a file of a PAR2 set, of that file's length but without one matching slice, is not that file's
/// download (neither repaired nor replaced by a copy) unless the job saved it damaged, and then it is repaired in place
/// only when no damaged copy with a good slice turns up elsewhere; a set that took for its damaged file a file another set
/// vouches for looks for its own copy.
/// </summary>
public sealed class PostProcessorSameSizeFileTests
{
    private static PostProcessor Create(ListLog? log = null) =>
        new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static PostedFile PostOf(string id, string path)
    {
        string name = Path.GetFileName(path);
        return Posts.YEncFile(id, name, name, File.ReadAllBytes(path), 1);
    }

    private static string Listing(string folder) =>
        string.Join(", ", Directory.GetFiles(folder).Select(f => $"{Path.GetFileName(f)} ({new FileInfo(f).Length} bytes)")
            .Order(StringComparer.OrdinalIgnoreCase));

    private static string State(TempDir dir, PostProcessResult result, ListLog log) =>
        $"{result.Outcome}: \"{result.Summary}\"; the folder holds: {Listing(dir.Root)}{Environment.NewLine}{log.Text}";

    private static bool AnyFileHolds(string folder, byte[] data) =>
        Directory.GetFiles(folder).Any(f => new FileInfo(f).Length == data.Length && File.ReadAllBytes(f).AsSpan().SequenceEqual(data));

    // ---- a file of the same size under the name of a file of a set ----------------------------------------------------------

    /// <summary>
    /// The verifier's rule: a file under the name of a file of the set, of its length, of which no slice matches is that
    /// file's damaged copy only as a last resort; for a caller that tells its files from others, only when it was saved
    /// damaged. A damaged copy with a good slice under another name comes first.
    /// </summary>
    [Fact]
    public async Task FileUnderItsNameWithoutAMatchingSlice_IsTheDamagedCopyOnlyAsALastResort()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] data = TestData.Random(12_288, 5_101);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([made.Write("show.part01.rar", data)], dir.PathOf("show"), 1024, 4);
        Par2Set set = Par2Set.Load(par2);
        string target = dir.Write("show.part01.rar", TestData.Random(12_288, 5_102));
        bool IsTarget(string path) => string.Equals(path, target, StringComparison.OrdinalIgnoreCase);
        Par2FileResult Verify(Func<string, bool>? own, Func<string, bool>? savedDamaged) =>
            Par2Verifier.Verify(set, dir.Root, null, Par2Verifier.DefaultPaddingBudget, own, savedDamaged, CancellationToken.None).Files.Single();

        Assert.Equal(Par2FileState.Damaged, Verify(null, null).State);
        Assert.Equal(Par2FileState.Damaged, Verify(_ => true, IsTarget).State);
        Assert.Equal(Par2FileState.Missing, Verify(_ => true, _ => false).State);

        byte[] damaged = (byte[])data.Clone();
        Array.Clear(damaged, 3_000, 1_500);
        string copy = dir.Write("show.part01 (1).rar", damaged);
        foreach (Func<string, bool>? own in new Func<string, bool>?[] { null, _ => true })
        {
            Par2FileResult r = Verify(own, IsTarget);
            Assert.Equal(Par2FileState.Damaged, r.State);
            Assert.Equal(copy, r.FoundPath, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(new[] { 2, 3, 4 }, r.BadBlocks);
        }
    }

    /// <summary>
    /// Week 1's photos.zip was extracted and deleted (DeleteArchivesAfterExtract), its PAR2 files kept. Week 2's photos.zip,
    /// of exactly the same size and without a PAR2 set of its own, was downloaded cleanly under the free name. Week 1's set
    /// finds none of its data in it: it neither rebuilds its old archive over the new one (its recovery blocks at hand) nor
    /// asks for its held-back volume; the new archive is extracted.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameSizeArchiveWithoutPar2_UnderTheNameOfOneExtractedAndDeletedBefore_IsExtracted_NotRepairedIntoTheOldOne(bool blocksAtHand)
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        string old = made.PathOf("photos.zip");
        TestData.MakeZip(old, CompressionLevel.NoCompression, ("week1.jpg", TestData.Random(6_000, 5_111)));
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([old], dir.PathOf("photos"), 1024, 8);
        Assert.Equal(2, setA.Count);
        string volume = setA[1];
        if (!blocksAtHand) File.Delete(volume); // held back on the server
        byte[] week2 = TestData.Random(6_000, 5_112);
        string photos = dir.PathOf("photos.zip");
        TestData.MakeZip(photos, CompressionLevel.NoCompression, ("week2.jpg", week2));
        Assert.Equal(new FileInfo(old).Length, new FileInfo(photos).Length);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = blocksAtHand ? [photos, .. setA] : [photos, setA[0]],
            DeleteArchivesAfterExtract = true,
            RecoveryBlocksOnServer = blocksAtHand ? 0 : 8,
            HeldBackVolumes = blocksAtHand ? [] : [Path.GetFileName(volume)],
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.Exists(dir.PathOf("week2.jpg")), "week 2's archive was not extracted: " + state);
        Assert.Equal(week2, File.ReadAllBytes(dir.PathOf("week2.jpg")));
        Assert.False(File.Exists(dir.PathOf("week1.jpg")), "week 1's archive was rebuilt over week 2's: " + state);
        Assert.Empty(result.VolumesToFetch);
        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
    }

    /// <summary>
    /// The same through the queue: week 1's photos.zip comes with its PAR2 index and a recovery volume (held back on
    /// demand) and is extracted and deleted; week 2's photos.zip of the same size, without PAR2 files, is added to the job
    /// and saved under the free name. It is extracted, and week 1's volume is not fetched.
    /// </summary>
    [Fact]
    public async Task SameSizeArchiveAddedToAFinishedJob_UnderTheNameOfOneExtractedAndDeletedBefore_IsExtracted_AndNoVolumeIsFetched()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] week1 = TestData.Random(6_000, 5_121);
        byte[] week2 = TestData.Random(6_000, 5_122);
        string zip1 = made.PathOf(Path.Combine("week1", "photos.zip"));
        string zip2 = made.PathOf(Path.Combine("week2", "photos.zip"));
        Directory.CreateDirectory(Path.GetDirectoryName(zip1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(zip2)!);
        TestData.MakeZip(zip1, CompressionLevel.NoCompression, ("week1.jpg", week1));
        TestData.MakeZip(zip2, CompressionLevel.NoCompression, ("week2.jpg", week2));
        Assert.Equal(new FileInfo(zip1).Length, new FileInfo(zip2).Length);
        IReadOnlyList<string> par1 = await Par2Creator.CreateAsync([zip1], made.PathOf(Path.Combine("week1", "photos")), 1024, 8);
        PostedFile[] firstWeek =
        [
            Posts.YEncFile("week1-zip", "photos.zip", "photos.zip", File.ReadAllBytes(zip1), 2), PostOf("week1-index", par1[0]),
            PostOf("week1-volume", par1[1]),
        ];
        PostedFile secondWeek = Posts.YEncFile("week2-zip", "photos.zip", "photos.zip", File.ReadAllBytes(zip2), 2);
        await using var server = new TestServer();
        foreach (var post in firstWeek.Append(secondWeek)) server.Add(post);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeleteArchivesAfterExtract = true);
        h.Manager.Start();
        string folder = h.JobFolder("photos");
        string volume = firstWeek[2].SubjectName;

        Guid jobId = h.Enqueue("photos", firstWeek).Id;
        var done = await h.WaitFinishedAsync(jobId);
        Assert.True(done.Status == JobStatus.Completed && File.Exists(Path.Combine(folder, "week1.jpg"))
            && !File.Exists(Path.Combine(folder, "photos.zip")) && done.Files.Single(f => f.FileName == volume).Paused,
            $"{Harness.Describe(done)}{Environment.NewLine}{log.Text}");

        Assert.True(h.Manager.AddFiles(jobId, [secondWeek.ToDownloadFile()]));
        var again = await h.WaitJobAsync(jobId, j => j.IsFinished && j.Files.Count == 4, 60_000, "week 2's archive to be post-processed");

        string state = $"{Harness.Describe(again)}; the folder holds: {Listing(folder)}{Environment.NewLine}{log.Text}";
        Assert.True(File.Exists(Path.Combine(folder, "week2.jpg")), "week 2's archive was not extracted: " + state);
        Assert.Equal(week2, File.ReadAllBytes(Path.Combine(folder, "week2.jpg")));
        Assert.Equal(week1, File.ReadAllBytes(Path.Combine(folder, "week1.jpg")));
        Assert.True(again.Files.Single(f => f.FileName == volume).Paused, "week 1's recovery volume was fetched: " + state);
        Assert.True(again.Status == JobStatus.Completed, state);
    }

    // ---- two sets of one job name the same file at the same size --------------------------------------------------------

    /// <summary>
    /// The two uploads share data (a fixed upload: the first slice is the same): week 2's set finds a matching slice in
    /// week 1's intact file under the name and takes it for its damaged file. That file is week 1's set's (verified
    /// intact): week 2's set looks for its own copy among the files that are its to change, and repairs its damaged
    /// download "show.part01 (1).rar" without touching week 1's file.
    /// </summary>
    [Fact]
    public async Task DamagedCopyOfOneSet_IsRepaired_WhenTheFileAnotherSetVerifiedUnderTheNameSharesASliceWithIt()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(12_288, 5_131);
        byte[] second = TestData.Random(12_288, 5_132);
        Array.Copy(first, second, 1_024);
        string volume = dir.Write("show.part01.rar", first);
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([volume], dir.PathOf("show"), 1024, 4);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([made.Write("show.part01.rar", second)], dir.PathOf("show2"), 1024, 4);
        byte[] damaged = (byte[])second.Clone();
        Array.Clear(damaged, 3_000, 1_500);
        string copy = dir.Write("show.part01 (1).rar", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [volume, .. setA, copy, .. setB],
            DamagedFiles = [copy],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.ReadAllBytes(volume).AsSpan().SequenceEqual(first), "week 1's volume changed: " + state);
        Assert.True(AnyFileHolds(dir.Root, second), "week 2's damaged volume was not repaired by its own set: " + state);
        Assert.False(AnyFileHolds(dir.Root, damaged), "the damaged copy was left next to the repaired one: " + state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.DoesNotContain("PAR2 OK", result.Summary, StringComparison.Ordinal);
    }

    /// <summary>
    /// Both uploads arrived damaged: week 1's under the name, week 2's as "show.part01 (1).rar" (the queue reports both).
    /// Week 2's set finds none of its data under the name and repairs its own copy; week 1's set repairs its file in place.
    /// </summary>
    [Fact]
    public async Task TwoSetsNamingOneFileOfTheSameSize_BothDownloadsDamaged_EachSetRepairsItsOwn()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(12_288, 5_141);
        byte[] second = TestData.Random(12_288, 5_142);
        string volume = dir.Write("show.part01.rar", first);
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([volume], dir.PathOf("show"), 1024, 4);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([made.Write("show.part01.rar", second)], dir.PathOf("show2"), 1024, 4);
        TestData.Corrupt(volume, 5_000, 300);
        byte[] damaged = (byte[])second.Clone();
        Array.Clear(damaged, 3_000, 1_500);
        string copy = dir.Write("show.part01 (1).rar", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [volume, .. setA, copy, .. setB],
            DamagedFiles = [volume, copy],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.ReadAllBytes(volume).AsSpan().SequenceEqual(first), "week 1's volume was not repaired in place: " + state);
        Assert.True(AnyFileHolds(dir.Root, second), "week 2's damaged volume was not repaired by its own set: " + state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.Equal(4, Directory.GetFiles(dir.Root, "*.par2").Length);
        Assert.Equal(6, Directory.GetFiles(dir.Root).Length);
    }

    // ---- another file of the job of the same size under the name of a set's file -------------------------------------------

    /// <summary>
    /// Another upload of the job holds "show.part01.rar" (the same size, other data, no PAR2 set of its own); the set's own
    /// download arrived damaged and was saved as "show.part01 (1).rar". The set repairs its copy; the repaired file keeps
    /// another name, and the other upload under the name is neither replaced nor deleted.
    /// </summary>
    [Fact]
    public async Task RepairedCopy_DoesNotReplaceAnotherFileOfTheSameSizeUnderItsName_ThatHoldsNoneOfItsData()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] other = TestData.Random(12_288, 5_161);
        byte[] data = TestData.Random(12_288, 5_162);
        string occupant = dir.Write("show.part01.rar", other);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([made.Write("show.part01.rar", data)], dir.PathOf("show"), 1024, 4);
        byte[] damaged = (byte[])data.Clone();
        Array.Clear(damaged, 3_000, 1_500);
        string copy = dir.Write("show.part01 (1).rar", damaged);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [occupant, copy, .. set],
            DamagedFiles = [copy],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.Exists(occupant) && File.ReadAllBytes(occupant).AsSpan().SequenceEqual(other),
            "the other upload under the name was replaced: " + state);
        Assert.True(AnyFileHolds(dir.Root, data), "the set's damaged copy was not repaired: " + state);
        Assert.False(AnyFileHolds(dir.Root, damaged), "the damaged copy was left next to the repaired one: " + state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }

    /// <summary>
    /// The same with the set's file downloaded intact under another name (an obfuscated post): it keeps that name, and the
    /// other upload of the same size under its name is neither replaced nor deleted.
    /// </summary>
    [Fact]
    public async Task IntactCopyUnderAnotherName_DoesNotReplaceAnotherFileOfTheSameSizeUnderItsName_ThatHoldsNoneOfItsData()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] other = TestData.Random(12_288, 5_171);
        byte[] data = TestData.Random(12_288, 5_172);
        string occupant = dir.Write("show.part01.rar", other);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([made.Write("show.part01.rar", data)], dir.PathOf("show"), 1024, 4);
        string copy = dir.Write("a1b2c3d4e5f6", data);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [occupant, copy, .. set],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.Exists(occupant) && File.ReadAllBytes(occupant).AsSpan().SequenceEqual(other),
            "the other upload under the name was replaced: " + state);
        Assert.True(File.Exists(copy) && File.ReadAllBytes(copy).AsSpan().SequenceEqual(data), state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
    }

    /// <summary>
    /// The job's download under the name, saved damaged with none of its slices intact (a file of one slice), is still
    /// replaced by the set's intact copy found under another name.
    /// </summary>
    [Fact]
    public async Task DamagedDownloadWithoutAMatchingSlice_IsReplacedByTheIntactCopyUnderAnotherName()
    {
        using var dir = new TempDir();
        byte[] data = TestData.Random(900, 5_181);
        string nfo = dir.Write("release.nfo", data);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([nfo], dir.PathOf("release"), 1024, 2);
        TestData.Corrupt(nfo, 100);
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
    /// A file of one slice (an .nfo, a small sample) that the job saved damaged under its name holds none of its data where
    /// PAR2 looks: with no damaged copy elsewhere it is still that file's download and is rebuilt in place.
    /// </summary>
    [Fact]
    public async Task DamagedDownloadWithoutAMatchingSlice_IsStillRebuiltInPlace()
    {
        using var dir = new TempDir();
        byte[] data = TestData.Random(900, 5_151);
        string nfo = dir.Write("release.nfo", data);
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([nfo], dir.PathOf("release"), 1024, 2);
        TestData.Corrupt(nfo, 100);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [nfo, .. set],
            DamagedFiles = [nfo],
            Extract = false,
        }, null, CancellationToken.None);

        string state = State(dir, result, log);
        Assert.True(File.ReadAllBytes(nfo).AsSpan().SequenceEqual(data), "the damaged download was not rebuilt: " + state);
        Assert.True(result.Outcome == PostProcessOutcome.Success, state);
        Assert.Equal(1 + set.Count, Directory.GetFiles(dir.Root).Length);
    }
}
