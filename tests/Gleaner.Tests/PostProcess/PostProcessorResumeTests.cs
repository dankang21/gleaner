using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing after a stop or a crash and after earlier runs: what a cancelled run reports, a job that holds other
/// files than PAR2 files, archives extracted and deleted before, nested archives and what counts as extracted, the
/// temporary files a crashed repair left, and the free space an extraction run leaves.
/// </summary>
public sealed class PostProcessorResumeTests
{
    private static PostProcessor Create(ListLog? log = null) => new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    /// <summary>release.zip posted obfuscated ("a1b2c3d4", PAR2 gives it its name back), second.zip, release's PAR2 files.</summary>
    private static async Task<(string Obfuscated, string Release, string Second, IReadOnlyList<string> Par2)> ObfuscatedReleaseAsync(TempDir dir)
    {
        string release = dir.PathOf("release.zip");
        TestData.MakeZip(release, CompressionLevel.NoCompression, ("movie.bin", TestData.Random(20_000, 301)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([release], dir.PathOf("release"), 1024, 2);
        string obfuscated = dir.PathOf("a1b2c3d4");
        File.Move(release, obfuscated);
        string second = dir.PathOf("second.zip");
        TestData.MakeZip(second, CompressionLevel.NoCompression, ("extra.bin", TestData.Random(5_000, 302)));
        return (obfuscated, release, second, par2);
    }

    // ---- what a cancelled run reports -------------------------------------------------------------------------------------

    [Fact]
    public async Task CancelledRun_Throws_WithTheFilesItMovedAndTheArchivesItExtractedCompletely()
    {
        using var dir = new TempDir();
        var (obfuscated, release, second, par2) = await ObfuscatedReleaseAsync(dir);
        using var cts = new CancellationTokenSource();
        var stop = new OnReport<string>(s =>
        {
            if (s == "Extracting second.zip") cts.Cancel();
        });

        PostProcessCanceledException cancelled = await Assert.ThrowsAsync<PostProcessCanceledException>(() => Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [obfuscated, second, .. par2] }, stop, cts.Token));

        Assert.Equal(cts.Token, cancelled.CancellationToken);
        PostProcessResult partial = cancelled.Partial;
        Assert.Equal(release, partial.MovedFiles[obfuscated]);
        Assert.Equal(new[] { release }, partial.ExtractedArchives);
        Assert.Contains(release, partial.VerifiedFiles!, StringComparer.OrdinalIgnoreCase);
        Assert.True(File.Exists(dir.PathOf("movie.bin")));
        Assert.False(File.Exists(dir.PathOf("extra.bin")));
    }

    /// <summary>
    /// The run after a stop does not extract again what the stopped run extracted, and deletes (DeleteArchivesAfterExtract)
    /// only the archives it extracts itself: the file under the name of an archive extracted before may be a new download
    /// that got the name, so release.zip is kept.
    /// </summary>
    [Fact]
    public async Task RunAfterAStop_SkipsTheArchivesTheStoppedRunExtracted_AndDeletesOnlyTheOnesItExtracts()
    {
        using var dir = new TempDir();
        var (obfuscated, release, second, par2) = await ObfuscatedReleaseAsync(dir);
        using var cts = new CancellationTokenSource();
        var stop = new OnReport<string>(s =>
        {
            if (s == "Extracting second.zip") cts.Cancel();
        });
        PostProcessCanceledException cancelled = await Assert.ThrowsAsync<PostProcessCanceledException>(() => Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [obfuscated, second, .. par2], DeleteArchivesAfterExtract = true }, stop, cts.Token));
        Assert.True(File.Exists(release), "nothing is deleted by a run that was stopped");

        // The queue followed the move and kept the archive extracted completely; post-processing runs again.
        PostProcessResult again = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [release, second, .. par2],
            DeleteArchivesAfterExtract = true,
            AlreadyExtracted = cancelled.Partial.ExtractedArchives,
        }, null, CancellationToken.None);

        Assert.True(again.Outcome == PostProcessOutcome.Success, again.Summary);
        Assert.Equal(new[] { second }, again.ExtractedArchives);
        Assert.False(File.Exists(second));
        Assert.Equal(new[] { "extra.bin", "movie.bin", "release.par2", "release.vol00+02.par2", "release.zip" }, dir.Names());
    }

    // ---- a job that holds other files than PAR2 files --------------------------------------------------------------------

    [Fact]
    public async Task NfoWithThePar2OfASet_NeitherRepairsNorExtractsTheSetsArchiveThatAnotherDownloadLeft()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("other.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("inside.txt", TestData.Random(10_000, 303)));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], dir.PathOf("other"), 1024, 4);
        TestData.Corrupt(zip, 3_000, 1); // another download's damaged copy
        byte[] before = File.ReadAllBytes(zip);
        string nfo = dir.Write("other.nfo", Encoding.ASCII.GetBytes("Release notes"));

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = [nfo, .. par2] }, null,
            CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Contains("1 file of the set not in this job", result.Summary, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(zip));
        Assert.False(File.Exists(dir.PathOf("other (1).zip")));
        Assert.False(File.Exists(dir.PathOf("inside.txt")));
    }

    // ---- archives extracted and deleted before --------------------------------------------------------------------------

    [Fact]
    public async Task FileExtractedAndDeletedBefore_IsNotRebuilt_WhileADamagedFileOfItsSetIs()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 4_000], 1024, recovery: 24);
        byte[] second = File.ReadAllBytes(data[1]);
        File.Delete(data[0]); // extracted, then deleted after the extraction
        TestData.Corrupt(data[1], 1_500, 1);

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [data[0], data[1], .. par2], AlreadyExtracted = [data[0]] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal("Repaired 1 block", result.Summary);
        Assert.Equal(second, File.ReadAllBytes(data[1]));
        Assert.False(File.Exists(data[0]), "the archive extracted and deleted before was rebuilt");
    }

    // ---- nested archives and what counts as extracted ---------------------------------------------------------------------

    [Fact]
    public async Task NestedArchiveThatFails_KeepsItsArchiveOutOfTheCompleteOnes_TheOtherArchiveIsIn()
    {
        using var dir = new TempDir();
        TestData.MakeZip(dir.PathOf("a.zip"), CompressionLevel.NoCompression, ("n.7z", TestData.Random(1_000, 304)), ("a.txt", TestData.Random(100, 305)));
        TestData.MakeZip(dir.PathOf("b.zip"), CompressionLevel.NoCompression, ("b.txt", TestData.Random(100, 306)));

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, new ExtractorTools(null, null), new ListLog(), null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("n.7z", result.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { dir.PathOf("a.zip"), dir.PathOf("b.zip") }, result.ArchiveFiles);
        Assert.Equal(new[] { dir.PathOf("b.zip") }, result.CompleteArchiveFiles);
        Assert.Equal(new[] { dir.PathOf("a.txt"), dir.PathOf("b.txt"), dir.PathOf("n.7z") }, result.CreatedFiles.Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NestedArchiveAnEarlierRunExtracted_IsNotExtractedAgain_ItsArchiveIsComplete()
    {
        using var dir = new TempDir();
        using var work = new TempDir();
        string inner = work.PathOf("inner.zip");
        TestData.MakeZip(inner, CompressionLevel.NoCompression, ("x.txt", TestData.Random(500, 307)));
        string outer = dir.PathOf("outer.zip");
        TestData.MakeZip(outer, CompressionLevel.NoCompression, ("inner.zip", File.ReadAllBytes(inner)), ("readme.txt", TestData.Random(100, 308)));
        ExtractResult first = await ArchiveExtractor.ExtractAsync(dir.Root, null, new ExtractorTools(null, null), new ListLog(), null, CancellationToken.None);
        Assert.True(first.Success, first.Message);
        Assert.Equal(new[] { outer, dir.PathOf("inner.zip") }, first.CompleteArchiveFiles);
        File.Delete(dir.PathOf("x.txt")); // deleted after the extraction

        // The earlier run's outer.zip did not count as done (say a third archive in it had failed); inner.zip did.
        var again = new ExtractResult();
        await ArchiveExtractor.ExtractAsync(again, dir.Root, [outer], null, [dir.PathOf("inner.zip")], new ExtractorTools(null, null), null,
            ExtractLimits.Default, new ListLog(), null, CancellationToken.None);

        Assert.True(again.Success, again.Message);
        Assert.Equal(new[] { outer }, again.ExtractedArchives);
        Assert.Equal(new[] { outer }, again.CompleteArchiveFiles);
        Assert.Empty(again.CreatedFiles);
        Assert.False(File.Exists(dir.PathOf("x.txt")));
        Assert.Equal(new[] { "inner.zip", "outer.zip", "readme.txt" }, dir.Names());
    }

    [Fact]
    public void FileAlreadyInPlaceWithTheSameContent_IsReportedAsPresent_NotAsMoved()
    {
        using var staging = new TempDir();
        using var destination = new TempDir();
        destination.Write("same.txt", [1, 2, 3]);
        staging.Write("same.txt", [1, 2, 3]);
        staging.Write("new.txt", [4]);
        var moved = new List<string>();
        var present = new List<string>();

        Assert.Null(ArchiveExtractor.MoveContents(staging.Root, destination.Root, moved, present));

        Assert.Equal(new[] { destination.PathOf("new.txt") }, moved);
        Assert.Equal(new[] { destination.PathOf("same.txt") }, present);
    }

    // ---- the temporary files a crashed repair left ------------------------------------------------------------------------

    [Fact]
    public async Task LeftoverRepairTemps_OfTheSetsFiles_AreRemoved_OthersAndOnesInUseAreNot()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 3_000], 1024, recovery: 2);
        Par2Set set = Par2Set.Load(par2);
        string[] targets = Par2Format.TargetPaths(set.Files, dir.Root);
        string[] removed =
        [
            dir.Write("file0.bin" + Par2Repairer.TempSuffix, new byte[20_000]),
            dir.Write("file0.bin (1)" + Par2Repairer.TempSuffix, []), // created, not sized yet
            dir.Write("file1.bin (12)" + Par2Repairer.TempSuffix, new byte[3_000]),
        ];
        string[] kept =
        [
            dir.Write("file1.bin" + Par2Repairer.TempSuffix, new byte[100]), // another length: not a repair's
            dir.Write("other.bin" + Par2Repairer.TempSuffix, new byte[20_000]), // not a file of the set
            dir.Write("file0.bin (x)" + Par2Repairer.TempSuffix, new byte[20_000]),
            dir.Write("file1.bin (2)" + Par2Repairer.TempSuffix, new byte[3_000]), // in use
        ];

        using (new FileStream(kept[^1], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Par2Repairer.RemoveLeftoverTemps(dir.Root, set.Files, targets);
        }

        Assert.All(removed, path => Assert.False(File.Exists(path), path));
        Assert.All(kept, path => Assert.True(File.Exists(path), path));
    }

    // ---- the free space an extraction run leaves -----------------------------------------------------------------------------

    [Fact]
    public void FreeSpaceToLeave_IsSetAtTheStartOfTheRun_NotArchiveByArchive()
    {
        long free = 100_000;
        ExtractLimits run = new ExtractLimits { FreeSpace = _ => free }.ForRun(Path.GetTempPath());
        free = 60_000; // the first archive took 40,000 bytes

        Assert.Equal(50_000, run.Floor(free));
        Assert.True(run.Fits(10_000, free));
        Assert.False(run.Fits(20_000, free)); // archive by archive, half of 60,000 would have been left: 30,000 to spare
        Assert.Same(run, run.ForRun(Path.GetTempPath()));
    }

    [Fact]
    public void UnrarListing_CoversEveryVolume() =>
        Assert.Equal(new[] { "lt", "-v", "-p-", "-c-", "--", "x.part1.rar" }, ArchiveExtractor.UnrarListArguments("x.part1.rar"));

    [Fact]
    public async Task ProgramThatEndedByItself_BeforeTheDiskCheckSaidStop_IsNotReportedAsStopped()
    {
        // cmd.exe ends with 3 at once; the program it started in the background keeps its output open for a few seconds,
        // so the run is still being waited for when the disk check (here: always "stop", once cmd.exe has ended) asks.
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        DateTime before = DateTime.Now.AddSeconds(-1); // process start times are recorded less precisely

        ToolRun run = await ExternalTools.RunAsync(cmd, ["/d", "/c", "start /b ping -n 4 127.0.0.1 >nul & exit 3"], Path.GetTempPath(), () =>
        {
            var waited = Stopwatch.StartNew();
            while (CmdStillRuns(before) && waited.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(20);
            return true;
        }, CancellationToken.None);

        Assert.False(run.Aborted);
        Assert.Equal(3, run.ExitCode);
    }

    /// <summary>
    /// Whether a cmd.exe started at or after <paramref name="startedSince"/> still runs. One that another test started
    /// counts too: waiting for it as well only takes a little longer.
    /// </summary>
    private static bool CmdStillRuns(DateTime startedSince)
    {
        Process[] processes = Process.GetProcessesByName("cmd");
        try
        {
            return processes.Any(process =>
            {
                try
                {
                    return !process.HasExited && process.StartTime >= startedSince;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    return false; // ended meanwhile, or another user's
                }
            });
        }
        finally
        {
            foreach (Process process in processes) process.Dispose();
        }
    }
}
