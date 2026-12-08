using Gleaner.Core.Common;

namespace Gleaner.Tests.Common;

/// <summary>
/// FileNames.Sanitize and SanitizeFolderName cut names to 200 and 120 characters and then trim trailing dots and spaces;
/// what is left is never a reserved device name or an empty name.
/// </summary>
public sealed class FileNamesLengthLimitTests
{
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Same rule FileNames itself applies: the part before the first '.', trailing spaces ignored.</summary>
    private static bool IsReservedDeviceName(string fileName)
    {
        int dot = fileName.IndexOf('.');
        string stem = dot >= 0 ? fileName[..dot] : fileName;
        return DeviceNames.Contains(stem.TrimEnd(' '));
    }

    [Theory]
    [InlineData("con")]
    [InlineData("NUL")]
    [InlineData("aux")]
    [InlineData("prn")]
    [InlineData("com1")]
    [InlineData("lpt9")]
    public void Sanitize_CutTo200Characters_MustNotYieldABareDeviceName(string device)
    {
        // "con      ...      tail" is not reserved as a whole; cut to 200 characters and trimmed, it would be "con".
        string hostile = device + new string(' ', 200 - device.Length) + "tail";

        string result = FileNames.Sanitize(hostile);

        Assert.False(IsReservedDeviceName(result), $"Sanitize returned the reserved device name '{result}'");
    }

    [Fact]
    public void Sanitize_CutTo200Characters_KeepingTheExtension_MustNotYieldADeviceName()
    {
        // 201 chars, extension ".txt" kept: cutting the stem to "nul" + spaces and trimming it would give "nul.txt"
        // (Sanitize itself maps "con.txt" to "_con.txt", so "nul.txt" must not come out either).
        string hostile = "nul" + new string(' ', 193) + "x.txt";

        string result = FileNames.Sanitize(hostile);

        Assert.False(IsReservedDeviceName(result), $"Sanitize returned the reserved device name '{result}'");
    }

    [Fact]
    public void SanitizeFolderName_CutTo120Characters_MustNotYieldADeviceName()
    {
        string hostile = "con" + new string(' ', 117) + "x"; // 121 chars

        string result = FileNames.SanitizeFolderName(hostile);

        Assert.False(IsReservedDeviceName(result), $"SanitizeFolderName returned the reserved device name '{result}'");
    }

    [Theory]
    [InlineData(210, 25)] // last '.' starts an "extension" longer than 20 chars, so it is dropped; the 200 dots trim to ""
    public void Sanitize_CutTo200Characters_MustNotReturnAnEmptyName(int dots, int letters)
    {
        string hostile = new string('.', dots) + new string('a', letters);

        string result = FileNames.Sanitize(hostile);

        Assert.False(string.IsNullOrEmpty(result), "Sanitize returned an empty file name instead of the fallback");
    }

    [Fact]
    public void Sanitize_DotThenSpaces_MustNotReturnAnEmptyName()
    {
        string hostile = "." + new string(' ', 205) + "abc";

        string result = FileNames.Sanitize(hostile);

        Assert.False(string.IsNullOrEmpty(result), "Sanitize returned an empty file name instead of the fallback");
    }

    [Fact]
    public void SanitizeFolderName_MustNotReturnAnEmptyName()
    {
        string result = FileNames.SanitizeFolderName(new string('.', 130) + "x");

        Assert.False(string.IsNullOrEmpty(result), "SanitizeFolderName returned an empty folder name instead of the fallback");
    }

    [Fact]
    public void MakeUnique_HostileName_MustReturnAPathInsideTheFolder()
    {
        // Folder not created yet (job folders are created lazily). If Sanitize returned "", Path.Combine(folder, "") would
        // be the folder itself, which does not exist, so the folder path would come back as the "file" path.
        string folder = Path.Combine(Path.GetTempPath(), "gleaner-unique-" + Guid.NewGuid().ToString("N"), "job");

        string path = FileNames.MakeUnique(folder, new string('.', 210) + new string('a', 25));

        Assert.Equal(folder, Path.GetDirectoryName(path));
        Assert.True(FileNames.IsInside(folder, path), $"'{path}' is not inside '{folder}'");
    }
}
