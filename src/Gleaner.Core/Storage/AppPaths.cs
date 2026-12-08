using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Gleaner.Core.Storage;

/// <summary>
/// Locations of all persistent data. Portable mode (everything in the program's own folder):
/// when a file named "portable.flag" exists next to the executable, data lives in "&lt;exe dir&gt;\data";
/// otherwise in "%APPDATA%\Gleaner".
/// Layout:
///   settings.json, queue.json, logs\gleaner.log,
///   cache\&lt;serverId:N&gt;\groups.dat                      (group list)
///   cache\&lt;serverId:N&gt;\&lt;safe group&gt;.hdr / .state.json (headers / GroupState)
/// Only computes paths; nothing is created until <see cref="EnsureCreated"/> (or a store writes a file).
/// </summary>
public sealed class AppPaths
{
    /// <summary>Marker file next to the executable that switches to portable mode.</summary>
    public const string PortableFlagFileName = "portable.flag";

    /// <summary>Maximum length of the readable part of a group file name (before the hash suffix).</summary>
    public const int MaxGroupStemLength = 80;

    private const int HashChars = 8;

    public AppPaths(string dataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        DataDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
        SettingsFile = Path.Combine(DataDir, "settings.json");
        QueueFile = Path.Combine(DataDir, "queue.json");
        HistoryFile = Path.Combine(DataDir, "history.txt");
        LogDir = Path.Combine(DataDir, "logs");
        LogFile = Path.Combine(LogDir, "gleaner.log");
        CacheDir = Path.Combine(DataDir, "cache");
    }

    /// <summary>Portable-aware default (see class remarks) for the running executable.</summary>
    public static AppPaths Default() => Default(AppContext.BaseDirectory);

    /// <summary>
    /// Portable-aware default for an executable in <paramref name="baseDirectory"/>:
    /// "&lt;baseDirectory&gt;\data" when "portable.flag" exists there, else "%APPDATA%\Gleaner".
    /// </summary>
    public static AppPaths Default(string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        if (IsPortable(baseDirectory)) return new AppPaths(Path.Combine(baseDirectory, "data"));

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return string.IsNullOrEmpty(appData)
            ? new AppPaths(Path.Combine(baseDirectory, "data")) // no profile (e.g. some service accounts)
            : new AppPaths(Path.Combine(appData, "Gleaner"));
    }

    /// <summary>True when "portable.flag" exists in <paramref name="baseDirectory"/>.</summary>
    public static bool IsPortable(string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        return File.Exists(Path.Combine(baseDirectory, PortableFlagFileName));
    }

    public string DataDir { get; }
    public string SettingsFile { get; }
    public string QueueFile { get; }

    /// <summary>Download history (DownloadHistory): one line per finished file, keyed by first-segment message-id.</summary>
    public string HistoryFile { get; }
    public string LogDir { get; }
    public string LogFile { get; }
    public string CacheDir { get; }

    public string GetServerCacheDir(Guid serverId) => Path.Combine(CacheDir, serverId.ToString("N"));

    /// <summary>Header cache file of a group; the group name is made file-system safe (and collision-free, e.g. by appending a short hash).</summary>
    public string GetHeaderFile(Guid serverId, string group) =>
        Path.Combine(GetServerCacheDir(serverId), GetGroupFileStem(group) + ".hdr");

    public string GetGroupStateFile(Guid serverId, string group) =>
        Path.Combine(GetServerCacheDir(serverId), GetGroupFileStem(group) + ".state.json");

    public string GetGroupListFile(Guid serverId) => Path.Combine(GetServerCacheDir(serverId), "groups.dat");

    /// <summary>Creates DataDir, CacheDir and the log folder.</summary>
    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(LogDir);
    }

    /// <summary>
    /// File-system safe, stable and collision-free file name stem for a newsgroup name: the name lower-cased (invariant),
    /// every character outside [a-z0-9._+-] replaced by '_', cut to <see cref="MaxGroupStemLength"/> characters,
    /// then "-" + the first 8 hex digits of SHA-256 over the original name (UTF-8). A stem whose part before the first
    /// '.' is a DOS device name ("con.x", "nul.y", "com1.z") gets a '_' prefix. Example: "alt.binaries.x" → "alt.binaries.x-1a2b3c4d".
    /// </summary>
    public static string GetGroupFileStem(string group)
    {
        ArgumentNullException.ThrowIfNull(group);

        int readable = Math.Min(group.Length, MaxGroupStemLength);
        Span<char> stem = stackalloc char[1 + MaxGroupStemLength + 1 + HashChars];
        int pos = 0;
        // char-wise invariant lower-casing is length preserving, so cutting first and mapping afterwards is equivalent.
        for (int i = 0; i < readable; i++)
        {
            char c = char.ToLowerInvariant(group[i]);
            stem[pos++] = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '+' or '-' ? c : '_';
        }

        // Windows treats "nul.anything" as the NUL device (before Windows 11); without a dot the hash suffix is enough.
        int dot = stem[..pos].IndexOf('.');
        if (dot > 0 && IsDeviceName(stem[..dot]))
        {
            stem[..pos].CopyTo(stem[1..]);
            stem[0] = '_';
            pos++;
        }

        stem[pos++] = '-';
        WriteHashPrefix(group, stem.Slice(pos, HashChars));
        pos += HashChars;
        return new string(stem[..pos]);
    }

    private static void WriteHashPrefix(string text, Span<char> destination)
    {
        int max = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]? rented = max > 512 ? ArrayPool<byte>.Shared.Rent(max) : null;
        Span<byte> utf8 = rented is null ? stackalloc byte[512] : rented;
        try
        {
            int length = Encoding.UTF8.GetBytes(text, utf8);
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(utf8[..length], hash);
            Convert.TryToHexStringLower(hash[..(HashChars / 2)], destination, out _);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>DOS device names (already lower-case, restricted to [a-z0-9._+-] by the caller).</summary>
    private static bool IsDeviceName(ReadOnlySpan<char> name) => name.Length switch
    {
        3 => name is "con" or "prn" or "aux" or "nul",
        4 => (name.StartsWith("com") || name.StartsWith("lpt")) && char.IsAsciiDigit(name[3]),
        _ => false,
    };
}
