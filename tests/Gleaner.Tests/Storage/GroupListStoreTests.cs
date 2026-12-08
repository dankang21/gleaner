using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;
using Xunit.Abstractions;

namespace Gleaner.Tests.Storage;

public sealed class GroupListStoreTests
{
    private static readonly Guid Server = Guid.NewGuid();

    [Fact]
    public void Load_Missing_ReturnsEmptyAndNoTimestamp()
    {
        using var dir = new TestDirectory();
        var store = new GroupListStore(dir.CreatePaths());
        Assert.Empty(store.Load(Server));
        Assert.Null(store.GetTimestamp(Server));
    }

    [Fact]
    public void SaveThenLoad_Roundtrips()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupListStore(paths);
        var groups = new List<NewsGroupInfo>
        {
            new("alt.binaries.test", 1, 5_000_000_000, 'y') { Description = "Test binaries" },
            new("alt.binaries.moderated", 10, 9, 'm'),
            new("comp.lang.c#", 0, 0, 'n') { Description = "" },
            new("de.alt.dateien.日本", -5, long.MaxValue, 'x') { Description = "Ünïcödé 설명 😀" },
            new("alias.group", 3, 4, 'é') { Description = "  spaces  kept  " },
        };

        var before = DateTime.UtcNow;
        store.Save(Server, groups);
        var after = DateTime.UtcNow;

        var loaded = store.Load(Server);
        Assert.Equal(groups.Count, loaded.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            Assert.Equal(groups[i].Name, loaded[i].Name);
            Assert.Equal(groups[i].Low, loaded[i].Low);
            Assert.Equal(groups[i].High, loaded[i].High);
            Assert.Equal(groups[i].Status, loaded[i].Status);
            Assert.Equal(string.IsNullOrEmpty(groups[i].Description) ? null : groups[i].Description, loaded[i].Description);
        }

        var timestamp = store.GetTimestamp(Server);
        Assert.NotNull(timestamp);
        Assert.Equal(DateTimeKind.Utc, timestamp.Value.Kind);
        Assert.InRange(timestamp.Value, before, after);
        Assert.False(File.Exists(paths.GetGroupListFile(Server) + ".tmp"));
    }

    [Fact]
    public void File_IsGzipTextInTheDocumentedFormat()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        new GroupListStore(paths).Save(Server, [new NewsGroupInfo("alt.binaries.x", 100, 200, 'y') { Description = "desc" }]);

        string[] lines = ReadGzipLines(paths.GetGroupListFile(Server));
        Assert.Equal(2, lines.Length);
        string[] header = lines[0].Split(' ');
        Assert.Equal(3, header.Length);
        Assert.Equal("GLEANER-GROUPS", header[0]);
        Assert.Equal("1", header[1]);
        Assert.InRange(long.Parse(header[2]), DateTime.UtcNow.AddMinutes(-5).Ticks, DateTime.UtcNow.Ticks);
        Assert.Equal("alt.binaries.x\t200\t100\ty\tdesc", lines[1]);
    }

    [Fact]
    public void Save_SanitizesDescriptionsAndStatus()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupListStore(paths);
        string longDescription = new string('d', GroupListStore.MaxDescriptionLength - 1) + "😀tail";
        store.Save(Server,
        [
            new NewsGroupInfo("a.tabs", 1, 2, 'y') { Description = "one\ttwo\r\nthree\nfour\0five" },
            new NewsGroupInfo("a.long", 1, 2, 'y') { Description = longDescription },
            new NewsGroupInfo("a.status.tab", 1, 2, '\t'),
            new NewsGroupInfo("a.status.nul", 1, 2, '\0'),
            new NewsGroupInfo("a.status.surrogate", 1, 2, '\uD83D'),
        ]);

        var loaded = store.Load(Server);

        Assert.Equal(5, loaded.Count);
        Assert.Equal("one two  three four five", loaded[0].Description);
        Assert.Equal(new string('d', GroupListStore.MaxDescriptionLength - 1), loaded[1].Description);
        Assert.All(loaded.Skip(2), g => Assert.Equal('y', g.Status));
        Assert.Equal(6, ReadGzipLines(paths.GetGroupListFile(Server)).Length);
    }

    [Fact]
    public void Save_SkipsEntriesThatCannotBeStored()
    {
        using var dir = new TestDirectory();
        var store = new GroupListStore(dir.CreatePaths());
        store.Save(Server,
        [
            null!,
            new NewsGroupInfo { Name = null! },
            new NewsGroupInfo("", 1, 2),
            new NewsGroupInfo("tab\tinside", 1, 2),
            new NewsGroupInfo("new\nline", 1, 2),
            new NewsGroupInfo(new string('n', GroupListStore.MaxNameLength + 1), 1, 2),
            new NewsGroupInfo("ok.group", 1, 2),
            new NewsGroupInfo(new string('n', GroupListStore.MaxNameLength), 3, 4),
        ]);

        var loaded = store.Load(Server);

        Assert.Equal(new[] { "ok.group", new string('n', GroupListStore.MaxNameLength) }, loaded.Select(g => g.Name));
    }

    [Fact]
    public void Save_ReplacesPreviousListAndEmptyListRoundtrips()
    {
        using var dir = new TestDirectory();
        var store = new GroupListStore(dir.CreatePaths());
        store.Save(Server, Enumerable.Range(0, 1000).Select(i => new NewsGroupInfo("g." + i, 1, i)).ToList());
        store.Save(Server, [new NewsGroupInfo("only.one", 1, 1)]);
        Assert.Equal("only.one", Assert.Single(store.Load(Server)).Name);

        store.Save(Server, []);
        Assert.Empty(store.Load(Server));
        Assert.NotNull(store.GetTimestamp(Server));
    }

    [Fact]
    public void ServersAreIndependent()
    {
        using var dir = new TestDirectory();
        var store = new GroupListStore(dir.CreatePaths());
        var other = Guid.NewGuid();
        store.Save(Server, [new NewsGroupInfo("first", 1, 1)]);
        store.Save(other, [new NewsGroupInfo("second", 1, 1)]);
        Assert.Equal("first", Assert.Single(store.Load(Server)).Name);
        Assert.Equal("second", Assert.Single(store.Load(other)).Name);
    }

    [Fact]
    public void Load_TruncatedFile_IsRejectedEntirelyAndQuarantined()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupListStore(paths);
        var groups = Enumerable.Range(0, 20_000).Select(i => new NewsGroupInfo($"alt.binaries.group{i}", 1, i) { Description = "description " + i }).ToList();
        store.Save(Server, groups);
        string file = paths.GetGroupListFile(Server);
        byte[] full = File.ReadAllBytes(file);

        foreach (int cut in new[] { full.Length - 1, full.Length - 4, full.Length - 8, full.Length - 9, full.Length / 2, 100, 20, 10, 1, 0 })
        {
            File.WriteAllBytes(file, full.AsSpan(0, cut).ToArray());
            Assert.Empty(store.Load(Server));
            Assert.False(File.Exists(file), $"cut at {cut} was not quarantined");
            Assert.Null(store.GetTimestamp(Server));
        }
        Assert.Equal(10, Directory.GetFiles(Path.GetDirectoryName(file)!, "groups.dat.corrupt-*").Length);

        File.WriteAllBytes(file, full);
        Assert.Equal(groups.Count, store.Load(Server).Count);
    }

    [Fact]
    public void GetTimestamp_VerifiesTheWholeFile_AndQuarantinesACorruptOneLikeLoad()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupListStore(paths);
        store.Save(Server, Enumerable.Range(0, 20_000).Select(i => new NewsGroupInfo($"alt.binaries.group{i}", 1, i)).ToList());
        string file = paths.GetGroupListFile(Server);
        byte[] bytes = File.ReadAllBytes(file);
        bytes[bytes.Length / 2] ^= 0xFF; // deep inside the compressed groups; the header line still decompresses fine
        File.WriteAllBytes(file, bytes);

        Assert.Null(store.GetTimestamp(Server));
        Assert.False(File.Exists(file));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!, "groups.dat.corrupt-*"));
        Assert.Empty(store.Load(Server));
        Assert.Null(store.GetTimestamp(Server));

        store.Save(Server, [new NewsGroupInfo("fresh.list", 1, 1)]);
        Assert.NotNull(store.GetTimestamp(Server));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("trailer-crc")]
    public void GetTimestamp_OfACorruptList_IsNull_JustLikeLoadTreatsItAsMissing(string damage)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupListStore(paths);
        store.Save(Server, Enumerable.Range(0, 5000).Select(i => new NewsGroupInfo($"alt.binaries.group{i}", 1, i)).ToList());
        string file = paths.GetGroupListFile(Server);
        byte[] bytes = File.ReadAllBytes(file);
        if (damage == "truncated") bytes = bytes.AsSpan(0, bytes.Length / 2).ToArray();
        else bytes[^8] ^= 0x01; // gzip trailer CRC-32: same length, the data no longer verifies
        File.WriteAllBytes(file, bytes);

        // A corrupt file is treated as missing: GetTimestamp reports no stored list, just as Load returns nothing for it,
        // although the first line of the file is still intact.
        DateTime? timestamp = store.GetTimestamp(Server);
        var groups = store.Load(Server);

        Assert.Empty(groups);
        Assert.Null(timestamp);
    }

    [Fact]
    public void Load_CorruptedBytes_AreRejected()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupListStore(paths);
        var names = Enumerable.Range(0, 5000).Select(i => $"alt.binaries.group{i}").ToList();
        store.Save(Server, names.Select((name, i) => new NewsGroupInfo(name, 1, i)).ToList());
        string file = paths.GetGroupListFile(Server);
        byte[] full = File.ReadAllBytes(file);
        var random = new Random(1234);

        for (int i = 0; i < 25; i++)
        {
            byte[] damaged = (byte[])full.Clone();
            int at = random.Next(10, damaged.Length); // past the 10-byte gzip header, whose fields are not checksummed
            damaged[at] ^= (byte)(1 << random.Next(8));
            File.WriteAllBytes(file, damaged);
            var loaded = store.Load(Server);
            // A flipped padding bit after the last deflate block changes nothing; anything else must be rejected.
            Assert.True(loaded.Count == 0 || loaded.Select(g => g.Name).SequenceEqual(names), $"damage at {at} returned wrong data");
        }
    }

    [Theory]
    [InlineData("not gzip at all, just text that is long enough")]
    [InlineData("")]
    public void Load_ForeignFile_IsRejected(string content)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        string file = paths.GetGroupListFile(Server);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        var store = new GroupListStore(paths);
        Assert.Empty(store.Load(Server));
        Assert.Null(store.GetTimestamp(Server));
    }

    [Fact]
    public void Load_BadHeaderLine_IsRejected()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupListStore(paths);
        foreach (string header in new[] { "SOMETHING-ELSE 1 638000000000000000", "GLEANER-GROUPS 1 -5", "GLEANER-GROUPS 1 x", "GLEANER-GROUPS 1", "GLEANER-GROUPS one 638000000000000000" })
        {
            WriteGzip(paths.GetGroupListFile(Server), header + "\na.b\t1\t1\ty\t\n");
            Assert.Empty(store.Load(Server));
        }
    }

    [Fact]
    public void Load_NewerFormatVersion_IsIgnoredButNotQuarantined()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        string file = paths.GetGroupListFile(Server);
        WriteGzip(file, $"GLEANER-GROUPS 2 {DateTime.UtcNow.Ticks}\na.b\t1\t1\ty\tdesc\n");
        var store = new GroupListStore(paths);

        Assert.Empty(store.Load(Server));
        Assert.Null(store.GetTimestamp(Server));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Load_ToleratesCrLfAndSkipsMalformedLines()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        long ticks = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).Ticks;
        WriteGzip(paths.GetGroupListFile(Server), string.Join("\r\n",
            $"GLEANER-GROUPS 1 {ticks}",
            "good.one\t10\t1\ty\tdescription",
            "no.tabs",
            "bad.high\tx\t1\ty\t",
            "bad.low\t1\t\ty\t",
            "missing.status\t1\t2\t\tdesc",
            "missing.fields\t1\t2",
            "\t1\t2\ty\tno name",
            "good.two\t-3\t+4\tm\twith\ttab",
            "",
            "good.three\t7\t6\tn\t") + "\r\n" + new string('z', 100_000) + "\nlast.one\t1\t1\ty\t");

        var store = new GroupListStore(paths);
        var loaded = store.Load(Server);

        Assert.Equal(new[] { "good.one", "good.two", "good.three", "last.one" }, loaded.Select(g => g.Name));
        Assert.Equal((10L, 1L, 'y', "description"), (loaded[0].High, loaded[0].Low, loaded[0].Status, loaded[0].Description));
        Assert.Equal((-3L, 4L, 'm', "with\ttab"), (loaded[1].High, loaded[1].Low, loaded[1].Status, loaded[1].Description));
        Assert.Null(loaded[2].Description);
        Assert.Equal(new DateTime(ticks, DateTimeKind.Utc), store.GetTimestamp(Server));
    }

    [Fact]
    public void ConcurrentSavesAndLoads_AlwaysSeeACompleteList()
    {
        using var dir = new TestDirectory();
        var store = new GroupListStore(dir.CreatePaths());
        var failures = new List<string>();

        Parallel.For(0, 6, new ParallelOptions { MaxDegreeOfParallelism = 6 }, worker =>
        {
            for (int i = 0; i < 15; i++)
            {
                if ((worker + i) % 2 == 0)
                {
                    int n = 100 + (worker * 100) + i;
                    store.Save(Server, Enumerable.Range(0, n).Select(k => new NewsGroupInfo($"w{n}.g{k}", k, n)).ToList());
                }
                else
                {
                    var list = store.Load(Server);
                    if (list.Count > 0 && list.Any(g => g.High != list.Count))
                    {
                        lock (failures) failures.Add($"inconsistent list of {list.Count}");
                    }
                }
            }
        });

        Assert.Empty(failures);
    }

    private static string[] ReadGzipLines(string file)
    {
        using var fs = File.OpenRead(file);
        using var gzip = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        string text = reader.ReadToEnd();
        Assert.EndsWith("\n", text);
        Assert.DoesNotContain("\r", text);
        return text[..^1].Split('\n');
    }

    private static void WriteGzip(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var fs = File.Create(file);
        using var gzip = new GZipStream(fs, CompressionLevel.Optimal);
        gzip.Write(Encoding.UTF8.GetBytes(text));
    }
}

[Collection(StoragePerformanceCollection.Name)]
public sealed class GroupListStorePerformanceTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void HundredThousandGroups_SaveAndLoadQuickly()
    {
        using var dir = new TestDirectory();
        var store = new GroupListStore(dir.CreatePaths());
        var groups = new List<NewsGroupInfo>(100_000);
        for (int i = 0; i < 100_000; i++)
        {
            groups.Add(new NewsGroupInfo($"alt.binaries.category{i % 97}.group{i}", 1_000 + i, 50_000_000 + (i * 7L), i % 10 == 0 ? 'm' : 'y')
            {
                Description = i % 3 == 0 ? null : $"Binary postings about topic number {i} (moderated: {i % 10 == 0})",
            });
        }

        store.Save(Server, groups); // warm-up (JIT)
        store.Load(Server);

        var sw = Stopwatch.StartNew();
        store.Save(Server, groups);
        var saveTime = sw.Elapsed;
        sw.Restart();
        var loaded = store.Load(Server);
        var loadTime = sw.Elapsed;
        sw.Restart();
        var timestamp = store.GetTimestamp(Server);
        var timestampTime = sw.Elapsed;

        output.WriteLine($"save {saveTime.TotalMilliseconds:F0} ms, load {loadTime.TotalMilliseconds:F0} ms, timestamp {timestampTime.TotalMilliseconds:F0} ms, file {new FileInfo(dir.CreatePaths().GetGroupListFile(Server)).Length:N0} bytes");
        Assert.Equal(groups.Count, loaded.Count);
        Assert.Equal(groups[^1].Name, loaded[^1].Name);
        Assert.Equal(groups[12345].Description, loaded[12345].Description);
        Assert.NotNull(timestamp);
        Assert.True(saveTime + loadTime < TestTiming.Limit(3_000), $"save {saveTime}, load {loadTime}");
        Assert.True(timestampTime < TestTiming.Limit(1_000), $"timestamp {timestampTime}");
    }

    private static readonly Guid Server = Guid.NewGuid();
}
