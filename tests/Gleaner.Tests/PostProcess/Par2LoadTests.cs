using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class Par2LoadTests
{
    [Fact]
    public async Task PacketWithBadMd5_IsSkipped()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [10_000, 20_000, 3_000], 1024, recovery: 4);
        string index = par2[0];
        byte[] bytes = File.ReadAllBytes(index);
        var descriptions = NaivePar2.Packets(bytes).Where(p => p.Type == NaivePar2.FileDesc).ToList();
        Assert.Equal(3, descriptions.Count);
        bytes[descriptions[1].Offset + 64 + 20] ^= 0xFF; // inside the body: the packet MD5 no longer matches
        File.WriteAllBytes(index, bytes);

        Par2Set fromIndex = Par2Set.Load([index]);
        Assert.False(fromIndex.IsComplete);
        Assert.Equal(2, fromIndex.Files.Count);
        Assert.Equal(0, Par2Verifier.Verify(fromIndex, dir.Root).RecoveryBlocksAvailable); // no repair without every file length

        // The volume repeats the critical packets, so together the set is complete again.
        Par2Set both = Par2Set.Load(par2);
        Assert.True(both.IsComplete);
        Assert.Equal(3, both.Files.Count);
        Assert.Equal(4, both.RecoverySlices.Count);
    }

    [Fact]
    public async Task CorruptMainPacket_LeavesNoUsableSet()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [5000], 1024, recovery: 2);
        using var other = new TempDir();
        byte[] bytes = File.ReadAllBytes(par2[0]);
        bytes[64 + 3] ^= 0x01; // slice size inside the Main body
        string index = other.Write("set.par2", bytes);

        Assert.Throws<InvalidDataException>(() => Par2Set.Load([index]));
        Assert.Empty(Par2Set.LoadAll([index]));
        Assert.Null(Par2Set.LoadFromFolder(other.Root));
    }

    [Fact]
    public async Task GarbageAroundAndBetweenPackets_IsSkipped()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [9000, 100], 512, recovery: 3);
        byte[] volume = File.ReadAllBytes(par2[1]);
        var output = new MemoryStream();
        output.Write(TestData.Random(1000, 1));
        // Fake headers: an absurd length, and a length that is not a multiple of 4.
        output.Write("PAR2\0PKT"u8);
        output.Write(BitConverter.GetBytes(ulong.MaxValue));
        output.Write(new byte[48]);
        output.Write("PAR2\0PKT"u8);
        output.Write(BitConverter.GetBytes(70UL));
        output.Write(new byte[62]);
        foreach ((int offset, int length, _) in NaivePar2.Packets(volume))
        {
            output.Write(volume, offset, length);
            output.Write(TestData.Random(37, offset));
        }
        output.Write("PAR2\0PK"u8);
        string mangled = dir.Write("mangled.bin", output.ToArray());

        Par2Set set = Par2Set.Load([mangled]);
        Par2Set reference = Par2Set.Load([par2[1]]);
        Assert.True(set.IsComplete);
        Assert.Equal(2, set.Files.Count);
        Assert.Equal(reference.RecoverySetId, set.RecoverySetId);
        Assert.Equal(3, set.RecoverySlices.Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(ReadSlice(reference.RecoverySlices[i], 512), ReadSlice(set.RecoverySlices[i], 512));
        }
    }

    [Fact]
    public async Task TruncatedVolume_KeepsOnlyCompletePackets()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [9000], 1024, recovery: 4);
        byte[] volume = File.ReadAllBytes(par2[1]);
        var third = NaivePar2.Packets(volume).Where(p => p.Type == NaivePar2.RecvSlic).ElementAt(2);
        string cut = dir.Write("cut.vol.par2", volume[..(third.Offset + 100)]);

        Assert.Empty(Par2Set.LoadAll([cut])); // the critical packets come after the recovery packets in a volume
        Par2Set set = Par2Set.Load([par2[0], cut, dir.PathOf("does-not-exist.par2")]);
        Assert.Equal(new[] { 0, 1 }, set.RecoverySlices.Select(r => r.Exponent));
    }

    [Fact]
    public void HostilePacketsWithValidChecksums_AreRejected()
    {
        using var dir = new TempDir();
        var source = new NaivePar2.Source("ok.bin", TestData.Random(3000, 1));
        var sorted = new List<NaivePar2.Source> { source };
        byte[] setId = NaivePar2.SetId(sorted, 1024);
        byte[] main = NaivePar2.Packet(setId, NaivePar2.Main, NaivePar2.MainBody(sorted, 1024));
        byte[] desc = NaivePar2.Packet(setId, NaivePar2.FileDesc, NaivePar2.FileDescBody(source));
        byte[] ifsc = NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(source, 1024));
        int round = 0;

        IReadOnlyList<Par2Set> Load(params byte[][] packets)
        {
            string path = dir.Write($"h{round++}.par2", packets.SelectMany(p => p).ToArray());
            return Par2Set.LoadAll([path]);
        }

        Par2Set good = Assert.Single(Load(main, desc, ifsc));
        Assert.NotNull(good.Files[0].Blocks);

        // Main packets: id that is not the MD5 of the body, more recoverable files than ids, bad slice sizes, duplicates, too many ids.
        Assert.Empty(Load(NaivePar2.Packet(TestData.Random(16, 2), NaivePar2.Main, NaivePar2.MainBody(sorted, 1024)), desc, ifsc));
        Assert.Empty(Load(MainPacket(1024, 5, source.FileId), DescFor(MainId(1024, 5, source.FileId), source)));
        foreach (long slice in new long[] { 0, 6, (1L << 30) + 4, long.MaxValue - 3 })
        {
            Assert.Empty(Load(MainPacket(slice, 1, source.FileId), DescFor(MainId(slice, 1, source.FileId), source)));
        }
        Assert.Empty(Load(MainPacket(1024, 2, source.FileId, source.FileId)));
        byte[][] manyIds = Enumerable.Range(0, 32769).Select(i => MD5.HashData(BitConverter.GetBytes(i))).ToArray();
        Assert.Empty(Load(MainPacket(1024, 1, manyIds)));

        // File descriptions: empty name, ≤16 KiB file whose two hashes differ, absurd lengths.
        byte[] id = source.FileId;
        Assert.Empty(Load(main, NaivePar2.Packet(setId, NaivePar2.FileDesc, DescBody(id, source.Md5, source.Md5First16K, 3000, [0, 0, 0, 0]))));
        Assert.Empty(Load(main, NaivePar2.Packet(setId, NaivePar2.FileDesc, DescBody(id, source.Md5, new byte[16], 3000, "ok.bin"u8.ToArray()))));
        Assert.Empty(Load(main, NaivePar2.Packet(setId, NaivePar2.FileDesc, DescBody(id, source.Md5, source.Md5, ulong.MaxValue, "ok.bin"u8.ToArray()))));
        Assert.Empty(Load(main, NaivePar2.Packet(setId, NaivePar2.FileDesc, DescBody(id, source.Md5, source.Md5, 1UL << 40, "ok.bin"u8.ToArray()))));

        // IFSC with the wrong number of entries: the set loads but has no block checksums.
        byte[] shortIfsc = NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(source, 1024)[..^20]);
        Par2Set noBlocks = Assert.Single(Load(main, desc, shortIfsc));
        Assert.Null(noBlocks.Files[0].Blocks);

        // Recovery packets: exponent out of range, wrong data length, duplicate exponent.
        byte[] slice1024 = new byte[1024];
        Par2Set recovery = Assert.Single(Load(main, desc, ifsc,
            NaivePar2.RecoveryPacket(setId, 65535, slice1024),
            NaivePar2.RecoveryPacket(setId, 5, new byte[1028]),
            NaivePar2.RecoveryPacket(setId, 3, slice1024),
            NaivePar2.RecoveryPacket(setId, 3, slice1024)));
        Assert.Equal(new[] { 3 }, recovery.RecoverySlices.Select(r => r.Exponent));

        // A name with path components is kept as stored; only the local file name is sanitized when used.
        var nested = new NaivePar2.Source("../../evil/x.bin", TestData.Random(10, 3));
        var nestedSorted = new List<NaivePar2.Source> { nested };
        byte[] nestedId = NaivePar2.SetId(nestedSorted, 1024);
        Par2Set evil = Assert.Single(Load(
            NaivePar2.Packet(nestedId, NaivePar2.Main, NaivePar2.MainBody(nestedSorted, 1024)),
            NaivePar2.Packet(nestedId, NaivePar2.FileDesc, NaivePar2.FileDescBody(nested))));
        Assert.Equal("../../evil/x.bin", evil.Files[0].Name);
        Par2VerifyResult verify = Par2Verifier.Verify(evil, dir.Root);
        Assert.Equal(Par2FileState.Missing, Assert.Single(verify.Files).State);
    }

    [Fact]
    public async Task RandomAndMutatedInput_NeverThrows()
    {
        using var dir = new TempDir();
        var (_, par2) = await Par2Fixture.CreateAsync(dir, [6000, 2500], 512, recovery: 3, volumes: 2);
        byte[][] originals = par2.Select(File.ReadAllBytes).ToArray();
        var random = new Random(77);
        string target = dir.PathOf("fuzz.par2");

        for (int round = 0; round < 100; round++)
        {
            byte[] junk = TestData.Random(random.Next(0, 5000), round);
            if (round % 2 == 0 && junk.Length >= 16) "PAR2\0PKT"u8.CopyTo(junk);
            File.WriteAllBytes(target, junk);
            Assert.Empty(Par2Set.LoadAll([target]));
        }

        for (int round = 0; round < 150; round++)
        {
            byte[] bytes = (byte[])originals[random.Next(originals.Length)].Clone();
            for (int m = random.Next(1, 12); m > 0; m--)
            {
                int at = random.Next(bytes.Length);
                switch (random.Next(3))
                {
                    case 0:
                        bytes[at] = (byte)random.Next(256);
                        break;
                    case 1:
                        bytes = bytes[..at];
                        break;
                    default:
                        bytes = [.. bytes[..at], .. TestData.Random(random.Next(1, 200), round), .. bytes[at..]];
                        break;
                }
                if (bytes.Length == 0) break;
            }
            File.WriteAllBytes(target, bytes);
            foreach (Par2Set set in Par2Set.LoadAll([target]))
            {
                Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root);
                Assert.Equal(set.Files.Count, result.Files.Count);
            }
        }
    }

    [Fact]
    public async Task SeveralSets_LoadAllReturnsEach_LoadPicksTheLargest()
    {
        using var dir = new TempDir();
        string a1 = dir.Write("a1.bin", TestData.Random(3000, 1));
        string a2 = dir.Write("a2.bin", TestData.Random(4000, 2));
        string b1 = dir.Write("b1.bin", TestData.Random(5000, 3));
        IReadOnlyList<string> setA = await Par2Creator.CreateAsync([a1, a2], dir.PathOf("A"), 1024, 2);
        IReadOnlyList<string> setB = await Par2Creator.CreateAsync([b1], dir.PathOf("B"), 1024, 1);

        IReadOnlyList<Par2Set> all = Par2Set.LoadAll(setB.Concat(setA));
        Assert.Equal(2, all.Count);
        Assert.Equal(2, all[0].Files.Count);
        Assert.Single(all[1].Files);
        Assert.Equal(all[0].RecoverySetId, Par2Set.Load(setB.Concat(setA)).RecoverySetId);

        Assert.Equal("b1.bin", Assert.Single(Par2Set.LoadFromFolder(dir.Root, "B")!.Files).Name);
        Assert.Equal(2, Par2Set.LoadFromFolder(dir.Root)!.Files.Count);
        Assert.Null(Par2Set.LoadFromFolder(dir.Root, "C"));
        Assert.Null(Par2Set.LoadFromFolder(dir.PathOf("nope")));

        // A PAR2 file with an obfuscated name is still read when passed explicitly.
        string hidden = dir.Write("8f2a9c", File.ReadAllBytes(setB[0]));
        Assert.Equal("b1.bin", Assert.Single(Par2Set.Load([hidden]).Files).Name);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void FakeHeadersClaimingTheRestOfTheFile_DoNotCauseQuadraticWork()
    {
        using var dir = new TempDir();
        const int size = 8 << 20;
        var bytes = new byte[size];
        for (int at = 0; at + 64 <= size; at += 64)
        {
            "PAR2\0PKT"u8.CopyTo(bytes.AsSpan(at));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(at + 8), (ulong)((size - at) & ~3));
            "PAR 2.0\0RecvSlic"u8.CopyTo(bytes.AsSpan(at + 48));
        }
        string path = dir.Write("hostile.par2", bytes);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(Par2Set.LoadAll([path])); // unbounded, this would hash about 512 GB
        Assert.True(watch.Elapsed < TestTiming.Limit(20_000), $"took {watch.Elapsed}");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void HostileSet_ManyTinyFilesWithAHugeSlice_VerifiesWithinBounds()
    {
        using var dir = new TempDir();
        const long slice = 256L << 20;
        const int count = 40;
        var ids = new byte[count][];
        var packets = new List<byte[]>();
        for (int i = 0; i < count; i++)
        {
            ids[i] = MD5.HashData(BitConverter.GetBytes(i));
            dir.Write($"tiny{i}.bin", [(byte)i]);
        }
        byte[] setId = MainId(slice, count, ids);
        packets.Add(MainPacket(slice, count, ids));
        for (int i = 0; i < count; i++)
        {
            byte[] claimedMd5 = MD5.HashData(new[] { (byte)(i ^ 0xFF) });
            packets.Add(NaivePar2.Packet(setId, NaivePar2.FileDesc, DescBody(ids[i], claimedMd5, claimedMd5, 1, Encoding.ASCII.GetBytes($"tiny{i}.bin"))));
            // The CRC is crafted to match the data on disk, so only the MD5 over 256 MB of padding could tell.
            uint crc = Gleaner.Core.Decoding.Crc32.Combine(Gleaner.Core.Decoding.Crc32.Compute([(byte)i]), Par2Verifier.ZeroCrc(slice - 1), slice - 1);
            var ifsc = new byte[36];
            ids[i].CopyTo(ifsc, 0);
            MD5.HashData(BitConverter.GetBytes(i + 1000)).CopyTo(ifsc, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(ifsc.AsSpan(32), crc);
            packets.Add(NaivePar2.Packet(setId, NaivePar2.Ifsc, ifsc));
        }
        string path = dir.Write("hostile.par2", packets.SelectMany(p => p).ToArray());
        Par2Set set = Par2Set.Load([path]);
        Assert.Equal(count, set.Files.Count);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Par2VerifyResult result = Par2Verifier.Verify(set, dir.Root, null, 300L << 20, CancellationToken.None);

        Assert.True(watch.Elapsed < TestTiming.Limit(20_000), $"took {watch.Elapsed}"); // unbounded: 10 GB of zeros
        Assert.All(result.Files, f =>
        {
            Assert.Equal(Par2FileState.Damaged, f.State);
            Assert.Equal(new[] { 0 }, f.BadBlocks);
        });
    }

    private static byte[] ReadSlice(Par2RecoverySlice slice, int size)
    {
        var data = new byte[size];
        using var stream = File.OpenRead(slice.Path);
        stream.Position = slice.DataOffset;
        stream.ReadExactly(data);
        return data;
    }

    private static byte[] MainBody(long sliceSize, uint recoverable, byte[][] ids)
    {
        var body = new byte[12 + (16 * ids.Length)];
        BinaryPrimitives.WriteUInt64LittleEndian(body, (ulong)sliceSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), recoverable);
        for (int i = 0; i < ids.Length; i++) ids[i].CopyTo(body, 12 + (16 * i));
        return body;
    }

    private static byte[] MainId(long sliceSize, uint recoverable, params byte[][] ids) => MD5.HashData(MainBody(sliceSize, recoverable, ids));

    /// <summary>A Main packet whose set id is the MD5 of its body (as a valid one), with arbitrary contents.</summary>
    private static byte[] MainPacket(long sliceSize, uint recoverable, params byte[][] ids) =>
        NaivePar2.Packet(MainId(sliceSize, recoverable, ids), NaivePar2.Main, MainBody(sliceSize, recoverable, ids));

    private static byte[] DescFor(byte[] setId, NaivePar2.Source source) => NaivePar2.Packet(setId, NaivePar2.FileDesc, NaivePar2.FileDescBody(source));

    private static byte[] DescBody(byte[] fileId, byte[] md5, byte[] md516K, ulong length, byte[] name)
    {
        var body = new byte[56 + ((name.Length + 3) / 4 * 4)];
        fileId.CopyTo(body, 0);
        md5.CopyTo(body, 16);
        md516K.CopyTo(body, 32);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), length);
        name.CopyTo(body, 56);
        return body;
    }

    [Fact]
    public void NamesAreDecodedAsUtf8_ThenTheFallbackCharset_ThenWindows1252()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var dir = new TempDir();
        byte[] western = [0x63, 0x61, 0x66, 0xE9, 0x2E, 0x74, 0x78, 0x74]; // "café.txt" in Windows-1252; E9 2E is not CP949
        var cases = new (string Charset, byte[] Raw, string Expected)[]
        {
            ("euc-kr", Encoding.UTF8.GetBytes("한글 파일.mkv"), "한글 파일.mkv"), // valid UTF-8 always wins
            ("windows-1252", Encoding.UTF8.GetBytes("한글 파일.mkv"), "한글 파일.mkv"),
            ("ks_c_5601-1987", Encoding.GetEncoding(949).GetBytes("한글 파일.mkv"), "한글 파일.mkv"), // the fallback charset
            ("windows-1252", Encoding.GetEncoding(1252).GetBytes("Don’t – café.txt"), "Don’t – café.txt"),
            ("euc-kr", western, "café.txt"), // not decodable with the fallback either: Windows-1252
            ("", "plain.txt"u8.ToArray(), "plain.txt"),
        };
        int round = 0;
        foreach ((string charset, byte[] raw, string expected) in cases)
        {
            string path = WriteNamedSet(dir, $"n{round++}.par2", raw);
            Encoding fallback = Charsets.Resolve(charset);
            Assert.Equal(expected, Assert.Single(Par2Set.Load([path], fallback).Files).Name);
            Assert.Equal(expected, Assert.Single(Par2Set.LoadAll([path], fallback)).Files[0].Name);
            Assert.Equal(expected, Assert.Single(Par2Set.LoadFromFolder(dir.Root, Path.GetFileNameWithoutExtension(path), fallback)!.Files).Name);
        }

        // Without a fallback the system ANSI code page is used; Windows-1252 still catches what it cannot decode.
        Assert.Equal("café.txt", Charsets.DecodeName(western, Charsets.Resolve("euc-kr")));
        Assert.Equal(Charsets.DecodeName(western, Charsets.SystemDefault), Assert.Single(Par2Set.Load([WriteNamedSet(dir, "d.par2", western)]).Files).Name);
    }

    [Fact]
    public void UnicodeFilenamePacket_OverridesTheNameOfItsFile()
    {
        using var dir = new TempDir();
        // As QuickPar writes it: the File Description holds the name in the poster's ANSI code page, the Unicode Filename
        // packet (file id + UTF-16LE, zero-padded) the real name.
        byte[] ansi = [0x3F, 0x3F, 0x2E, 0x6D, 0x6B, 0x76]; // "??.mkv"
        string good = WriteNamedSet(dir, "good.par2", ansi, (setId, fileId) => [NaivePar2.Packet(setId, UniFileN, UnicodeBody(fileId, Encoding.Unicode.GetBytes("한글 영화.mkv")))]);
        Assert.Equal("한글 영화.mkv", Assert.Single(Par2Set.Load([good]).Files).Name);

        // One for another file id, or with an unpaired surrogate or no name, is ignored.
        string bad = WriteNamedSet(dir, "bad.par2", ansi, (setId, fileId) =>
        [
            NaivePar2.Packet(setId, UniFileN, UnicodeBody(MD5.HashData(fileId), Encoding.Unicode.GetBytes("other.mkv"))),
            NaivePar2.Packet(setId, UniFileN, UnicodeBody(fileId, [0x00, 0xD8, 0x78, 0x00])),
            NaivePar2.Packet(setId, UniFileN, UnicodeBody(fileId, [])),
        ]);
        Assert.Equal("??.mkv", Assert.Single(Par2Set.Load([bad]).Files).Name);
    }

    [Fact]
    public void UnicodeFilenamePacket_NamesItsFile_WhateverNameItsFileDescriptionsGive()
    {
        using var dir = new TempDir();
        var x = new NaivePar2.Source("x.bin", TestData.Random(5000, 7));
        IReadOnlyList<NaivePar2.Source> files = [x];
        byte[] setId = NaivePar2.SetId(files, 1024);
        byte[] DescNaming(string name) =>
            NaivePar2.Packet(setId, NaivePar2.FileDesc, DescBody(x.FileId, x.Md5, x.Md5First16K, (ulong)x.Data.Length, Encoding.UTF8.GetBytes(name)));
        string index = dir.Write("x.par2",
        [
            .. NaivePar2.Packet(setId, NaivePar2.Main, NaivePar2.MainBody(files, 1024)),
            .. DescNaming(@"..\x.bin"),
            .. NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(x, 1024)),
            .. NaivePar2.Packet(setId, UniFileN, UnicodeBody(x.FileId, Encoding.Unicode.GetBytes("x.bin"))),
        ]);
        // The volume repeats the File Description under another name.
        string volume = dir.Write("x.vol0+1.par2", DescNaming("y.bin"));

        Assert.Equal("x.bin", Assert.Single(Par2Set.Load([index, volume]).Files).Name);
    }

    [Fact]
    public void NameInTheFallbackCharset_WithABackslashAsItsSecondByte_IsOneFileName()
    {
        using var dir = new TempDir();
        // "表x.bin" in Shift-JIS: 0x95 0x5C 'x'...; 0x5C is '\' in ASCII.
        string path = WriteNamedSet(dir, "x.par2", [0x95, 0x5C, .. Encoding.ASCII.GetBytes("x.bin")]);

        Par2Set set = Par2Set.Load([path], Charsets.Resolve("shift_jis"));

        Assert.Equal("表x.bin", Assert.Single(set.Files).Name);
        Assert.Equal(dir.PathOf("表x.bin"), Par2Format.TargetPaths(set.Files, dir.Root)[0]);
    }

    [Fact]
    public void FilesOfTheNonRecoverySet_AreKeptApart()
    {
        using var dir = new TempDir();
        // The Main packet lists x.bin in the recovery set and readme.txt in the non-recovery set; both have a File
        // Description.
        var x = new NaivePar2.Source("x.bin", TestData.Random(3000, 7));
        var readme = new NaivePar2.Source("readme.txt", TestData.Random(100, 3));
        byte[] setId = MainId(1024, 1, x.FileId, readme.FileId);
        string path = dir.Write("x.par2",
        [
            .. MainPacket(1024, 1, x.FileId, readme.FileId),
            .. DescFor(setId, x),
            .. NaivePar2.Packet(setId, NaivePar2.Ifsc, NaivePar2.IfscBody(x, 1024)),
            .. DescFor(setId, readme),
        ]);

        Par2Set set = Par2Set.Load([path]);

        Assert.Equal("x.bin", Assert.Single(set.Files).Name);
        Assert.Equal("readme.txt", Assert.Single(set.NonRecoverableFiles).Name);
    }

    private const string UniFileN = "PAR 2.0\0UniFileN";

    private static byte[] UnicodeBody(byte[] fileId, byte[] utf16)
    {
        var body = new byte[16 + Math.Max(4, (utf16.Length + 3) / 4 * 4)];
        fileId.CopyTo(body, 0);
        utf16.CopyTo(body, 16);
        return body;
    }

    /// <summary>A one-file set: Main + File Description with <paramref name="rawName"/> as stored name, plus extra packets.</summary>
    private static string WriteNamedSet(TempDir dir, string fileName, byte[] rawName, Func<byte[], byte[], byte[][]>? extra = null)
    {
        byte[] data = TestData.Random(100, rawName.Length);
        byte[] md5 = MD5.HashData(data);
        byte[] fileId = MD5.HashData([.. md5, .. BitConverter.GetBytes((ulong)data.Length), .. rawName]);
        byte[] setId = MainId(64, 1, fileId);
        var packets = new List<byte[]>
        {
            MainPacket(64, 1, fileId),
            NaivePar2.Packet(setId, NaivePar2.FileDesc, DescBody(fileId, md5, md5, (ulong)data.Length, rawName)),
        };
        if (extra is not null) packets.AddRange(extra(setId, fileId));
        return dir.Write(fileName, packets.SelectMany(p => p).ToArray());
    }
}
