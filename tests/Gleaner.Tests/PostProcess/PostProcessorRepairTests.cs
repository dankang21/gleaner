using System.IO.Compression;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing after earlier runs and failed repairs: what counts as extracted before (a file this run or the queue
/// put under such a name is new data), the temporary file a crashed repair left, failed files whose names no PAR2 set
/// knows, and what a repair that fails while putting files into place reports.
/// </summary>
public sealed class PostProcessorRepairTests
{
    private static PostProcessor Create() => new(new ListLog(), () => new ExtractorTools(null, null));

    // ---- what counts as extracted before ----------------------------------------------------------------------------------

    /// <summary>
    /// An earlier run of the job extracted a "release.zip" and deleted it. Another post joins the job under an obfuscated
    /// name, and PAR2 gives it the name release.zip: the archive there now is not the one extracted before.
    /// </summary>
    [Fact]
    public async Task ArchiveThatPar2NamesAfterOneExtractedAndDeletedBefore_IsExtractedAndDeleted()
    {
        using var dir = new TempDir();
        string release = dir.PathOf("release.zip");
        TestData.MakeZip(release, CompressionLevel.NoCompression, ("part2.bin", TestData.Random(12_000, 451)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([release], dir.PathOf("release2"), 1024, 4);
        string obfuscated = dir.PathOf("c4d5e6f7a8b9");
        File.Move(release, obfuscated);

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [release, obfuscated, .. par2], // the first archive's output (deleted) and the new file
            DeleteArchivesAfterExtract = true,
            AlreadyExtracted = [release],
        }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.True(File.Exists(dir.PathOf("part2.bin")), $"\"{result.Summary}\"; the folder holds: {string.Join(", ", dir.Names())}");
        Assert.Equal(new[] { release }, result.ExtractedArchives);
        Assert.False(File.Exists(release), "an archive this run extracted is deleted after the extraction");
    }

    /// <summary>
    /// The queue side of it: a job extracted photos.zip and deleted it (DeleteArchivesAfterExtract); another photos.zip
    /// of the set is added to the finished job and saved under the free name. It is extracted, then deleted.
    /// </summary>
    [Fact]
    public async Task NewArchiveAddedToAFinishedJob_UnderTheNameOfOneExtractedAndDeletedBefore_IsExtractedAndDeleted()
    {
        using var temp = new TempFolder();
        using var made = new TempDir();
        byte[] week1 = TestData.Random(6_000, 461);
        byte[] week2 = TestData.Random(6_000, 462);
        string zip1 = made.PathOf("week1.zip");
        string zip2 = made.PathOf("week2.zip");
        TestData.MakeZip(zip1, CompressionLevel.NoCompression, ("week1.jpg", week1));
        TestData.MakeZip(zip2, CompressionLevel.NoCompression, ("week2.jpg", week2));
        var first = Posts.YEncFile("photos-1", "photos.zip", "photos.zip", File.ReadAllBytes(zip1), 2);
        var later = Posts.YEncFile("photos-2", "photos.zip", "photos.zip", File.ReadAllBytes(zip2), 2);
        await using var server = new TestServer();
        server.Add(first);
        server.Add(later);
        await using var h = new Harness(temp, new[] { server.Config("main", 2) }, postProcessor: Create(),
            configure: s => s.DeleteArchivesAfterExtract = true);
        h.Manager.Start();
        string folder = h.JobFolder("photos");
        string archive = Path.Combine(folder, "photos.zip");

        Guid jobId = h.Enqueue("photos", first).Id;
        var done = await h.WaitFinishedAsync(jobId);
        Assert.True(done.Status == JobStatus.Completed && !File.Exists(archive), Harness.Describe(done));
        Assert.True(h.Manager.AddFiles(jobId, new[] { later.ToDownloadFile() }));
        var again = await h.WaitJobAsync(jobId, j => j.IsFinished && j.Files.Count == 2, what: "the added archive to be post-processed");

        Assert.True(again.Status == JobStatus.Completed, Harness.Describe(again));
        Assert.True(File.Exists(Path.Combine(folder, "week2.jpg")),
            $"the new photos.zip was not extracted: {Harness.Describe(again)}{Environment.NewLine}{h.Log}");
        Assert.Equal(week2, File.ReadAllBytes(Path.Combine(folder, "week2.jpg")));
        Assert.Equal(week1, File.ReadAllBytes(Path.Combine(folder, "week1.jpg")));
        Assert.False(File.Exists(archive), "the archive extracted is deleted after the extraction");
    }

    // ---- the temporary file a crashed repair left -------------------------------------------------------------------------

    [Fact]
    public async Task Verify_DoesNotTakeARepairsTemporaryFileForACopyOfItsFile()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [8_000], 1024, recovery: 8);
        byte[] whole = File.ReadAllBytes(data[0]);
        File.Delete(data[0]);
        dir.Write("file0.bin" + Par2Repairer.TempSuffix, whole); // even one written to the end

        Par2VerifyResult verify = Par2Verifier.Verify(Par2Set.Load(par2), dir.Root);

        Par2FileResult file = Assert.Single(verify.Files);
        Assert.Equal(Par2FileState.Missing, file.State);
        Assert.Null(file.FoundPath);
    }

    /// <summary>
    /// A file no server has was being rebuilt when the app ended: the repair's temporary file is there at full length, its
    /// first slices written, the rest zeros. Post-processing again rebuilds the file and removes the leftover. With
    /// <paramref name="obfuscated"/> the job's files have names that tell nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepairTempLeftByACrash_IsNotTakenForACopy_TheFileIsRebuiltAndTheTempRemoved(bool obfuscated)
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 8_000], 1024, recovery: 24);
        byte[] lost = File.ReadAllBytes(data[0]);
        File.Delete(data[0]);
        byte[] partial = new byte[lost.Length];
        Array.Copy(lost, partial, 5 * 1024);
        string temp = dir.Write("file0.bin" + Par2Repairer.TempSuffix, partial);
        string kept = data[1];
        string failedName = "file0.bin";
        if (obfuscated)
        {
            kept = dir.PathOf("Gt3Lm9Rw1Zc.bin");
            File.Move(data[1], kept);
            failedName = "Vb7Qe2Ns4Hx.bin";
        }

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [kept, .. par2], FailedFiles = [failedName] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(lost, File.ReadAllBytes(data[0]));
        Assert.False(File.Exists(temp), $"the leftover is still there; the folder holds: {string.Join(", ", dir.Names())}");
        Assert.Contains(data[0], result.VerifiedFiles!, StringComparer.OrdinalIgnoreCase);
    }

    // ---- failed files whose names no PAR2 set knows -----------------------------------------------------------------------

    /// <summary>
    /// A set of two .mkv files; the job has one, and a file it could not download has a name the set does not know. A
    /// name that may be obfuscated (none, a generic or numbered extension, or one of the set's) may be the missing file,
    /// which is rebuilt; a plain name of another kind is a file outside the set, and the missing file was not picked.
    /// </summary>
    [Theory]
    [InlineData("Vb7Qe2Ns4Hx", true)]
    [InlineData("Vb7Qe2Ns4Hx.bin", true)]
    [InlineData("Vb7Qe2Ns4Hx.007", true)]
    [InlineData("Vb7Qe2Ns4Hx.mkv", true)]
    [InlineData("release.nfo", false)]
    [InlineData("cover.jpg", false)]
    public async Task FailedFileWithANameNoSetKnows_StandsForAMissingFileOfTheSet_OnlyWhenTheNameMayBeObfuscated(string failedName, bool rebuilt)
    {
        using var dir = new TempDir();
        string movie = dir.Write("movie.mkv", TestData.Random(12_000, 441));
        byte[] extra = TestData.Random(6_000, 442);
        string extraPath = dir.Write("extra.mkv", extra);
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([movie, extraPath], dir.PathOf("movie"), 1024, 12);
        File.Delete(extraPath);

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [movie, .. par2], FailedFiles = [failedName] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(rebuilt, File.Exists(extraPath));
        if (rebuilt) Assert.Equal(extra, File.ReadAllBytes(extraPath));
        else Assert.Contains("1 file of the set not in this job", result.Summary, StringComparison.Ordinal);
    }

    // ---- a repair that fails while putting files into place -------------------------------------------------------------

    /// <summary>
    /// The repair rebuilds a file that could not be downloaded and puts it into place, then cannot move the damaged file
    /// aside (the user has it open in a player). The run fails, but the rebuilt file is whole: the result says so.
    /// </summary>
    [Fact]
    public async Task RepairThatFailsWhilePuttingFilesIntoPlace_ReportsTheFilesItRebuilt()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [8_192, 8_192, 8_192], 1024, 24);
        // The repair puts the files into place in the set's order: the lost one first, then the damaged one.
        List<string> order = Par2Set.Load(par2).Files.Select(f => dir.PathOf(f.Name)).ToList();
        (string lost, string damaged, string intact) = (order[0], order[1], order[2]);
        byte[] lostData = File.ReadAllBytes(lost);
        File.Delete(lost);
        TestData.Corrupt(damaged, 2_000);

        PostProcessResult result;
        using (new FileStream(damaged, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = await Create().ProcessAsync(new PostProcessRequest
            {
                Folder = dir.Root,
                Files = [damaged, intact, .. par2],
                FailedFiles = [Path.GetFileName(lost)],
            }, null, CancellationToken.None);
        }

        Assert.Equal(PostProcessOutcome.Failed, result.Outcome);
        Assert.Equal(lostData, File.ReadAllBytes(lost));
        Assert.Equal(new[] { intact, lost }.Order(StringComparer.OrdinalIgnoreCase), result.VerifiedFiles!.Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
    }
}
