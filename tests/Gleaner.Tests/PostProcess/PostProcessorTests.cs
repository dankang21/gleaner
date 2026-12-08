using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class PostProcessorTests
{
    private const int Slice = 8192;

    private static PostProcessor Create(ListLog log) => new(log, () => new ExtractorTools(null, null));

    /// <summary>A job folder with "movie.zip" (movie.mkv + info.nfo) and a PAR2 set for it (index + 3 volumes, 12 blocks).</summary>
    private static async Task<(string Zip, byte[] Movie, IReadOnlyList<string> Par2)> CreateJobAsync(TempDir dir, int recovery = 12)
    {
        byte[] movie = TestData.Random(200_000, 42);
        string zip = dir.PathOf("movie.zip");
        TestData.MakeZip(zip, ("movie.mkv", movie), ("info.nfo", "release notes"u8.ToArray()));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], dir.PathOf("movie"), Slice, recovery, volumes: 3);
        return (zip, movie, par2);
    }

    private static PostProcessRequest Request(TempDir dir, IEnumerable<string> files, int onServer = 0, bool deleteArchives = false,
        bool deletePar2 = false) => new()
    {
        Folder = dir.Root,
        Files = files.ToList(),
        RecoveryBlocksOnServer = onServer,
        DeleteArchivesAfterExtract = deleteArchives,
        DeletePar2AfterSuccess = deletePar2,
    };

    [Fact]
    public async Task DamagedSet_IsRepaired_ThenExtracted()
    {
        using var dir = new TempDir();
        var (zip, movie, par2) = await CreateJobAsync(dir);
        byte[] intactZip = File.ReadAllBytes(zip);
        TestData.Corrupt(zip, 10_000);
        TestData.Corrupt(zip, 50_000);
        TestData.Corrupt(zip, 150_000);
        var log = new ListLog();
        var status = new Collect<string>();

        PostProcessResult result = await Create(log).ProcessAsync(Request(dir, [zip, .. par2]), status, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.Equal("Repaired 3 blocks, extracted 1 archive", result.Summary);
        Assert.Equal(intactZip, File.ReadAllBytes(zip));
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
        Assert.Contains(status.Values, s => s.StartsWith("Verifying movie.par2", StringComparison.Ordinal));
        Assert.Contains(status.Values, s => s.StartsWith("Repairing movie.par2", StringComparison.Ordinal));
        Assert.Contains(log.Entries, e => e.Message.Contains("repairing 3 blocks", StringComparison.Ordinal));
        Assert.DoesNotContain(dir.Names(), n => n.Contains(".gleaner-repair", StringComparison.Ordinal) || n.Contains(".damaged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NotEnoughBlocksAtHand_AsksForMore_WhenTheServerHasThem()
    {
        using var dir = new TempDir();
        using var server = new TempDir();
        var (zip, movie, par2) = await CreateJobAsync(dir);
        var heldBack = new List<string>();
        foreach (string volume in par2.Skip(1))
        {
            string moved = server.PathOf(Path.GetFileName(volume));
            File.Move(volume, moved);
            heldBack.Add(moved);
        }
        int onServer = heldBack.Sum(v => PostProcessor.RecoveryBlocksFromName(Path.GetFileName(v)));
        Assert.Equal(12, onServer);
        TestData.Corrupt(zip, 1_000);
        TestData.Corrupt(zip, 90_000);
        TestData.Corrupt(zip, 180_000);
        byte[] damaged = File.ReadAllBytes(zip);
        PostProcessor processor = Create(new ListLog());

        PostProcessResult need = await processor.ProcessAsync(Request(dir, [zip, par2[0]], onServer), null, CancellationToken.None);
        Assert.Equal(PostProcessOutcome.NeedRecoveryBlocks, need.Outcome);
        Assert.Equal(3, need.AdditionalBlocksNeeded);
        Assert.Equal(damaged, File.ReadAllBytes(zip));
        Assert.False(File.Exists(dir.PathOf("movie.mkv")));

        PostProcessResult notEnough = await processor.ProcessAsync(Request(dir, [zip, par2[0]], onServer: 2), null, CancellationToken.None);
        Assert.Equal(PostProcessOutcome.Failed, notEnough.Outcome);
        Assert.Contains("3 blocks damaged", notEnough.Summary, StringComparison.Ordinal);
        Assert.Equal(damaged, File.ReadAllBytes(zip));

        // The download manager fetches the held-back volumes and runs the job again.
        var files = new List<string> { zip, par2[0] };
        foreach (string volume in heldBack)
        {
            string back = dir.PathOf(Path.GetFileName(volume));
            File.Move(volume, back);
            files.Add(back);
        }
        PostProcessResult done = await processor.ProcessAsync(Request(dir, files), null, CancellationToken.None);
        Assert.Equal(PostProcessOutcome.Success, done.Outcome);
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
    }

    [Fact]
    public async Task IntactJob_IsVerifiedExtractedAndCleanedUp()
    {
        using var dir = new TempDir();
        var (zip, movie, par2) = await CreateJobAsync(dir);

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(
            Request(dir, [zip, .. par2], deleteArchives: true, deletePar2: true), null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.StartsWith("PAR2 OK, extracted 1 archive", result.Summary, StringComparison.Ordinal);
        Assert.Equal(new[] { "info.nfo", "movie.mkv" }, dir.Names());
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
    }

    [Fact]
    public async Task ObfuscatedFiles_AreRenamedByPar2_BeforeExtraction()
    {
        using var dir = new TempDir();
        var (zip, movie, par2) = await CreateJobAsync(dir);
        string obfuscated = dir.PathOf("a1b2c3d4e5f6");
        File.Move(zip, obfuscated);
        string hiddenIndex = dir.PathOf("f6e5d4c3b2a1");
        File.Move(par2[0], hiddenIndex); // PAR2 index with an obfuscated name: found by its packet signature

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(Request(dir, [obfuscated, hiddenIndex]), null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.Equal("Renamed 1 file, extracted 1 archive", result.Summary);
        Assert.True(File.Exists(zip));
        Assert.False(File.Exists(obfuscated));
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
    }

    [Fact]
    public async Task PasswordProtectedArchive_Fails()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("secret.zip");
        TestData.MakeZip(zip, ("a.txt", TestData.Random(100, 1)));
        TestData.MarkZipEncrypted(zip);

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(Request(dir, [zip]), null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Failed, result.Outcome);
        Assert.Contains("password", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OnlyTheJobsOwnArchivesAreExtracted()
    {
        using var dir = new TempDir();
        TestData.MakeZip(dir.PathOf("mine.zip"), ("mine.txt", [1]));
        TestData.MakeZip(dir.PathOf("someone-elses.zip"), ("other.txt", [2]));

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(Request(dir, [dir.PathOf("mine.zip")]), null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.Equal("No PAR2 files, extracted 1 archive", result.Summary);
        Assert.True(File.Exists(dir.PathOf("mine.txt")));
        Assert.False(File.Exists(dir.PathOf("other.txt")));
    }

    [Fact]
    public async Task MissingIndex_WithVolumesOnTheServer_AsksForOneBlock()
    {
        using var dir = new TempDir();
        string zip = dir.PathOf("x.zip");
        TestData.MakeZip(zip, ("x.txt", [1, 2, 3]));

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(Request(dir, [zip], onServer: 7), null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.NeedRecoveryBlocks, result.Outcome);
        Assert.Equal(1, result.AdditionalBlocksNeeded);
        Assert.False(File.Exists(dir.PathOf("x.txt")));
    }

    [Fact]
    public async Task UnusablePar2_IsAFailureUnlessAnArchiveVouchesForTheData()
    {
        using var dir = new TempDir();
        var (zip, movie, par2) = await CreateJobAsync(dir);
        foreach (string volume in par2.Skip(1)) File.Delete(volume);
        byte[] index = File.ReadAllBytes(par2[0]);
        index[64 + 2] ^= 0xFF; // break the Main packet
        File.WriteAllBytes(par2[0], index);

        PostProcessResult extracted = await Create(new ListLog()).ProcessAsync(Request(dir, [zip, par2[0]]), null, CancellationToken.None);
        Assert.Equal(PostProcessOutcome.Success, extracted.Outcome);
        Assert.Equal("PAR2 data unusable, extracted 1 archive", extracted.Summary);
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));

        string plain = dir.Write("plain.bin", [1, 2, 3]);
        PostProcessResult unverified = await Create(new ListLog()).ProcessAsync(Request(dir, [plain, par2[0]]), null, CancellationToken.None);
        Assert.Equal(PostProcessOutcome.Failed, unverified.Outcome);
        Assert.Equal("PAR2 data unusable", unverified.Summary);
    }

    [Fact]
    public async Task VerifyOff_SkipsPar2_AndBrokenArchivesFail()
    {
        using var dir = new TempDir();
        var (zip, _, par2) = await CreateJobAsync(dir);
        TestData.Corrupt(zip, 100_000);
        var request = new PostProcessRequest { Folder = dir.Root, Files = [zip, .. par2], Verify = false };

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(request, null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Failed, result.Outcome);
        Assert.Contains("movie.zip", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepairOff_ReportsTheDamage()
    {
        using var dir = new TempDir();
        var (zip, _, par2) = await CreateJobAsync(dir);
        TestData.Corrupt(zip, 100_000);
        var request = new PostProcessRequest { Folder = dir.Root, Files = [zip, .. par2], Repair = false, RecoveryBlocksOnServer = 50 };

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(request, null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Failed, result.Outcome);
        Assert.Contains("1 block damaged", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingFolder_Fails_AndCancellationThrows()
    {
        using var dir = new TempDir();
        PostProcessor processor = new(new AppSettings(), new ListLog());

        PostProcessResult missing = await processor.ProcessAsync(
            new PostProcessRequest { Folder = dir.PathOf("gone"), Files = [] }, null, CancellationToken.None);
        Assert.Equal(PostProcessOutcome.Failed, missing.Outcome);

        var (zip, _, par2) = await CreateJobAsync(dir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(Request(dir, [zip, .. par2]), null, cts.Token));

        Assert.Throws<ArgumentNullException>(() => new PostProcessor(null!, new ListLog()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => processor.ProcessAsync(null!, null, CancellationToken.None));
    }

    [Fact]
    public async Task DamagedObfuscatedCopy_IsRepairedUnderItsPar2Name_AndDeleted()
    {
        using var dir = new TempDir();
        var (zip, movie, par2) = await CreateJobAsync(dir);
        string obfuscated = dir.PathOf("9c1e77d2b04f");
        File.Move(zip, obfuscated);
        TestData.Corrupt(obfuscated, 100_000, 1);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(Request(dir, [obfuscated, .. par2]), null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal("Repaired 1 block, extracted 1 archive", result.Summary);
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
        Assert.True(File.Exists(zip));
        Assert.False(File.Exists(obfuscated)); // a file of this job, superseded by the repaired movie.zip
        Assert.Contains("deleted the damaged copy 9c1e77d2b04f", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DamagedCopyThatIsNotAJobFile_IsUsedButKept()
    {
        using var dir = new TempDir();
        var (zip, movie, par2) = await CreateJobAsync(dir);
        string earlier = dir.PathOf("movie (old download).bin");
        File.Move(zip, earlier);
        TestData.Corrupt(earlier, 100_000, 1);
        byte[] before = File.ReadAllBytes(earlier);

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(Request(dir, par2), null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
        Assert.True(File.Exists(zip));
        Assert.Equal(before, File.ReadAllBytes(earlier));
    }

    [Fact]
    public async Task DamagedCopyHoldingTheNameOfAnotherFile_MakesWayForIt()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [20_000, 20_000], 1024, recovery: 2);
        byte[][] contents = data.Select(File.ReadAllBytes).ToArray();
        string hidden = dir.PathOf("zzzz");
        File.Move(data[1], hidden); // file1's intact data under an obfuscated name
        File.Move(data[0], data[1]); // file0's data under file1's name...
        TestData.Corrupt(data[1], 18_000, 1); // ...with one bad slice

        PostProcessResult result = await Create(new ListLog()).ProcessAsync(Request(dir, [hidden, data[1], .. par2]), null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, result.Summary);
        Assert.Equal("Repaired 1 block, renamed 1 file", result.Summary);
        Assert.Equal(contents[0], File.ReadAllBytes(data[0]));
        Assert.Equal(contents[1], File.ReadAllBytes(data[1]));
        string[] expected = ["file0.bin", "file1.bin", .. par2.Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase)];
        Assert.Equal(expected, dir.Names());
    }

    [Fact]
    public async Task Par2NamesInTheConfiguredCharset_MatchTheDownloadedFiles()
    {
        using var dir = new TempDir();
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        // A PAR2 set made on a Korean system stores CP949 names; the downloader decodes the yEnc names the same way.
        var source = new NaivePar2.Source("x", TestData.Random(3000, 9));
        byte[] name = System.Text.Encoding.GetEncoding(949).GetBytes("영화.bin");
        string file = dir.Write("영화.bin", source.Data);
        string par2 = dir.Write("set.par2", OneFileSet(source, name));
        var processor = new PostProcessor(new ListLog(), () => new ExtractorTools(null, null), nameEncoding: () => Charsets.Resolve("euc-kr"));

        PostProcessResult result = await processor.ProcessAsync(Request(dir, [file, par2]), null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.Equal("PAR2 OK", result.Summary);
        Assert.Equal(new[] { "set.par2", "영화.bin" }, dir.Names());
    }

    /// <summary>Main + File Description (with raw name bytes) + IFSC of one file, slice size 1024, no recovery data.</summary>
    private static byte[] OneFileSet(NaivePar2.Source source, byte[] rawName)
    {
        byte[] fileId = System.Security.Cryptography.MD5.HashData([.. source.Md5First16K, .. BitConverter.GetBytes((ulong)source.Data.Length), .. rawName]);
        byte[] main = [.. BitConverter.GetBytes(1024UL), .. BitConverter.GetBytes(1u), .. fileId];
        byte[] setId = System.Security.Cryptography.MD5.HashData(main);
        byte[] desc = [.. fileId, .. source.Md5, .. source.Md5First16K, .. BitConverter.GetBytes((ulong)source.Data.Length), .. rawName,
            .. new byte[(4 - (rawName.Length % 4)) % 4]];
        byte[] ifsc = [.. fileId, .. source.Slices(1024).SelectMany(Checksums)];
        return [.. NaivePar2.Packet(setId, NaivePar2.Main, main), .. NaivePar2.Packet(setId, NaivePar2.FileDesc, desc), .. NaivePar2.Packet(setId, NaivePar2.Ifsc, ifsc)];

        static byte[] Checksums(byte[] slice) => [.. System.Security.Cryptography.MD5.HashData(slice), .. BitConverter.GetBytes(NaivePar2.Crc32(slice))];
    }

    private const string UniFileN = "PAR 2.0\0UniFileN";

    /// <summary>"x.bin", 3 slices: the file whose damaged copy the repair in the tests below fails to rebuild.</summary>
    private static readonly NaivePar2.Source FailingX = new("x.bin", TestData.Random((3 * Slice) - 100, 7));

    /// <summary>
    /// The set of x.bin in x.par2 names it as <paramref name="descName"/> (its File Description) and
    /// <paramref name="unicodeName"/> (a Unicode Filename packet; none when null); its only recovery slice is garbage.
    /// </summary>
    [Theory]
    [InlineData("x.bin", null)]
    [InlineData("x.bin", "x.bin")]
    [InlineData(@"..\x.bin", null)]
    [InlineData("../x.bin", null)]
    [InlineData(@"C:\x.bin", null)]
    [InlineData(@"..\x.bin", "x.bin")]
    [InlineData("x.bin", @"..\x.bin")]
    [InlineData("x.bin", "..")]
    public async Task RepairThatFails_FailsTheJob_WhateverNameThePacketsGive(string descName, string? unicodeName)
    {
        byte[] setId = NaivePar2.SetId([FailingX], Slice);
        byte[] index = Concat(
            NaivePar2.Packet(setId, NaivePar2.Main, NaivePar2.MainBody([FailingX], Slice)),
            DescNaming(setId, FailingX, Encoding.UTF8.GetBytes(descName)),
            NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(FailingX, Slice)),
            unicodeName is null ? [] : UnicodeNaming(setId, FailingX, unicodeName));

        await AssertRepairFailsAsync([("x.par2", index), ("x.vol0+1.par2", Garbage(setId))]);
    }

    /// <summary>
    /// The set of x.bin, whose only recovery slice is garbage, with what <paramref name="variant"/> says in the PAR2 files
    /// or next to them: names that are not plain file names, other sets, packets the reader refuses or never reaches,
    /// files that are not the job's PAR2 files.
    /// </summary>
    [Theory]
    [InlineData("a Unicode name that is not valid UTF-16")]
    [InlineData("a volume that repeats the File Description under a path")]
    [InlineData("a Shift-JIS name whose second byte is a backslash")]
    [InlineData("another set first in the index")]
    [InlineData("a set whose id is not the MD5 of its Main packet first in the index")]
    [InlineData("a Main packet of the set that lists another file first in the index")]
    [InlineData("bad packets that stop the reader before the File Description")]
    [InlineData("bad packets after the set")]
    [InlineData("PAR2 files next to the index that are not the job's")]
    [InlineData("recovery slices in a job file that is not a PAR2 file")]
    [InlineData("a file the set does not recover")]
    public async Task RepairThatFails_FailsTheJob_WhateverElseThePar2FilesHold(string variant)
    {
        NaivePar2.Source x = FailingX;
        byte[] setId = NaivePar2.SetId([x], Slice);
        byte[] main = NaivePar2.Packet(setId, NaivePar2.Main, NaivePar2.MainBody([x], Slice));
        byte[] desc = NaivePar2.Packet(setId, NaivePar2.FileDesc, NaivePar2.FileDescBody(x));
        byte[] ifsc = NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(x, Slice));
        var evil = new NaivePar2.Source(@"..\evil.bin", TestData.Random(1000, 9));
        (string Name, byte[] Data)[] par2 = [("x.par2", Concat(main, desc, ifsc)), ("x.vol0+1.par2", Garbage(setId))];
        (string Name, byte[] Data, bool OfTheJob)[] others = [];
        Encoding names = Charsets.SystemDefault;
        switch (variant)
        {
            case "a Unicode name that is not valid UTF-16":
                par2[0].Data = Concat(main, desc, ifsc, UnicodeNaming(setId, x, "..\\x\uD800.bin"));
                break;
            case "a volume that repeats the File Description under a path":
                par2[1].Data = Concat(Garbage(setId), DescNaming(setId, x, Encoding.UTF8.GetBytes(@"..\x.bin")));
                break;
            case "a Shift-JIS name whose second byte is a backslash":
                // "表x.bin" in Shift-JIS: 0x95 0x5C 'x'..., one file name although its second byte is '\'.
                names = Charsets.Resolve("shift_jis");
                par2[0].Data = Concat(main, DescNaming(setId, x, [0x95, 0x5C, .. Encoding.ASCII.GetBytes("x.bin")]), ifsc);
                break;
            case "another set first in the index":
                // A complete set whose only file is "..\evil.bin", with the recovery slice that rebuilds it.
                par2[0].Data = Concat(SetWithRecovery(NaivePar2.SetId([evil], Slice), evil), main, desc, ifsc);
                break;
            case "a set whose id is not the MD5 of its Main packet first in the index":
                par2[0].Data = Concat(SetWithRecovery(MD5.HashData("another set"u8), evil), main, desc, ifsc);
                break;
            case "a Main packet of the set that lists another file first in the index":
            {
                // Under the set's id, but its MD5 is not the set id: the reader takes the set's own Main packet after it.
                List<NaivePar2.Source> both = NaivePar2.Sorted([x, evil]);
                par2[0].Data = Concat(
                    NaivePar2.Packet(setId, NaivePar2.Main, NaivePar2.MainBody(both, Slice)),
                    NaivePar2.Packet(setId, NaivePar2.FileDesc, NaivePar2.FileDescBody(evil)),
                    NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(evil, Slice)),
                    main, desc, ifsc);
                break;
            }
            case "bad packets that stop the reader before the File Description":
                // The reader stops reading x.par2 before a File Description that names x.bin "..\evil.bin"; the volume names it.
                par2[0].Data = WithBadPackets(main, Concat(DescNaming(setId, x, Encoding.UTF8.GetBytes(evil.Name)), ifsc));
                par2[1].Data = Concat(Garbage(setId), desc, ifsc);
                break;
            case "bad packets after the set":
                par2[0].Data = WithBadPackets(Concat(main, desc, ifsc), []);
                break;
            case "PAR2 files next to the index that are not the job's":
            {
                var other = new NaivePar2.Source("other.bin", TestData.Random(1000, 9));
                others =
                [
                    ("other.par2", SetWithRecovery(NaivePar2.SetId([other], Slice), other), false),
                    ("x.vol1+1.par2", DescNaming(MD5.HashData("planted"u8), other, Encoding.UTF8.GetBytes(evil.Name)), false),
                ];
                break;
            }
            case "recovery slices in a job file that is not a PAR2 file":
            {
                // x.dat is the index (found by its packet signature). x.evil.dat (no ".par2" name, no packet at its
                // start) holds a Unicode name for x.bin and the recovery slices that rebuild it: it is not a PAR2 file,
                // so neither is used.
                List<byte[]> inputs = NaivePar2.InputSlices([x], Slice);
                par2 = [("x.dat", Concat(main, desc, ifsc, Garbage(setId)))];
                others =
                [
                    ("x.evil.dat", Concat(TestData.Random(16, 10), UnicodeNaming(setId, x, "evil.exe"),
                        NaivePar2.RecoveryPacket(setId, 1, NaivePar2.RecoverySlice(inputs, Slice, 1)),
                        NaivePar2.RecoveryPacket(setId, 2, NaivePar2.RecoverySlice(inputs, Slice, 2)),
                        NaivePar2.RecoveryPacket(setId, 3, NaivePar2.RecoverySlice(inputs, Slice, 3))), true),
                ];
                break;
            }
            case "a file the set does not recover":
            {
                // The Main packet lists readme.txt in the non-recovery set, with its File Description.
                var readme = new NaivePar2.Source("readme.txt", TestData.Random(100, 3));
                var body = new byte[12 + 32];
                BinaryPrimitives.WriteUInt64LittleEndian(body, Slice);
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), 1);
                x.FileId.CopyTo(body, 12);
                readme.FileId.CopyTo(body, 28);
                byte[] id = MD5.HashData(body);
                par2 =
                [
                    ("x.par2", Concat(
                        NaivePar2.Packet(id, NaivePar2.Main, body),
                        NaivePar2.Packet(id, NaivePar2.FileDesc, NaivePar2.FileDescBody(x)),
                        NaivePar2.Packet(id, NaivePar2.Ifsc, NaivePar2.IfscBody(x, Slice)),
                        NaivePar2.Packet(id, NaivePar2.FileDesc, NaivePar2.FileDescBody(readme)))),
                    ("x.vol0+1.par2", Garbage(id)),
                ];
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(variant));
        }

        await AssertRepairFailsAsync(par2, others, names);
    }

    /// <summary>
    /// Runs a job in the folder "job" of a new test folder: <paramref name="par2"/> (its PAR2 files), <see cref="FailingX"/>
    /// with its second slice damaged under the name the set in them gives it, and <paramref name="others"/> (files of the
    /// job or only of the folder). The repair runs and fails: the job fails, the damaged file stays as it was, and nothing
    /// is written next to the job folder.
    /// </summary>
    private static async Task AssertRepairFailsAsync(IReadOnlyList<(string Name, byte[] Data)> par2,
        IReadOnlyList<(string Name, byte[] Data, bool OfTheJob)>? others = null, Encoding? names = null)
    {
        Encoding encoding = names ?? Charsets.SystemDefault;
        using var dir = new TempDir();
        string folder = dir.PathOf("job");
        Directory.CreateDirectory(folder);
        List<string> files = par2.Select(f => WriteTo(folder, f.Name, f.Data)).ToList();
        byte[] id = FailingX.FileId;
        Par2Set set = Assert.Single(Par2Set.LoadAll(files, encoding), s => s.Files.Any(f => f.FileId.AsSpan().SequenceEqual(id)));
        string target = Par2Format.TargetPaths(set.Files, folder)[0];
        byte[] damaged = (byte[])FailingX.Data.Clone();
        damaged[Slice + 10] ^= 0xFF;
        File.WriteAllBytes(target, damaged);
        files.Insert(0, target);
        foreach ((string name, byte[] data, bool ofTheJob) in others ?? Array.Empty<(string, byte[], bool)>())
        {
            string path = WriteTo(folder, name, data);
            if (ofTheJob) files.Add(path);
        }
        var log = new ListLog();
        var processor = new PostProcessor(log, () => new ExtractorTools(null, null), nameEncoding: () => encoding);

        PostProcessResult result = await processor.ProcessAsync(new PostProcessRequest { Folder = folder, Files = files }, null,
            CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Failed, result.Outcome);
        Assert.Contains("repair failed", result.Summary, StringComparison.Ordinal);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.EndsWith(": native repair failed", StringComparison.Ordinal));
        Assert.Equal(damaged, File.ReadAllBytes(target));
        Assert.Equal(new[] { "job" }, Directory.GetFileSystemEntries(dir.Root).Select(p => Path.GetFileName(p)));

        static string WriteTo(string folder, string name, byte[] data)
        {
            string path = Path.Combine(folder, name);
            File.WriteAllBytes(path, data);
            return path;
        }
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Garbage(byte[] setId) => NaivePar2.RecoveryPacket(setId, 0, TestData.Random(Slice, 8));

    /// <summary>A File Description of <paramref name="file"/> that names it <paramref name="name"/> (its bytes).</summary>
    private static byte[] DescNaming(byte[] setId, NaivePar2.Source file, byte[] name)
    {
        var body = new byte[56 + ((name.Length + 3) / 4 * 4)];
        file.FileId.CopyTo(body, 0);
        file.Md5.CopyTo(body, 16);
        file.Md5First16K.CopyTo(body, 32);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), (ulong)file.Data.Length);
        name.CopyTo(body, 56);
        return NaivePar2.Packet(setId, NaivePar2.FileDesc, body);
    }

    /// <summary>A Unicode Filename packet that names <paramref name="file"/> <paramref name="name"/>: its UTF-16 code units as they are.</summary>
    private static byte[] UnicodeNaming(byte[] setId, NaivePar2.Source file, string name)
    {
        var body = new byte[16 + (((2 * name.Length) + 3) / 4 * 4)];
        file.FileId.CopyTo(body, 0);
        for (int i = 0; i < name.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16 + (2 * i)), name[i]);
        return NaivePar2.Packet(setId, UniFileN, body);
    }

    /// <summary>
    /// Main, File Description and IFSC of a set (id <paramref name="setId"/>) of <paramref name="file"/>, and the recovery
    /// slice that rebuilds it.
    /// </summary>
    private static byte[] SetWithRecovery(byte[] setId, NaivePar2.Source file)
    {
        IReadOnlyList<NaivePar2.Source> files = [file];
        return Concat(
            NaivePar2.Packet(setId, NaivePar2.Main, NaivePar2.MainBody(files, Slice)),
            NaivePar2.Packet(setId, NaivePar2.FileDesc, NaivePar2.FileDescBody(file)),
            NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(file, Slice)),
            NaivePar2.RecoveryPacket(setId, 0, NaivePar2.RecoverySlice(NaivePar2.InputSlices(files, Slice), Slice, 0)));
    }

    /// <summary>
    /// 2 MiB: <paramref name="first"/>, then 40 packet headers with a wrong MD5 that each claim the rest of the file (more
    /// hashing than the PAR2 reader spends on bad packets, so it stops reading the file), then <paramref name="last"/>.
    /// </summary>
    private static byte[] WithBadPackets(byte[] first, byte[] last)
    {
        const int Total = 2 << 20;
        var file = new byte[Total];
        first.CopyTo(file, 0);
        int pos = first.Length;
        for (int k = 0; k < 40; k++, pos += 64)
        {
            "PAR2\0PKT"u8.CopyTo(file.AsSpan(pos));
            BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(pos + 8), (ulong)((Total - pos) & ~3));
        }
        last.CopyTo(file, pos);
        return file;
    }

    [Theory]
    [InlineData("x.vol07+08.par2", 8)]
    [InlineData("x.par2", 0)]
    [InlineData("x.vol000+001.PAR2", 1)]
    [InlineData("Some.Movie.2024.vol015+16.par2", 16)]
    [InlineData("x.vol00+01.par2.1", 0)]
    [InlineData("x.vol07+08.txt", 0)]
    [InlineData("x.vol1+999999999.par2", 65535)]
    [InlineData("", 0)]
    [InlineData("x.vol07_08.par2", 8)] // "+" replaced by a posting tool
    [InlineData("x.vol07 08.par2", 8)]
    [InlineData("x.vol20-29.par2", 10)] // the PAR 2.0 specification's exponent range
    [InlineData("x.vol29-20.par2", 0)]
    [InlineData("x.vol0-99999.par2", 65535)]
    public void RecoveryBlocksFromName_ReadsTheCount(string name, int expected) =>
        Assert.Equal(expected, PostProcessor.RecoveryBlocksFromName(name));

    private static string VerifyLine(ListLog log) =>
        Assert.Single(log.Entries, e => e.Source == "PostProcess" && e.Message.Contains(" file(s): ", StringComparison.Ordinal)).Message;

    /// <summary>
    /// The log line a set's verification writes ("x.par2: n file(s): ...; m of N blocks bad, k recovery blocks") uses the
    /// singular for one block and one recovery block.
    /// </summary>
    [Fact]
    public async Task VerifyLogLine_UsesTheSingularForOneBlockAndOneRecoveryBlock()
    {
        using var dir = new TempDir();
        string data = dir.Write("notes.nfo", TestData.Random(3_000, 61));
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([data], dir.PathOf("notes"), 4096, 1);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [data, .. set],
            Extract = false,
        }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, $"{result.Outcome}: {result.Summary}{Environment.NewLine}{log.Text}");
        Assert.EndsWith(": 1 file(s): 1 ok, 0 renamed, 0 damaged, 0 missing; 0 of 1 block bad, 1 recovery block", VerifyLine(log),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyLogLine_KeepsThePluralForMoreBlocks()
    {
        using var dir = new TempDir();
        string first = dir.Write("a.bin", TestData.Random(10_000, 62));
        string second = dir.Write("b.bin", TestData.Random(10_000, 63));
        IReadOnlyList<string> set = await Par2Creator.CreateAsync([first, second], dir.PathOf("pair"), 4096, 2);
        var log = new ListLog();

        PostProcessResult result = await Create(log).ProcessAsync(new PostProcessRequest
        {
            Folder = dir.Root,
            Files = [first, second, .. set],
            Extract = false,
        }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, $"{result.Outcome}: {result.Summary}{Environment.NewLine}{log.Text}");
        Assert.EndsWith(": 2 file(s): 2 ok, 0 renamed, 0 damaged, 0 missing; 0 of 6 blocks bad, 2 recovery blocks", VerifyLine(log),
            StringComparison.Ordinal);
    }
}
