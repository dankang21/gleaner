using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

public sealed class HeaderCacheTests
{
    private static readonly Guid Server = Guid.NewGuid();
    private const string Group = "alt.binaries.test";

    [Fact]
    public void Load_MissingFile_ReturnsZeroAndCreatesNothing()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);

        Assert.Equal(0, cache.Load(Server, Group, _ => Assert.Fail("no headers expected")));
        Assert.Equal(0, cache.GetSize(Server, Group));
        Assert.False(Directory.Exists(paths.DataDir));
    }

    [Fact]
    public void AppendThenLoad_RoundtripsEveryFieldIncludingExtremes()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        var headers = new List<ArticleHeader>
        {
            H(0, "", "", "", default, 0, 0),
            H(1, "Ünïcödé 日本語 설명 😀 \"quoted\"", "Poster <p@example.com>", "abc.def@example.com",
                new DateTime(2026, 12, 4, 12, 34, 56, DateTimeKind.Utc).AddTicks(1_234_567), int.MaxValue, int.MaxValue),
            H(long.MaxValue, "control \t\r\n\0 chars", "x", "<kept.as.is@x>", DateTime.MaxValue, int.MinValue, int.MinValue),
            H(long.MinValue, new string('s', 10_000), new string('f', 300), new string('m', 500), DateTime.MinValue, -1, -1),
            H(-1, "date before previous", "x", "y", new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1, 2),
            H(5, "local kind is stored by ticks", "x", "z", new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Local), 3, 4),
        };

        cache.Append(Server, Group, headers);
        var loaded = LoadAll(cache, Group);

        Assert.Equal(headers.Count, loaded.Count);
        for (int i = 0; i < headers.Count; i++) AssertHeader(headers[i], loaded[i]);
        Assert.All(loaded, h => Assert.Equal(DateTimeKind.Utc, h.DateUtc.Kind));
    }

    [Fact]
    public void Appends_KeepOrderAcrossBlocks()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        var all = new List<ArticleHeader>();
        foreach (var (first, count) in new[] { (1000L, 1), (5L, 250), (100_000L, 3000), (7L, 2) })
        {
            var batch = CreateHeaders(first, count, seed: (int)first);
            cache.Append(Server, Group, batch);
            all.AddRange(batch);
        }

        var loaded = LoadAll(cache, Group);
        Assert.Equal(all.Count, loaded.Count);
        for (int i = 0; i < all.Count; i++) AssertHeader(all[i], loaded[i]);
        Assert.Equal(4, CountBlocks(dir.CreatePaths()));
    }

    [Fact]
    public void Append_EmptyListOrOnlyNulls_WritesNothing()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, Group, []);
        cache.Append(Server, Group, [null!, null!]);
        Assert.False(File.Exists(paths.GetHeaderFile(Server, Group)));

        cache.Append(Server, Group, [null!, H(1, "a", "b", "c", default, 1, 1), null!]);
        Assert.Equal(1, cache.Load(Server, Group, _ => { }));
        Assert.Equal(1, CountBlocks(paths));
    }

    [Fact]
    public void LongStringsAreCutWithoutSplittingSurrogatePairs_LoneSurrogatesAreReplaced()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        string longSubject = new string('a', HeaderCacheLimits.MaxStringLength - 1) + "😀" + new string('b', 100);
        string longFrom = new string('f', HeaderCacheLimits.MaxStringLength + 5000);
        cache.Append(Server, Group, [H(1, longSubject, longFrom, "a\uD800b\uDC00", default, 1, 1)]);

        var loaded = Assert.Single(LoadAll(cache, Group));
        Assert.Equal(new string('a', HeaderCacheLimits.MaxStringLength - 1), loaded.Subject);
        Assert.Equal(new string('f', HeaderCacheLimits.MaxStringLength), loaded.From);
        Assert.Equal("a�b�", loaded.MessageId);
    }

    [Fact]
    public void FileFormat_MatchesTheDocumentedLayout()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        var headers = CreateHeaders(1, 2000, seed: 1);
        cache.Append(Server, Group, headers);

        byte[] file = File.ReadAllBytes(paths.GetHeaderFile(Server, Group));
        Assert.Equal("GLHC"u8.ToArray(), file[..4]);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4)));
        Assert.Equal(0x47484231u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(8)));
        int compressedLength = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(12));
        Assert.Equal(file.Length - 24, compressedLength);
        Assert.Equal(2000, BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(16)));
        Assert.Equal(Crc32.Compute(file.AsSpan(24)), BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(20)));

        byte[] raw = Inflate(file.AsSpan(24).ToArray());
        long rawFieldBytes = headers.Sum(h => (long)Encoding.UTF8.GetByteCount(h.Subject + h.From + h.MessageId) + 28);
        Assert.True(raw.Length < rawFieldBytes, $"records {raw.Length} bytes vs {rawFieldBytes} bytes of fields");
        Assert.True(file.Length * 3 < raw.Length, $"compressed {file.Length} bytes vs {raw.Length} raw");
        Assert.Equal(cache.GetSize(Server, Group), file.Length);
    }

    [Fact]
    public void HandWrittenBlock_InTheDocumentedEncoding_IsDecoded()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var date = new DateTime(2026, 12, 4, 1, 2, 3, DateTimeKind.Utc).AddTicks(42);
        var records = new RecordWriter()
            .Add(1_000_000, "Subject (1/2)", "Poster <p@x>", "id1@x", date, 750_000, 5800)
            .Add(999_998, "Subject (2/2)", "Poster <p@x>", "id2@x", date.AddSeconds(-30), 12, -3);
        WriteCacheFile(paths, "handmade", [.. FileHeader(), .. Block(records.ToArray(), 2)]);

        var loaded = LoadAll(new HeaderCache(paths), "handmade");

        Assert.Equal(2, loaded.Count);
        AssertHeader(H(1_000_000, "Subject (1/2)", "Poster <p@x>", "id1@x", date, 750_000, 5800), loaded[0]);
        AssertHeader(H(999_998, "Subject (2/2)", "Poster <p@x>", "id2@x", date.AddSeconds(-30), 12, -3), loaded[1]);
    }

    [Fact]
    public void TornTail_LoadReturnsWholeBlocksOnly_AndTheNextAppendCutsTheTail()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        int[] blockSizes = [1, 10, 100, 1000, 5, 300];
        var boundaries = new List<long>();
        var counts = new List<int>();
        long number = 1;
        foreach (int size in blockSizes)
        {
            cache.Append(Server, "reference", CreateHeaders(number, size, seed: size));
            number += size;
            boundaries.Add(cache.GetSize(Server, "reference"));
            counts.Add(size);
        }
        byte[] reference = File.ReadAllBytes(paths.GetHeaderFile(Server, "reference"));
        Assert.Equal(boundaries[^1], reference.Length);

        var cuts = new SortedSet<long> { 0, 1, 4, 7, 8, 9, 23, 24, 25 };
        foreach (long b in boundaries)
        {
            foreach (int delta in new[] { -17, -16, -15, -2, -1, 0, 1, 2, 15, 16, 17 }) cuts.Add(b + delta);
        }
        var random = new Random(42);
        for (int i = 0; i < 60; i++) cuts.Add(random.NextInt64(0, reference.Length));
        cuts.RemoveWhere(c => c < 0 || c > reference.Length);

        var extra = CreateHeaders(5_000_000, 7, seed: 99);
        long extraLength = ExtraBlockLength(extra);
        foreach (long cut in cuts)
        {
            string group = "cut." + cut;
            WriteCacheFile(paths, group, reference.AsSpan(0, (int)cut).ToArray());

            int expected = 0;
            long goodEnd = cut >= 8 ? 8 : 0;
            for (int i = 0; i < boundaries.Count && boundaries[i] <= cut; i++)
            {
                expected += counts[i];
                goodEnd = boundaries[i];
            }
            Assert.Equal(expected, cache.Load(Server, group, _ => { }));

            cache.Append(Server, group, extra);
            var loaded = LoadAll(cache, group);
            Assert.Equal(expected + extra.Count, loaded.Count);
            for (int i = 0; i < extra.Count; i++) AssertHeader(extra[i], loaded[expected + i]);
            // Cut back to the end of the last whole block (or a fresh file header) before appending.
            Assert.Equal(Math.Max(goodEnd, 8) + extraLength, cache.GetSize(Server, group));
        }
    }

    [Fact]
    public void TruncatedWhileRunning_IsDetectedByTheNextAppend()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, Group, CreateHeaders(1, 100, 1));
        long firstEnd = cache.GetSize(Server, Group);
        cache.Append(Server, Group, CreateHeaders(101, 100, 2));
        cache.Append(Server, Group, CreateHeaders(201, 100, 3));

        string file = paths.GetHeaderFile(Server, Group);
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Write)) fs.SetLength(firstEnd + 20);
        cache.Append(Server, Group, CreateHeaders(1001, 10, 4));

        var numbers = LoadAll(cache, Group).Select(h => h.Number).ToList();
        Assert.Equal(Enumerable.Range(1, 100).Select(i => (long)i).Concat(Enumerable.Range(1001, 10).Select(i => (long)i)), numbers);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(5000)]
    public void GarbageTail_IsIgnoredByLoad_AndCutByAppend(int garbageLength)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        var first = CreateHeaders(1, 500, 7);
        cache.Append(Server, Group, first);
        long validLength = cache.GetSize(Server, Group);

        var garbage = new byte[garbageLength];
        new Random(garbageLength).NextBytes(garbage);
        if (garbageLength >= 16)
        {
            // Looks like the start of a block whose payload never fully reached the disk.
            BinaryPrimitives.WriteUInt32LittleEndian(garbage, 0x47484231);
            BinaryPrimitives.WriteInt32LittleEndian(garbage.AsSpan(4), Math.Max(1, garbageLength - 16));
            BinaryPrimitives.WriteInt32LittleEndian(garbage.AsSpan(8), 3);
        }
        AppendBytes(paths.GetHeaderFile(Server, Group), garbage);
        var reopened = new HeaderCache(paths);

        Assert.Equal(500, reopened.Load(Server, Group, _ => { }));
        var second = CreateHeaders(10_001, 20, 8);
        reopened.Append(Server, Group, second);

        Assert.Equal(validLength + ExtraBlockLength(second), reopened.GetSize(Server, Group));
        var loaded = LoadAll(reopened, Group);
        Assert.Equal(520, loaded.Count);
        AssertHeader(second[^1], loaded[^1]);
    }

    [Fact]
    public void CorruptPayloadInTheMiddle_SkipsOnlyThatBlock()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, Group, CreateHeaders(1, 100, 1));
        long firstEnd = cache.GetSize(Server, Group);
        cache.Append(Server, Group, CreateHeaders(101, 100, 2));
        cache.Append(Server, Group, CreateHeaders(201, 100, 3));

        string file = paths.GetHeaderFile(Server, Group);
        byte[] bytes = File.ReadAllBytes(file);
        bytes[firstEnd + 16 + 40] ^= 0x5A;
        File.WriteAllBytes(file, bytes);
        var reopened = new HeaderCache(paths);

        var numbers = LoadAll(reopened, Group).Select(h => h.Number).ToList();
        Assert.Equal(Range(1, 100).Concat(Range(201, 100)), numbers);

        reopened.Append(Server, Group, CreateHeaders(301, 5, 4));
        Assert.Equal(Range(1, 100).Concat(Range(201, 100)).Concat(Range(301, 5)), LoadAll(reopened, Group).Select(h => h.Number));
    }

    [Fact]
    public void CorruptBlockHeaderInTheMiddle_IsSkipped_AndTheBlocksAfterItSurviveTheNextAppend()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, Group, CreateHeaders(1, 100, 1));
        long firstEnd = cache.GetSize(Server, Group);
        cache.Append(Server, Group, CreateHeaders(101, 100, 2));
        cache.Append(Server, Group, CreateHeaders(201, 100, 3));
        long thirdEnd = cache.GetSize(Server, Group);

        string file = paths.GetHeaderFile(Server, Group);
        byte[] bytes = File.ReadAllBytes(file);
        bytes[firstEnd] ^= 0xFF; // the magic of block 2
        File.WriteAllBytes(file, bytes);
        var reopened = new HeaderCache(paths);

        Assert.Equal(Range(1, 100).Concat(Range(201, 100)), LoadAll(reopened, Group).Select(h => h.Number));
        reopened.Append(Server, Group, CreateHeaders(301, 5, 4));
        Assert.True(reopened.GetSize(Server, Group) > thirdEnd);
        Assert.Equal(Range(1, 100).Concat(Range(201, 100)).Concat(Range(301, 5)), LoadAll(reopened, Group).Select(h => h.Number));
    }

    [Fact]
    public void BlockLengthDamagedToPointIntoTheNextBlock_OnlyThatBlockIsLost()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, "source", CreateHeaders(1, 100, 1));
        long firstEnd = cache.GetSize(Server, "source");
        cache.Append(Server, "source", CreateHeaders(101, 100, 2));
        long secondEnd = cache.GetSize(Server, "source");
        cache.Append(Server, "source", CreateHeaders(201, 100, 3));
        long thirdEnd = cache.GetSize(Server, "source");
        cache.Append(Server, "source", CreateHeaders(301, 100, 4));

        // Block 2 now claims to end in the middle of block 3: trusting that length would skip block 3 as well.
        byte[] bytes = File.ReadAllBytes(paths.GetHeaderFile(Server, "source"));
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)firstEnd + 4));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan((int)firstEnd + 4), length + (int)((thirdEnd - secondEnd) / 2));
        WriteCacheFile(paths, "loaded", bytes);
        WriteCacheFile(paths, "appended", bytes);

        var expected = Range(1, 100).Concat(Range(201, 200)).ToList();
        Assert.Equal(expected, LoadAll(cache, "loaded").Select(h => h.Number));

        cache.Append(Server, "appended", CreateHeaders(1001, 3, 5)); // no Load before: the append scans by itself
        Assert.Equal(bytes.Length + ExtraBlockLength(CreateHeaders(1001, 3, 5)), cache.GetSize(Server, "appended"));
        Assert.Equal(expected.Concat(Range(1001, 3)), LoadAll(cache, "appended").Select(h => h.Number));
    }

    [Fact]
    public void AnySingleDamagedByte_CostsOnlyTheBlockItIsIn_OnLoadAndOnAppendWithoutLoad()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        var starts = new List<long>();
        var ends = new List<long>();
        var numbers = new List<long[]>();
        long number = 1;
        foreach (int size in new[] { 50, 120, 7, 300, 60 })
        {
            starts.Add(Math.Max(8, cache.GetSize(Server, "reference")));
            var batch = CreateHeaders(number, size, seed: size);
            cache.Append(Server, "reference", batch);
            ends.Add(cache.GetSize(Server, "reference"));
            numbers.Add(batch.Select(h => h.Number).ToArray());
            number += size + 1000;
        }
        byte[] reference = File.ReadAllBytes(paths.GetHeaderFile(Server, "reference"));

        var random = new Random(2026);
        var offsets = new List<long>();
        for (int b = 0; b < starts.Count; b++)
        {
            for (int i = 0; i < 18; i++) offsets.Add(starts[b] + i); // the whole block header and the zlib header
            for (int i = 0; i < 6; i++) offsets.Add(random.NextInt64(starts[b] + 18, ends[b]));
        }
        var extra = CreateHeaders(9_000_000, 3, seed: 5);

        for (int c = 0; c < offsets.Count; c++)
        {
            long offset = offsets[c];
            int damagedBlock = starts.FindLastIndex(s => s <= offset);
            byte[] bytes = (byte[])reference.Clone();
            bytes[offset] ^= (byte)random.Next(1, 256);
            var expected = numbers.Where((_, i) => i != damagedBlock).SelectMany(n => n).ToList();

            WriteCacheFile(paths, "load." + c, bytes);
            var loaded = LoadAll(cache, "load." + c).Select(h => h.Number).ToList();
            Assert.True(expected.SequenceEqual(loaded), $"damage at {offset} (block {damagedBlock}): loaded {loaded.Count} headers, expected {expected.Count}");

            // Fresh file, no Load in this process: the append has to find the end of the last intact block itself.
            WriteCacheFile(paths, "append." + c, bytes);
            cache.Append(Server, "append." + c, extra);
            loaded = LoadAll(cache, "append." + c).Select(h => h.Number).ToList();
            Assert.True(expected.Concat(extra.Select(h => h.Number)).SequenceEqual(loaded), $"append after damage at {offset} (block {damagedBlock})");
            if (damagedBlock < starts.Count - 1)
            {
                Assert.True(cache.GetSize(Server, "append." + c) > reference.Length, $"append after damage at {offset} cut intact blocks");
            }
        }
    }

    [Theory]
    [InlineData("zeros")]
    [InlineData("random")]
    [InlineData("block-lookalikes")]
    public void GarbageBetweenBlocks_IsSkipped_AndNotCutByAppend(string kind)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        byte[] first = Block(new RecordWriter().Add(1, "first", "p", "f@x", date, 1, 1).ToArray(), 1);
        byte[] second = Block(new RecordWriter().Add(2, "second", "p", "s@x", date, 1, 1).ToArray(), 1);
        byte[] third = Block(new RecordWriter().Add(3, "third", "p", "t@x", date, 1, 1).ToArray(), 1);
        byte[] garbage = kind switch
        {
            "zeros" => new byte[300_000],
            "random" => RandomBytes(300_000, 11),
            _ => BlockLookalikes(300_000),
        };
        byte[] content = [.. FileHeader(), .. first, .. garbage, .. second, .. third];
        WriteCacheFile(paths, "loaded", content);
        WriteCacheFile(paths, "appended", content);
        var cache = new HeaderCache(paths);

        Assert.Equal(new[] { "first", "second", "third" }, LoadAll(cache, "loaded").Select(h => h.Subject));

        cache.Append(Server, "appended", [H(4, "fourth", "p", "4@x", date, 1, 1)]);
        Assert.True(cache.GetSize(Server, "appended") > content.Length);
        Assert.Equal(new[] { "first", "second", "third", "fourth" }, LoadAll(cache, "appended").Select(h => h.Subject));

        // Lookalikes: magic, plausible length/count and a zlib header, but the checksum does not match.
        static byte[] BlockLookalikes(int length)
        {
            var bytes = new byte[length];
            for (int pos = 0; pos + 20 <= length; pos += 20)
            {
                var span = bytes.AsSpan(pos);
                BinaryPrimitives.WriteUInt32LittleEndian(span, 0x47484231);
                BinaryPrimitives.WriteInt32LittleEndian(span[4..], 1000);
                BinaryPrimitives.WriteInt32LittleEndian(span[8..], 5);
                BinaryPrimitives.WriteUInt32LittleEndian(span[12..], 12345);
                span[16] = 0x78;
                span[17] = 0x01;
            }
            return bytes;
        }
    }

    [Fact]
    public void DamageInTheMiddleAndATornTail_AppendWithoutLoadCutsOnlyTheTail()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, "source", CreateHeaders(1, 100, 1));
        long firstEnd = cache.GetSize(Server, "source");
        cache.Append(Server, "source", CreateHeaders(101, 100, 2));
        cache.Append(Server, "source", CreateHeaders(201, 100, 3));
        long thirdEnd = cache.GetSize(Server, "source");
        cache.Append(Server, "source", CreateHeaders(301, 100, 4));
        long fourthEnd = cache.GetSize(Server, "source");

        byte[] bytes = File.ReadAllBytes(paths.GetHeaderFile(Server, "source"));
        bytes[firstEnd + 16 + 30] ^= 0x10; // payload of block 2
        byte[] torn = bytes.AsSpan(0, (int)((thirdEnd + fourthEnd) / 2)).ToArray(); // block 4 only half written
        WriteCacheFile(paths, Group, torn);

        var extra = CreateHeaders(1001, 4, 5);
        cache.Append(Server, Group, extra);

        Assert.Equal(thirdEnd + ExtraBlockLength(extra), cache.GetSize(Server, Group));
        Assert.Equal(Range(1, 100).Concat(Range(201, 100)).Concat(Range(1001, 4)), LoadAll(cache, Group).Select(h => h.Number));
    }

    [Fact]
    public void CancelledLoad_DoesNotSteerTheNextAppend()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, Group, CreateHeaders(1, 100, 1));
        cache.Append(Server, Group, CreateHeaders(101, 100, 2));
        long validEnd = cache.GetSize(Server, Group);
        AppendBytes(paths.GetHeaderFile(Server, Group), RandomBytes(40, 3)); // torn tail

        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => cache.Load(Server, Group, _ => cts.Cancel(), cts.Token));

        var extra = CreateHeaders(1001, 2, 3);
        cache.Append(Server, Group, extra);
        Assert.Equal(validEnd + ExtraBlockLength(extra), cache.GetSize(Server, Group));
        Assert.Equal(Range(1, 200).Concat(Range(1001, 2)), LoadAll(cache, Group).Select(h => h.Number));
    }

    [Theory]
    [InlineData("random")]
    [InlineData("empty")]
    [InlineData("short")]
    [InlineData("future-version")]
    public void ForeignFile_LoadsNothing_AndIsReplacedByTheNextAppend(string kind)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        byte[] content = kind switch
        {
            "random" => RandomBytes(10_000, 3),
            "empty" => [],
            "short" => "GLH"u8.ToArray(),
            _ => [.. "GLHC"u8, 2, 0, 0, 0, .. RandomBytes(100, 4)],
        };
        WriteCacheFile(paths, Group, content);
        var cache = new HeaderCache(paths);

        Assert.Equal(0, cache.Load(Server, Group, _ => { }));
        var headers = CreateHeaders(1, 10, 5);
        cache.Append(Server, Group, headers);

        Assert.Equal(10, cache.Load(Server, Group, _ => { }));
        Assert.Equal(8 + ExtraBlockLength(headers), cache.GetSize(Server, Group));
    }

    [Fact]
    public void HostileBlocks_WithValidChecksums_AreSkippedWithoutThrowing()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        byte[] before = Block(new RecordWriter().Add(1, "before", "p", "b@x", date, 1, 1).ToArray(), 1);
        byte[] after = Block(new RecordWriter().Add(2, "after", "p", "a@x", date, 1, 1).ToArray(), 1);
        byte[] oneRecord = new RecordWriter().Add(7, "s", "f", "m", date, 1, 1).ToArray();
        var tenWriter = new RecordWriter();
        for (int i = 0; i < 10; i++) tenWriter.Add(100 + i, "subject number " + i, "poster", "id" + i + "@x", date, 1, 1);
        byte[] tenZlib = Zlib(tenWriter.ToArray());

        var hostile = new Dictionary<string, byte[]>
        {
            ["count too high"] = Block(oneRecord, 2),
            ["count too low"] = Block([.. oneRecord, .. oneRecord], 1),
            ["count zero with data"] = Block(oneRecord, 0),
            ["string longer than block"] = Block(new RecordWriter().Raw(0, 1UL << 40).ToArray(), 1),
            ["overlong varint"] = Block([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01], 1),
            ["varint overflow"] = Block([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x02], 1),
            ["date beyond max"] = Block(new RecordWriter().Raw(0, 0, 0, 0, ZigZag(315_537_897_600), 0, 0, 0).ToArray(), 1),
            ["negative date"] = Block(new RecordWriter().Raw(0, 0, 0, 0, ZigZag(-1), 0, 0, 0).ToArray(), 1),
            ["sub-second ticks out of range"] = Block(new RecordWriter().Raw(0, 0, 0, 0, 0, 10_000_000, 0, 0).ToArray(), 1),
            ["bytes beyond int"] = Block(new RecordWriter().Raw(0, 0, 0, 0, 0, 0, 1UL << 33, 0).ToArray(), 1),
            ["not zlib"] = BlockFromPayload(RandomBytes(500, 9), 1),
            ["truncated zlib"] = BlockFromPayload(tenZlib[..(tenZlib.Length / 2)], 10),
            ["decompression bomb"] = BlockFromPayload(Zlib(new byte[70 << 20]), 1),
            ["wrong checksum"] = Block(oneRecord, 1, crcOverride: 12345),
        };

        foreach (var (name, block) in hostile)
        {
            string group = "hostile." + name;
            WriteCacheFile(paths, group, [.. FileHeader(), .. before, .. block, .. after]);
            var loaded = LoadAll(new HeaderCache(paths), group);
            Assert.True(loaded.Select(h => h.Subject).SequenceEqual(["before", "after"]),
                $"{name}: got [{string.Join(", ", loaded.Select(h => h.Subject))}]");
        }
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(10, -1)]
    public void HostileBlockHeaders_StopTheLoadCleanly(int compressedLength, int recordCount)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        byte[] before = Block(new RecordWriter().Add(1, "before", "p", "b@x", date, 1, 1).ToArray(), 1);
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x47484231);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), compressedLength);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), recordCount);
        WriteCacheFile(paths, Group, [.. FileHeader(), .. before, .. header, .. RandomBytes(100, 1)]);
        var cache = new HeaderCache(paths);

        Assert.Equal(new[] { "before" }, LoadAll(cache, Group).Select(h => h.Subject));
        cache.Append(Server, Group, [H(2, "after", "p", "a@x", date, 1, 1)]);
        Assert.Equal(new[] { "before", "after" }, LoadAll(cache, Group).Select(h => h.Subject));
    }

    [Fact]
    public void Rewrite_ReplacesTheCache_AndAppendsContinueAfterIt()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        for (int i = 0; i < 3; i++) cache.Append(Server, Group, CreateHeaders(1 + (i * 1000L), 1000, i));
        var kept = LoadAll(cache, Group).Where(h => h.Number % 3 == 0).ToList();

        cache.Rewrite(Server, Group, kept);

        var loaded = LoadAll(cache, Group);
        Assert.Equal(kept.Count, loaded.Count);
        for (int i = 0; i < kept.Count; i++) AssertHeader(kept[i], loaded[i]);
        Assert.False(File.Exists(paths.GetHeaderFile(Server, Group) + ".tmp"));

        cache.Append(Server, Group, CreateHeaders(10_000, 5, 9));
        Assert.Equal(kept.Count + 5, cache.Load(Server, Group, _ => { }));

        cache.Rewrite(Server, Group, []);
        Assert.Equal(0, cache.Load(Server, Group, _ => { }));
        Assert.Equal(8, cache.GetSize(Server, Group));
    }

    [Fact]
    public void LargeAppendAndRewrite_AreSplitIntoBlocks()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Append(Server, Group, CreateHeaders(1, 100_001, 1));
        Assert.Equal(3, CountBlocks(paths));
        Assert.Equal(100_001, cache.Load(Server, Group, _ => { }));

        cache.Rewrite(Server, Group, Lazy(1, 120_001));
        Assert.Equal(3, CountBlocks(paths));
        long expected = 1;
        int count = cache.Load(Server, Group, h => Assert.Equal(expected++, h.Number));
        Assert.Equal(120_001, count);

        static IEnumerable<ArticleHeader> Lazy(long first, int count)
        {
            for (int i = 0; i < count; i++) yield return H(first + i, "s" + i, "f", "m" + i, default, i, i);
        }
    }

    [Fact]
    public void Delete_RemovesTheCache()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        cache.Delete(Server, Group); // nothing there yet, not even the folder
        cache.Append(Server, Group, CreateHeaders(1, 10, 1));
        Assert.True(cache.GetSize(Server, Group) > 8);

        cache.Delete(Server, Group);

        Assert.False(File.Exists(paths.GetHeaderFile(Server, Group)));
        Assert.Equal(0, cache.GetSize(Server, Group));
        Assert.Equal(0, cache.Load(Server, Group, _ => { }));
        cache.Append(Server, Group, CreateHeaders(1, 3, 2));
        Assert.Equal(3, cache.Load(Server, Group, _ => { }));
    }

    [Fact]
    public void GetSize_GrowsWithEveryAppend()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        long previous = 0;
        for (int i = 0; i < 5; i++)
        {
            cache.Append(Server, Group, CreateHeaders(1 + (i * 100L), 100, i));
            long size = cache.GetSize(Server, Group);
            Assert.True(size > previous);
            previous = size;
        }
    }

    [Fact]
    public void ParallelAppendsToOneGroup_AreAllPresentAsContiguousBlocks()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        const int Workers = 8, AppendsPerWorker = 25, BatchSize = 400;

        Parallel.For(0, Workers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, worker =>
        {
            var cache = new HeaderCache(paths); // separate instances must share the per-file lock
            for (int a = 0; a < AppendsPerWorker; a++)
            {
                long first = (worker * 1_000_000L) + (a * 1000L);
                cache.Append(Server, Group, CreateHeaders(first, BatchSize, worker * 100 + a));
            }
        });

        var loaded = LoadAll(new HeaderCache(paths), Group);
        Assert.Equal(Workers * AppendsPerWorker * BatchSize, loaded.Count);
        Assert.Equal(loaded.Count, loaded.Select(h => h.Number).Distinct().Count());
        for (int i = 0; i < loaded.Count; i += BatchSize)
        {
            long batch = loaded[i].Number / 1000;
            Assert.Equal(0, loaded[i].Number % 1000);
            for (int k = 0; k < BatchSize; k++) Assert.Equal((batch * 1000) + k, loaded[i + k].Number);
        }
        Assert.Equal(Workers * AppendsPerWorker, CountBlocks(paths));
    }

    [Fact]
    public void ParallelAppendsAndLoads_OnSeveralGroups()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var cache = new HeaderCache(paths);
        var errors = new List<string>();

        Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            string group = "group." + (i % 4);
            cache.Append(Server, group, CreateHeaders(i * 1000L, 200, i));
            int seen = 0;
            long previous = long.MinValue;
            bool ordered = true;
            int count = cache.Load(Server, "group." + ((i + 1) % 4), h =>
            {
                seen++;
                if (h.Number % 1000 != 0 && h.Number != previous + 1) ordered = false;
                previous = h.Number;
            });
            if (count != seen || count % 200 != 0 || !ordered)
            {
                lock (errors) errors.Add($"load of group.{(i + 1) % 4}: count {count}, seen {seen}, ordered {ordered}");
            }
        });

        Assert.Empty(errors);
        for (int g = 0; g < 4; g++) Assert.Equal(8 * 200, cache.Load(Server, "group." + g, _ => { }));
    }

    [Fact]
    public void Load_HonoursCancellation()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        cache.Append(Server, Group, CreateHeaders(1, 30_000, 1));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => cache.Load(Server, Group, _ => Assert.Fail("not expected"), cancelled.Token));

        using var cts = new CancellationTokenSource();
        int seen = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => cache.Load(Server, Group, _ =>
        {
            if (++seen == 10_000) cts.Cancel();
        }, cts.Token));
        Assert.InRange(seen, 10_000, 15_000);

        // The file lock was released.
        cache.Append(Server, Group, CreateHeaders(100_000, 1, 2));
        Assert.Equal(30_001, cache.Load(Server, Group, _ => { }));
    }

    [Fact]
    public async Task Load_CallbackException_PropagatesAndReleasesTheLock()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        cache.Append(Server, Group, CreateHeaders(1, 100, 1));

        Assert.Throws<InvalidOperationException>(() => cache.Load(Server, Group, h =>
        {
            if (h.Number == 5) throw new InvalidOperationException("consumer failed");
        }));

        var appender = Task.Run(() => cache.Append(Server, Group, CreateHeaders(101, 1, 2)));
        var finished = await Task.WhenAny(appender, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(ReferenceEquals(appender, finished), "append blocked after a failed load");
        await appender;
        Assert.Equal(101, cache.Load(Server, Group, _ => { }));
    }

    [Fact]
    public void RepeatedPosters_ShareOneStringInstance()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        var headers = new List<ArticleHeader>();
        for (int i = 0; i < 1000; i++) headers.Add(H(i, "s" + i, "poster" + (i % 7) + " <p@x>", "m" + i, default, 1, 1));
        cache.Append(Server, Group, headers);

        var loaded = LoadAll(cache, Group);

        for (int i = 7; i < loaded.Count; i++) Assert.Same(loaded[i - 7].From, loaded[i].From);
        Assert.Equal(headers.Select(h => h.From), loaded.Select(h => h.From));
    }

    [Fact]
    public void Arguments_AreValidated()
    {
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());
        Assert.Throws<ArgumentNullException>(() => new HeaderCache(null!));
        Assert.Throws<ArgumentNullException>(() => cache.Append(Server, null!, []));
        Assert.Throws<ArgumentNullException>(() => cache.Append(Server, Group, null!));
        Assert.Throws<ArgumentNullException>(() => cache.Load(Server, Group, null!));
        Assert.Throws<ArgumentNullException>(() => cache.Rewrite(Server, Group, null!));
    }

    // ---- helpers ---------------------------------------------------------------------------

    internal static List<ArticleHeader> CreateHeaders(long firstNumber, int count, int seed)
    {
        var random = new Random(seed);
        var baseDate = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var list = new List<ArticleHeader>(count);
        for (int i = 0; i < count; i++)
        {
            long number = firstNumber + i;
            long file = number / 50;
            int part = (int)(number % 50) + 1;
            int poster = random.Next(40);
            list.Add(new ArticleHeader
            {
                Number = number,
                Subject = $"Some.Release.Name.{file / 40}.2026.1080p [{(file % 40) + 1:00}/40] - \"some.release.part{(file % 40) + 1:00}.rar\" yEnc ({part}/50)",
                From = $"poster{poster} <poster{poster}@example.com>",
                MessageId = $"part{part}of50.{number:x}{random.Next():x8}@news.example.com",
                DateUtc = baseDate.AddSeconds((number * 3) + random.Next(5)),
                Bytes = 700_000 + random.Next(100_000),
                Lines = 5_000 + random.Next(500),
            });
        }
        return list;
    }

    private static ArticleHeader H(long number, string subject, string from, string messageId, DateTime date, int bytes, int lines) =>
        new() { Number = number, Subject = subject, From = from, MessageId = messageId, DateUtc = date, Bytes = bytes, Lines = lines };

    private static void AssertHeader(ArticleHeader expected, ArticleHeader actual)
    {
        Assert.Equal(expected.Number, actual.Number);
        Assert.Equal(expected.Subject, actual.Subject);
        Assert.Equal(expected.From, actual.From);
        Assert.Equal(expected.MessageId, actual.MessageId);
        Assert.Equal(expected.DateUtc.Ticks, actual.DateUtc.Ticks);
        Assert.Equal(expected.Bytes, actual.Bytes);
        Assert.Equal(expected.Lines, actual.Lines);
    }

    private static List<ArticleHeader> LoadAll(HeaderCache cache, string group)
    {
        var list = new List<ArticleHeader>();
        int count = cache.Load(Server, group, list.Add);
        Assert.Equal(list.Count, count);
        return list;
    }

    private static IEnumerable<long> Range(long first, int count) => Enumerable.Range(0, count).Select(i => first + i);

    /// <summary>Number of blocks in the group file (walks the block headers).</summary>
    private static int CountBlocks(AppPaths paths)
    {
        byte[] file = File.ReadAllBytes(paths.GetHeaderFile(Server, Group));
        int blocks = 0;
        for (long pos = 8; pos + 16 <= file.Length; blocks++)
        {
            Assert.Equal(0x47484231u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)pos)));
            pos += 16 + BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan((int)pos + 4));
        }
        return blocks;
    }

    /// <summary>Size of the block an append of <paramref name="headers"/> produces (measured in a scratch cache).</summary>
    private static long ExtraBlockLength(List<ArticleHeader> headers)
    {
        using var scratch = new TestDirectory();
        var cache = new HeaderCache(scratch.CreatePaths());
        cache.Append(Server, "scratch", headers);
        return cache.GetSize(Server, "scratch") - 8;
    }

    private static void WriteCacheFile(AppPaths paths, string group, byte[] content)
    {
        string file = paths.GetHeaderFile(Server, group);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
    }

    private static void AppendBytes(string file, byte[] bytes)
    {
        using var fs = new FileStream(file, FileMode.Append, FileAccess.Write);
        fs.Write(bytes);
    }

    private static byte[] FileHeader() => [.. "GLHC"u8, 1, 0, 0, 0];

    private static byte[] Block(byte[] records, int recordCount, uint? crcOverride = null) =>
        BlockFromPayload(Zlib(records), recordCount, crcOverride);

    private static byte[] BlockFromPayload(byte[] payload, int recordCount, uint? crcOverride = null)
    {
        var block = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(block, 0x47484231);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(4), payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(8), recordCount);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(12), crcOverride ?? Crc32.Compute(payload));
        payload.CopyTo(block, 16);
        return block;
    }

    private static byte[] Zlib(byte[] data)
    {
        var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(data);
        return ms.ToArray();
    }

    private static byte[] Inflate(byte[] payload)
    {
        using var zlib = new ZLibStream(new MemoryStream(payload), CompressionMode.Decompress);
        var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static ulong ZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));

    /// <summary>Independent implementation of the documented record encoding.</summary>
    private sealed class RecordWriter
    {
        private readonly MemoryStream _stream = new();
        private long _previousNumber;
        private long _previousSeconds;

        public RecordWriter Add(long number, string subject, string from, string messageId, DateTime date, int bytes, int lines)
        {
            Varint(ZigZag(number - _previousNumber));
            _previousNumber = number;
            foreach (string s in new[] { subject, from, messageId })
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(s);
                Varint((ulong)utf8.Length);
                _stream.Write(utf8);
            }
            long seconds = date.Ticks / TimeSpan.TicksPerSecond;
            Varint(ZigZag(seconds - _previousSeconds));
            _previousSeconds = seconds;
            Varint((ulong)(date.Ticks % TimeSpan.TicksPerSecond));
            Varint((uint)((bytes << 1) ^ (bytes >> 31)));
            Varint((uint)((lines << 1) ^ (lines >> 31)));
            return this;
        }

        public RecordWriter Raw(params ulong[] varints)
        {
            foreach (ulong v in varints) Varint(v);
            return this;
        }

        public byte[] ToArray() => _stream.ToArray();

        private void Varint(ulong value)
        {
            while (value >= 0x80)
            {
                _stream.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }
            _stream.WriteByte((byte)value);
        }
    }
}

/// <summary>Limits from the HeaderCache documentation.</summary>
internal static class HeaderCacheLimits
{
    public const int MaxStringLength = 16 * 1024;
}
