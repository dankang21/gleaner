using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

/// <summary>Tests that change the process's current folder: they run alone (no parallel test can observe the change).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CurrentFolderCollection
{
    public const string Name = "Current folder (process-wide)";
}

/// <summary>
/// A relative 7-Zip or UnRAR path in the settings (Tools > Options refuses one, settings.json may hold one) is never
/// looked for in the current folder: that can be the folder of the .nzb file Gleaner was opened with, e.g. the download
/// folder, where a download may have saved a file under the program's name. The program is found automatically instead.
/// </summary>
[Collection(CurrentFolderCollection.Name)]
public sealed class ExternalToolsCurrentFolderTests
{
    public enum Tool
    {
        SevenZip,
        Unrar,
    }

    public static TheoryData<Tool, string, string> RelativeToolPaths => new()
    {
        // tool, path in the settings, file a download saved in the current folder
        { Tool.SevenZip, "7z.exe", "7z.exe" },
        { Tool.SevenZip, @"tools\7z.exe", @"tools\7z.exe" },
        { Tool.Unrar, "UnRAR.exe", "UnRAR.exe" },
        { Tool.Unrar, "tools", @"tools\UnRAR.exe" },
    };

    [Theory]
    [MemberData(nameof(RelativeToolPaths))]
    public void ConfiguredRelativeToolPath_IsNotResolvedFromTheCurrentFolder(Tool tool, string configured, string saved)
    {
        using var downloads = new TempDir();
        string planted = downloads.Write(saved, [0x4D, 0x5A]);
        var settings = tool == Tool.SevenZip ? new AppSettings { SevenZipPath = configured } : new AppSettings { UnrarPath = configured };

        string before = Environment.CurrentDirectory;
        string? found;
        try
        {
            // Gleaner started by opening an .nzb file in the download folder.
            Environment.CurrentDirectory = downloads.Root;
            found = tool == Tool.SevenZip ? ExternalTools.FindSevenZip(settings) : ExternalTools.FindUnrar(settings);
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }

        bool fromCurrentFolder = found is not null && string.Equals(Path.GetFullPath(found), planted, StringComparison.OrdinalIgnoreCase);
        Assert.False(fromCurrentFolder,
            $"The configured tool path \"{configured}\" was resolved from the current folder: Gleaner would run \"{found}\", a file a download saved there.");
    }
}
