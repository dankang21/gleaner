using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Post-processing of what other tools and locales produce: PAR2 and zip names in the configured fallback charset, damaged
/// files under obfuscated names, PAR 2.0 range volume names, the exit codes and output of 7-Zip and UnRAR, and tool output
/// in the console code page.
/// </summary>
public class PostProcessCompatibilityTests
{
    static PostProcessCompatibilityTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    // ---- PAR2 file names are decoded with the configured fallback charset ----------------------------------------
    // File-name bytes are decoded as strict UTF-8, then with the configured FallbackCharset (the system code page when it
    // is empty), then as Windows-1252 (docs/DESIGN.md, "Charsets"). A download is named from its yEnc name bytes that way,
    // and the names in a PAR2 file are decoded the same way, so the two match.

    public static TheoryData<string, string> NonUtf8Names => new()
    {
        { "ks_c_5601-1987", "한글 영화.bin" },          // code page 949 (the ANSI code page of Korean Windows)
        { "windows-1252", "Don’t Stop – Live.bin" },    // 0x92 / 0x96: Latin-1 decodes them to C1 control characters
    };

    [Theory]
    [MemberData(nameof(NonUtf8Names))]
    public async Task Par2NameInTheFallbackCharset_IntactFileKeepsItsName(string charset, string name)
    {
        using var dir = new TempDir();
        byte[] nameBytes = Encoding.GetEncoding(charset).GetBytes(name);
        byte[] data = TestData.Random(8 * 1024, 11);
        string file = dir.Write(name, data); // as downloaded: yEnc name bytes decoded with the fallback charset
        string par2 = dir.Write("set.par2", BuildPar2(nameBytes, data, 1024, recovery: 2));
        var processor = new PostProcessor(new AppSettings { FallbackCharset = charset }, new ListLog());

        PostProcessResult result = await processor.ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [file, par2] }, null, CancellationToken.None);

        Assert.Equal(PostProcessOutcome.Success, result.Outcome);
        Assert.True(File.Exists(file), $"the intact file was renamed: folder now holds [{string.Join(", ", dir.Names())}]; summary: {result.Summary}");
        Assert.Equal(data, File.ReadAllBytes(file));
    }

    [Theory]
    [MemberData(nameof(NonUtf8Names))]
    public async Task Par2NameInTheFallbackCharset_DamagedFileIsRepairedFromOneBlock(string charset, string name)
    {
        using var dir = new TempDir();
        byte[] nameBytes = Encoding.GetEncoding(charset).GetBytes(name);
        byte[] data = TestData.Random(8 * 1024, 12);
        string file = dir.Write(name, data);
        string par2 = dir.Write("set.par2", BuildPar2(nameBytes, data, 1024, recovery: 2));
        TestData.Corrupt(file, (5 * 1024) + 100, 1); // one bad slice of eight; two recovery slices are at hand
        var processor = new PostProcessor(new AppSettings { FallbackCharset = charset }, new ListLog());

        PostProcessResult result = await processor.ProcessAsync(
            new PostProcessRequest { Folder = dir.Root, Files = [file, par2] }, null, CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, $"{result.Outcome}: {result.Summary}");
        Assert.Equal(data, File.ReadAllBytes(file));
    }

    // ---- A damaged file under another (obfuscated) name is used for the repair ----------------------------------
    // Par2Verifier finds copies under other names by length and 16k MD5; a copy whose full MD5 does not match is checked
    // slice by slice (IFSC checksums), so a renamed copy with one bad slice counts as one missing block, not as a missing
    // file.

    [Fact]
    public async Task DamagedFileUnderAnObfuscatedName_OnlyItsBadSliceIsMissing()
    {
        using var dir = new TempDir();
        var (data, par2) = await Par2Fixture.CreateAsync(dir, [40_000], 1024, recovery: 3);
        byte[] original = File.ReadAllBytes(data[0]);
        string obfuscated = dir.PathOf("a8f7e6d5c4b3");
        File.Move(data[0], obfuscated);
        TestData.Corrupt(obfuscated, 30_000, 1); // slice 29; length and first 16 KiB unchanged
        Par2Set set = Par2Set.Load(par2);

        Par2VerifyResult verify = Par2Verifier.Verify(set, dir.Root);

        Assert.Equal(1, verify.MissingBlocks); // one bad slice of 40
        Assert.True(verify.Repairable);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, dir.Root));
        Assert.Equal(original, File.ReadAllBytes(data[0]));
    }

    [Fact]
    public async Task ObfuscatedJob_WithOneDamagedSlice_IsRepairedAndExtracted()
    {
        using var dir = new TempDir();
        byte[] movie = TestData.Random(200_000, 42);
        string zip = dir.PathOf("movie.zip");
        TestData.MakeZip(zip, CompressionLevel.NoCompression, ("movie.mkv", movie));
        IReadOnlyList<string> par2 = await Par2Creator.CreateAsync([zip], dir.PathOf("movie"), 8192, 12, volumes: 3);
        // Typical obfuscated post: random names everywhere, one missing article inside the archive.
        string obfuscatedZip = dir.PathOf("9c1e77d2b04f");
        File.Move(zip, obfuscatedZip);
        TestData.Corrupt(obfuscatedZip, 100_000, 1);
        var files = new List<string> { obfuscatedZip };
        for (int i = 0; i < par2.Count; i++)
        {
            string hidden = dir.PathOf($"p{i}x{i}q");
            File.Move(par2[i], hidden);
            files.Add(hidden);
        }
        var processor = new PostProcessor(new ListLog(), () => new ExtractorTools(null, null));

        PostProcessResult result = await processor.ProcessAsync(new PostProcessRequest { Folder = dir.Root, Files = files }, null,
            CancellationToken.None);

        Assert.True(result.Outcome == PostProcessOutcome.Success, $"{result.Outcome}: {result.Summary}");
        Assert.Equal(movie, File.ReadAllBytes(dir.PathOf("movie.mkv")));
    }

    // ---- Spec-style volume names are exponent ranges, not start+count --------------------------------------------
    // PAR 2.0 spec: ".volXX-YY ... where XX to YY is the range of exponents" (e.g. "file.vol20-29.par2").

    [Theory]
    [InlineData("file.vol20-29.par2", 10)]
    [InlineData("file.vol075-149.par2", 75)]
    [InlineData("file.vol0-0.par2", 1)]
    public void RecoveryBlocksFromName_ReadsSpecRangeNotation(string name, int blocks) =>
        Assert.Equal(blocks, PostProcessor.RecoveryBlocksFromName(name));

    // ---- A successful exit code wins over the password heuristic ---------------------------------------------------
    // The exit code decides success; the output of 7-Zip and UnRAR is searched for password messages only after a failure.
    // 7-Zip echoes the archive path ("Extracting archive: ..."), so an archive whose name or folder contains words such as
    // "Encrypted" and "Password" is still extracted when the program exits with 0.

    [Fact]
    public async Task ToolExitingWithZero_IsASuccess_EvenWhenItsOutputMentionsAnEncryptedPasswordFolder()
    {
        using var outer = new TempDir();
        string folder = Path.Combine(outer.Root, "Encrypted Password Vault 2.1");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "vault.7z"), TestData.Random(64, 1));
        // Stand-in for 7-Zip: cmd.exe ignores the arguments, prints its banner and a prompt showing the working
        // directory (as 7-Zip prints the archive path) and exits with code 0.
        var tools = new ExtractorTools(System32("cmd.exe"), null);

        ExtractResult result = await ArchiveExtractor.ExtractAsync(folder, null, tools, new ListLog(), null, CancellationToken.None);

        Assert.False(result.PasswordRequired, result.Message);
        Assert.True(result.Success, result.Message);
    }

    // ---- Zip entry names without the UTF-8 flag are decoded with the fallback charset --------------------------------
    // ZipFile.OpenRead decodes such names as UTF-8 on .NET; zips made on Korean Windows store CP949 names.

    [Fact]
    public async Task ZipEntryNamesWithoutTheUtf8Flag_AreDecodedWithTheFallbackCharset()
    {
        using var dir = new TempDir();
        const string name = "한글 문서.txt";
        string zip = dir.PathOf("docs.zip");
        using (FileStream stream = File.Create(zip))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, Encoding.GetEncoding(949)))
        {
            using Stream entry = archive.CreateEntry(name).Open();
            entry.Write([1, 2, 3]);
        }
        Assert.True(File.ReadAllBytes(zip).AsSpan().IndexOf(Encoding.GetEncoding(949).GetBytes(name)) > 0); // stored as CP949

        ExtractResult result = await ArchiveExtractor.ExtractAllAsync(dir.Root,
            new AppSettings { FallbackCharset = "ks_c_5601-1987", SevenZipPath = dir.PathOf("none.exe") }, new ListLog());

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(dir.PathOf(name)), $"extracted as [{string.Join(", ", dir.Names())}]");
    }

    // ---- A RAR that 7-Zip cannot open is extracted with UnRAR --------------------------------------------------------
    // 7-Zip 9.20 cannot open RAR5, and 7za.exe cannot open RAR at all. UnRAR, when it is configured, goes first for a RAR,
    // and when one program fails for another reason than a password the other one is tried.

    [Fact]
    public async Task RarThatSevenZipCannotOpen_IsRetriedWithUnrar()
    {
        using var dir = new TempDir();
        dir.Write("movie.rar", TestData.Random(64, 2));
        // Stand-ins: where.exe rejects the 7-Zip arguments (exit code 2, like "Can not open the file as archive");
        // cmd.exe exits with 0 (an UnRAR run that succeeds).
        var tools = new ExtractorTools(System32("where.exe"), System32("cmd.exe"));

        ExtractResult result = await ArchiveExtractor.ExtractAsync(dir.Root, null, tools, new ListLog(), null, CancellationToken.None);

        Assert.True(result.Success, result.Message);
    }

    // ---- Tool output is decoded with the console (OEM) code page -----------------------------------------------------
    // 7-Zip, UnRAR and cmd.exe write to a pipe in the console code page (949 on Korean Windows). ExternalTools.RunAsync
    // decodes their output with it, so file names and localized messages reach ExtractResult.Message and
    // PostProcessResult.Summary intact.

    [Fact]
    public async Task ToolOutputInTheConsoleCodePage_IsDecodedCorrectly()
    {
        // A new (hidden) console normally starts with the system OEM code page: 949 on Korean Windows, 437 or 850 on
        // most Western ones. The test uses the first of these names that the code page can write.
        var oem = Encoding.GetEncoding((int)GetOEMCP(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        string? name = new[]
        {
            "한글 영화.mkv", "Café déjà vu.mkv", "Привет мир.mkv", "Καλημέρα.mkv", "Café.mkv", "שלום.mkv", "สวัสดี.mkv", "電影.mkv",
        }.FirstOrDefault(candidate => CanEncode(oem, candidate));
        if (name is null) return; // this code page can write none of the names above
        using var dir = new TempDir();

        (int exitCode, string output) =
            await ExternalTools.RunAsync(System32("cmd.exe"), ["/d", "/c", "chcp & echo " + name], dir.Root);

        Assert.Equal(0, exitCode);
        // chcp prints the code page of the hidden console, which cmd.exe writes the echo in. A CodePage value under
        // HKCU\Console can make it differ from the OEM code page RunAsync decodes with; cmd.exe is then no stand-in.
        string consoleCodePage =
            new string(output.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit).ToArray());
        if (consoleCodePage != GetOEMCP().ToString(CultureInfo.InvariantCulture)) return;
        Assert.Contains(name, output, StringComparison.Ordinal);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static bool CanEncode(Encoding encoding, string text)
    {
        try
        {
            encoding.GetBytes(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>A one-file PAR2 set (Main, FileDesc with raw name bytes, IFSC, Creator, recovery slices 0..n-1).</summary>
    private static byte[] BuildPar2(byte[] nameBytes, byte[] data, int sliceSize, int recovery)
    {
        byte[] md5 = MD5.HashData(data);
        byte[] md516K = MD5.HashData(data.AsSpan(0, Math.Min(data.Length, 16 * 1024)));
        var idInput = new byte[16 + 8 + nameBytes.Length];
        md516K.CopyTo(idInput, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(idInput.AsSpan(16), (ulong)data.Length);
        nameBytes.CopyTo(idInput, 24);
        byte[] fileId = MD5.HashData(idInput);

        var main = new byte[12 + 16];
        BinaryPrimitives.WriteUInt64LittleEndian(main, (ulong)sliceSize);
        BinaryPrimitives.WriteUInt32LittleEndian(main.AsSpan(8), 1);
        fileId.CopyTo(main, 12);
        byte[] setId = MD5.HashData(main);

        var desc = new byte[56 + ((nameBytes.Length + 3) / 4 * 4)];
        fileId.CopyTo(desc, 0);
        md5.CopyTo(desc, 16);
        md516K.CopyTo(desc, 32);
        BinaryPrimitives.WriteUInt64LittleEndian(desc.AsSpan(48), (ulong)data.Length);
        nameBytes.CopyTo(desc, 56);

        var slices = new List<byte[]>();
        for (int offset = 0; offset < data.Length; offset += sliceSize)
        {
            var slice = new byte[sliceSize];
            Array.Copy(data, offset, slice, 0, Math.Min(sliceSize, data.Length - offset));
            slices.Add(slice);
        }
        var ifsc = new byte[16 + (20 * slices.Count)];
        fileId.CopyTo(ifsc, 0);
        for (int i = 0; i < slices.Count; i++)
        {
            MD5.HashData(slices[i]).CopyTo(ifsc, 16 + (20 * i));
            BinaryPrimitives.WriteUInt32LittleEndian(ifsc.AsSpan(16 + (20 * i) + 16), NaivePar2.Crc32(slices[i]));
        }

        var output = new MemoryStream();
        output.Write(NaivePar2.Packet(setId, NaivePar2.Main, main));
        output.Write(NaivePar2.Packet(setId, NaivePar2.FileDesc, desc));
        output.Write(NaivePar2.Packet(setId, NaivePar2.Ifsc, ifsc));
        output.Write(NaivePar2.Packet(setId, NaivePar2.Creator, NaivePar2.CreatorBody("sample")));
        for (int e = 0; e < recovery; e++) output.Write(NaivePar2.RecoveryPacket(setId, e, NaivePar2.RecoverySlice(slices, sliceSize, e)));
        return output.ToArray();
    }
}
