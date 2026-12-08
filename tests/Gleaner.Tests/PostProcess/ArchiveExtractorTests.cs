using System.Diagnostics;
using System.IO.Compression;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class ArchiveExtractorTests
{
    private static readonly ExtractorTools NoTools = new(null, null);

    private static Task<ExtractResult> Extract(TempDir dir, IReadOnlyCollection<string>? jobFiles = null, ListLog? log = null) =>
        ArchiveExtractor.ExtractAsync(dir.Root, jobFiles, NoTools, log ?? new ListLog(), null, CancellationToken.None);

    /// <summary>Folder names directly inside the folder, sorted (a leftover private extraction folder would show here).</summary>
    private static string[] SubFolders(TempDir dir) =>
        Directory.GetDirectories(dir.Root).Select(d => Path.GetFileName(d)).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    [Fact]
    public async Task Zip_IsExtractedInPlace_WithFolders()
    {
        using var dir = new TempDir();
        byte[] movie = TestData.Random(150_000, 1);
        byte[] text = "hello"u8.ToArray();
        string zip = dir.PathOf("pack.zip");
        TestData.MakeZip(zip, ("movie.mkv", movie), ("docs/readme.txt", text), ("docs/empty/", []), ("./dot/ok.txt", [8]));
        var status = new Collect<string>();

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, NoTools, new ListLog(), status, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.False(result.NothingToExtract);
        Assert.False(result.PasswordRequired);
        Assert.Equal(new[] { zip }, result.ExtractedArchives);
        Assert.Equal(new[] { zip }, result.ArchiveFiles);
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
        Assert.Equal(text, File.ReadAllBytes(dir.PathOf(Path.Combine("docs", "readme.txt"))));
        Assert.True(Directory.Exists(dir.PathOf(Path.Combine("docs", "empty"))));
        Assert.Equal(new byte[] { 8 }, File.ReadAllBytes(dir.PathOf(Path.Combine("dot", "ok.txt"))));
        Assert.Equal(new[] { "movie.mkv", "pack.zip" }, dir.Names());
        Assert.Equal(new[] { "docs", "dot" }, SubFolders(dir));
        Assert.Contains(status.Values, s => s.Contains("pack.zip", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("sub/../../evil.txt")]
    [InlineData("good/../fine.txt")]
    [InlineData("/abs.txt")]
    [InlineData("C:/drive.txt")]
    [InlineData("\\\\server\\share\\unc.txt")]
    [InlineData("ads.txt:stream")]
    public async Task ZipSlipEntry_RefusesTheWholeArchive_AndNothingIsWritten(string hostile)
    {
        using var outer = new TempDir();
        string folder = Path.Combine(outer.Root, "job");
        Directory.CreateDirectory(folder);
        string zip = Path.Combine(folder, "evil.zip");
        TestData.MakeZip(zip, ("./good/ok.txt", [8]), (hostile, [5]));

        ExtractResult result = await ArchiveExtractor.ExtractAsync(folder, null, NoTools, new ListLog(), null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("unsafe", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(result.ArchiveFiles);
        Assert.Equal(new[] { folder }, Directory.GetFileSystemEntries(outer.Root));
        Assert.Equal(new[] { zip }, Directory.GetFileSystemEntries(folder));
        Assert.False(File.Exists(@"C:\drive.txt") && File.ReadAllBytes(@"C:\drive.txt") is [5]);
    }

    [Theory]
    [InlineData("a/b/c.txt", true)]
    [InlineData("./a.txt", true)]
    [InlineData("a\\b.txt", true)]
    [InlineData("CON.txt", true)]
    [InlineData("../a.txt", false)]
    [InlineData("a/../../b.txt", false)]
    [InlineData("a/../b.txt", false)]
    [InlineData("/a.txt", false)]
    [InlineData("\\a.txt", false)]
    [InlineData("C:a.txt", false)]
    [InlineData("C:/a.txt", false)]
    [InlineData("a.txt:hidden", false)]
    [InlineData("...", false)]
    [InlineData("", false)]
    [InlineData("/", false)]
    public void SafeRelativePath_AcceptsOnlyPlainRelativeNames(string entry, bool safe)
    {
        string? relative = ArchiveExtractor.SafeRelativePath(entry);
        Assert.Equal(safe, relative is not null);
        if (relative is not null)
        {
            Assert.False(Path.IsPathRooted(relative));
            Assert.DoesNotContain("..", relative.Split(Path.DirectorySeparatorChar));
        }
    }

    [Fact]
    public async Task EncryptedZip_ReportsPasswordRequired_AndWritesNothing()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("secret.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("a.txt", TestData.Random(100, 1)));
        TestData.MarkZipEncrypted(zip);

        ExtractResult result = await Extract(dir);

        Assert.False(result.Success);
        Assert.True(result.PasswordRequired);
        Assert.Contains("password", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { "secret.zip" }, dir.Names());
        Assert.Empty(SubFolders(dir));
        Assert.Empty(result.ArchiveFiles);
    }

    [Fact]
    public async Task ExistingFiles_AreNeverOverwritten()
    {
        using var dir = new TempDir();
        byte[] mine = "my own file"u8.ToArray();
        dir.Write("a.txt", mine);
        byte[] packed = TestData.Random(500, 2);
        TestData.MakeZip(dir.PathOf("pack.zip"), ("a.txt", packed));

        ExtractResult result = await Extract(dir);

        Assert.True(result.Success, result.Message);
        Assert.Equal(mine, File.ReadAllBytes(dir.PathOf("a.txt")));
        Assert.Equal(packed, File.ReadAllBytes(dir.PathOf("a (1).txt")));
        Assert.Empty(SubFolders(dir));
    }

    [Fact]
    public async Task ExtractedFolders_AreMergedIntoExistingOnes_ButNeverIntoALink()
    {
        using var outside = new TempDir();
        using var dir = new TempDir();
        byte[] mine = "mine"u8.ToArray();
        dir.Write(Path.Combine("docs", "readme.txt"), mine);
        dir.Write("data", mine); // a file where the archive has a folder
        TestData.MakeJunction(dir.PathOf("linked"), outside.Root);
        TestData.MakeZip(dir.PathOf("pack.zip"),
            ("docs/readme.txt", [1]), ("docs/new.txt", [2]), ("data/inner.txt", [3]), ("linked/escape.txt", [4]));

        ExtractResult result = await Extract(dir);

        Assert.True(result.Success, result.Message);
        Assert.Equal(mine, File.ReadAllBytes(dir.PathOf(Path.Combine("docs", "readme.txt"))));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(dir.PathOf(Path.Combine("docs", "readme (1).txt"))));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(dir.PathOf(Path.Combine("docs", "new.txt"))));
        Assert.Equal(mine, File.ReadAllBytes(dir.PathOf("data")));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(dir.PathOf(Path.Combine("data (1)", "inner.txt"))));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(dir.PathOf(Path.Combine("linked (1)", "escape.txt"))));
        Assert.Empty(Directory.GetFileSystemEntries(outside.Root));
        Assert.Equal(new[] { "data (1)", "docs", "linked", "linked (1)" }, SubFolders(dir));
    }

    [Fact]
    public void MoveContents_TakesHiddenAndReadOnlyFiles_AndLeavesLinksBehind()
    {
        using var outside = new TempDir();
        using var staging = new TempDir();
        using var destination = new TempDir();
        outside.Write("victim.txt", [9]);
        string hidden = staging.Write(".hidden", [1]);
        File.SetAttributes(hidden, FileAttributes.Hidden);
        string readOnly = staging.Write(Path.Combine("sub", "deep", "ro.txt"), [2]);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        Directory.CreateDirectory(staging.PathOf(Path.Combine("sub", "empty")));
        TestData.MakeJunction(staging.PathOf("link"), outside.Root);
        var moved = new List<string>();

        string? error = ArchiveExtractor.MoveContents(staging.Root, destination.Root, moved);

        string movedReadOnly = destination.PathOf(Path.Combine("sub", "deep", "ro.txt"));
        try
        {
            Assert.Null(error);
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(destination.PathOf(".hidden")));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(movedReadOnly));
            Assert.True(Directory.Exists(destination.PathOf(Path.Combine("sub", "empty"))));
            Assert.False(Directory.Exists(destination.PathOf("link")));
            Assert.Equal(new[] { destination.PathOf(".hidden"), movedReadOnly }.Order(StringComparer.Ordinal), moved.Order(StringComparer.Ordinal));
            var files = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            Assert.Empty(Directory.GetFiles(staging.Root, "*", files));
            Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(outside.PathOf("victim.txt")));
        }
        finally
        {
            if (File.Exists(movedReadOnly)) File.SetAttributes(movedReadOnly, FileAttributes.Normal);
            if (File.Exists(readOnly)) File.SetAttributes(readOnly, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task CorruptZipEntry_FailsAndLeavesNothingBehind_SoARetryKeepsTheNames()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("bad.zip");
        byte[] data = TestData.Random(5000, 3);
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("ok.txt", "fine"u8.ToArray()), ("data.bin", data));
        byte[] good = File.ReadAllBytes(zip);
        byte[] bad = (byte[])good.Clone();
        int header = bad.AsSpan().IndexOf("data.bin"u8) - 30; // local header of the second entry
        int nameLength = BitConverter.ToUInt16(bad, header + 26);
        int extraLength = BitConverter.ToUInt16(bad, header + 28);
        bad[header + 30 + nameLength + extraLength + 1000] ^= 0xFF;
        File.WriteAllBytes(zip, bad);

        ExtractResult result = await Extract(dir);

        Assert.False(result.Success);
        Assert.Contains("data.bin", result.Message, StringComparison.Ordinal);
        // "ok.txt" was extracted before the failure, but a failed extraction leaves nothing behind.
        Assert.Equal(new[] { "bad.zip" }, dir.Names());
        Assert.Empty(SubFolders(dir));

        // Once the archive is repaired, a retry gives the original names (no "ok (1).txt" beside a leftover).
        File.WriteAllBytes(zip, good);
        ExtractResult retry = await Extract(dir);
        Assert.True(retry.Success, retry.Message);
        Assert.Equal(new[] { "bad.zip", "data.bin", "ok.txt" }, dir.Names());
        Assert.Equal(data, File.ReadAllBytes(dir.PathOf("data.bin")));
    }

    [Fact]
    public async Task Cancellation_LeavesNothingBehind()
    {
        using var dir = new TempDir();
        TestData.MakeZip(dir.PathOf("big.zip"), ("a.bin", TestData.Random(100_000, 7)));
        using var cts = new CancellationTokenSource();
        var status = new OnReport<string>(_ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveExtractor.ExtractAsync(dir.Root, null, NoTools, new ListLog(), status, cts.Token));

        Assert.Equal(new[] { "big.zip" }, dir.Names());
        Assert.Empty(SubFolders(dir));
    }

    [Fact]
    public async Task UnsupportedCompression_WithoutSevenZip_FailsBeforeWriting()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("lzma.zip");
        TestData.MakeZip(zip, ("x.bin", TestData.Random(1000, 4)));
        TestData.SetZipMethod(zip, 14);

        ExtractResult result = await Extract(dir);

        Assert.False(result.Success);
        Assert.False(result.PasswordRequired);
        Assert.Equal(new[] { "lzma.zip" }, dir.Names());
        Assert.Empty(SubFolders(dir));
    }

    [Fact]
    public async Task NotAZip_IsReportedNotThrown()
    {
        using var dir = new TempDir();
        dir.Write("fake.zip", TestData.Random(3000, 5));
        ExtractResult result = await Extract(dir);
        Assert.False(result.Success);
        Assert.Contains("fake.zip", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedArchive_IsExtractedOneLevelDeep()
    {
        using var dir = new TempDir();
        using var work = new TempDir();
        byte[] deep = TestData.Random(2000, 6);
        string deepest = work.PathOf("deepest.zip");
        TestData.MakeZip(deepest, ("never.txt", [1, 2, 3]));
        string inner = work.PathOf("inner.zip");
        TestData.MakeZip(inner, ("deep.bin", deep), ("deepest.zip", File.ReadAllBytes(deepest)));
        TestData.MakeZip(dir.PathOf("outer.zip"), ("inner.zip", File.ReadAllBytes(inner)));

        ExtractResult result = await Extract(dir);

        Assert.True(result.Success, result.Message);
        Assert.Equal(deep, File.ReadAllBytes(dir.PathOf("deep.bin")));
        Assert.Equal(2, result.ExtractedArchives.Count);
        Assert.Equal(new[] { dir.PathOf("outer.zip"), dir.PathOf("inner.zip") }, result.ArchiveFiles);
        Assert.True(File.Exists(dir.PathOf("deepest.zip")));
        Assert.False(File.Exists(dir.PathOf("never.txt")));
        Assert.Empty(SubFolders(dir));
    }

    [Fact]
    public async Task ArchivesAppearingDuringExtraction_AreNotTakenForNestedOnes()
    {
        using var dir = new TempDir();
        TestData.MakeZip(dir.PathOf("mine.zip"), ("mine.txt", [1]));
        // Another download finishes an archive in the same folder while this one is being extracted.
        var status = new OnReport<string>(s =>
        {
            if (s.Contains("mine.zip", StringComparison.Ordinal)) TestData.MakeZip(dir.PathOf("late.zip"), ("late.txt", [2]));
        });

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, [dir.PathOf("mine.zip")], NoTools, new ListLog(), status,
            CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { dir.PathOf("mine.zip") }, result.ArchiveFiles);
        Assert.True(File.Exists(dir.PathOf("mine.txt")));
        Assert.True(File.Exists(dir.PathOf("late.zip")));
        Assert.False(File.Exists(dir.PathOf("late.txt")));
    }

    [Fact]
    public async Task ManyNestedArchives_AreLeftForTheUser()
    {
        using var dir = new TempDir();
        using var work = new TempDir();
        TestData.MakeZip(work.PathOf("small.zip"), ("x.txt", [1]));
        byte[] small = File.ReadAllBytes(work.PathOf("small.zip"));
        TestData.MakeZip(dir.PathOf("collection.zip"), Enumerable.Range(0, 101).Select(i => ($"inner{i:D3}.zip", small)).ToArray());
        var log = new ListLog();

        ExtractResult result = await Extract(dir, log: log);

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { dir.PathOf("collection.zip") }, result.ExtractedArchives);
        Assert.Equal(102, dir.Names().Length);
        Assert.False(File.Exists(dir.PathOf("x.txt")));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("left as they are", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JobFiles_RestrictWhichArchivesAreExtracted()
    {
        using var dir = new TempDir();
        TestData.MakeZip(dir.PathOf("mine.zip"), ("mine.txt", [1]));
        TestData.MakeZip(dir.PathOf("other.zip"), ("other.txt", [2]));

        ExtractResult result = await Extract(dir, [dir.PathOf("mine.zip"), dir.PathOf("mine.par2")]);

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(dir.PathOf("mine.txt")));
        Assert.False(File.Exists(dir.PathOf("other.txt")));

        ExtractResult none = await Extract(dir, [dir.PathOf("readme.nfo")]);
        Assert.True(none.Success);
        Assert.True(none.NothingToExtract);
    }

    [Fact]
    public async Task WithoutTools_RarAnd7zFailWithAClearMessage_ButZipStillWorks()
    {
        using var dir = new TempDir();
        dir.Write("movie.part1.rar", TestData.Random(100, 1));
        dir.Write("movie.part2.rar", TestData.Random(100, 2));
        dir.Write("backup.7z", TestData.Random(100, 3));
        TestData.MakeZip(dir.PathOf("extras.zip"), ("extra.txt", [42]));

        ExtractResult result = await Extract(dir);

        Assert.False(result.Success);
        Assert.Contains("movie.part1.rar", result.Message, StringComparison.Ordinal);
        Assert.Contains("7-Zip", result.Message, StringComparison.Ordinal);
        Assert.Contains("backup.7z", result.Message, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(dir.PathOf("extra.txt")));
        Assert.Equal(new[] { dir.PathOf("extras.zip") }, result.ExtractedArchives);
    }

    [Fact]
    public async Task WithoutTools_TheMessageNamesTheToolPathsThatAreIgnored()
    {
        using var dir = new TempDir();
        string rar = dir.Write("movie.rar", TestData.Random(100, 1));
        string sevenZ = dir.Write("backup.7z", TestData.Random(100, 3));
        var both = new ExtractorTools(null, null) { IgnoredSevenZipPath = @"tools\7z.exe", IgnoredUnrarPath = "UnRAR.exe" };
        var unrarOnly = new ExtractorTools(null, null) { IgnoredUnrarPath = "UnRAR.exe" };

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, both, new ListLog(), null, CancellationToken.None);
        ExtractResult rarResult = await ArchiveExtractor.ExtractAsync(dir.Root, [rar], unrarOnly, new ListLog(), null, CancellationToken.None);
        ExtractResult sevenZResult = await ArchiveExtractor.ExtractAsync(dir.Root, [sevenZ], unrarOnly, new ListLog(), null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("movie.rar: no RAR extractor found (the 7-Zip path \"tools\\7z.exe\" and the UnRAR path \"UnRAR.exe\" in the "
            + "settings are ignored because they are not full paths; enter full paths or install 7-Zip)", result.Message, StringComparison.Ordinal);
        Assert.Contains("backup.7z: 7-Zip is required for this archive (the 7-Zip path \"tools\\7z.exe\" in the settings is ignored "
            + "because it is not a full path; enter a full path or install 7-Zip)", result.Message, StringComparison.Ordinal);
        Assert.Equal("movie.rar: no RAR extractor found (the UnRAR path \"UnRAR.exe\" in the settings is ignored because it is not a "
            + "full path; enter a full path or install 7-Zip)", rarResult.Message);
        // UnRAR cannot read 7z archives: its path is not named.
        Assert.Equal("backup.7z: 7-Zip is required for this archive (install it or set its path in the settings)", sevenZResult.Message);
    }

    [Fact]
    public async Task EmptyFolder_HasNothingToExtract_AndMissingFolderFails()
    {
        using var dir = new TempDir();
        dir.Write("readme.txt", [1]);
        ExtractResult result = await ArchiveExtractor.ExtractAllAsync(dir.Root, new AppSettings { SevenZipPath = dir.PathOf("none.exe") }, new ListLog());
        Assert.True(result.Success);
        Assert.True(result.NothingToExtract);

        ExtractResult missing = await Extract(dir, null);
        Assert.True(missing.NothingToExtract);
        ExtractResult noFolder = await ArchiveExtractor.ExtractAsync(dir.PathOf("gone"), null, NoTools, new ListLog(), null, CancellationToken.None);
        Assert.False(noFolder.Success);
    }

    [Fact]
    public void FirstVolumes_AreDetected()
    {
        string folder = @"C:\dl\job";
        string[] names =
        [
            "a.part1.rar", "a.part2.rar", "a.part3.rar",
            "b.part01.rar", "b.part02.rar",
            "c.part001.rar",
            "d.part2.rar", "d.part3.rar",
            "e.rar", "e.r00", "e.r01", "e.s00",
            "f.7z",
            "g.7z.001", "g.7z.002",
            "h.7z.002",
            "i.zip",
            "j.zip", "j.z01", "j.z02",
            "K.PART1.RAR", "K.PART2.RAR",
            "show.s01e02.part01.rar", "show.s01e02.part02.rar",
            "readme.txt", "x.par2", "x.vol00+01.par2", "y.r00",
        ];

        List<ArchiveSet> sets = ArchiveExtractor.FindArchives(names.Select(n => Path.Combine(folder, n)));
        var byFirst = sets.ToDictionary(s => Path.GetFileName(s.FirstVolume), StringComparer.OrdinalIgnoreCase);

        Assert.Equal(
            new[] { "a.part1.rar", "b.part01.rar", "c.part001.rar", "e.rar", "f.7z", "g.7z.001", "i.zip", "j.zip", "K.PART1.RAR", "show.s01e02.part01.rar" }
                .Order(StringComparer.OrdinalIgnoreCase),
            byFirst.Keys.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(new[] { "a.part1.rar", "a.part2.rar", "a.part3.rar" }, byFirst["a.part1.rar"].Volumes.Select(v => Path.GetFileName(v)));
        Assert.Equal(ArchiveKind.Rar, byFirst["e.rar"].Kind);
        Assert.Equal(new[] { "e.rar", "e.r00", "e.r01", "e.s00" }, byFirst["e.rar"].Volumes.Select(v => Path.GetFileName(v)));
        Assert.Equal(ArchiveKind.SevenZip, byFirst["g.7z.001"].Kind);
        Assert.Equal(2, byFirst["g.7z.001"].Volumes.Count);
        Assert.False(byFirst["i.zip"].SplitZip);
        Assert.True(byFirst["j.zip"].SplitZip);
        Assert.Equal(3, byFirst["j.zip"].Volumes.Count);
        Assert.Equal(2, byFirst["show.s01e02.part01.rar"].Volumes.Count);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void FirstVolumes_AreFoundInLinearTime()
    {
        var names = new List<string>();
        for (int i = 0; i < 20_000; i++)
        {
            names.Add($@"C:\dl\many\n{i:D5}.part1.rar");
            names.Add($@"C:\dl\many\n{i:D5}.part2.rar");
        }
        var watch = Stopwatch.StartNew();

        List<ArchiveSet> sets = ArchiveExtractor.FindArchives(names);

        watch.Stop();
        Assert.Equal(20_000, sets.Count);
        Assert.All(sets, s => Assert.Equal(new[] { s.FirstVolume, s.FirstVolume.Replace(".part1.", ".part2.", StringComparison.Ordinal) }, s.Volumes));
        Assert.True(watch.Elapsed < TestTiming.Limit(20_000), $"took {watch.Elapsed}");
    }

    [Fact]
    public void ToolArguments_NeverPromptAndNeverOverwrite()
    {
        string[] sevenZip = ArchiveExtractor.SevenZipArguments(@"C:\dl\a b\x.part1.rar", @"C:\dl\a b");
        Assert.Equal("x", sevenZip[0]);
        Assert.Contains("-y", sevenZip);
        Assert.Contains("-aou", sevenZip);
        Assert.Contains("-p-", sevenZip);
        Assert.Contains(@"-oC:\dl\a b", sevenZip);
        Assert.Equal(new[] { "--", @"C:\dl\a b\x.part1.rar" }, sevenZip[^2..]);

        string[] unrar = ArchiveExtractor.UnrarArguments(@"C:\dl\x.rar", @"C:\dl");
        Assert.Equal("x", unrar[0]);
        Assert.Contains("-y", unrar);
        Assert.Contains("-or", unrar);
        Assert.Contains("-p-", unrar);
        Assert.Equal(new[] { "--", @"C:\dl\x.rar", @"C:\dl\" }, unrar[^3..]);
    }

    [Theory]
    [InlineData("ERROR: Wrong password : movie.mkv", true)]
    [InlineData("Can not open encrypted archive. Wrong password?", true)]
    [InlineData("The specified password is incorrect.", true)]
    [InlineData("Incorrect password for x.rar", true)]
    [InlineData("Enter password (will not be echoed):", true)]
    [InlineData("Encrypted file:  CRC failed in movie.mkv (password incorrect ?)", true)]
    [InlineData("Everything is Ok", false)]
    [InlineData("ERROR: Unexpected end of archive", false)]
    public void PasswordProblems_AreRecognized(string output, bool expected) =>
        Assert.Equal(expected, ArchiveExtractor.LooksLikePasswordProblem(output));

    [Theory]
    [InlineData("Extracting archive: C:\\dl\\Encrypted Password Vault\\x.7z\nERROR: C:\\dl\\Encrypted Password Vault\\x.7z\nUnexpected end of archive", false)]
    [InlineData("Extracting from C:\\dl\\Wrong Password Fix\\x.rar\nx.rar - checksum error", false)]
    [InlineData("Extracting archive: C:\\dl\\Encrypted Password Vault\\x.7z\nERROR: Wrong password : movie.mkv", true)]
    [InlineData("ERROR: CRC Failed : Encrypted Passwords Backup.kdbx", false)] // a file name, not the message
    [InlineData("Extracting  Wrong Password Recovery.txt     OK\r\nCreating    Encrypted password notes     OK\r\nx.rar - checksum error", false)]
    [InlineData("ERROR: Data Error in encrypted file. Wrong password? : movie.mkv", true)]
    [InlineData("ERROR: C:\\dl\\Encrypted Password Vault\\x.7z\r\nCan not open encrypted archive. Wrong password?", true)]
    public void PasswordProblems_IgnoreTheEchoedPaths(string output, bool expected) =>
        Assert.Equal(expected, ArchiveExtractor.LooksLikePasswordProblem(output, @"C:\dl\Encrypted Password Vault\x.7z", @"C:\dl\Encrypted Password Vault",
            @"C:\dl\Wrong Password Fix\x.rar", @"C:\dl\Wrong Password Fix"));

    private static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    [Fact]
    public async Task RarThatUnrarCannotOpen_IsRetriedWithSevenZip()
    {
        using var dir = new TempDir();
        dir.Write("movie.rar", TestData.Random(64, 2));
        var log = new ListLog();
        // Stand-ins: where.exe rejects the UnRAR arguments (exit code 2); cmd.exe exits with 0 (a 7-Zip run that succeeds).
        var tools = new ExtractorTools(System32("cmd.exe"), System32("where.exe"));

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, tools, log, null, CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Contains("UnRAR failed (exit code 2)", log.Text, StringComparison.Ordinal);
        Assert.Contains("trying 7-Zip", log.Text, StringComparison.Ordinal);
        Assert.Equal(new[] { "movie.rar" }, dir.Names());
        Assert.Empty(SubFolders(dir));
    }

    [Fact]
    public async Task WhenBothProgramsFail_BothFailuresAreReported()
    {
        using var dir = new TempDir();
        dir.Write("movie.rar", TestData.Random(64, 2));

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, new ExtractorTools(System32("where.exe"), System32("where.exe")),
            new ListLog(), null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.PasswordRequired);
        Assert.StartsWith("movie.rar: UnRAR failed (exit code 2)", result.Message, StringComparison.Ordinal);
        Assert.Contains("; 7-Zip failed (exit code 2)", result.Message, StringComparison.Ordinal);
        Assert.Empty(SubFolders(dir));
    }

    [Fact]
    public async Task SevenZipVersionsWithoutRar_AreNotUsedForRar()
    {
        using var dir = new TempDir();
        dir.Write("movie.rar", TestData.Random(64, 2));
        using var bin = new TempDir();
        string sevenZa = bin.Write("7za.exe", [0x4D, 0x5A]); // never started: it would fail with "not a valid application"

        ExtractResult alone = await ArchiveExtractor.ExtractAsync(dir.Root, null, new ExtractorTools(sevenZa, null), new ListLog(), null, CancellationToken.None);
        Assert.False(alone.Success);
        Assert.Contains("7za.exe cannot read RAR archives", alone.Message, StringComparison.Ordinal);

        ExtractResult withUnrar = await ArchiveExtractor.ExtractAsync(dir.Root, null, new ExtractorTools(sevenZa, System32("cmd.exe")), new ListLog(), null,
            CancellationToken.None);
        Assert.True(withUnrar.Success, withUnrar.Message);
    }

    [Theory]
    [InlineData(@"C:\Program Files\7-Zip\7z.exe", true, true, true)]
    [InlineData(@"C:\tools\7za.exe", false, true, true)]
    [InlineData(@"C:\tools\7ZA.EXE", false, true, true)]
    [InlineData(@"C:\tools\7zr.exe", false, false, true)]
    [InlineData(@"C:\tools\7zz", true, true, true)]
    [InlineData("", false, false, false)]
    public void SevenZipPrograms_ReadWhatTheyCan(string exe, bool rar, bool zip, bool sevenZip)
    {
        Assert.Equal(rar, ArchiveExtractor.CanRead(exe, ArchiveKind.Rar));
        Assert.Equal(zip, ArchiveExtractor.CanRead(exe, ArchiveKind.Zip));
        Assert.Equal(sevenZip, ArchiveExtractor.CanRead(exe, ArchiveKind.SevenZip));
    }

    [Fact]
    public async Task ZipEntryNames_AreDecodedAsUtf8_ThenTheFallbackCharset_ThenWindows1252()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        using var dir = new TempDir();
        // Unflagged UTF-8 names (some zip programs omit the flag): valid UTF-8 wins over the fallback charset.
        WriteZip(dir.PathOf("utf8.zip"), System.Text.Encoding.Latin1, System.Text.Encoding.Latin1.GetString(System.Text.Encoding.UTF8.GetBytes("유니코드.txt")));
        // CP949 names (a zip made on Korean Windows): the fallback charset.
        WriteZip(dir.PathOf("korean.zip"), System.Text.Encoding.GetEncoding(949), "한국어.txt");
        // Neither UTF-8 nor CP949 (E9 2E): Windows-1252.
        WriteZip(dir.PathOf("western.zip"), System.Text.Encoding.Latin1, "café.txt");
        // Names flagged as UTF-8.
        WriteZip(dir.PathOf("flagged.zip"), System.Text.Encoding.UTF8, "日本語.txt");

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, NoTools, Charsets.Resolve("euc-kr"), new ListLog(), null,
            CancellationToken.None);

        Assert.True(result.Success, result.Message);
        Assert.Equal(4, result.ExtractedArchives.Count);
        foreach (string name in new[] { "유니코드.txt", "한국어.txt", "café.txt", "日本語.txt" })
        {
            Assert.True(File.Exists(dir.PathOf(name)), $"{name} missing; folder holds [{string.Join(", ", dir.Names())}]");
        }
    }

    private static void WriteZip(string path, System.Text.Encoding names, string entryName)
    {
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, names);
        using Stream entry = archive.CreateEntry(entryName).Open();
        entry.Write([1, 2, 3]);
    }
}
