using System.Buffers.Binary;
using System.Buffers.Text;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.Storage;

/// <summary>
/// A stored file exists but cannot be read: another program holds it, the account may not read it, or reading fails
/// (disk, network or cloud-sync error). The stores throw it instead of returning their defaults, because defaults saved
/// later would replace the stored data; the file is left as it is. <see cref="Exception.InnerException"/> is the
/// original error. Derives from <see cref="IOException"/>, so existing handlers of file errors catch it.
/// </summary>
public sealed class StoreUnreadableException : IOException
{
    public StoreUnreadableException()
        : this("A stored file cannot be read.")
    {
    }

    public StoreUnreadableException(string message)
        : base(message) => FilePath = "";

    public StoreUnreadableException(string message, Exception? innerException)
        : base(message, innerException) => FilePath = "";

    public StoreUnreadableException(string filePath, string message, Exception? innerException)
        : base(message, innerException) => FilePath = filePath ?? "";

    /// <summary>Full path of the file that could not be read ("" when not known).</summary>
    public string FilePath { get; }

    /// <summary>"<paramref name="what"/> cannot be read: &lt;reason&gt;. It was left unchanged."</summary>
    internal static StoreUnreadableException Create(string filePath, string what, Exception error, string? advice = null) =>
        new(filePath, $"{what} cannot be read: {Reason(error)}. It was left unchanged{advice}.", error);

    /// <summary>The message of <paramref name="error"/> without its final period.</summary>
    internal static string Reason(Exception error)
    {
        string message = error.Message.Trim();
        return message.Length == 0 ? error.GetType().Name : message.TrimEnd('.');
    }
}

/// <summary>
/// JSON persistence helpers: System.Text.Json, indented, enums as strings, case-insensitive properties,
/// comments/trailing commas allowed on read, null properties omitted. Writes are atomic (write "file.tmp", flush to disk,
/// then replace), so a crash never leaves a half-written file. Load returns the fallback when the file is missing or
/// corrupt (a corrupt file is renamed to "file.corrupt-yyyyMMddHHmmss" before falling back). A file that exists but cannot
/// be read (held by another program, no permission, read error) is never taken for a missing one, because the fallback
/// would later be saved over it: Load throws <see cref="StoreUnreadableException"/> then (the overload with an
/// "unreadable" flag returns the fallback and leaves the decision to the caller), and the file is left as it is.
/// Loads, saves and deletes of the same path are serialized (thread-safe per path).
/// </summary>
public static class JsonStore
{
    /// <summary>Shared, read-only serializer options (indented). Copy them to customize.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions(indented: true);

    /// <summary>Same as <see cref="Options"/> without indentation, for large machine-written files (queue.json).</summary>
    public static JsonSerializerOptions CompactOptions { get; } = CreateOptions(indented: false);

    /// <summary><see cref="Load{T}(string, Func{T}, JsonSerializerOptions)"/> with <see cref="Options"/>.</summary>
    public static T Load<T>(string path, Func<T> fallback) => Load(path, fallback, Options);

    /// <summary>
    /// The stored value, or <paramref name="fallback"/>() when the file is missing, holds JSON null or is corrupt (a
    /// corrupt file is quarantined first). Throws <see cref="StoreUnreadableException"/> when the file exists but cannot
    /// be read, after a few retries for short locks (virus scanners, indexers); the file is left unchanged.
    /// </summary>
    public static T Load<T>(string path, Func<T> fallback, JsonSerializerOptions options)
    {
        string full = CheckLoadArguments(path, fallback, options);
        if (TryRead<T>(full, options, out var value, out var unreadable)) return value;
        if (unreadable is not null) throw StoreUnreadableException.Create(full, $"\"{full}\"", unreadable);
        return fallback();
    }

    /// <summary>
    /// Like <see cref="Load{T}(string, Func{T}, JsonSerializerOptions)"/>, but a file that exists and cannot be read gives
    /// <paramref name="fallback"/>() with <paramref name="unreadable"/> set (the file is left unchanged). The caller must
    /// not save over the file then: that would replace the stored data with the fallback.
    /// </summary>
    public static T Load<T>(string path, Func<T> fallback, JsonSerializerOptions options, out bool unreadable)
    {
        string full = CheckLoadArguments(path, fallback, options);
        bool read = TryRead(full, options, out T? value, out var error);
        unreadable = error is not null;
        return read ? value! : fallback();
    }

    /// <summary>
    /// Reads <paramref name="full"/> (a full path). True with the value when it holds a non-null document. False when it
    /// is missing, holds JSON null or is corrupt (then it is quarantined), and also when it exists but cannot be read:
    /// <paramref name="unreadable"/> is the error then (null otherwise) and the file is left as it is.
    /// </summary>
    internal static bool TryRead<T>(string full, JsonSerializerOptions options, [MaybeNullWhen(false)] out T value,
        out Exception? unreadable)
    {
        value = default;
        unreadable = null;
        lock (PathLocks.For(full))
        {
            T? read = default;
            bool corrupt = false;
            try
            {
                using var fs = StorageFile.TryOpenRead(full);
                if (fs is null) return false;
                try
                {
                    read = JsonSerializer.Deserialize<T>(fs, options);
                }
                catch (Exception ex) when (IsCorruptContent(ex))
                {
                    corrupt = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable (locked, no permission, bad sector, offline cloud file): the file may well be fine, so keep it.
                unreadable = ex;
                return false;
            }

            if (corrupt)
            {
                StorageFile.QuarantineCorrupt(full);
                return false;
            }
            if (read is null) return false;
            value = read;
            return true;
        }
    }

    private static string CheckLoadArguments<T>(string path, Func<T> fallback, JsonSerializerOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(fallback);
        ArgumentNullException.ThrowIfNull(options);
        return Path.GetFullPath(path);
    }

    public static void Save<T>(string path, T value) => Save(path, value, Options);

    /// <summary>Atomic save. Throws IOException/UnauthorizedAccessException when the file cannot be written (the old file is kept).</summary>
    public static void Save<T>(string path, T value, JsonSerializerOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(options);

        string full = Path.GetFullPath(path);
        lock (PathLocks.For(full))
        {
            StorageFile.WriteAtomic(full, fs => JsonSerializer.Serialize(fs, value, options));
        }
    }

    /// <summary>Deletes the file (and a leftover temporary file); missing files are fine.</summary>
    public static void Delete(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string full = Path.GetFullPath(path);
        lock (PathLocks.For(full))
        {
            StorageFile.Delete(full);
            StorageFile.TryDelete(full + ".tmp");
        }
    }

    private static bool IsCorruptContent(Exception ex) =>
        ex is JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException;

    private static JsonSerializerOptions CreateOptions(bool indented)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // Local files, never embedded in HTML: keep non-ASCII text (e.g. folder names) readable.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

/// <summary>
/// settings.json. Missing values get defaults; Servers with empty Id get a new Guid. A missing file gives the defaults,
/// a corrupt one is moved aside first ("settings.json.corrupt-..."). A file that exists but cannot be read is never
/// replaced by defaults: Load keeps trying for about two seconds (a sync or backup program, or a virus scanner, may hold
/// it for a moment), then throws <see cref="StoreUnreadableException"/> and leaves the file as it is. A password stored
/// without encryption (typed into the file by hand) is encrypted when the file is loaded, and the file is saved at once.
/// </summary>
public static class SettingsStore
{
    private const string LogSource = "Settings";

    /// <summary>How long Load keeps retrying a settings file that exists but cannot be read.</summary>
    internal static readonly TimeSpan UnreadableRetryTime = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan UnreadableRetryPause = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The stored settings (normalized), or the defaults when none are stored or the file is corrupt. Throws
    /// <see cref="StoreUnreadableException"/> when settings.json exists but stays unreadable (it is left unchanged):
    /// defaults in its place would be saved over the user's servers, passwords, subscriptions and rules. Passwords that
    /// are encrypted while loading are reported to <paramref name="log"/> (see <see cref="ProtectPlainPasswords"/>).
    /// </summary>
    public static AppSettings Load(AppPaths paths, ILog? log = null) => Load(paths, UnreadableRetryTime, log);

    /// <summary>
    /// Like <see cref="Load(AppPaths, ILog)"/>, but a settings file that exists and stays unreadable gives the defaults
    /// with <paramref name="unreadable"/> set (the file is left unchanged). Those settings must not be saved: that would
    /// replace the user's settings with the defaults.
    /// </summary>
    public static AppSettings Load(AppPaths paths, out bool unreadable, ILog? log = null) =>
        Load(paths, UnreadableRetryTime, out unreadable, log);

    /// <summary><see cref="Load(AppPaths, out bool, ILog)"/> that retries an unreadable file for <paramref name="retryFor"/>.</summary>
    internal static AppSettings Load(AppPaths paths, TimeSpan retryFor, out bool unreadable, ILog? log = null)
    {
        var settings = Read(paths, retryFor, log, out var error);
        unreadable = error is not null;
        return settings;
    }

    /// <summary><see cref="Load(AppPaths, ILog)"/> that retries an unreadable file for <paramref name="retryFor"/>.</summary>
    internal static AppSettings Load(AppPaths paths, TimeSpan retryFor, ILog? log = null)
    {
        var settings = Read(paths, retryFor, log, out var error);
        if (error is not null)
        {
            throw StoreUnreadableException.Create(Path.GetFullPath(paths.SettingsFile),
                $"The settings file \"{Path.GetFullPath(paths.SettingsFile)}\"", error,
                ", so that your servers and settings are not replaced by defaults. Close the program that is using it (or "
                + "check its permissions) and try again");
        }
        return settings;
    }

    /// <summary>
    /// The normalized settings; the defaults with <paramref name="unreadable"/> set when the file stayed unreadable.
    /// Settings read from the file get their passwords encrypted (<see cref="ProtectPlainPasswords"/>); the defaults are
    /// never saved here.
    /// </summary>
    private static AppSettings Read(AppPaths paths, TimeSpan retryFor, ILog? log, out Exception? unreadable)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string path = Path.GetFullPath(paths.SettingsFile);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            AppSettings? stored = null;
            try
            {
                if (JsonStore.TryRead<AppSettings>(path, JsonStore.Options, out var settings, out unreadable)) stored = Normalize(settings);
            }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException))
            {
                // Not a content problem JsonStore knows about. Move the file aside rather than overwrite it on the next save.
                StorageFile.QuarantineCorrupt(path);
                unreadable = null;
                return Normalize(new AppSettings());
            }
            if (stored is not null)
            {
                ProtectPlainPasswords(path, stored, log);
                return stored;
            }
            // Missing, JSON null or corrupt (quarantined): the defaults. Unreadable: retry a while, then give up.
            if (unreadable is null || watch.Elapsed >= retryFor) return Normalize(new AppSettings());
            Thread.Sleep(UnreadableRetryPause);
        }
    }

    /// <summary>
    /// Encrypts the passwords in <paramref name="settings"/> that are stored without encryption (without the "dpapi:"
    /// prefix, as when typed into settings.json by hand) and saves the file at <paramref name="path"/> at once, so no
    /// password stays readable on disk. Logs one line that names the servers, never a password. A password Windows cannot
    /// encrypt is kept as it is (it still works), and when the file cannot be saved it keeps the passwords until the
    /// settings are saved again; both are logged as warnings, and the settings load all the same.
    /// </summary>
    private static void ProtectPlainPasswords(string path, AppSettings settings, ILog? log)
    {
        var encrypted = new List<string>();
        foreach (var server in settings.Servers)
        {
            string? stored = server.ProtectedPassword;
            if (string.IsNullOrEmpty(stored) || SecretProtector.IsProtected(stored)) continue;
            try
            {
                server.SetPassword(stored);
                encrypted.Add(server.DisplayName);
            }
            catch (Win32Exception ex)
            {
                log?.Warn(LogSource, $"The password of server \"{server.DisplayName}\" is stored without encryption in "
                    + $"\"{path}\", and Windows could not encrypt it: {StoreUnreadableException.Reason(ex)}.");
            }
        }
        if (encrypted.Count == 0) return;

        bool one = encrypted.Count == 1;
        string servers = string.Join(", ", encrypted.Select(name => $"\"{name}\""));
        string found = one
            ? $"The password of server {servers} was stored without encryption in \"{path}\"."
            : $"The passwords of servers {servers} were stored without encryption in \"{path}\".";
        try
        {
            JsonStore.Save(path, settings);
            log?.Info(LogSource, found + (one ? " It is encrypted now." : " They are encrypted now."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            string later = one ? "The encrypted password is" : "The encrypted passwords are";
            log?.Warn(LogSource, $"{found} The file could not be saved: {StoreUnreadableException.Reason(ex)}. {later} written "
                + "the next time the settings are saved.");
        }
    }

    public static void Save(AppPaths paths, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(settings);
        JsonStore.Save(paths.SettingsFile, settings);
    }

    /// <summary>
    /// Repairs what hand edits or old versions can break: null lists/objects/strings, out-of-range numbers
    /// (Connections 1..100, TimeoutSeconds 5..600, HeaderChunkSize 1000..200000, HeaderConnections 1..16,
    /// DefaultHeaderCount &gt;= 1000, SegmentRetries 0..20, no negative limits), empty or duplicate server ids,
    /// undefined enum values, an empty download folder. Returns the same instance.
    /// </summary>
    public static AppSettings Normalize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var s = settings;
        var defaults = new AppSettings();

        if (s.Version < 1) s.Version = 1;
        s.Servers ??= new List<ServerConfig>();
        s.Servers.RemoveAll(server => server is null);
        var ids = new HashSet<Guid>();
        foreach (var server in s.Servers)
        {
            if (server.Id == Guid.Empty || !ids.Add(server.Id))
            {
                server.Id = Guid.NewGuid();
                ids.Add(server.Id);
            }
            server.Name ??= "";
            server.Host = (server.Host ?? "").Trim();
            if (server.Port is < 1 or > 65535) server.Port = server.UseSsl ? 563 : 119;
            server.Connections = Math.Clamp(server.Connections, 1, 100);
            server.TimeoutSeconds = Math.Clamp(server.TimeoutSeconds, 5, 600);
            if (server.ProtectedPassword is { Length: 0 }) server.ProtectedPassword = null;
            server.SubscribedGroups = CleanGroupList(server.SubscribedGroups);
        }

        if (string.IsNullOrWhiteSpace(s.DownloadFolder)) s.DownloadFolder = defaults.DownloadFolder;
        s.SpeedLimitKBps = Math.Max(0, s.SpeedLimitKBps);
        s.SegmentRetries = Math.Clamp(s.SegmentRetries, 0, 20);
        s.MinFreeDiskMB = Math.Max(0, s.MinFreeDiskMB);
        s.HeaderChunkSize = Math.Clamp(s.HeaderChunkSize, 1000, 200_000);
        s.HeaderConnections = Math.Clamp(s.HeaderConnections, 1, 16);
        s.DefaultHeaderCount = Math.Max(1000, s.DefaultHeaderCount);
        s.HeaderExpireDays = Math.Max(0, s.HeaderExpireDays);
        if (string.IsNullOrWhiteSpace(s.FallbackCharset)) s.FallbackCharset = defaults.FallbackCharset;
        if (string.IsNullOrWhiteSpace(s.ListFont)) s.ListFont = defaults.ListFont;
        if (string.IsNullOrWhiteSpace(s.BodyFont)) s.BodyFont = defaults.BodyFont;

        s.Window ??= new WindowLayout();
        s.Window.ColumnWidths ??= new Dictionary<string, int>();

        s.FilterRules ??= new List<FilterRule>();
        s.FilterRules.RemoveAll(rule => rule is null);
        foreach (var rule in s.FilterRules)
        {
            if (string.IsNullOrWhiteSpace(rule.GroupPattern)) rule.GroupPattern = "*";
            rule.Pattern ??= "";
            if (!Enum.IsDefined(rule.Field)) rule.Field = FilterField.Subject;
            if (!Enum.IsDefined(rule.Action)) rule.Action = FilterAction.Hide;
        }
        return s;
    }

    private static List<string> CleanGroupList(List<string>? groups)
    {
        var result = new List<string>(groups?.Count ?? 0);
        if (groups is null) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (string.IsNullOrWhiteSpace(group)) continue;
            string name = group.Trim();
            if (seen.Add(name)) result.Add(name);
        }
        return result;
    }
}

/// <summary>Per-(server, group) <see cref="GroupState"/> (JSON). Thread-safe.</summary>
public sealed class GroupStateStore
{
    private readonly AppPaths _paths;

    public GroupStateStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    /// <summary>
    /// Returns a new empty state (ServerId/Group set) when none is stored, or when the stored one is corrupt (it is
    /// quarantined) or belongs to another group. Lists are never null and watermarks/counts never negative. Throws
    /// <see cref="StoreUnreadableException"/> when the state file exists but cannot be read (it is left unchanged): an
    /// empty state in its place would be saved over the group's fetched ranges and read and delete marks.
    /// </summary>
    public GroupState Load(Guid serverId, string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        string path = Path.GetFullPath(_paths.GetGroupStateFile(serverId, group));
        if (!JsonStore.TryRead(path, JsonStore.Options, out GroupState? state, out var unreadable) && unreadable is not null)
        {
            throw StoreUnreadableException.Create(path, $"The saved state of {group} (\"{path}\")", unreadable);
        }
        return Repair(state, serverId, group);
    }

    /// <summary>
    /// Like <see cref="Load(Guid, string)"/>, but a state file that exists and cannot be read gives an empty state with
    /// <paramref name="unreadable"/> set (the file is left unchanged). That state must not be saved: it would replace the
    /// stored fetched ranges and read and delete marks.
    /// </summary>
    public GroupState Load(Guid serverId, string group, out bool unreadable)
    {
        ArgumentNullException.ThrowIfNull(group);
        string path = Path.GetFullPath(_paths.GetGroupStateFile(serverId, group));
        JsonStore.TryRead(path, JsonStore.Options, out GroupState? state, out var error);
        unreadable = error is not null;
        return Repair(state, serverId, group);
    }

    private static GroupState Repair(GroupState? state, Guid serverId, string group)
    {
        if (state is null || (!string.IsNullOrEmpty(state.Group) && !string.Equals(state.Group, group, StringComparison.Ordinal)))
        {
            return new GroupState { ServerId = serverId, Group = group };
        }

        state.ServerId = serverId;
        state.Group = group;
        state.Fetched ??= new ArticleRangeSet();
        state.Read ??= new ArticleRangeSet();
        state.Deleted ??= new ArticleRangeSet();
        state.ServerLow = Math.Max(0, state.ServerLow);
        state.ServerHigh = Math.Max(0, state.ServerHigh);
        state.ServerCount = Math.Max(0, state.ServerCount);
        state.TotalPosts = Math.Max(0, state.TotalPosts);
        state.UnreadPosts = Math.Clamp(state.UnreadPosts, 0, state.TotalPosts);
        return state;
    }

    /// <summary>
    /// Atomic save. The state must not be mutated meanwhile (call it under the owning GroupData lock or pass a copy).
    /// Throws IOException/UnauthorizedAccessException when the file cannot be written.
    /// </summary>
    public void Save(GroupState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(state.Group, nameof(state) + "." + nameof(state.Group));
        JsonStore.Save(_paths.GetGroupStateFile(state.ServerId, state.Group), state);
    }

    public void Delete(Guid serverId, string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        JsonStore.Delete(_paths.GetGroupStateFile(serverId, group));
    }
}

/// <summary>
/// Server group lists (100k+ entries) in a compact gzip-compressed UTF-8 text file:
/// a header line "GLEANER-GROUPS 1 &lt;utc ticks of the save&gt;", then one line per group
/// "name\thigh\tlow\tstatus\tdescription" ('\n' terminated). Tabs, line breaks and other control characters in
/// descriptions become spaces and descriptions are cut to <see cref="MaxDescriptionLength"/> characters; entries whose
/// name is empty, longer than <see cref="MaxNameLength"/> or contains control characters cannot be stored and are skipped.
/// Load and GetTimestamp verify the whole file including the gzip CRC-32/size trailer; a corrupt file is renamed to
/// "groups.dat.corrupt-&lt;timestamp&gt;" and treated as missing by both. Saves are atomic. Thread-safe.
/// </summary>
public sealed class GroupListStore
{
    public const int MaxNameLength = 1000;
    public const int MaxDescriptionLength = 1024;

    private const string Magic = "GLEANER-GROUPS";
    private const int FormatVersion = 1;
    private const int MaxLineBytes = 64 * 1024;
    private const int GzipMinimumSize = 18;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly AppPaths _paths;

    public GroupListStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    /// <summary>Replaces the stored list atomically. Throws IOException/UnauthorizedAccessException on write errors.</summary>
    public void Save(Guid serverId, IReadOnlyList<NewsGroupInfo> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        string path = _paths.GetGroupListFile(serverId);
        long ticks = DateTime.UtcNow.Ticks;
        lock (PathLocks.For(path))
        {
            StorageFile.WriteAtomic(path, fs =>
            {
                using var gzip = new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true);
                using var writer = new StreamWriter(gzip, Utf8NoBom, 1 << 16);
                writer.Write(Magic);
                writer.Write(' ');
                WriteNumber(writer, FormatVersion);
                writer.Write(' ');
                WriteNumber(writer, ticks);
                writer.Write('\n');
                for (int i = 0; i < groups.Count; i++)
                {
                    var g = groups[i];
                    if (g is null || !IsStorableName(g.Name)) continue;
                    writer.Write(g.Name);
                    writer.Write('\t');
                    WriteNumber(writer, g.High);
                    writer.Write('\t');
                    WriteNumber(writer, g.Low);
                    writer.Write('\t');
                    writer.Write(IsStorableStatus(g.Status) ? g.Status : 'y');
                    writer.Write('\t');
                    WriteDescription(writer, g.Description);
                    writer.Write('\n');
                }
            });
        }
    }

    /// <summary>Empty list when none stored (or the stored file is corrupt or from an unknown format version).</summary>
    public IReadOnlyList<NewsGroupInfo> Load(Guid serverId)
    {
        string path = _paths.GetGroupListFile(serverId);
        lock (PathLocks.For(path))
        {
            var groups = Read(path, parseGroups: true, out _, out var status);
            if (status == ReadStatus.Corrupt) StorageFile.QuarantineCorrupt(path);
            return status == ReadStatus.Ok && groups is not null ? groups : [];
        }
    }

    /// <summary>
    /// When the stored list was saved (UTC); null when none is stored, the file is corrupt (then it is quarantined, just as
    /// <see cref="Load"/> does) or from an unknown format version. The whole file is verified (gzip CRC and size, without
    /// building the list), so a timestamp is reported exactly when Load returns the list.
    /// </summary>
    public DateTime? GetTimestamp(Guid serverId)
    {
        string path = _paths.GetGroupListFile(serverId);
        lock (PathLocks.For(path))
        {
            Read(path, parseGroups: false, out var timestamp, out var status);
            if (status == ReadStatus.Corrupt) StorageFile.QuarantineCorrupt(path);
            return status == ReadStatus.Ok ? timestamp : null;
        }
    }

    private enum ReadStatus
    {
        Ok,
        Missing,
        Unsupported,
        Corrupt,
    }

    /// <summary>
    /// Reads and verifies the whole file. <paramref name="parseGroups"/> false only checks it (the result is null then);
    /// <paramref name="timestamp"/> is set when the status is <see cref="ReadStatus.Ok"/>.
    /// </summary>
    private static List<NewsGroupInfo>? Read(string path, bool parseGroups, out DateTime? timestamp, out ReadStatus status)
    {
        timestamp = null;
        try
        {
            using var fs = StorageFile.TryOpenRead(path);
            if (fs is null)
            {
                status = ReadStatus.Missing;
                return null;
            }

            long length = fs.Length;
            if (length < GzipMinimumSize)
            {
                status = ReadStatus.Corrupt;
                return null;
            }

            // gzip ends with CRC-32 and size (mod 2^32) of the uncompressed data. GZipStream does not notice a cut-off
            // stream, so the trailer is checked here.
            Span<byte> trailer = stackalloc byte[8];
            fs.Position = length - 8;
            fs.ReadExactly(trailer);
            fs.Position = 0;
            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
            uint expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]);

            using var gzip = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new Utf8LineReader(gzip, MaxLineBytes, computeCrc: true);
            if (!reader.TryReadLine(out var line) || !TryParseHeader(line, out int version, out long ticks))
            {
                status = ReadStatus.Corrupt;
                return null;
            }
            if (version != FormatVersion)
            {
                status = ReadStatus.Unsupported;
                return null;
            }

            List<NewsGroupInfo>? groups = null;
            if (parseGroups)
            {
                groups = new List<NewsGroupInfo>((int)Math.Min(length / 8, 1 << 20));
                while (reader.TryReadLine(out line))
                {
                    if (TryParseGroup(line, out var group)) groups.Add(group);
                }
            }
            else
            {
                reader.ReadToEnd();
            }
            if (reader.Crc != expectedCrc || unchecked((uint)reader.BytesRead) != expectedSize)
            {
                status = ReadStatus.Corrupt;
                return null;
            }
            timestamp = new DateTime(ticks, DateTimeKind.Utc);
            status = ReadStatus.Ok;
            return groups;
        }
        catch (InvalidDataException)
        {
            status = ReadStatus.Corrupt;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable right now (locked, permissions, read error); not proof of corruption.
            status = ReadStatus.Missing;
            return null;
        }
    }

    private static bool TryParseHeader(ReadOnlySpan<byte> line, out int version, out long ticks)
    {
        version = 0;
        ticks = 0;
        ReadOnlySpan<byte> magic = "GLEANER-GROUPS "u8;
        if (!line.StartsWith(magic)) return false;
        line = line[magic.Length..];
        int space = line.IndexOf((byte)' ');
        if (space <= 0) return false;
        return Utf8Parser.TryParse(line[..space], out version, out int consumed) && consumed == space
            && Utf8Parser.TryParse(line[(space + 1)..], out ticks, out consumed) && consumed == line.Length - space - 1
            && ticks > 0 && ticks <= DateTime.MaxValue.Ticks;
    }

    private static bool TryParseGroup(ReadOnlySpan<byte> line, [NotNullWhen(true)] out NewsGroupInfo? group)
    {
        group = null;
        int tab = line.IndexOf((byte)'\t');
        if (tab <= 0) return false;
        var name = line[..tab];
        var rest = line[(tab + 1)..];

        if (!TryTakeNumber(ref rest, out long high) || !TryTakeNumber(ref rest, out long low)) return false;

        tab = rest.IndexOf((byte)'\t');
        if (tab <= 0) return false;
        char status = DecodeStatus(rest[..tab]);
        var description = rest[(tab + 1)..];

        group = new NewsGroupInfo(Encoding.UTF8.GetString(name), low, high, status)
        {
            Description = description.IsEmpty ? null : Encoding.UTF8.GetString(description),
        };
        return true;
    }

    private static bool TryTakeNumber(ref ReadOnlySpan<byte> rest, out long value)
    {
        value = 0;
        int tab = rest.IndexOf((byte)'\t');
        if (tab <= 0) return false;
        if (!Utf8Parser.TryParse(rest[..tab], out value, out int consumed) || consumed != tab) return false;
        rest = rest[(tab + 1)..];
        return true;
    }

    private static char DecodeStatus(ReadOnlySpan<byte> field)
    {
        if (field[0] < 0x80) return IsStorableStatus((char)field[0]) ? (char)field[0] : 'y';
        Rune.DecodeFromUtf8(field, out Rune rune, out _);
        return rune.IsBmp && IsStorableStatus((char)rune.Value) ? (char)rune.Value : 'y';
    }

    private static bool IsStorableName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= MaxNameLength && !name.AsSpan().ContainsAnyInRange('\0', '\u001f');

    private static bool IsStorableStatus(char c) => !char.IsControl(c) && !char.IsWhiteSpace(c) && !char.IsSurrogate(c);

    private static void WriteNumber(StreamWriter writer, long value)
    {
        Span<char> digits = stackalloc char[20];
        value.TryFormat(digits, out int written, default, CultureInfo.InvariantCulture);
        writer.Write(digits[..written]);
    }

    private static void WriteDescription(StreamWriter writer, string? description)
    {
        if (string.IsNullOrEmpty(description)) return;
        ReadOnlySpan<char> text = description;
        if (text.Length > MaxDescriptionLength)
        {
            int cut = MaxDescriptionLength;
            if (char.IsHighSurrogate(text[cut - 1])) cut--;
            text = text[..cut];
        }
        while (!text.IsEmpty)
        {
            int control = text.IndexOfAnyInRange('\0', '\u001f');
            if (control < 0)
            {
                writer.Write(text);
                return;
            }
            writer.Write(text[..control]);
            writer.Write(' ');
            text = text[(control + 1)..];
        }
    }
}

/// <summary>
/// Download queue (queue.json) — jobs with files and segment states, so downloads resume after restart.
/// <see cref="Save"/> stores compact JSON {"Version":1,"Jobs":[...]}; <see cref="SaveChanged"/> stores one file per job
/// (format 2, see QueueStore.Jobs.cs). Load reads both. Saves are atomic. Thread-safe.
/// </summary>
public sealed partial class QueueStore
{
    private readonly AppPaths _paths;

    public QueueStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    /// <summary>
    /// Writes the queue atomically. The jobs must not be mutated while this runs (pass copies or hold the queue lock).
    /// Throws IOException/UnauthorizedAccessException when the file cannot be written (the previous file is kept).
    /// </summary>
    public void Save(IReadOnlyList<DownloadJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        JsonStore.Save(_paths.QueueFile, new QueueDocument { Jobs = jobs }, JsonStore.CompactOptions);
    }

    /// <summary>
    /// Empty list when none stored or corrupt (a corrupt file is quarantined). Repairs what would break the download
    /// manager: null entries/lists/strings, empty or duplicate job/file ids (replaced by new ids), undefined enum values,
    /// negative sizes and counters. Throws <see cref="StoreUnreadableException"/> when queue.json exists but cannot be
    /// read (it is left unchanged): an empty queue saved in its place would lose every stored job.
    /// </summary>
    public List<DownloadJob> Load()
    {
        string path = Path.GetFullPath(_paths.QueueFile);
        if (!JsonStore.TryRead(path, JsonStore.Options, out QueueDocument? document, out var unreadable) && unreadable is not null)
        {
            throw StoreUnreadableException.Create(path, $"The download queue (\"{path}\")", unreadable);
        }
        var jobs = JobsOf(document, out string? jobPath, out var jobUnreadable);
        if (jobUnreadable is not null)
        {
            throw StoreUnreadableException.Create(jobPath!, $"A job of the download queue (\"{jobPath}\")", jobUnreadable);
        }
        return Normalize(jobs);
    }

    /// <summary>
    /// Like <see cref="Load()"/>, but a queue.json that exists and cannot be read gives an empty list with
    /// <paramref name="unreadable"/> set (the file is left unchanged). The queue must not be saved then: that would
    /// replace the stored jobs.
    /// </summary>
    public List<DownloadJob> Load(out bool unreadable)
    {
        string path = Path.GetFullPath(_paths.QueueFile);
        JsonStore.TryRead(path, JsonStore.Options, out QueueDocument? document, out var error);
        var jobs = error is null ? JobsOf(document, out _, out error) : null;
        unreadable = error is not null;
        return Normalize(unreadable ? null : jobs);
    }

    private static List<DownloadJob> Normalize(IReadOnlyList<DownloadJob?>? jobs)
    {
        var result = new List<DownloadJob>(jobs?.Count ?? 0);
        if (jobs is null) return result;

        var jobIds = new HashSet<Guid>();
        var fileIds = new HashSet<Guid>();
        foreach (var job in jobs)
        {
            if (job is null) continue;
            if (job.Id == Guid.Empty || !jobIds.Add(job.Id))
            {
                job.Id = Guid.NewGuid();
                jobIds.Add(job.Id);
            }
            job.Name ??= "";
            job.Folder ??= "";
            if (!Enum.IsDefined(job.Status)) job.Status = JobStatus.Queued;
            job.Files ??= new List<DownloadFile>();
            job.Files.RemoveAll(file => file is null);

            foreach (var file in job.Files)
            {
                if (file.Id == Guid.Empty || !fileIds.Add(file.Id))
                {
                    file.Id = Guid.NewGuid();
                    fileIds.Add(file.Id);
                }
                file.Subject ??= "";
                file.Poster ??= "";
                file.FileName ??= "";
                file.Groups ??= new List<string>();
                file.Groups.RemoveAll(group => group is null);
                file.FileSize = Math.Max(0, file.FileSize);
                if (!Enum.IsDefined(file.Status)) file.Status = FileStatus.Queued;
                file.Segments ??= new List<DownloadSegment>();
                file.Segments.RemoveAll(segment => segment is null);

                foreach (var segment in file.Segments)
                {
                    segment.MessageId ??= "";
                    segment.Bytes = Math.Max(0, segment.Bytes);
                    segment.Attempts = Math.Max(0, segment.Attempts);
                    segment.DecodedOffset = Math.Max(-1, segment.DecodedOffset);
                    segment.DecodedSize = Math.Max(0, segment.DecodedSize);
                    if (!Enum.IsDefined(segment.State)) segment.State = SegmentState.Pending;
                }
            }
            result.Add(job);
        }
        return result;
    }

    internal sealed class QueueDocument
    {
        public int Version { get; set; } = 1;
        public IReadOnlyList<DownloadJob?>? Jobs { get; set; }
        /// <summary>Format 2: the ids of the jobs, in queue order; each job is in its own file.</summary>
        public IReadOnlyList<Guid>? Order { get; set; }
    }
}
