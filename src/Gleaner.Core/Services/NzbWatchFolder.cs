using System.Diagnostics;
using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Storage;

namespace Gleaner.Core.Services;

/// <summary>
/// Imports NZB files (*.nzb and gzip-compressed *.nzb.gz, as File &gt; Import NZB accepts them) dropped into a folder
/// (files present at start included). Each file is imported once it can be opened exclusively (the writer has finished;
/// waits about 10 s at most); once the queue holding its job is saved, it is renamed to "name.nzb.imported", or to
/// "name.nzb.failed" with a log entry when the import fails. When the queue cannot be saved yet (blocked, disk full),
/// the file keeps its name and the save is tried again every few seconds; it is renamed as soon as the queue is stored,
/// at the latest after the last save when the app closes (<see cref="FinishPending"/>).
/// A file is never imported twice: one that cannot be renamed (no rename rights on a share, held open, every name
/// taken) is remembered in a small list in the data folder (one entry per such file, forgotten once the file is gone or
/// changed), so the next start skips it as long as it is unchanged, and so does this session; a changed file or another
/// one under its name is imported. When that list cannot be read at start (held by a backup or virus scanner for a
/// moment), imports wait up to 10 s for it.
/// </summary>
internal sealed class NzbWatchFolder : IDisposable
{
    private const string Source = "Watch";

    /// <summary>The remembered files are checked against the folder again when their number doubled.</summary>
    private const int LedgerPruneThreshold = 1_000;

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PersistRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Files wait this long with a save tried every second, then every <see cref="SlowPendingRetryDelay"/>.</summary>
    private static readonly TimeSpan FastPendingPeriod = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SlowPendingRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LedgerWait = TimeSpan.FromSeconds(10);
    private static readonly string[] Patterns = ["*.nzb", "*.nzb.gz"];

    private readonly Func<string, string?> _import;
    private readonly Func<Task<bool>> _persist;
    private readonly string? _ledgerPath;
    private readonly ILog _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();

    /// <summary>Serializes the reads and writes of the ledger file (innermost but _lock).</summary>
    private readonly object _ledgerFileLock = new();

    /// <summary>One import at a time waits for a ledger that could not be read at start.</summary>
    private readonly SemaphoreSlim _ledgerWait = new(1, 1);

    /// <summary>
    /// Files being processed or waiting for the queue to be saved (<see cref="_pending"/>). The claim goes once a file is
    /// done with (renamed, remembered, skipped as remembered), so that another file dropped under its name is imported.
    /// </summary>
    private readonly HashSet<string> _claimed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Imported files that could not be renamed, by full path (under _lock; loaded at Start).</summary>
    private readonly Dictionary<string, ImportedNzb> _remembered = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Imported files whose job is queued but not stored yet, with the import sequence number (under _lock).</summary>
    private readonly Dictionary<string, long> _pending = new(StringComparer.OrdinalIgnoreCase);

    private readonly Stopwatch _sinceStart = new();
    private FileSystemWatcher? _watcher;
    private Task? _pendingLoop;
    private bool _disposed;

    // Ledger state, under _lock: the version of the remembered entries and the version last saved; whether the file
    // exists but could not be read yet (nothing is saved over it then), and whether imports stopped waiting for it.
    private long _ledgerVersion;
    private long _ledgerSavedVersion;
    private bool _ledgerUnread;
    private bool _ledgerGaveUp;
    private int _ledgerPruneAt = LedgerPruneThreshold;

    /// <summary>Incremented for every import (under _lock): a save that started later holds the job.</summary>
    private long _importSequence;

    /// <param name="folder">The folder to watch.</param>
    /// <param name="import">
    /// Imports one file and returns a description (the job name) for the log, or null when nothing was imported because
    /// the downloads of the file are in the queue already (it is renamed like an imported one).
    /// </param>
    /// <param name="persist">Saves the download queue; true when the imported jobs are stored.</param>
    /// <param name="ledgerPath">Where imported files that could not be renamed are remembered (null: nowhere).</param>
    /// <param name="log">The application log.</param>
    public NzbWatchFolder(string folder, Func<string, string?> import, Func<Task<bool>> persist, string? ledgerPath, ILog log)
    {
        Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        _import = import;
        _persist = persist;
        _ledgerPath = ledgerPath;
        _log = log;
    }

    public string Folder { get; }

    /// <summary>Imported files keep their names until the queue holding their jobs is saved.</summary>
    public bool HasPending
    {
        get
        {
            lock (_lock) return _pending.Count > 0;
        }
    }

    /// <summary>The file is being processed or waits for the queue to be saved: events for its path are ignored meanwhile.</summary>
    public bool IsClaimed(string path)
    {
        lock (_lock) return _claimed.Contains(Path.GetFullPath(path));
    }

    /// <summary>True for the names the watch folder imports: *.nzb and *.nzb.gz (case-insensitive).</summary>
    public static bool IsNzbFile(string path) =>
        path.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".nzb.gz", StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts watching and queues the files already present.</summary>
    public void Start()
    {
        _sinceStart.Start();
        LoadLedger();
        var watcher = new FileSystemWatcher(Folder)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        foreach (string pattern in Patterns) watcher.Filters.Add(pattern);
        watcher.Created += (_, e) => Enqueue(e.FullPath);
        watcher.Changed += (_, e) => Enqueue(e.FullPath);
        watcher.Renamed += (_, e) => Enqueue(e.FullPath);
        watcher.Error += (_, e) =>
        {
            _log.Warn(Source, $"Watching \"{Folder}\" failed ({e.GetException().Message}); rescanning.");
            Scan();
        };
        lock (_lock)
        {
            if (_disposed)
            {
                watcher.Dispose();
                return;
            }
            _watcher = watcher;
        }
        watcher.EnableRaisingEvents = true;
        Scan();
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            watcher = _watcher;
            _watcher = null;
        }
        _cts.Cancel(); // pending imports and saves stop; the CTS stays undisposed because they may still read its token
        if (watcher is null) return;
        try
        {
            watcher.EnableRaisingEvents = false;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException)
        {
        }
        watcher.Dispose();
    }

    private void Scan()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(Folder, "*.nzb*"))
            {
                if (IsNzbFile(path)) Enqueue(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn(Source, $"Cannot read the watch folder \"{Folder}\": {ex.Message}");
        }
    }

    private void Enqueue(string path)
    {
        if (!IsNzbFile(path)) return;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }
        if (!string.Equals(Path.GetDirectoryName(full), Folder, StringComparison.OrdinalIgnoreCase)) return;
        lock (_lock)
        {
            if (_disposed || !_claimed.Add(full)) return;
        }
        _ = Task.Run(() => ProcessAsync(full));
    }

    private async Task ProcessAsync(string path)
    {
        bool release = true;
        try
        {
            if (!await WaitUntilReadyAsync(path).ConfigureAwait(false)) return;
            if (_cts.IsCancellationRequested) return;

            string name = Path.GetFileName(path);
            await WaitForLedgerAsync().ConfigureAwait(false);
            if (_cts.IsCancellationRequested) return;
            if (IsRemembered(path))
            {
                _log.Info(Source, $"\"{name}\" was imported before and could not be renamed; it is not imported again.");
                return;
            }

            string? error = null;
            long sequence;
            try
            {
                string? job = _import(path);
                _log.Info(Source, job is null
                    ? $"The downloads of \"{name}\" are in the queue already; it is not imported again."
                    : $"Imported \"{name}\" from the watch folder as \"{job}\".");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Shutting down: leave the file for the next start instead of marking it failed.
                if (_cts.IsCancellationRequested || ex is ObjectDisposedException) return;
                error = ex.Message;
                _log.Error(Source, $"Importing \"{name}\" from the watch folder failed: {error}");
            }
            finally
            {
                lock (_lock) sequence = ++_importSequence;
            }

            if (error is null && !await PersistAsync().ConfigureAwait(false))
            {
                // The job is queued but not stored: the file keeps its name until a save works (a crash before the queue
                // is saved loses nothing; the next start imports it again).
                release = false;
                if (!_cts.IsCancellationRequested && AddPending(path, sequence))
                {
                    _log.Warn(Source, $"The download queue could not be saved; \"{name}\" stays in the watch folder until it can be, then it is renamed.");
                }
                return;
            }
            release = Finish(path, error is null);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Disposed meanwhile.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error(Source, $"Watch folder: {ex.Message}");
        }
        finally
        {
            if (release)
            {
                lock (_lock) _claimed.Remove(path);
            }
        }
    }

    /// <summary>
    /// Renames a processed file (".imported" when its job is stored, ".failed" when the import failed); an imported
    /// file that cannot be renamed is remembered. True when its claim can go: false only for an imported file that is
    /// still there but could not be remembered (it is not imported again in this session).
    /// </summary>
    private bool Finish(string path, bool imported)
    {
        if (TryRename(path, imported ? ".imported" : ".failed")) return true;
        return !imported || Remember(path);
    }

    /// <summary>Saves the queue (three tries a second apart); false when it could not be stored.</summary>
    private async Task<bool> PersistAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (await _persist().ConfigureAwait(false)) return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (attempt >= 3) _log.Warn(Source, $"Saving the download queue failed: {ex.Message}");
            }
            if (attempt >= 3 || _cts.IsCancellationRequested) return false;
            try
            {
                await Task.Delay(PersistRetryDelay, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    // ---- Imported files whose job is not stored yet -------------------------------------------------------------------

    /// <summary>Keeps an imported file until a save of the queue works (see <see cref="SavePendingAsync"/>). False when disposed.</summary>
    private bool AddPending(string path, long sequence)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            _pending[path] = sequence;
            _pendingLoop ??= Task.Run(SavePendingAsync);
            return true;
        }
    }

    /// <summary>
    /// Tries to save the queue again (every second, after half a minute every 5 s) while imported files wait for it;
    /// after a save that started once their job was queued, they are renamed (or remembered). Ends when none is left
    /// or on dispose.
    /// </summary>
    private async Task SavePendingAsync()
    {
        var waiting = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                await Task.Delay(waiting.Elapsed < FastPendingPeriod ? PersistRetryDelay : SlowPendingRetryDelay, _cts.Token)
                    .ConfigureAwait(false);
                long horizon;
                lock (_lock) horizon = _importSequence;
                bool saved;
                try
                {
                    saved = await _persist().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    saved = false;
                    _log.Debug(Source, $"Saving the download queue failed: {ex.Message}");
                }
                if (_cts.IsCancellationRequested) return;
                if (!saved) continue;

                List<string> stored;
                lock (_lock)
                {
                    stored = _pending.Where(p => p.Value <= horizon).Select(p => p.Key).ToList();
                    foreach (string path in stored) _pending.Remove(path);
                }
                foreach (string path in stored) FinishStored(path);
                lock (_lock)
                {
                    if (_pending.Count == 0)
                    {
                        _pendingLoop = null;
                        return;
                    }
                }
                waiting.Restart(); // files queued after the save started: back to quick tries
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed: the files wait for FinishPending (the app closing), else they are imported again at the next start.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error(Source, $"Watch folder: {ex.Message}");
        }
        lock (_lock)
        {
            _pendingLoop = null;
            // A file added after the loop decided to end (cannot happen while it runs, but keep it safe): start again.
            if (!_disposed && _pending.Count > 0) _pendingLoop = Task.Run(SavePendingAsync);
        }
    }

    /// <summary>
    /// For the app closing, after <see cref="Dispose"/> and a save of the queue that stored everything queued: renames the
    /// files still waiting for such a save (or remembers them), as the stopped retry loop would have. Left with their names,
    /// they would be imported again at the next start, and downloaded once more if their jobs finish before.
    /// </summary>
    public void FinishPending()
    {
        List<string> stored;
        lock (_lock)
        {
            stored = _pending.Keys.ToList();
            _pending.Clear();
        }
        foreach (string path in stored) FinishStored(path);
    }

    /// <summary>A file whose job is stored now: renamed (or remembered), and its claim released (see <see cref="Finish"/>).</summary>
    private void FinishStored(string path)
    {
        _log.Info(Source, $"The download queue was saved; \"{Path.GetFileName(path)}\" is renamed now.");
        bool released = false;
        try
        {
            released = Finish(path, imported: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error(Source, $"Watch folder: {ex.Message}");
        }
        if (released)
        {
            lock (_lock) _claimed.Remove(path);
        }
    }

    /// <summary>Waits until the file can be opened exclusively; false when it vanished, stays busy or we are disposed.</summary>
    private async Task<bool> WaitUntilReadyAsync(string path)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.None))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (elapsed.Elapsed >= ReadyTimeout)
                {
                    _log.Warn(Source, $"\"{Path.GetFileName(path)}\" is still in use; it will be imported when it changes again.");
                    return false;
                }
            }
            try
            {
                await Task.Delay(RetryDelay, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    /// <summary>Renames to path + suffix (numbered when taken). False when it could not be renamed.</summary>
    private bool TryRename(string path, string suffix)
    {
        string target = path + suffix;
        for (int i = 1; i < 1000 && (File.Exists(target) || Directory.Exists(target)); i++)
        {
            target = path + "." + i.ToString(CultureInfo.InvariantCulture) + suffix;
        }
        try
        {
            File.Move(path, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn(Source, $"Cannot rename \"{Path.GetFileName(path)}\" to \"{Path.GetFileName(target)}\": {ex.Message}");
            return false;
        }
    }

    // ---- Imported files that could not be renamed ------------------------------------------------------------------

    /// <summary>An imported file that kept its name: identified by path, size and last write time.</summary>
    internal sealed class ImportedNzb
    {
        public string Path { get; set; } = "";
        public long Length { get; set; }
        public DateTime LastWriteUtc { get; set; }
        public DateTime ImportedUtc { get; set; }
    }

    private static ImportedNzb? Describe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return new ImportedNzb { Path = info.FullName, Length = info.Length, LastWriteUtc = info.LastWriteTimeUtc, ImportedUtc = DateTime.UtcNow };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The entry still describes its file: the file exists, same size and last write time.</summary>
    private static bool IsCurrent(ImportedNzb entry) =>
        Describe(entry.Path) is { } now && now.Length == entry.Length && now.LastWriteUtc == entry.LastWriteUtc;

    private bool IsRemembered(string path)
    {
        var now = Describe(path);
        if (now is null) return false;
        lock (_lock)
        {
            return _remembered.TryGetValue(now.Path, out var entry) && entry.Length == now.Length && entry.LastWriteUtc == now.LastWriteUtc;
        }
    }

    /// <summary>
    /// Remembers an imported file that kept its name and saves the list (without a list path, for this session only). No
    /// entry is ever evicted while its file is there unchanged (the folder bounds the list); entries of files gone or
    /// changed are dropped when the list grows. False when the file is still there but cannot be described.
    /// </summary>
    private bool Remember(string path)
    {
        if (Describe(path) is not { } entry) return !File.Exists(path); // gone meanwhile: nothing to remember
        long version;
        bool prune;
        lock (_lock)
        {
            _remembered[entry.Path] = entry;
            version = ++_ledgerVersion;
            prune = _remembered.Count >= _ledgerPruneAt;
        }
        if (prune) PruneLedger();
        string name = System.IO.Path.GetFileName(path);
        if (SaveLedger(version, out string? failure))
        {
            _log.Info(Source, $"\"{name}\" is remembered as imported, so it is not imported again.");
        }
        else
        {
            _log.Warn(Source, $"Cannot remember \"{name}\" as imported: {failure}; it is imported again at the next start.");
        }
        return true;
    }

    /// <summary>Drops the entries whose file is gone or changed (file checks outside the lock).</summary>
    private void PruneLedger()
    {
        List<ImportedNzb> entries;
        lock (_lock) entries = _remembered.Values.ToList();
        var stale = entries.Where(e => !IsCurrent(e)).ToList();
        lock (_lock)
        {
            foreach (var entry in stale)
            {
                if (_remembered.TryGetValue(entry.Path, out var current) && ReferenceEquals(current, entry)) _remembered.Remove(entry.Path);
            }
            if (stale.Count > 0) _ledgerVersion++;
            _ledgerPruneAt = Math.Max(LedgerPruneThreshold, _remembered.Count * 2);
        }
    }

    /// <summary>
    /// Writes the remembered entries unless a save that includes <paramref name="version"/> ran already. The copy is
    /// taken inside the save lock, so a later save never writes an older list. A ledger that could not be read is read
    /// (and merged) first and never overwritten while it stays unreadable.
    /// </summary>
    private bool SaveLedger(long version, out string? failure)
    {
        failure = null;
        if (_ledgerPath is null) return true;
        lock (_ledgerFileLock)
        {
            List<ImportedNzb> copy;
            long current;
            lock (_lock)
            {
                if (_ledgerSavedVersion >= version) return true;
            }
            if (!TryReadUnreadLedgerLocked())
            {
                failure = "the list of imported NZB files cannot be read, so it is not replaced";
                return false;
            }
            lock (_lock)
            {
                if (_ledgerSavedVersion >= version) return true;
                copy = _remembered.Values.ToList();
                current = _ledgerVersion;
            }
            try
            {
                JsonStore.Save(_ledgerPath, copy);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                failure = ex.Message;
                return false;
            }
            lock (_lock) _ledgerSavedVersion = Math.Max(_ledgerSavedVersion, current);
            return true;
        }
    }

    /// <summary>Reads the ledger at start; entries of files gone or changed are dropped (and the list saved without them).</summary>
    private void LoadLedger()
    {
        if (_ledgerPath is null) return;
        bool dropped;
        lock (_ledgerFileLock)
        {
            if (!TryReadLedger(out var stored, out string? error))
            {
                lock (_lock) _ledgerUnread = true;
                _log.Warn(Source, $"Cannot read the list of imported NZB files: {error}. Imports wait for it to become readable (at most {LedgerWait.TotalSeconds:0} s).");
                return;
            }
            var kept = stored.Where(IsCurrent).ToList();
            dropped = kept.Count != stored.Count;
            lock (_lock)
            {
                foreach (var entry in kept) _remembered.TryAdd(entry.Path, entry);
                if (dropped) _ledgerVersion++;
            }
        }
        if (!dropped) return;
        long version;
        lock (_lock) version = _ledgerVersion;
        if (!SaveLedger(version, out string? failure)) _log.Warn(Source, $"Cannot update the list of imported NZB files: {failure}");
    }

    /// <summary>
    /// The ledger could not be read at start: waits (up to <see cref="LedgerWait"/> after the start, one import at a
    /// time) until it can be read and merged, so that no remembered file is imported again because of a short lock.
    /// After that imports go ahead without it (with a warning); it is still never saved over while unreadable.
    /// </summary>
    private async Task WaitForLedgerAsync()
    {
        lock (_lock)
        {
            if (!_ledgerUnread || _ledgerGaveUp) return;
        }
        await _ledgerWait.WaitAsync(_cts.Token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                lock (_lock)
                {
                    if (!_ledgerUnread || _ledgerGaveUp) return;
                }
                bool read;
                lock (_ledgerFileLock) read = TryReadUnreadLedgerLocked();
                if (read) return;
                if (_sinceStart.Elapsed >= LedgerWait)
                {
                    lock (_lock) _ledgerGaveUp = true;
                    _log.Warn(Source, "The list of imported NZB files still cannot be read; NZB files are imported without it, so a file imported before that could not be renamed may be imported again.");
                    return;
                }
                await Task.Delay(RetryDelay, _cts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            _ledgerWait.Release();
        }
    }

    /// <summary>
    /// When the ledger could not be read so far, reads it now and merges it with the entries remembered meanwhile (they
    /// win). True when it is known (read now or before). Under _ledgerFileLock.
    /// </summary>
    private bool TryReadUnreadLedgerLocked()
    {
        lock (_lock)
        {
            if (!_ledgerUnread) return true;
        }
        if (!TryReadLedger(out var stored, out _)) return false;
        var kept = stored.Where(IsCurrent).ToList(); // file checks outside _lock
        lock (_lock)
        {
            // Entries remembered meanwhile describe the file as it is now: they win.
            foreach (var entry in kept) _remembered.TryAdd(entry.Path, entry);
            _ledgerUnread = false;
            _ledgerVersion++; // the merged list is written with the next save
        }
        _log.Info(Source, "The list of imported NZB files could be read now.");
        return true;
    }

    /// <summary>Reads the ledger file: false with the error when it exists but cannot be read (a missing or corrupt one is empty).</summary>
    private bool TryReadLedger(out List<ImportedNzb> entries, out string? error)
    {
        entries = new List<ImportedNzb>();
        error = null;
        if (_ledgerPath is null) return true;
        try
        {
            var stored = JsonStore.Load(_ledgerPath, static () => new List<ImportedNzb>(), JsonStore.Options, out bool unreadable);
            if (unreadable)
            {
                error = $"\"{_ledgerPath}\" is in use or cannot be read";
                return false;
            }
            entries = (stored ?? new List<ImportedNzb>())
                .Where(r => r is not null && !string.IsNullOrEmpty(r.Path))
                .ToList();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }
}
