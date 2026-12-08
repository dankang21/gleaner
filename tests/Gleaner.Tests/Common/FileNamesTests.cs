using Gleaner.Core.Common;

namespace Gleaner.Tests.Common;

public sealed class FileNamesTests
{
    [Theory]
    [InlineData("..\\..\\x.exe", "x.exe")]
    [InlineData("../../x.exe", "x.exe")]
    [InlineData("C:\\Windows\\x", "x")]
    [InlineData("C:x.dll", "C_x.dll")]
    [InlineData("\\\\server\\share\\file.bin", "file.bin")]
    [InlineData("\\\\?\\C:\\Windows\\evil.sys", "evil.sys")]
    [InlineData("/etc/passwd", "passwd")]
    [InlineData("dir/", "dir")]
    [InlineData("a/b/  ", "b")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("CON", "_CON")]
    [InlineData("nul", "_nul")]
    [InlineData("Com1.log", "_Com1.log")]
    [InlineData("lpt9", "_lpt9")]
    [InlineData("conin$", "_conin$")]
    [InlineData("aux .txt", "_aux .txt")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("a:b?c*d", "a_b_c_d")]
    [InlineData("a<b>c|d\"e", "a_b_c_d_e")]
    [InlineData("file.txt:hidden:$DATA", "file.txt_hidden_$DATA")]
    [InlineData("x.exe   ", "x.exe")]
    [InlineData("name. . .", "name")]
    [InlineData("   lead.txt", "lead.txt")]
    [InlineData("a\u0001b\tc\u001f.txt", "a_b_c_.txt")]
    [InlineData("a\0b", "a_b")]
    [InlineData("日本語 ファイル.rar", "日本語 ファイル.rar")]
    [InlineData("Some.Release.2026.part01.rar", "Some.Release.2026.part01.rar")]
    [InlineData(".hidden", ".hidden")]
    public void Sanitize_ProducesASingleSafeName(string input, string expected)
    {
        Assert.Equal(expected, FileNames.Sanitize(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData(" . ")]
    [InlineData("/")]
    [InlineData("\\")]
    [InlineData("//..//")]
    [InlineData("a/../..")]
    public void Sanitize_ReturnsFallbackWhenNothingUsableRemains(string? input)
    {
        Assert.Equal("unnamed", FileNames.Sanitize(input));
        Assert.Equal("fallback.bin", FileNames.Sanitize(input, "fallback.bin"));
    }

    [Fact]
    public void Sanitize_LongNamesAreCutTo200CharactersKeepingTheExtension()
    {
        string stem = new('a', 296);
        string result = FileNames.Sanitize(stem + ".mkv");
        Assert.Equal(200, result.Length);
        Assert.Equal(new string('a', 196) + ".mkv", result);

        Assert.Equal(new string('b', 200), FileNames.Sanitize(new string('b', 300)));

        string longExtension = "." + new string('e', 25);
        string cut = FileNames.Sanitize(new string('c', 250) + longExtension);
        Assert.Equal(200, cut.Length);
        Assert.Equal(new string('c', 200), cut);

        string dotted = FileNames.Sanitize(new string('d', 195) + "....." + new string('x', 50) + ".rar");
        Assert.Equal(new string('d', 195) + ".rar", dotted);
    }

    [Fact]
    public void Sanitize_NeverReturnsInvalidCharactersOrPathSeparators()
    {
        var random = new Random(7);
        char[] alphabet = "abc.: \\/<>|?*\"\t\0\u0001\u007f한😀".ToCharArray();
        var invalid = Path.GetInvalidFileNameChars();
        for (int i = 0; i < 5000; i++)
        {
            int length = random.Next(0, 40);
            var chars = new char[length];
            for (int k = 0; k < length; k++) chars[k] = alphabet[random.Next(alphabet.Length)];
            string result = FileNames.Sanitize(new string(chars));

            Assert.False(string.IsNullOrWhiteSpace(result));
            Assert.True(result.IndexOfAny(invalid) < 0, $"'{result}' contains an invalid character");
            Assert.False(result.EndsWith('.') || result.EndsWith(' '), $"'{result}' ends with a dot or space");
            Assert.NotEqual(".", result);
            Assert.NotEqual("..", result);
            Assert.InRange(result.Length, 1, 200);
        }
    }

    [Fact]
    public void Sanitize_CutDoesNotSplitSurrogatePairs()
    {
        string name = new string('a', 195) + "😀" + new string('b', 100) + ".mkv";
        string result = FileNames.Sanitize(name);
        Assert.False(char.IsHighSurrogate(result[195]), "lone high surrogate before the extension");
        string folder = FileNames.SanitizeFolderName(new string('f', 119) + "😀" + new string('g', 10));
        Assert.False(char.IsHighSurrogate(folder[^1]), "lone high surrogate at the end of the folder name");
    }

    [Theory]
    [InlineData("COM\u00B9.txt")]
    [InlineData("lpt\u00B3")]
    public void Sanitize_SuperscriptDigitDeviceNamesArePrefixed(string name)
    {
        Assert.StartsWith("_", FileNames.Sanitize(name));
    }

    [Theory]
    [InlineData("photo\u202Egpj.exe", "photo_gpj.exe")]     // right-to-left override would display as "photoexe.jpg"
    [InlineData("a\u200Bb.txt", "a_b.txt")]                 // zero-width space
    [InlineData("\uFEFFbom.txt", "_bom.txt")]               // byte order mark
    [InlineData("c1\u0085x\u009F.bin", "c1_x_.bin")]        // C1 controls
    [InlineData("del\u007F.bin", "del_.bin")]               // DEL
    [InlineData("tag\U000E0041.bin", "tag_.bin")]           // invisible tag character (supplementary plane, Cf)
    public void Sanitize_ReplacesInvisibleAndControlCharacters(string input, string expected)
    {
        Assert.Equal(expected, FileNames.Sanitize(input));
    }

    [Fact]
    public void Sanitize_ReplacesLoneSurrogates()
    {
        // Not as InlineData: xUnit's test-case serialization mangles lone surrogates.
        Assert.Equal("lone_.bin", FileNames.Sanitize("lone" + (char)0xD800 + ".bin"));
        Assert.Equal("lone_.bin", FileNames.Sanitize("lone" + (char)0xDC00 + ".bin"));
        Assert.Equal("ab_", FileNames.Sanitize("ab" + (char)0xD83D));
    }

    [Theory]
    [InlineData("😀 smile.txt")]                  // emoji (valid surrogate pair) is kept
    [InlineData("می\u200Cخواهم.txt")] // ZWNJ in Persian text is kept
    [InlineData("👨\u200D💻 dev.txt")] // ZWJ emoji sequence is kept
    [InlineData("한글 파일.txt")]
    public void Sanitize_KeepsLegitimateUnicode(string input)
    {
        Assert.Equal(input, FileNames.Sanitize(input));
    }

    [Fact]
    public void Sanitize_LongHostileNames_NeverYieldEmptyReservedOrSplitNames()
    {
        string[] devices = ["con", "NUL", "aux", "Prn", "com1", "LPT9", "conin$", "COM¹", "lpt³"];
        string[] fillers = [" ", ".", ". ", " .", "  "];
        string[] tails = ["", "x", "tail", ".txt", "x.rar", ".part01.rar", "😀", "日本.mkv", "." + new string('e', 25)];
        string[] pieces = ["con", "nul", ".", "..", " ", "a", "x.txt", ".rar", "😀", "日本", "\\", "/", ":", "\t", "?"];
        var random = new Random(4242);
        for (int i = 0; i < 20_000; i++)
        {
            var sb = new System.Text.StringBuilder();
            if (i % 2 == 0)
            {
                // A device name, filler up to around one of the two limits, then a tail.
                sb.Append(devices[random.Next(devices.Length)]);
                int target = (random.Next(2) == 0 ? 200 : 120) + random.Next(-6, 7);
                string filler = fillers[random.Next(fillers.Length)];
                while (sb.Length < target) sb.Append(filler);
                sb.Append(tails[random.Next(tails.Length)]);
            }
            else
            {
                int target = random.Next(100, 420);
                while (sb.Length < target) sb.Append(pieces[random.Next(pieces.Length)]);
            }
            string name = sb.ToString();
            AssertSafe(name, FileNames.Sanitize(name), 200);
            AssertSafe(name, FileNames.SanitizeFolderName(name), 120);
        }

        static void AssertSafe(string name, string result, int maxLength)
        {
            string context = $"'{name}' -> '{result}'";
            Assert.True(result.Length >= 1 && result.Length <= maxLength, "length: " + context);
            int dot = result.IndexOf('.');
            string stem = (dot >= 0 ? result[..dot] : result).TrimEnd();
            Assert.False(ReservedDeviceNames.Contains(stem), "device name: " + context);
            Assert.False(result.EndsWith('.') || result.EndsWith(' '), "trailing dot or space: " + context);
            Assert.True(result.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, "invalid character: " + context);
            for (int k = 0; k < result.Length; k++)
            {
                if (char.IsHighSurrogate(result[k])) Assert.True(k + 1 < result.Length && char.IsLowSurrogate(result[k + 1]), "split pair: " + context);
                if (char.IsLowSurrogate(result[k])) Assert.True(k > 0 && char.IsHighSurrogate(result[k - 1]), "split pair: " + context);
            }
        }
    }

    /// <summary>Windows device names, including the superscript-digit forms ("Naming Files, Paths, and Namespaces").</summary>
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    [Fact]
    public void SanitizeFolderName_IsShorterAndHasItsOwnFallback()
    {
        Assert.Equal("download", FileNames.SanitizeFolderName("  "));
        Assert.Equal("My Job", FileNames.SanitizeFolderName("..\\My Job"));
        Assert.Equal(120, FileNames.SanitizeFolderName(new string('j', 150)).Length);
        Assert.Equal(new string('j', 118), FileNames.SanitizeFolderName(new string('j', 118) + ". " + new string('k', 50)));
    }

    [Fact]
    public void MakeUnique_AppendsCountersAndStaysInsideTheFolder()
    {
        using var dir = new CommonTestDirectory();
        string first = FileNames.MakeUnique(dir.Root, "file.txt");
        Assert.Equal(Path.Combine(dir.Root, "file.txt"), first);
        File.WriteAllText(first, "");
        string second = FileNames.MakeUnique(dir.Root, "file.txt");
        Assert.Equal(Path.Combine(dir.Root, "file (1).txt"), second);
        File.WriteAllText(second, "");
        Assert.Equal(Path.Combine(dir.Root, "file (2).txt"), FileNames.MakeUnique(dir.Root, "file.txt"));

        Directory.CreateDirectory(Path.Combine(dir.Root, "README"));
        Assert.Equal(Path.Combine(dir.Root, "README (1)"), FileNames.MakeUnique(dir.Root, "README"));

        foreach (string hostile in new[] { "..\\..\\evil.exe", "C:\\Windows\\win.ini", "/etc/passwd", "con", "..", "a/../../b" })
        {
            string path = FileNames.MakeUnique(dir.Root, hostile);
            Assert.True(FileNames.IsInside(dir.Root, path), $"{hostile} -> {path}");
            Assert.Equal(dir.Root, Path.GetDirectoryName(path));
        }
    }

    [Fact]
    public void MakeUnique_DotFileGetsCounterAfterTheName()
    {
        string root = Path.Combine(Path.GetTempPath(), "gleaner-unique-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, ".nfo"), "x");
            Assert.Equal(Path.Combine(root, ".nfo (1)"), FileNames.MakeUnique(root, ".nfo"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\a", @"C:\a\b", true)]
    [InlineData(@"C:\a", @"C:\a\b\c.txt", true)]
    [InlineData(@"C:\a\", @"C:\a\b", true)]
    [InlineData(@"C:\a", @"C:\A\B", true)]
    [InlineData(@"C:\a", "C:/a/b", true)]
    [InlineData(@"C:\a", @"C:\a\.\b", true)]
    [InlineData(@"C:\", @"C:\x", true)]
    [InlineData(@"C:\a", @"C:\ab\c", false)]
    [InlineData(@"C:\a", @"C:\a", false)]
    [InlineData(@"C:\a", @"C:\a\..\b", false)]
    [InlineData(@"C:\a", @"C:\a\b\..\..\c", false)]
    [InlineData(@"C:\a", @"D:\a\b", false)]
    [InlineData(@"C:\a\b", @"C:\a", false)]
    public void IsInside_ComparesResolvedPaths(string folder, string path, bool expected)
    {
        Assert.Equal(expected, FileNames.IsInside(folder, path));
    }
}

/// <summary>Unique temporary folder under %TEMP%, deleted on dispose.</summary>
internal sealed class CommonTestDirectory : IDisposable
{
    public CommonTestDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "gleaner-common-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public void Dispose()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}
