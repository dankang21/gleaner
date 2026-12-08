using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

public sealed class JsonStoreTests
{
    public enum Mode
    {
        First,
        Second,
    }

    public sealed class Sample
    {
        public string Name { get; set; } = "";
        public int Count { get; set; }
        public Mode Mode { get; set; }
        public string? Optional { get; set; }
        public List<int> Values { get; set; } = new();
        public Dictionary<string, int> Map { get; set; } = new();
        public long Checksum { get; set; }
    }

    public sealed class Exploding
    {
        public string Before { get; set; } = "x";
        public string Boom => throw new InvalidOperationException("boom");
    }

    public static TheoryData<byte[]> CorruptContents => new()
    {
        Array.Empty<byte>(),
        "{"u8.ToArray(),
        "{ \"Name\": "u8.ToArray(),
        "[1, 2, 3]"u8.ToArray(),
        "{\"Count\": \"not a number\"}"u8.ToArray(),
        "{\"Mode\": \"NoSuchMode\"}"u8.ToArray(),
        "{\"Name\": \"x\"} trailing"u8.ToArray(),
        new byte[] { (byte)'{', (byte)'"', (byte)'N', (byte)'a', (byte)'m', (byte)'e', (byte)'"', (byte)':', (byte)'"', 0xFF, 0xFE, (byte)'"', (byte)'}' },
        new byte[] { 0x00, 0x01, 0x02, 0xFF, 0x7F, 0x80 },
        Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("{\"Name\":\"utf16\"}")).ToArray(),
        Encoding.UTF8.GetBytes(new string('[', 10_000)),
    };

    [Fact]
    public void SaveThenLoad_Roundtrips()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sub", "folder", "sample.json");
        var sample = new Sample
        {
            Name = "다운로드 \"quoted\" \\ <tag> & 😀",
            Count = 42,
            Mode = Mode.Second,
            Values = { 1, -2, int.MaxValue },
            Map = { ["a"] = 1, ["ß"] = 2 },
        };

        JsonStore.Save(path, sample);
        var loaded = JsonStore.Load(path, () => new Sample { Name = "fallback" });

        Assert.Equal(sample.Name, loaded.Name);
        Assert.Equal(42, loaded.Count);
        Assert.Equal(Mode.Second, loaded.Mode);
        Assert.Null(loaded.Optional);
        Assert.Equal(sample.Values, loaded.Values);
        Assert.Equal(sample.Map, loaded.Map);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Save_WritesIndentedReadableJson_EnumsAsStrings_OmitsNulls()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        JsonStore.Save(path, new Sample { Name = "폴더 ä", Mode = Mode.Second });

        string text = File.ReadAllText(path);
        Assert.Contains("\n  \"Name\": \"폴더 ä\"", text.Replace("\r\n", "\n"));
        Assert.Contains("\"Mode\": \"Second\"", text);
        Assert.DoesNotContain("Optional", text);
        Assert.False(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()));

        JsonStore.Save(path, new Sample { Name = "compact" }, JsonStore.CompactOptions);
        Assert.DoesNotContain("\n", File.ReadAllText(path));
    }

    [Fact]
    public void Options_AreSharedAndReadOnly()
    {
        Assert.True(JsonStore.Options.IsReadOnly);
        Assert.True(JsonStore.Options.WriteIndented);
        Assert.True(JsonStore.Options.PropertyNameCaseInsensitive);
        Assert.True(JsonStore.Options.AllowTrailingCommas);
        Assert.Equal(JsonCommentHandling.Skip, JsonStore.Options.ReadCommentHandling);
        Assert.Same(JsonStore.Options, JsonStore.Options);
        Assert.Throws<InvalidOperationException>(() => JsonStore.Options.WriteIndented = false);
        Assert.False(JsonStore.CompactOptions.WriteIndented);
    }

    [Fact]
    public void Load_MissingFileOrFolder_ReturnsFallbackWithoutCreatingAnything()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "missing", "sample.json");
        int calls = 0;
        var loaded = JsonStore.Load(path, () =>
        {
            calls++;
            return new Sample { Name = "fallback" };
        });
        Assert.Equal("fallback", loaded.Name);
        Assert.Equal(1, calls);
        Assert.False(Directory.Exists(Path.Combine(dir.Root, "missing")));
    }

    [Fact]
    public void Load_AcceptsHandEditedJson()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        File.WriteAllText(path, """
            // hand edited
            {
              "name": "lower case keys", /* block comment */
              "COUNT": 7,
              "mode": "second",
              "values": [1, 2, 3,],
              "Unknown": { "ignored": true },
            }
            """);
        var loaded = JsonStore.Load(path, () => new Sample());
        Assert.Equal("lower case keys", loaded.Name);
        Assert.Equal(7, loaded.Count);
        Assert.Equal(Mode.Second, loaded.Mode);
        Assert.Equal(new[] { 1, 2, 3 }, loaded.Values);
    }

    [Fact]
    public void Load_AcceptsUtf8ByteOrderMark()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "bom.json");
        File.WriteAllText(path, "{\"Name\":\"bom\"}", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal("bom", JsonStore.Load(path, () => new Sample()).Name);
    }

    [Theory]
    [MemberData(nameof(CorruptContents))]
    public void Load_CorruptFile_IsQuarantinedAndFallbackReturned(byte[] content)
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        File.WriteAllBytes(path, content);

        var loaded = JsonStore.Load(path, () => new Sample { Name = "fallback" });

        Assert.Equal("fallback", loaded.Name);
        Assert.False(File.Exists(path));
        string quarantined = Assert.Single(Directory.GetFiles(dir.Root, "sample.json.corrupt-*"));
        Assert.Matches(new Regex(@"sample\.json\.corrupt-\d{14}$"), quarantined);
        Assert.Equal(content, File.ReadAllBytes(quarantined));

        JsonStore.Save(path, new Sample { Name = "fresh" });
        Assert.Equal("fresh", JsonStore.Load(path, () => new Sample()).Name);
    }

    [Fact]
    public void Load_RepeatedCorruption_KeepsEveryCopy()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        for (int i = 0; i < 3; i++)
        {
            File.WriteAllText(path, "{ broken " + i);
            Assert.Equal("fallback", JsonStore.Load(path, () => new Sample { Name = "fallback" }).Name);
        }
        var copies = Directory.GetFiles(dir.Root, "sample.json.corrupt-*");
        Assert.Equal(3, copies.Length);
        Assert.Equal(3, copies.Select(File.ReadAllText).Distinct().Count());
    }

    [Fact]
    public void Load_JsonNullLiteral_ReturnsFallbackAndKeepsFile()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        File.WriteAllText(path, "null");
        Assert.Equal("fallback", JsonStore.Load(path, () => new Sample { Name = "fallback" }).Name);
        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(dir.Root, "*.corrupt-*"));
    }

    // An unreadable file is not taken for a missing one: it is reported and never touched, so callers do not save their
    // defaults over it later (settings, group state, queue).
    [Fact]
    public void Load_FileLockedByAnotherProcess_IsReportedAsUnreadableAndKept()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        JsonStore.Save(path, new Sample { Name = "stored" });
        int fallbacks = 0;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.Throws<StoreUnreadableException>(() => JsonStore.Load(path, () =>
            {
                fallbacks++;
                return new Sample { Name = "fallback" };
            }));
            Assert.Equal(0, fallbacks);
            Assert.Equal(Path.GetFullPath(path), ex.FilePath);
            Assert.IsAssignableFrom<IOException>(ex.InnerException);
            Assert.Contains(path, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("left unchanged", ex.Message, StringComparison.Ordinal);

            var loaded = JsonStore.Load(path, () => new Sample { Name = "fallback" }, JsonStore.Options, out bool unreadable);
            Assert.True(unreadable);
            Assert.Equal("fallback", loaded.Name);
        }
        Assert.Equal("stored", JsonStore.Load(path, () => new Sample()).Name);
        Assert.Equal("stored", JsonStore.Load(path, () => new Sample(), JsonStore.Options, out bool readable).Name);
        Assert.False(readable);
        Assert.Empty(Directory.GetFiles(dir.Root, "*.corrupt-*"));
    }

    [Fact]
    public void Load_WithUnreadableFlag_MissingCorruptAndNullAreNotUnreadable()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        Assert.Equal("missing", JsonStore.Load(path, () => new Sample { Name = "missing" }, JsonStore.Options, out bool unreadable).Name);
        Assert.False(unreadable);

        File.WriteAllText(path, "null");
        Assert.Equal("null", JsonStore.Load(path, () => new Sample { Name = "null" }, JsonStore.Options, out unreadable).Name);
        Assert.False(unreadable);

        File.WriteAllText(path, "{ broken");
        Assert.Equal("corrupt", JsonStore.Load(path, () => new Sample { Name = "corrupt" }, JsonStore.Options, out unreadable).Name);
        Assert.False(unreadable);
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(dir.Root, "sample.json.corrupt-*"));

        Assert.ThrowsAny<ArgumentException>(() => JsonStore.Load<Sample>("", () => new Sample(), JsonStore.Options, out _));
        Assert.Throws<ArgumentNullException>(() => JsonStore.Load<Sample>(path, null!, JsonStore.Options, out _));
        Assert.Throws<ArgumentNullException>(() => JsonStore.Load(path, () => new Sample(), null!, out _));
    }

    [Fact]
    public void Save_ReplacesExistingFile()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        JsonStore.Save(path, new Sample { Name = "a", Values = Enumerable.Range(0, 1000).ToList() });
        JsonStore.Save(path, new Sample { Name = "b" });
        var loaded = JsonStore.Load(path, () => new Sample());
        Assert.Equal("b", loaded.Name);
        Assert.Empty(loaded.Values);
        Assert.Single(Directory.GetFiles(dir.Root));
    }

    [Fact]
    public void Save_SerializationFailure_KeepsPreviousFileAndRemovesTemp()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "exploding.json");
        File.WriteAllText(path, "{\"Before\":\"old\"}");

        Assert.ThrowsAny<Exception>(() => JsonStore.Save(path, new Exploding()));

        Assert.Equal("{\"Before\":\"old\"}", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Save_DestinationHeldOpen_ThrowsAndKeepsPreviousFile()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        JsonStore.Save(path, new Sample { Name = "old" });

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var ex = Record.Exception(() => JsonStore.Save(path, new Sample { Name = "new" }));
            Assert.True(ex is IOException or UnauthorizedAccessException, ex?.ToString());
        }

        Assert.False(File.Exists(path + ".tmp"));
        Assert.Equal("old", JsonStore.Load(path, () => new Sample()).Name);
        JsonStore.Save(path, new Sample { Name = "new" });
        Assert.Equal("new", JsonStore.Load(path, () => new Sample()).Name);
    }

    [Fact]
    public void Save_OverwritesStaleTempFile()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        File.WriteAllText(path + ".tmp", "garbage from a crash");
        JsonStore.Save(path, new Sample { Name = "ok" });
        Assert.Equal("ok", JsonStore.Load(path, () => new Sample()).Name);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Delete_RemovesFileAndToleratesMissingFiles()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "sample.json");
        JsonStore.Save(path, new Sample());
        File.WriteAllText(path + ".tmp", "x");
        JsonStore.Delete(path);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
        JsonStore.Delete(path);
        JsonStore.Delete(Path.Combine(dir.Root, "no", "such", "folder.json"));
    }

    [Fact]
    public void ConcurrentSavesAndLoads_OfOnePath_AlwaysSeeCompleteDocuments()
    {
        using var dir = new TestDirectory();
        string path = Path.Combine(dir.Root, "shared.json");
        var failures = new List<string>();

        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
        {
            var random = new Random(worker);
            for (int i = 0; i < 40; i++)
            {
                if (random.Next(2) == 0)
                {
                    var values = Enumerable.Range(0, random.Next(1, 3000)).Select(_ => random.Next()).ToList();
                    JsonStore.Save(path, new Sample { Name = $"w{worker}", Values = values, Checksum = values.Sum(v => (long)v) });
                }
                else
                {
                    var loaded = JsonStore.Load(path, () => new Sample { Name = "fallback" });
                    if (loaded.Name != "fallback" && loaded.Values.Sum(v => (long)v) != loaded.Checksum)
                    {
                        lock (failures) failures.Add($"torn document from {loaded.Name}");
                    }
                }
            }
        });

        Assert.Empty(failures);
        Assert.Empty(Directory.GetFiles(dir.Root, "*.corrupt-*"));
        Assert.Empty(Directory.GetFiles(dir.Root, "*.tmp"));
    }

    [Fact]
    public void Arguments_AreValidated()
    {
        Assert.ThrowsAny<ArgumentException>(() => JsonStore.Load<Sample>("", () => new Sample()));
        Assert.Throws<ArgumentNullException>(() => JsonStore.Load<Sample>("x.json", null!));
        Assert.ThrowsAny<ArgumentException>(() => JsonStore.Save("", new Sample()));
    }
}
