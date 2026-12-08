using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.PostProcess;
using Gleaner.DemoServer;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing edge cases: a disguised PAR2 file in a shared download folder, held-back volumes of one set while
/// another set is hopeless, a job removed with its files after PAR2 renamed one, a partial pick of a PAR2 set, an
/// extraction interrupted by a crash, and a zip handed to 7-Zip that declares more than the free space. Loopback server
/// only; temporary files under %TEMP%\gleaner-tests.
/// </summary>
public class PostProcessorEdgeCaseTests
{
    private const int Slice = 1024;

    private static PostProcessor Create(ListLog? log = null) => new(log ?? new ListLog(), () => new ExtractorTools(null, null));

    private static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    private static string Names(TempDir dir) => string.Join(", ", dir.Names());

    // ---- the PAR2 phase changes only the job's files --------------------------------------------------------------

    [Fact]
    public async Task DisguisedPar2InASingleFileJob_DoesNotReplaceAnUnrelatedFileOfTheSharedFolder()
    {
        using var downloads = new TempDir(); // DownloadFolder: single posts are saved flat here (SaveSingleFilesFlat)
        using var attacker = new TempDir();
        byte[] original = TestData.Random(100_000, 1);
        string tool = downloads.Write("tool.exe", original); // downloaded earlier, not part of the new job
        attacker.Write("tool.exe", TestData.Random(100_000, 666));
        IReadOnlyList<string> made = await Par2Creator.CreateAsync([attacker.PathOf("tool.exe")], attacker.PathOf("x"), 100_000, 1);
        // The new job is one harmless-looking single post whose bytes are a PAR2 volume (packets + 1 recovery slice).
        string cat = downloads.Write("cute-cat.jpg", File.ReadAllBytes(made[^1]));

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = downloads.Root, Files = [cat] }, null, CancellationToken.None);

        Assert.True(original.AsSpan().SequenceEqual(File.ReadAllBytes(tool)),
            $"tool.exe, which is not a file of this job, now holds the bytes the job's PAR2 data describes ({result.Outcome}: {result.Summary})");
    }

    [Fact]
    public async Task RenamingTheJobsCopyBack_DoesNotDeleteAnOlderFileOfThatNameThatIsNotAJobFile()
    {
        using var folder = new TempDir(); // shared by several downloads
        using var poster = new TempDir();
        byte[] older = TestData.Random(30_000, 2);
        byte[] newer = TestData.Random(30_000, 3);
        folder.Write("notes.pdf", older); // an earlier, unrelated notes.pdf
        poster.Write("notes.pdf", newer);
        IReadOnlyList<string> made = await Par2Creator.CreateAsync([poster.PathOf("notes.pdf")], poster.PathOf("notes"), Slice, 2);
        // The new job saved its notes.pdf as "notes (1).pdf" (the name was taken), next to its PAR2 files.
        var files = new List<string> { folder.Write("notes (1).pdf", newer) };
        foreach (string p in made) files.Add(folder.Write(Path.GetFileName(p), File.ReadAllBytes(p)));

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = folder.Root, Files = files }, null, CancellationToken.None);

        bool olderKept = Directory.GetFiles(folder.Root).Any(p => File.ReadAllBytes(p).AsSpan().SequenceEqual(older));
        Assert.True(olderKept,
            $"the older notes.pdf (not a file of this job) is gone ({result.Outcome}: {result.Summary}); folder: [{Names(folder)}]");
    }

    // ---- held-back volumes are counted per set ---------------------------------------------------------------------

    [Fact]
    public async Task ASetItsOwnHeldBackVolumesCanRepair_IsNotGivenUpBecauseAnotherSetIsHopeless()
    {
        using var dir = new TempDir();
        using var server = new TempDir(); // held-back volumes
        string a = dir.Write("a.bin", TestData.Random(20_000, 4));
        string b = dir.Write("b.bin", TestData.Random(20_000, 5));
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([a], dir.PathOf("a"), Slice, 7, volumes: 3); // 1 + 2 + 4 blocks
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([b], dir.PathOf("b"), Slice, 4, volumes: 2); // 1 + 3 blocks
        int onServer = 0;
        foreach (string volume in setA.Skip(1).Concat(setB.Skip(1)))
        {
            onServer += PostProcessor.RecoveryBlocksFromName(Path.GetFileName(volume));
            File.Move(volume, server.PathOf(Path.GetFileName(volume)));
        }
        Assert.Equal(11, onServer); // 7 of set a, 4 of set b
        foreach (int k in new[] { 0, 5, 10 }) TestData.Corrupt(a, (k * Slice) + 7, 1); // a.bin: 3 bad blocks
        for (int k = 0; k < 11; k++) TestData.Corrupt(b, (k * Slice) + 7, 1); // b.bin: 11 bad blocks, more than set b has

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [a, b, setA[0], setB[0]],
            RecoveryBlocksOnServer = onServer,
        }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.NeedRecoveryBlocks,
            $"set a needs 3 of the 11 recovery blocks still on the server, yet none is fetched: {result.Outcome}: {result.Summary}");
    }

    // ---- names PAR2 restored reach the queue -------------------------------------------------------------------------

    [Fact]
    public async Task RemoveAndDeleteFiles_AlsoDeletesTheFileThatPar2RenamedBack()
    {
        using var temp = new TempDir();
        const string Group = "alt.binaries.test.obfuscated";
        byte[] movie = TestData.Random(120_000, 808);
        string source = temp.Write(Path.Combine("poster", "movie.mkv"), movie);
        IReadOnlyList<string> made = await Par2Creator.CreateAsync([source], Path.Combine(temp.Root, "poster", "movie"), 4096, 0);

        await using var server = new DemoNntpServer([new DemoGroup(Group)]);
        server.Start();
        // An obfuscated post: the data under a random name; the PAR2 index knows the real one.
        DownloadFile data = Post(server, Group, "a8f3e1c9.bin", movie, parts: 3);
        DownloadFile index = Post(server, Group, "movie.par2", File.ReadAllBytes(made[0]), parts: 1);

        var log = new ListLog();
        var settings = new AppSettings { DownloadFolder = Path.Combine(temp.Root, "downloads") };
        settings.Servers.Add(new ServerConfig
        {
            Name = "main", Host = "127.0.0.1", Port = server.Port, UseSsl = false, Connections = 2, TimeoutSeconds = 10,
        });
        await using var pools = new ServerPoolRegistry(log);
        await using var manager = new DownloadManager(settings, pools, null, Create(log), log);
        manager.Tuning.FreeSpace = static _ => 1L << 40;
        manager.Start();
        string folder = Path.Combine(temp.Root, "jobs", "obfuscated");

        DownloadJob job = manager.Enqueue("obfuscated", [data, index], folder);
        DownloadJobSnapshot done = await WaitForJobAsync(manager, job.Id, j => j.IsFinished, log);
        string real = Path.Combine(folder, "movie.mkv");
        Assert.True(done.Status == JobStatus.Completed && File.Exists(real), $"{done.Status}: {done.Message}");
        string? recorded = done.Files[0].OutputPath;

        manager.RemoveJob(job.Id, deleteFiles: true);
        await WaitUntilAsync(() => !File.Exists(Path.Combine(folder, "movie.par2")), log);
        await Task.Delay(300); // the clean-up ends with the job folder, which is not empty

        Assert.False(File.Exists(real),
            $"\"Remove and Delete Files\" left movie.mkv ({movie.Length:N0} bytes) behind; the queue still records " +
            $"{Path.GetFileName(recorded)} (exists: {File.Exists(recorded)}), its name before PAR2 renamed it (job message: {done.Message})");
    }

    private static DownloadFile Post(DemoNntpServer server, string group, string name, byte[] data, int parts)
    {
        uint crc = Crc32.Compute(data);
        var segments = new List<DownloadSegment>(parts);
        for (int p = 0; p < parts; p++)
        {
            int start = (int)((long)data.Length * p / parts);
            int end = (int)((long)data.Length * (p + 1) / parts);
            byte[] body = parts == 1
                ? YEnc.Encode(data, name, data.Length, 1, 1, 0)
                : YEnc.Encode(data.AsSpan(start, end - start), name, data.Length, p + 1, parts, start, 128, crc);
            string id = $"post.{name}.{p + 1}.{Guid.NewGuid():N}@test.invalid";
            server.AddArticle(group, new DemoArticle
            {
                MessageId = id,
                Subject = $"\"{name}\" yEnc ({p + 1}/{parts})",
                From = "poster@example.invalid",
                DateUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Body = body,
            });
            segments.Add(new DownloadSegment { Number = p + 1, Bytes = body.Length, MessageId = id });
        }
        return new DownloadFile
        {
            Subject = $"\"{name}\" yEnc (1/{parts})",
            Poster = "poster@example.invalid",
            Groups = [group],
            FileName = name,
            Segments = segments,
        };
    }

    private static async Task<DownloadJobSnapshot> WaitForJobAsync(DownloadManager manager, Guid id, Func<DownloadJobSnapshot, bool> condition,
        ListLog log)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            DownloadJobSnapshot? job = manager.GetSnapshot().FirstOrDefault(j => j.Id == id);
            if (job is not null && condition(job)) return job;
            if (watch.ElapsedMilliseconds > 30_000)
                throw new TimeoutException($"job: {job?.Status} {job?.Message}{Environment.NewLine}{log.Text}");
            await Task.Delay(10);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, ListLog log)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > 30_000) throw new TimeoutException(log.Text);
            await Task.Delay(10);
        }
    }

    // ---- a partial pick of a PAR2 set ----------------------------------------------------------------------------------

    /// <summary>
    /// Set "pics" (two zips, one PAR2 set) of which only pics.e01.zip was picked: the job has e01 and the index (added by
    /// AutoAddPar2ForSets); the volumes are held back on the server; pics.e02.zip was never downloaded.
    /// </summary>
    private static async Task<(string E01, string E02, string Index, List<string> HeldBack, int OnServer)> PickOneOfPicsAsync(
        TempDir dir, TempDir server, int recovery)
    {
        string e01 = dir.PathOf("pics.e01.zip");
        string e02 = dir.PathOf("pics.e02.zip");
        TestData.MakeZip(e01, CompressionLevel.NoCompression, ("episode1.txt", TestData.Random(30_000, 11)));
        TestData.MakeZip(e02, CompressionLevel.NoCompression, ("episode2.txt", TestData.Random(30_000, 12)));
        IReadOnlyList<string> made = await Par2Creator.CreateAsync([e01, e02], dir.PathOf("pics"), 4096, recovery, volumes: 2);
        var held = new List<string>();
        int onServer = 0;
        foreach (string volume in made.Skip(1))
        {
            onServer += PostProcessor.RecoveryBlocksFromName(Path.GetFileName(volume));
            string moved = server.PathOf(Path.GetFileName(volume));
            File.Move(volume, moved);
            held.Add(moved);
        }
        File.Delete(e02);
        return (e01, e02, made[0], held, onServer);
    }

    [Fact]
    public async Task PickingOneFileOfAPar2Set_ExtractsIt_WhenTheVolumesCouldNotRebuildTheOthers()
    {
        using var dir = new TempDir();
        using var server = new TempDir();
        var (e01, _, index, _, onServer) = await PickOneOfPicsAsync(dir, server, recovery: 4);

        PostProcessResult result = await Create().ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [e01, index], RecoveryBlocksOnServer = onServer }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success && File.Exists(dir.PathOf("episode1.txt")),
            $"the intact pics.e01.zip that was picked is not extracted: {result.Outcome}: {result.Summary}; folder: [{Names(dir)}]");
    }

    [Fact]
    public async Task PickingOneFileOfAPar2Set_DoesNotFetchVolumesToRebuildTheFilesThatWereNotPicked()
    {
        using var dir = new TempDir();
        using var server = new TempDir();
        var (e01, e02, index, held, onServer) = await PickOneOfPicsAsync(dir, server, recovery: 12);
        PostProcessor processor = Create();

        PostProcessResult first = await processor.ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [e01, index], RecoveryBlocksOnServer = onServer }, null, CancellationToken.None);
        PostProcessResult? second = null;
        if (first.Outcome == PostProcessOutcome.NeedRecoveryBlocks)
        {
            // What the download manager does next: download the held-back volumes and run the job again.
            var files = new List<string> { e01, index };
            foreach (string volume in held)
            {
                string back = dir.PathOf(Path.GetFileName(volume));
                File.Move(volume, back);
                files.Add(back);
            }
            second = await processor.ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = files }, null, CancellationToken.None);
        }

        Assert.True(first.Outcome != PostProcessOutcome.NeedRecoveryBlocks && !File.Exists(e02),
            $"first run: {first.Outcome} ({first.AdditionalBlocksNeeded} blocks): {first.Summary}; after the volumes: {second?.Outcome}: " +
            $"{second?.Summary}; folder: [{Names(dir)}]");
    }

    // ---- an extraction interrupted by a crash ------------------------------------------------------------------------

    private const string LeftoverStaging = "_gleaner-unpack-0badf00d";

    [Fact]
    public async Task PostProcessingAgainAfterACrash_RemovesThePrivateFolderTheCrashLeftBehind()
    {
        using var dir = new TempDir();
        byte[] movie = TestData.Random(60_000, 21);
        string zip = dir.PathOf("movie.zip");
        TestData.MakeZip(zip, ("movie.mkv", movie), ("info.nfo", "release notes"u8.ToArray()));
        // The process died while extracting: the private folder of that run still holds a partial result.
        string leftover = Path.Combine(dir.Root, LeftoverStaging);
        Directory.CreateDirectory(leftover);
        File.WriteAllBytes(Path.Combine(leftover, "movie.mkv"), movie[..20_000]);

        // After the restart the job is post-processed again (PostProcessed is still false).
        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = [zip] }, null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        string[] staging = Directory.GetDirectories(dir.Root, "_gleaner-unpack-*").Select(d => Path.GetFileName(d)).ToArray();
        Assert.True(staging.Length == 0, $"left behind for good: [{string.Join(", ", staging)}]");
    }

    [Fact]
    public async Task PostProcessingAgainAfterACrashDuringTheMove_DoesNotDuplicateTheFilesAlreadyMoved()
    {
        using var dir = new TempDir();
        byte[] movie = TestData.Random(60_000, 22);
        byte[] nfo = "release notes"u8.ToArray();
        string zip = dir.PathOf("movie.zip");
        TestData.MakeZip(zip, ("movie.mkv", movie), ("info.nfo", nfo));
        // The process died while moving the result out of its private folder: movie.mkv was already in place.
        dir.Write("movie.mkv", movie);
        string leftover = Path.Combine(dir.Root, LeftoverStaging);
        Directory.CreateDirectory(leftover);
        File.WriteAllBytes(Path.Combine(leftover, "info.nfo"), nfo);

        PostProcessResult result = await Create().ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = [zip] }, null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.True(!File.Exists(dir.PathOf("movie (1).mkv")), $"the movie is in the folder twice: [{Names(dir)}]");
    }

    // ---- archives handed to 7-Zip or UnRAR are checked against the free space ---------------------------------------

    private const long DeclaredEntrySize = 0xFFFF_FFF0L;

    [Fact]
    public async Task ZipHandedToSevenZip_IsCheckedAgainstTheFreeSpaceLikeANativeZip()
    {
        using var dir = new TempDir();
        const int Entries = 2600; // declares about 11 TB
        long free = new DriveInfo(Path.GetPathRoot(dir.Root)!).AvailableFreeSpace;
        Assert.True((Entries - 1) * DeclaredEntrySize > free, "precondition: the archive must declare more than the free space");
        // Stand-in for 7-Zip that extracts nothing and exits with 0 (cmd.exe ignores the 7-Zip arguments).
        var tools = new ExtractorTools(System32("cmd.exe"), null);

        string native = dir.PathOf("native.zip");
        MakeOversizedZip(native, Entries, lastEntryLzma: false);
        ExtractResult refused = await ArchiveExtractor.ExtractAsync(dir.Root, [native], tools, new ListLog(), null, CancellationToken.None);
        Assert.False(refused.Success, refused.Message);
        Assert.Contains("not enough disk space", refused.Message, StringComparison.Ordinal);

        // The same archive with one entry System.IO.Compression cannot decode goes to 7-Zip.
        string bomb = dir.PathOf("bomb.zip");
        MakeOversizedZip(bomb, Entries, lastEntryLzma: true);
        var log = new ListLog();
        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, [bomb], tools, log, null, CancellationToken.None);

        Assert.False(result.Success,
            $"an archive declaring {(Entries - 1) * DeclaredEntrySize:N0} bytes ({free:N0} free) was handed to 7-Zip unchecked: {result.Message}");
    }

    /// <summary>
    /// A zip whose entries declare 0xFFFFFFF0 bytes each (one zero byte deflated); with <paramref name="lastEntryLzma"/> the
    /// last entry says LZMA (method 14), which System.IO.Compression cannot decode.
    /// </summary>
    private static void MakeOversizedZip(string path, int entries, bool lastEntryLzma)
    {
        using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            for (int i = 0; i < entries; i++)
            {
                using Stream s = zip.CreateEntry($"part{i:D5}.bin", CompressionLevel.Optimal).Open();
                s.WriteByte(0);
            }
        }
        byte[] bytes = File.ReadAllBytes(path);
        int eocd = bytes.Length - 22;
        Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(eocd)));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(eocd + 10));
        int at = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(eocd + 16));
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(0x02014b50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)));
            int local = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 42));
            Assert.Equal(0x04034b50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(local)));
            if (lastEntryLzma && i == count - 1)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at + 10), 14);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(local + 8), 14);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 24), (uint)DeclaredEntrySize);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(local + 22), (uint)DeclaredEntrySize);
            }
            at += 46 + BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 28)) + BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 30))
                + BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 32));
        }
        File.WriteAllBytes(path, bytes);
    }
}
