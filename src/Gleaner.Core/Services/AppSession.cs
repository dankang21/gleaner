using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Core.Services;

public enum HeaderFetchMode
{
    /// <summary>Articles newer than the newest cached one (first time: the newest DefaultHeaderCount).</summary>
    New,
    /// <summary>Every article the server has that is not cached yet.</summary>
    All,
    /// <summary>The newest N articles (fills gaps among them).</summary>
    Last,
}

public sealed record HeaderProgress(long Done, long Total, string Message);

public sealed record HeaderFetchResult(int NewHeaders, long ServerLow, long ServerHigh, bool Cancelled);

/// <summary>
/// Result of a GROUP probe. <see cref="NewSinceCached"/>: articles above the newest cached one, plus those an unfinished
/// header fetch left missing above the newest one cached before it (everything the server has when nothing is cached
/// yet, or when the group was renumbered; none while every cached article lies above the server's numbers, see
/// GroupState.NumberingCheckFrom). <see cref="Uncached"/>: articles in [ServerLow, ServerHigh] not cached yet
/// (estimate from the watermarks, the server's count can be smaller).
/// </summary>
public sealed record GroupProbe(long ServerLow, long ServerHigh, long ServerCount, long NewSinceCached, long Uncached)
{
    /// <summary>
    /// What <see cref="AppSession.ProbeGroupAsync"/> reported for the watermarks stored in <paramref name="state"/> by the
    /// last GROUP (probe or header fetch), without asking the server: e.g. the "+N new" counts after a restart.
    /// </summary>
    public static GroupProbe FromState(GroupState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return AppSession.ProbeStoredState(state);
    }
}

/// <summary>
/// Headers of one subscribed group loaded in memory: the combined post list plus persistent state.
/// All mutation happens under <see cref="SyncRoot"/>; <see cref="Changed"/> is raised (throttled) from background
/// threads after posts are added or flags change.
/// </summary>
public sealed partial class GroupData
{
    internal GroupData(AppSession session, ServerConfig server, string name, GroupState state)
    {
        Session = session;
        Server = server;
        Name = name;
        State = state;
    }

    public ServerConfig Server { get; }
    public string Name { get; }
    public GroupState State { get; }
    public object SyncRoot { get; } = new();

    /// <summary>Incremented on every change (cheap "did anything change" check for the UI).</summary>
    public int Version => Volatile.Read(ref _version);

    public int Count => Volatile.Read(ref _count);
    public int UnreadCount => Volatile.Read(ref _unread);

    /// <summary>Copy of the current post list (taken under the lock).</summary>
    public PostItem[] GetPostsSnapshot()
    {
        lock (SyncRoot)
        {
            var items = Collector.Items;
            var copy = new PostItem[items.Count];
            for (int i = 0; i < copy.Length; i++) copy[i] = items[i];
            return copy;
        }
    }

    public event EventHandler? Changed;
}

/// <summary>An article fetched for the viewer.</summary>
public sealed class ArticleContent
{
    public ParsedArticle? Article { get; init; }
    /// <summary>Decoded binary payload for single-part binaries (e.g. an image), else null.</summary>
    public byte[]? BinaryData { get; init; }
    public string? BinaryFileName { get; init; }
    /// <summary>Human readable info when only a summary is shown (e.g. multi-part binary: parts present/missing).</summary>
    public string? Info { get; init; }
    public bool IsImage => BinaryFileName is not null && ImageExtensions.Contains(Path.GetExtension(BinaryFileName));

    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".ico", ".webp",
    };
}

/// <summary>
/// Application façade used by the UI: settings, servers, group lists, subscriptions, header fetching, read marks,
/// article viewing, download queueing and NZB import/export. One instance per process.
/// Long operations are async and cancellable; nothing here touches WinForms.
/// </summary>
/// <remarks>
/// Threading: the synchronous methods are meant for the UI thread and stay short; everything that touches posts or a
/// group's state does so under <see cref="GroupData.SyncRoot"/>. Events are raised outside all locks.
/// </remarks>
public sealed partial class AppSession : IAsyncDisposable
{
    private const string LogSource = "Session";

    /// <summary>Watch folder files that were imported but could not be renamed (in the data folder).</summary>
    private const string WatchLedgerFileName = "watch-imported.json";

    private static readonly TimeSpan IdleCheckPeriod = TimeSpan.FromSeconds(30);

    private readonly GroupStateStore _states;
    private readonly GroupListStore _groupLists;
    private readonly HeaderCache _cache;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lifecycleLock = new();
    private readonly object _settingsSaveLock = new();
    private bool _started;
    private volatile bool _disposed;
    private Timer? _idleTimer;
    private NzbWatchFolder? _watchFolder;

    /// <summary>
    /// Ids of the servers that may have data on disk (lock it to use it): those in the settings when they were loaded or last
    /// applied, and those this session wrote a header cache, group state or group list for since. One that is gone from the
    /// settings when they are applied was removed.
    /// </summary>
    private readonly HashSet<Guid> _knownServers;

    public AppSession(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        paths.EnsureCreated();
        Paths = paths;
        // The log comes first: loading the settings logs which servers' passwords it encrypts.
        Log = new AppLog(paths.LogFile);
        try
        {
            Settings = SettingsStore.Load(paths, Log);
        }
        catch
        {
            Log.Dispose();
            throw;
        }
        _knownServers = ServerIds(Settings);
        _states = new GroupStateStore(paths);
        _groupLists = new GroupListStore(paths);
        _cache = new HeaderCache(paths);
        ApplyCharsetFallback();
        Pools = new ServerPoolRegistry(Log);
        Downloads = new DownloadManager(Settings, Pools, new QueueStore(paths), new PostProcessor(Settings, Log), Log,
            paths.HistoryFile);
        Downloads.JobFinished += OnJobFinished;
        Downloads.QueueChanged += OnQueueChanged;
    }

    public AppPaths Paths { get; }
    public AppSettings Settings { get; }
    public AppLog Log { get; }
    public ServerPoolRegistry Pools { get; }
    public DownloadManager Downloads { get; }

    /// <summary>
    /// Starts the download manager, NZB watch folder and the idle-connection timer, and warns about tool paths in the
    /// settings that are ignored (<see cref="WarnAboutIgnoredToolPaths"/>).
    /// </summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
        }
        Pools.Sync(Settings.Servers);
        Downloads.Start();
        UpdateWatchFolder();
        WarnAboutIgnoredToolPaths();
        lock (_lifecycleLock)
        {
            if (!_disposed) _idleTimer = new Timer(static s => ((AppSession)s!).CloseIdleConnections(), this, IdleCheckPeriod, IdleCheckPeriod);
        }
    }

    public void SaveSettings()
    {
        lock (_settingsSaveLock) SettingsStore.Save(Paths, Settings);
    }

    /// <summary>
    /// Applies changed settings: syncs pools, download manager, charset fallback, watch folder; then saves. Once started,
    /// warns about tool paths that are ignored, as <see cref="Start"/> does. A server that is no longer in the settings
    /// takes its data along: its open groups are closed and its cache folder (header caches, group states, group list) is
    /// deleted.
    /// </summary>
    public void ApplySettings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Pools.Sync(Settings.Servers);
        Downloads.ApplySettings();
        ApplyCharsetFallback();
        bool started;
        lock (_lifecycleLock) started = _started;
        if (started)
        {
            UpdateWatchFolder();
            WarnAboutIgnoredToolPaths();
        }
        ForgetRemovedServers();
        SaveSettings();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static HashSet<Guid> ServerIds(AppSettings settings) =>
        new((settings.Servers ?? new List<ServerConfig>()).Where(s => s is not null).Select(s => s.Id));

    /// <summary>Notes that the server has data on disk now (see <see cref="ForgetRemovedServers"/>).</summary>
    private void NoteServerData(Guid serverId)
    {
        lock (_knownServers) _knownServers.Add(serverId);
    }

    /// <summary>
    /// Deletes the cached data of the known servers (<see cref="_knownServers"/>) that are no longer in the settings. Data of
    /// servers this session never knew is left alone (e.g. settings that could not be read start without servers). Errors
    /// are logged.
    /// </summary>
    private void ForgetRemovedServers()
    {
        var current = ServerIds(Settings);
        Guid[] removed;
        lock (_knownServers)
        {
            removed = _knownServers.Where(id => !current.Contains(id)).ToArray();
            _knownServers.Clear();
            _knownServers.UnionWith(current);
        }
        foreach (var id in removed) DeleteServerData(id);
    }

    /// <summary>
    /// A removed server's groups are closed without saving (loads cancelled, closes waited for, like Unsubscribe with
    /// "delete cached headers") and its cache folder is deleted.
    /// </summary>
    private void DeleteServerData(Guid serverId)
    {
        string prefix = serverId.ToString("N") + "\n";
        string[] names;
        lock (_groupsLock)
        {
            names = _groups.Keys.Concat(_windDowns.Keys).Concat(_closing.Keys)
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .Select(k => k[prefix.Length..])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        foreach (string name in names)
        {
            try
            {
                DeleteGroupFiles(serverId, name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(LogSource, $"{name}: deleting the cached headers of the removed server failed: {ex.Message}");
            }
        }

        // Leftovers of interrupted cache rewrites and of headers read again (normally gone with their group).
        foreach (string scratch in new[] { HeaderCacheRewriter.TempFolderName, RecodeFolderName })
        {
            string dir = new AppPaths(Path.Combine(Paths.CacheDir, scratch)).GetServerCacheDir(serverId);
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(LogSource, $"A temporary folder of a removed server could not be deleted ({dir}): {ex.Message}");
            }
        }

        string folder = Paths.GetServerCacheDir(serverId);
        try
        {
            if (!Directory.Exists(folder)) return;
            Directory.Delete(folder, recursive: true);
            Log.Info(LogSource, $"The cached headers and group states of a removed server were deleted ({folder}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(LogSource, $"The cache folder of a removed server could not be deleted ({folder}): {ex.Message}");
        }
    }

    /// <summary>Raised after ApplySettings / subscription changes (UI refreshes the group tree).</summary>
    public event EventHandler? SettingsChanged;

    // ---- Servers & group lists -----------------------------------------------------------

    /// <summary>Connects with the given (possibly unsaved) settings and returns a short report (greeting, capabilities, auth).</summary>
    public async Task<string> TestServerAsync(ServerConfig server, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        try
        {
            var client = new NntpClient(server, Log);
            await using (client.ConfigureAwait(false))
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
                var report = new StringBuilder();
                report.Append("Greeting: ").AppendLine(Printable(client.Greeting, 300));
                report.Append("TLS: ").AppendLine(server.UseSsl ? "yes" : "no");
                report.Append("Authenticated: ").AppendLine(client.IsAuthenticated ? "yes" : "no");
                var capabilities = client.Capabilities.Select(c => Printable(c, 60)).Where(c => c.Length > 0)
                    .OrderBy(c => c, StringComparer.Ordinal).Take(100).ToList();
                report.Append("Capabilities: ").AppendLine(capabilities.Count > 0 ? string.Join(", ", capabilities) : "(none)");
                if (client.IsCompressed) report.AppendLine("Compression: yes");

                var watch = Stopwatch.StartNew();
                await client.SendCommandAsync("DATE", ct).ConfigureAwait(false);
                watch.Stop();
                report.Append("Round trip: ").Append(watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append(" ms");
                await client.QuitAsync(ct).ConfigureAwait(false);
                return report.ToString();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "Failed: " + Describe(ex);
        }
    }

    /// <summary>Downloads LIST ACTIVE (+ descriptions when available), stores and returns it.</summary>
    public async Task<IReadOnlyList<NewsGroupInfo>> DownloadGroupListAsync(ServerConfig server, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        const int MaxGroups = 2_000_000;
        ArgumentNullException.ThrowIfNull(server);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var groups = new List<NewsGroupInfo>();
        var byName = new Dictionary<string, NewsGroupInfo>(StringComparer.Ordinal);
        var lease = await Pools.GetPool(server).AcquireAsync(priority: true, ct).ConfigureAwait(false);
        try
        {
            await lease.Client.ListActiveAsync(null, group =>
            {
                if (groups.Count >= MaxGroups || string.IsNullOrEmpty(group.Name) || !byName.TryAdd(group.Name, group)) return;
                groups.Add(group);
                if (groups.Count % 1000 == 0) progress?.Report(groups.Count);
            }, ct).ConfigureAwait(false);
            progress?.Report(groups.Count);

            try
            {
                await lease.Client.ListNewsgroupsAsync(null, (name, description) =>
                {
                    if (byName.TryGetValue(name, out var group) && group.Description is null && !string.IsNullOrWhiteSpace(description))
                    {
                        group.Description = description.Trim();
                    }
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                if (ex is not NntpArticleNotFoundException) lease.MarkBroken();
                Log.Warn(LogSource, $"{server.DisplayName}: group descriptions are not available ({Describe(ex)}).");
            }
        }
        catch (Exception ex) when (ex is not (NntpArticleNotFoundException or NntpNoSuchGroupException))
        {
            lease.MarkBroken();
            throw;
        }
        finally
        {
            lease.Dispose();
        }

        groups.Sort(static (a, b) =>
        {
            int c = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
        });
        try
        {
            NoteServerData(server.Id);
            _groupLists.Save(server.Id, groups);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(LogSource, $"{server.DisplayName}: the group list could not be saved: {ex.Message}");
        }
        Log.Info(LogSource, $"{server.DisplayName}: {Count(groups.Count, "group")} listed.");
        return groups;
    }

    public IReadOnlyList<NewsGroupInfo> GetGroupList(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return _groupLists.Load(server.Id);
    }

    public DateTime? GetGroupListTimestamp(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return _groupLists.GetTimestamp(server.Id);
    }

    public void Subscribe(ServerConfig server, string group)
    {
        ArgumentNullException.ThrowIfNull(server);
        string name = NormalizeGroupName(group);
        ObjectDisposedException.ThrowIf(_disposed, this);
        UpdateSubscriptions(server, list => list.Add(name));
        SaveSettings();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Unsubscribes; optionally deletes the cached headers and state.</summary>
    public void Unsubscribe(ServerConfig server, string group, bool deleteCache)
    {
        ArgumentNullException.ThrowIfNull(server);
        string name = CanonicalGroupName(server, NormalizeGroupName(group));
        ObjectDisposedException.ThrowIf(_disposed, this);
        UpdateSubscriptions(server, list => list.RemoveAll(g => string.Equals(g.Trim(), name, StringComparison.OrdinalIgnoreCase)));
        Exception? failure = null;
        if (deleteCache)
        {
            try
            {
                DeleteGroupFiles(server.Id, name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error(LogSource, $"{name}: deleting the cached headers failed: {ex.Message}");
                failure = ex;
            }
        }
        SaveSettings();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>Saves group states and settings, stops downloads (queue persisted), closes connections.</summary>
    public async ValueTask DisposeAsync()
    {
        Timer? timer;
        NzbWatchFolder? watch;
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _idleTimer;
            _idleTimer = null;
            watch = _watchFolder;
            _watchFolder = null;
        }
        Try("Stopping", () => _shutdown.Cancel());
        Try("Stopping the idle timer", () => timer?.Dispose());
        Try("Stopping the watch folder", () => watch?.Dispose());
        Try("Saving the open groups", CloseAllGroups);
        Try("Detaching from the download manager", () =>
        {
            Downloads.JobFinished -= OnJobFinished;
            Downloads.QueueChanged -= OnQueueChanged;
        });
        try
        {
            await Downloads.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(LogSource, "Stopping the downloads failed: " + ex.Message);
        }
        // Watch-folder files whose jobs were queued while the queue could not be saved: the last save may have stored them.
        if (watch is { HasPending: true })
        {
            try
            {
                if (await Downloads.SaveNowAsync().ConfigureAwait(false)) watch.FinishPending();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Error(LogSource, "Renaming the imported NZB files failed: " + ex.Message);
            }
        }
        try
        {
            await Pools.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(LogSource, "Closing the connections failed: " + ex.Message);
        }
        Try("Saving the settings", SaveSettings);
        try
        {
            Log.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Nothing left to report to.
        }
    }

    // ---- Helpers -------------------------------------------------------------------------

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void Try(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(LogSource, $"{what} failed: {ex.Message}");
        }
    }

    private void CloseIdleConnections()
    {
        if (_disposed) return;
        try
        {
            Pools.CloseIdle();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_disposed) Log.Warn("Nntp", "Closing idle connections failed: " + ex.Message);
        }
    }

    /// <summary>Sets HeaderDecoder/OverviewParser fallback encodings from AppSettings.FallbackCharset.</summary>
    private void ApplyCharsetFallback()
    {
        var encoding = CharsetFallback.Resolve(Settings.FallbackCharset, out string? warning);
        if (warning is not null) Log.Warn(LogSource, warning);
        HeaderDecoder.FallbackEncoding = encoding;
        OverviewParser.FallbackEncoding = encoding;
    }

    /// <summary>
    /// Logs a warning for each 7-Zip or UnRAR path in the settings that is ignored because it is not a full path
    /// (<see cref="ExternalTools.IgnoredPath"/>; Tools > Options refuses one, settings.json may hold one): the program is
    /// looked for as if no path were set.
    /// </summary>
    private void WarnAboutIgnoredToolPaths()
    {
        foreach ((string tool, string? configured) in new[] { ("7-Zip", Settings.SevenZipPath), ("UnRAR", Settings.UnrarPath) })
        {
            if (ExternalTools.IgnoredPath(configured) is not { } ignored) continue;
            Log.Warn("Extract", $"The {tool} path \"{ignored}\" in the settings is ignored because it is not a full path. Enter the full path of the program or its folder in Tools > Options, or leave it empty to find {tool} automatically.");
        }
    }

    /// <summary>
    /// (Re)starts the NZB watch folder when its setting changed or it is not running yet. The download folder itself is
    /// not watched (logged): downloads save single files straight into it, and an .nzb file among them would be imported
    /// as a new job.
    /// </summary>
    private void UpdateWatchFolder()
    {
        string? wanted = null;
        string? configured = Settings.NzbWatchFolder;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured.Trim()));
                if (!Directory.Exists(full))
                {
                    Log.Warn("Watch", $"The NZB watch folder \"{full}\" does not exist.");
                }
                else if (string.Equals(full, Path.TrimEndingDirectorySeparator(ResolveDownloadFolder(warn: false)), StringComparison.OrdinalIgnoreCase))
                {
                    Log.Warn("Watch", $"The NZB watch folder \"{full}\" is the download folder, so it is not watched: an .nzb file that a download saves there would be imported as a new job. Choose another watch folder in Tools > Options.");
                }
                else
                {
                    wanted = full;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
            {
                Log.Warn("Watch", $"The NZB watch folder \"{configured}\" is not a valid path: {ex.Message}");
            }
        }

        NzbWatchFolder? old;
        NzbWatchFolder? created = null;
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            old = _watchFolder;
            if (old is not null && wanted is not null && string.Equals(old.Folder, wanted, StringComparison.OrdinalIgnoreCase)) return;
            _watchFolder = null;
            if (wanted is not null)
            {
                // Renamed to .imported only once the queue holding the job is stored (a crash in between loses nothing;
                // an NZB whose files are all in the queue already, some still waiting, is not queued again).
                created = new NzbWatchFolder(wanted, ImportWatchedNzb, Downloads.SaveNowAsync,
                    Path.Combine(Paths.DataDir, WatchLedgerFileName), Log);
                _watchFolder = created;
            }
        }
        old?.Dispose();
        if (created is null) return;
        try
        {
            created.Start();
            Log.Info("Watch", $"Watching \"{created.Folder}\" for NZB files.");
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Log.Warn("Watch", $"Cannot watch \"{created.Folder}\": {ex.Message}");
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_watchFolder, created)) _watchFolder = null;
            }
            created.Dispose();
        }
    }

    /// <summary>Edits the subscription list of the live server instance (case-insensitively unique, sorted).</summary>
    private void UpdateSubscriptions(ServerConfig server, Action<List<string>> edit)
    {
        var live = Settings.FindServer(server.Id) ?? server;
        var list = new List<string>(live.SubscribedGroups ?? new List<string>());
        edit(list);
        var unique = new List<string>(list.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in list)
        {
            if (string.IsNullOrWhiteSpace(g)) continue;
            string name = g.Trim();
            if (seen.Add(name)) unique.Add(name);
        }
        unique.Sort(static (a, b) =>
        {
            int c = StringComparer.OrdinalIgnoreCase.Compare(a, b);
            return c != 0 ? c : string.CompareOrdinal(a, b);
        });
        live.SubscribedGroups = unique;
        if (!ReferenceEquals(live, server)) server.SubscribedGroups = new List<string>(unique);
    }

    /// <summary>Trimmed group name; throws ArgumentException for names no server can have (empty, blanks, controls).</summary>
    private static string NormalizeGroupName(string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        string name = group.Trim();
        if (name.Length == 0 || name.Length > GroupListStore.MaxNameLength) throw new ArgumentException("Invalid newsgroup name.", nameof(group));
        foreach (char c in name)
        {
            if (c <= ' ' || c == '\u007F' || char.IsWhiteSpace(c) || char.IsControl(c))
            {
                throw new ArgumentException($"Invalid newsgroup name \"{Printable(name, 80)}\".", nameof(group));
            }
        }
        return name;
    }

    /// <summary>
    /// The subscribed spelling of a (normalized) group name, else the name itself: groups are matched case-insensitively,
    /// but the cache and state file names depend on the exact spelling.
    /// </summary>
    private string CanonicalGroupName(ServerConfig server, string name)
    {
        try
        {
            var list = (Settings.FindServer(server.Id) ?? server).SubscribedGroups;
            if (list is null) return name;
            for (int i = 0; i < list.Count; i++)
            {
                string? subscribed = list[i]?.Trim();
                if (subscribed is not null && string.Equals(subscribed, name, StringComparison.OrdinalIgnoreCase)) return subscribed;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            // Edited concurrently by the UI: the name as given is fine.
        }
        return name;
    }

    /// <summary>Text from the network for display: control characters removed, length bounded.</summary>
    private static string Printable(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (char c in text)
        {
            if (sb.Length >= maxLength) break;
            sb.Append(char.IsControl(c) ? ' ' : c);
        }
        if (text.Length > maxLength) sb.Append('…');
        return sb.ToString().Trim();
    }

    /// <summary>A count with its noun, singular for 1: "1 file", "2 files" (<paramref name="plural"/>: not the noun + "s").</summary>
    private static string Count(long count, string noun, string? plural = null) =>
        $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? noun : plural ?? noun + "s")}";

    /// <summary>One-line error description (no stack trace).</summary>
    private static string Describe(Exception ex)
    {
        var e = ex;
        while (e is AggregateException { InnerException: { } inner }) e = inner;
        string message = Printable(e.Message, 400);
        if (e.InnerException is { } cause && !string.IsNullOrWhiteSpace(cause.Message) && !message.Contains(cause.Message, StringComparison.Ordinal))
        {
            message += " (" + Printable(cause.Message, 200) + ")";
        }
        return message.Length > 0 ? message : e.GetType().Name;
    }

    /// <summary>Runs one command on a priority connection (interactive browsing); the connection is discarded on errors.</summary>
    private async Task<T> OnPriorityConnectionAsync<T>(ServerConfig server, Func<NntpClient, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        var lease = await Pools.GetPool(server).AcquireAsync(priority: true, ct).ConfigureAwait(false);
        try
        {
            return await action(lease.Client, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (NntpArticleNotFoundException or NntpNoSuchGroupException))
        {
            lease.MarkBroken();
            throw;
        }
        finally
        {
            lease.Dispose();
        }
    }
}
