using System.Globalization;
using System.Text;

namespace Gleaner.Core.Common;

/// <summary>
/// File-name hygiene for names that come from the network (yEnc/UU headers, subjects, NZB, PAR2).
/// Never trust them: strip directories (path traversal), invalid characters, invisible/bidi control characters and
/// reserved device names.
/// </summary>
public static class FileNames
{
    private const int MaxLength = 200;
    private const int MaxFolderLength = 120;
    private const int MaxExtensionLength = 20;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    private static readonly char[] Invalid = BuildInvalid();

    /// <summary>
    /// Returns a safe single file name: last path component only, invalid characters, control characters (C0, DEL, C1),
    /// invisible format characters (bidi overrides such as U+202E, zero-width spaces; ZWNJ/ZWJ are kept) and lone
    /// surrogates replaced by '_', trailing dots/spaces removed, reserved device names prefixed with '_', at most 200
    /// characters (extension kept, surrogate pairs never split). Returns <paramref name="fallback"/> when nothing usable remains.
    /// </summary>
    public static string Sanitize(string? name, string fallback = "unnamed") =>
        SanitizeCore(name, fallback, MaxLength, keepExtension: true);

    /// <summary>
    /// Like <see cref="Sanitize"/> but for folder names (job names): at most 120 characters. Like Sanitize it keeps
    /// only the last path component, so callers passing display names ("Lumen/Drift - Live") should replace '/' and
    /// '\' first.
    /// </summary>
    public static string SanitizeFolderName(string? name, string fallback = "download") =>
        SanitizeCore(name, fallback, MaxFolderLength, keepExtension: false);

    /// <summary>
    /// Returns a path inside <paramref name="folder"/> for <paramref name="fileName"/> that does not exist yet:
    /// "name.ext", "name (1).ext", "name (2).ext", ... (dot files: ".nfo", ".nfo (1)", ...).
    /// </summary>
    public static string MakeUnique(string folder, string fileName)
    {
        var safe = Sanitize(fileName);
        var path = Path.Combine(folder, safe);
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(safe);
        string ext = Path.GetExtension(safe);
        if (stem.Length == 0)
        {
            stem = safe;
            ext = "";
        }
        for (int i = 1; i < 100000; i++)
        {
            path = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
        return Path.Combine(folder, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    /// <summary>True when <paramref name="path"/> resolves to a location inside <paramref name="folder"/>.</summary>
    public static bool IsInside(string folder, string path)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeCore(string? name, string fallback, int maxLength, bool keepExtension)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;

        // Keep only the last path component (defeats "..\..\x" and "C:\x").
        var parts = name.Split('/', '\\');
        string last = "";
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(parts[i])) { last = parts[i]; break; }
        }

        var sb = new StringBuilder(last.Length);
        for (int i = 0; i < last.Length; i++)
        {
            char ch = last[i];
            if (char.IsHighSurrogate(ch) && i + 1 < last.Length && char.IsLowSurrogate(last[i + 1]))
            {
                // A valid pair: replace it only when the code point is an invisible format character (e.g. U+E0001 tags).
                bool format = CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(ch, last[i + 1])) == UnicodeCategory.Format;
                if (format) sb.Append('_');
                else sb.Append(ch).Append(last[i + 1]);
                i++;
                continue;
            }
            sb.Append(IsUnsafe(ch) ? '_' : ch);
        }

        // Cut first: the TrimEnd that follows a cut can expose an empty or a reserved name, so both checks come after it.
        string s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length > maxLength) s = Cut(s, maxLength, keepExtension);
        if (s.Length == 0 || s == "." || s == "..") return fallback;

        int dot = s.IndexOf('.');
        string stem = dot > 0 ? s[..dot] : s;
        if (Reserved.Contains(stem.TrimEnd()))
        {
            s = "_" + s;
            if (s.Length > maxLength) s = Cut(s, maxLength, keepExtension); // still starts with '_', so it stays safe
        }
        return s;
    }

    private static bool IsUnsafe(char ch)
    {
        if (ch < 32 || (ch >= 0x7F && ch <= 0x9F)) return true;            // C0, DEL, C1 controls
        if (char.IsSurrogate(ch)) return true;                              // lone surrogate (invalid UTF-16)
        if (Array.IndexOf(Invalid, ch) >= 0) return true;
        if (ch is '\u200C' or '\u200D') return false;                       // ZWNJ/ZWJ are needed by some scripts and emoji
        return CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format; // bidi overrides, zero-width space, BOM ...
    }

    /// <summary>Cuts to <paramref name="maxLength"/> (keeping a short extension) without splitting a surrogate pair.</summary>
    private static string Cut(string s, int maxLength, bool keepExtension)
    {
        string ext = keepExtension ? Path.GetExtension(s) : "";
        if (ext.Length > MaxExtensionLength) ext = "";
        int cut = maxLength - ext.Length;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut].TrimEnd('.', ' ') + ext;
    }

    private static char[] BuildInvalid()
    {
        var set = new HashSet<char>(Path.GetInvalidFileNameChars()) { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
        return set.ToArray();
    }
}
