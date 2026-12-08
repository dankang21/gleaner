using System.Security.Cryptography;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

public sealed class AppPathsTests
{
    private static readonly Guid ServerId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    public static TheoryData<string> HostileGroupNames => new()
    {
        "alt.binaries.x",
        "con",
        "CON",
        "con.x",
        "aux.foo.bar",
        "nul",
        "com1.multimedia",
        "lpt9.x",
        "prn.",
        "a/b\\c",
        "..",
        ".",
        "",
        " ",
        "..\\..\\..\\Windows\\evil",
        "C:\\Windows\\System32\\x",
        "\\\\server\\share\\x",
        "a:b*c?d\"e<f>g|h",
        "a\tb\r\nc\0d\u001f",
        "trailing.dot.",
        "trailing space ",
        new string('x', 300),
        new string('.', 300),
        "日本語.グループ.テスト",
        "alt.binaries.😀.emoji",
        "\uD800lone.surrogate",
        "Alt.Binaries.MiXeD.Case",
        "alt.binaries.x:stream",
        "alt.binaries.x::$DATA",
    };

    [Fact]
    public void Layout_IsBelowDataDir_AndNothingIsCreated()
    {
        using var dir = new TestDirectory();
        string data = Path.Combine(dir.Root, "data");
        var paths = new AppPaths(data);

        Assert.Equal(data, paths.DataDir);
        Assert.Equal(Path.Combine(data, "settings.json"), paths.SettingsFile);
        Assert.Equal(Path.Combine(data, "queue.json"), paths.QueueFile);
        Assert.Equal(Path.Combine(data, "logs"), paths.LogDir);
        Assert.Equal(Path.Combine(data, "logs", "gleaner.log"), paths.LogFile);
        Assert.Equal(Path.Combine(data, "cache"), paths.CacheDir);

        string serverDir = Path.Combine(data, "cache", ServerId.ToString("N"));
        Assert.Equal(serverDir, paths.GetServerCacheDir(ServerId));
        Assert.Equal(Path.Combine(serverDir, "groups.dat"), paths.GetGroupListFile(ServerId));
        string stem = AppPaths.GetGroupFileStem("alt.binaries.x");
        Assert.Equal(Path.Combine(serverDir, stem + ".hdr"), paths.GetHeaderFile(ServerId, "alt.binaries.x"));
        Assert.Equal(Path.Combine(serverDir, stem + ".state.json"), paths.GetGroupStateFile(ServerId, "alt.binaries.x"));

        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public void Constructor_NormalizesToFullPathWithoutTrailingSeparator()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(Path.Combine(dir.Root, "x", "..", "data") + Path.DirectorySeparatorChar);
        Assert.Equal(Path.Combine(dir.Root, "data"), paths.DataDir);

        var relative = new AppPaths("relative-data");
        Assert.True(Path.IsPathFullyQualified(relative.DataDir));
        Assert.Equal(Path.GetFullPath("relative-data"), relative.DataDir);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_RejectsMissingFolder(string? dataDir)
    {
        Assert.ThrowsAny<ArgumentException>(() => new AppPaths(dataDir!));
    }

    [Fact]
    public void EnsureCreated_CreatesDataCacheAndLogFolders()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        paths.EnsureCreated();
        paths.EnsureCreated(); // idempotent
        Assert.True(Directory.Exists(paths.DataDir));
        Assert.True(Directory.Exists(paths.CacheDir));
        Assert.True(Directory.Exists(Path.GetDirectoryName(paths.LogFile)));
    }

    [Fact]
    public void Default_WithoutPortableFlag_UsesAppDataGleaner()
    {
        using var dir = new TestDirectory();
        var paths = AppPaths.Default(dir.Root);
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Gleaner");
        Assert.Equal(expected, paths.DataDir, ignoreCase: true);
        Assert.False(AppPaths.IsPortable(dir.Root));
    }

    [Fact]
    public void Default_WithPortableFlag_UsesDataFolderNextToExecutable()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(Path.Combine(dir.Root, "portable.flag"), "");
        var paths = AppPaths.Default(dir.Root);
        Assert.True(AppPaths.IsPortable(dir.Root));
        Assert.Equal(Path.Combine(dir.Root, "data"), paths.DataDir);
        Assert.Equal(Path.Combine(dir.Root, "data", "settings.json"), paths.SettingsFile);
        Assert.False(Directory.Exists(paths.DataDir));
    }

    [Fact]
    public void Default_WithPortableFlag_AcceptsTrailingSeparatorInBaseDirectory()
    {
        using var dir = new TestDirectory();
        File.WriteAllText(Path.Combine(dir.Root, "PORTABLE.FLAG"), "");
        var paths = AppPaths.Default(dir.Root + Path.DirectorySeparatorChar);
        Assert.Equal(Path.Combine(dir.Root, "data"), paths.DataDir);
    }

    [Fact]
    public void Default_Parameterless_UsesAppContextBaseDirectory()
    {
        Assert.Equal(AppPaths.Default(AppContext.BaseDirectory).DataDir, AppPaths.Default().DataDir);
    }

    [Theory]
    [InlineData("alt.binaries.x", "alt.binaries.x")]
    [InlineData("Alt.Binaries.X", "alt.binaries.x")]
    [InlineData("a/b\\c", "a_b_c")]
    [InlineData("con", "con")]
    [InlineData("con.x", "_con.x")]
    [InlineData("NUL.Tar.gz", "_nul.tar.gz")]
    [InlineData("com1.pictures", "_com1.pictures")]
    [InlineData("comx.pictures", "comx.pictures")]
    [InlineData("console.x", "console.x")]
    [InlineData("a+b-c_d.e", "a+b-c_d.e")]
    [InlineData("日本", "__")]
    [InlineData("", "")]
    public void GroupFileStem_ReadablePartFollowedByHash(string group, string readable)
    {
        Assert.Equal(readable + "-" + Sha256Prefix(group), AppPaths.GetGroupFileStem(group));
    }

    [Fact]
    public void GroupFileStem_LongNamesAreCutTo80Characters()
    {
        string group = "alt.binaries." + new string('y', 300);
        string stem = AppPaths.GetGroupFileStem(group);
        Assert.Equal(group[..80] + "-" + Sha256Prefix(group), stem);
        Assert.Equal(89, stem.Length);
    }

    [Fact]
    public void GroupFileStem_IsStableAndDistinguishesNamesThatSanitizeAlike()
    {
        string[] names =
        [
            "a/b", "a\\b", "a_b", "A_B", "a b", "a:b", "a*b", "a?b", "ä_b", "a\u00A0b",
            new string('z', 300), new string('z', 299) + "y", new string('z', 81),
        ];
        var stems = names.Select(AppPaths.GetGroupFileStem).ToList();
        Assert.Equal(names.Length, stems.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(stems, names.Select(AppPaths.GetGroupFileStem));

        using var dir = new TestDirectory();
        var first = new AppPaths(dir.Root);
        var second = new AppPaths(dir.Root);
        Assert.Equal(first.GetHeaderFile(ServerId, "alt.binaries.x"), second.GetHeaderFile(ServerId, "alt.binaries.x"));
        Assert.NotEqual(first.GetHeaderFile(ServerId, "alt.binaries.x"), first.GetHeaderFile(Guid.NewGuid(), "alt.binaries.x"));
    }

    [Theory]
    [MemberData(nameof(HostileGroupNames))]
    public void HostileGroupNames_MapToPlainFilesInsideTheServerFolder(string group)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        string serverDir = paths.GetServerCacheDir(ServerId);
        string stem = AppPaths.GetGroupFileStem(group);

        Assert.InRange(stem.Length, 9, 90);
        Assert.All(stem, c => Assert.True(
            c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '+' or '-', $"unexpected char U+{(int)c:X4}"));

        foreach (string file in new[] { paths.GetHeaderFile(ServerId, group), paths.GetGroupStateFile(ServerId, group) })
        {
            Assert.Equal(serverDir, Path.GetDirectoryName(file));
            Assert.True(FileNames.IsInside(serverDir, file));
            Directory.CreateDirectory(serverDir);
            File.WriteAllText(file, group);
            Assert.Equal(group.Replace("\uD800", "\uFFFD"), File.ReadAllText(file));
        }
        Assert.Equal(2, Directory.GetFiles(serverDir).Length);
        Assert.Empty(Directory.GetDirectories(serverDir));
        Assert.Equal(2, Directory.GetFiles(paths.DataDir, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void GroupFileStem_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => AppPaths.GetGroupFileStem(null!));
    }

    private static string Sha256Prefix(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8];
}
