namespace Gleaner.Core.Common;

/// <summary>
/// Gleaner's program folder (where Gleaner.exe and its DLLs are). Nothing is downloaded into it or into a folder above
/// it: a DLL saved next to Gleaner.exe, or an archive extracted above it, would be loaded the next time Gleaner starts.
/// A folder inside it is fine.
/// </summary>
public static class ProgramFolder
{
    /// <summary>True when <paramref name="folder"/> is the program folder or a folder above it.</summary>
    public static bool IsOrContains(string? folder) => IsOrContains(folder, AppContext.BaseDirectory);

    /// <summary>
    /// True when <paramref name="folder"/> is <paramref name="programFolder"/> or a folder above it: full paths compared,
    /// case ignored, a trailing separator left out. False for a folder inside it and for a path that is not valid.
    /// </summary>
    internal static bool IsOrContains(string? folder, string? programFolder)
    {
        string? candidate = FullFolder(folder);
        string? program = FullFolder(programFolder);
        if (candidate is null || program is null) return false;
        if (string.Equals(candidate, program, StringComparison.OrdinalIgnoreCase)) return true;
        // A root ("C:\") keeps its separator.
        string above = Path.EndsInDirectorySeparator(candidate) ? candidate : candidate + Path.DirectorySeparatorChar;
        return program.StartsWith(above, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FullFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
