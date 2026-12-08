using System.IO.Compression;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing and the queue when a new archive takes a name used before: an archive under the name of one extracted
/// before when the run that gave it that name ends before the extraction, and PAR2 sets of one job that name the same file
/// (an earlier download's set and a later one's: week 1's and week 2's photos.zip).
/// </summary>
public sealed class PostProcessorReusedArchiveNameTests
{
    private static PostProcessor Create(ListLog? log = null) => new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static PostedFile PostOf(string id, string path)
    {
        string name = Path.GetFileName(path);
        return Posts.YEncFile(id, name, name, File.ReadAllBytes(path), 1);
    }

    private static string Listing(string folder) =>
        Directory.Exists(folder)
            ? string.Join(", ", Directory.GetFiles(folder).Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase))
            : "(no folder)";

    private static bool AnyFileHolds(string folder, byte[] data) =>
        Directory.GetFiles(folder).Any(p => new FileInfo(p).Length == data.Length && File.ReadAllBytes(p).AsSpan().SequenceEqual(data));

    // ---- an archive PAR2 names after one extracted before, in a run that ends before the extraction ----------------------

    /// <summary>
    /// An archive PAR2 names after one extracted and deleted before is new data, also when the run that renames it does not
    /// get to the extraction: the job's photos.zip was extracted and deleted (DeleteArchivesAfterExtract); later the post
    /// set's second photos.zip (obfuscated name, with a PAR2 index naming it) and a clip with a PAR2 set of its own join the
    /// job. One of the clip's articles is gone, so the run renames the archive to photos.zip and then stops to fetch the
    /// clip's held-back recovery volume (the normal on-demand PAR2 flow). The next run repairs the clip and completes the
    /// job, and the new archive is extracted, then deleted.
    /// </summary>
    [Fact]
    public async Task ArchivePar2NamesAfterOneExtractedBefore_InARunThatStopsToFetchRecoveryVolumes_IsExtractedWhenTheJobCompletes()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] week1 = TestData.Random(6_000, 4801);
        byte[] week2 = TestData.Random(6_000, 4802);
        string zip1 = made.PathOf("week1.zip");
        TestData.MakeZip(zip1, CompressionLevel.NoCompression, ("week1.jpg", week1));
        // Week 2's archive is also "photos.zip"; it is posted under an obfuscated name with a PAR2 index that names it.
        string zip2 = made.PathOf(Path.Combine("week2", "photos.zip"));
        Directory.CreateDirectory(Path.GetDirectoryName(zip2)!);
        TestData.MakeZip(zip2, CompressionLevel.NoCompression, ("week2.jpg", week2));
        IReadOnlyList<string> photosIndex = await Par2Creator.CreateAsync([zip2], made.PathOf(Path.Combine("week2", "photos2")), 1024, 0);
        // A clip of the same post set with a PAR2 set of its own: an index and one recovery volume (held back on demand).
        byte[] clip = TestData.Random(20_000, 4803);
        string clipPath = made.Write(Path.Combine("clip", "clip.bin"), clip);
        IReadOnlyList<string> clipPar2 = await Par2Creator.CreateAsync([clipPath], made.PathOf(Path.Combine("clip", "clip")), 1024, 16);
        Assert.Equal(2, clipPar2.Count);

        var first = Posts.YEncFile("week1-photos", "photos.zip", "photos.zip", File.ReadAllBytes(zip1), 2);
        var obfuscated = Posts.YEncFile("week2-photos", "c4d5e6f7a8b9", "c4d5e6f7a8b9", File.ReadAllBytes(zip2), 2);
        var index = PostOf("week2-index", photosIndex[0]);
        var clipPost = Posts.YEncFile("clip", "clip.bin", "clip.bin", clip, 2);
        var clipIndex = PostOf("clip-index", clipPar2[0]);
        var clipVolume = PostOf("clip-volume", clipPar2[1]);
        await using var server = new TestServer();
        foreach (var post in new[] { first, obfuscated, index, clipIndex, clipVolume }) server.Add(post);
        server.Add(clipPost, p => p != clipPost.Parts[1]); // the clip's second article is gone
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeleteArchivesAfterExtract = true);
        h.Manager.Start();
        string folder = h.JobFolder("photos");

        Guid jobId = h.Enqueue("photos", first).Id;
        var done = await h.WaitFinishedAsync(jobId);
        Assert.True(done.Status == JobStatus.Completed && File.Exists(Path.Combine(folder, "week1.jpg")) && !File.Exists(Path.Combine(folder, "photos.zip")),
            Harness.Describe(done));

        Assert.True(h.Manager.AddFiles(jobId, new[] { obfuscated, index, clipPost, clipIndex, clipVolume }.Select(f => f.ToDownloadFile()).ToList()));
        var again = await h.WaitJobAsync(jobId, j => j.IsFinished && j.Files.Count == 6, 60_000, "the added files to be post-processed");

        // The flow: a run ended NeedRecoveryBlocks after PAR2 had given the obfuscated archive its name; the clip's recovery
        // volume was fetched and the clip repaired by the next run.
        Assert.False(again.Files.Single(f => f.FileName == clipVolume.SubjectName).Paused, Harness.Describe(again));
        Assert.Equal(clip, File.ReadAllBytes(Path.Combine(folder, "clip.bin")));
        Assert.True(File.Exists(Path.Combine(folder, "week2.jpg")),
            $"week 2's photos.zip was never extracted; the job ended as {Harness.Describe(again)}{Environment.NewLine}" +
            $"the folder holds: {Listing(folder)}{Environment.NewLine}{log.Text}");
        Assert.Equal(week2, File.ReadAllBytes(Path.Combine(folder, "week2.jpg")));
        Assert.False(File.Exists(Path.Combine(folder, "photos.zip")), "the archive extracted is deleted after the extraction");
    }

    // ---- an earlier download's PAR2 set and the new archive saved under the name it describes --------------------------

    /// <summary>
    /// The scenario of PostProcessorRepairTests.NewArchiveAddedToAFinishedJob_UnderTheNameOfOneExtractedAndDeletedBefore_IsExtractedAndDeleted
    /// with PAR2 files, as nearly every post has them: week 1's photos.zip came with photos.par2 (a recovery volume held
    /// back); it was extracted and deleted (DeleteArchivesAfterExtract), the PAR2 files were kept (DeletePar2AfterSuccess
    /// is off by default). Week 2's photos.zip of the set, with its own photos2.par2, joins the job and is saved under the
    /// free name. Week 1's PAR2 set does not take the new archive for its own photos.zip, missing or damaged: the new
    /// archive, intact by its own PAR2 set, is extracted and the job ends Completed.
    /// </summary>
    [Fact]
    public async Task NewArchiveSavedUnderTheNameOfOneExtractedAndDeletedBefore_IsNotTakenForADamagedFileByThePar2SetOfTheFirst()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] week1 = TestData.Random(6_000, 4811);
        byte[] week2 = TestData.Random(7_000, 4812);
        string zip1 = made.PathOf(Path.Combine("week1", "photos.zip"));
        string zip2 = made.PathOf(Path.Combine("week2", "photos.zip"));
        Directory.CreateDirectory(Path.GetDirectoryName(zip1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(zip2)!);
        TestData.MakeZip(zip1, CompressionLevel.NoCompression, ("week1.jpg", week1));
        TestData.MakeZip(zip2, CompressionLevel.NoCompression, ("week2.jpg", week2));
        // Each week's post: the archive, a PAR2 index and a recovery volume (held back on demand).
        IReadOnlyList<string> par1 = await Par2Creator.CreateAsync([zip1], made.PathOf(Path.Combine("week1", "photos")), 1024, 2);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip2], made.PathOf(Path.Combine("week2", "photos2")), 1024, 2);
        PostedFile[] firstWeek =
            [Posts.YEncFile("week1-zip", "photos.zip", "photos.zip", File.ReadAllBytes(zip1), 2), PostOf("week1-index", par1[0]), PostOf("week1-volume", par1[1])];
        PostedFile[] secondWeek =
            [Posts.YEncFile("week2-zip", "photos.zip", "photos.zip", File.ReadAllBytes(zip2), 2), PostOf("week2-index", par2[0]), PostOf("week2-volume", par2[1])];
        await using var server = new TestServer();
        foreach (var post in firstWeek.Concat(secondWeek)) server.Add(post);
        var log = new ListLog();
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(log),
            configure: s => s.DeleteArchivesAfterExtract = true);
        h.Manager.Start();
        string folder = h.JobFolder("photos");

        Guid jobId = h.Enqueue("photos", firstWeek).Id;
        var done = await h.WaitFinishedAsync(jobId);
        Assert.True(done.Status == JobStatus.Completed && File.Exists(Path.Combine(folder, "week1.jpg")) && !File.Exists(Path.Combine(folder, "photos.zip")),
            $"{Harness.Describe(done)}{Environment.NewLine}{log.Text}");

        Assert.True(h.Manager.AddFiles(jobId, secondWeek.Select(f => f.ToDownloadFile()).ToList()));
        var again = await h.WaitJobAsync(jobId, j => j.IsFinished && j.Files.Count == 6, 60_000, "the second week's files to be post-processed");

        Assert.True(File.Exists(Path.Combine(folder, "week2.jpg")),
            $"week 2's photos.zip was not extracted; the job ended as {Harness.Describe(again)}{Environment.NewLine}" +
            $"the folder holds: {Listing(folder)}{Environment.NewLine}{log.Text}");
        Assert.Equal(week2, File.ReadAllBytes(Path.Combine(folder, "week2.jpg")));
        Assert.True(again.Status == JobStatus.Completed, Harness.Describe(again));
    }

    /// <summary>
    /// The same at the post-processor, when week 1's recovery blocks are at hand (its volume was downloaded to repair a lost
    /// article) and the two archives have the same size: the run does not "repair" the new archive into the old one, which
    /// week 2's set (no recovery blocks) could not undo; the new archive is kept or extracted.
    /// </summary>
    [Fact]
    public async Task RepairForThePar2SetOfAnArchiveExtractedAndDeletedBefore_DoesNotOverwriteTheNewArchiveSavedUnderItsName()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        // Week 1: photos.zip, its PAR2 index and recovery volume; the archive was extracted and deleted, the PAR2 files kept.
        string old = made.PathOf("photos.zip");
        TestData.MakeZip(old, CompressionLevel.NoCompression, ("week1.jpg", TestData.Random(6_000, 4821)));
        IReadOnlyList<string> par1 = await Par2Creator.CreateAsync([old], dir.PathOf("photos"), 1024, 8);
        // Week 2: another photos.zip of the same size, saved under the free name, with its own PAR2 index.
        string photos = dir.PathOf("photos.zip");
        TestData.MakeZip(photos, CompressionLevel.NoCompression, ("week2.jpg", TestData.Random(6_000, 4822)));
        byte[] newArchive = File.ReadAllBytes(photos);
        Assert.Equal(new FileInfo(old).Length, newArchive.Length);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([photos], dir.PathOf("photos2"), 1024, 0);

        // As the queue asks: week 1's output (the path, which holds the new file now) and week 2's, every PAR2 file of the
        // job; photos.zip is no longer listed as extracted before (a new file was saved there).
        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [photos, .. par1, photos, .. par2],
            DeleteArchivesAfterExtract = true,
        }, null, CancellationToken.None);

        Assert.True(AnyFileHolds(dir.Root, newArchive) || File.Exists(dir.PathOf("week2.jpg")),
            $"the new photos.zip was overwritten by the old archive's data ({result.Outcome}: \"{result.Summary}\"); " +
            $"the folder holds: {string.Join(", ", dir.Names())}");
    }

    // ---- a renamed copy of one set and a file another set verified intact -------------------------------------------------

    /// <summary>
    /// Two PAR2 sets of the job name the same archive volume, with the same (fixed) volume size and other data: week 1's
    /// volume is under the name and its set verifies it intact; week 2's was saved as "show.part01 (1).rar" because the name
    /// was taken. Week 2's set does not take week 1's intact volume for a damaged copy of its file (same length) to put its
    /// own copy under the name: week 1's volume is kept.
    /// </summary>
    [Fact]
    public async Task RenamedCopyOfOneSet_DoesNotReplaceAFileOfTheSameNameAndSizeThatAnotherSetVerifiedIntact()
    {
        using var dir = new TempDir();
        using var made = new TempDir();
        byte[] first = TestData.Random(12_288, 4831);
        byte[] second = TestData.Random(12_288, 4832);
        string volume = dir.Write("show.part01.rar", first);
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([volume], dir.PathOf("show"), 1024, 4);
        string staged = made.Write("show.part01.rar", second);
        List<string> setB = (await Par2Creator.CreateAsync([staged], made.PathOf("show2"), 1024, 0))
            .Select(p =>
            {
                string to = dir.PathOf(Path.GetFileName(p));
                File.Copy(p, to);
                return to;
            })
            .ToList();
        string copy = dir.Write("show.part01 (1).rar", second);

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [volume, .. setA, copy, .. setB],
            Extract = false,
        }, null, CancellationToken.None);

        Assert.True(AnyFileHolds(dir.Root, first),
            $"week 1's intact volume was deleted ({result.Outcome}: \"{result.Summary}\", verified: " +
            $"{string.Join(", ", (result.VerifiedFiles ?? []).Select(p => Path.GetFileName(p)))}); the folder holds: {string.Join(", ", dir.Names())}");
    }
}
