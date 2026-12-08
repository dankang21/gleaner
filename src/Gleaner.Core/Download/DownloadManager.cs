using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;

namespace Gleaner.Core.Download;

public sealed record DownloadFileSnapshot(
    Guid Id,
    string FileName,
    FileStatus Status,
    bool Paused,
    long TotalBytes,
    long DoneBytes,
    int Segments,
    int SegmentsDone,
    int SegmentsMissing,
    string? OutputPath,
    string? Error);

public sealed record DownloadJobSnapshot(
    Guid Id,
    string Name,
    JobStatus Status,
    bool Paused,
    string Folder,
    long TotalBytes,
    long DoneBytes,
    int FileCount,
    int FilesDone,
    int SegmentsMissing,
    string? Message,
    DateTime AddedUtc,
    DateTime? CompletedUtc,
    IReadOnlyList<DownloadFileSnapshot> Files)
{
    public double Progress => TotalBytes <= 0 ? 0 : Math.Min(1.0, (double)DoneBytes / TotalBytes);
    public bool IsFinished => Status is JobStatus.Completed or JobStatus.CompletedWithWarnings or JobStatus.Failed;

    /// <summary>
    /// The job's folder holds Gleaner's program files: nothing is downloaded there, and Retry and Post-process Again leave
    /// the job as it is.
    /// </summary>
    public bool InProgramFolder { get; init; }
}

public sealed record DownloadStats(
    double BytesPerSecond,
    long RemainingBytes,
    int ActiveConnections,
    TimeSpan? Eta,
    bool Paused,
    /// <summary>Why downloading is paused automatically (e.g. "Low disk space"), or null.</summary>
    string? AutoPauseReason);

/// <summary>
/// The download engine. Owns the queue of <see cref="DownloadJob"/>s (persisted through <see cref="QueueStore"/>,
/// debounced), runs worker loops per enabled server (one per pool slot), fetches segments with BODY, decodes them
/// (yEnc/UU) and assembles files:
///  - yEnc parts with offsets are written at their offset into a pre-sized "&lt;job folder&gt;\_incomplete\&lt;fileId&gt;.part";
///    other encodings go to per-segment temp files and are concatenated in part order at the end.
///  - The file name comes from the first decoded yEnc/UU name (sanitized with FileNames.Sanitize), else the subject.
///  - Missing segments (430/423 on every enabled server in Priority order) are zero-filled and the file is Damaged.
///  - Transient errors retry up to AppSettings.SegmentRetries with backoff, marking the lease broken on I/O errors.
///  - Finished files are moved to the job folder with FileNames.MakeUnique; whole-file CRC checked when declared.
///  - When all non-paused files are finished the job is post-processed via <see cref="IPostProcessor"/>; on
///    NeedRecoveryBlocks, held-back PAR2 volumes with enough blocks are unpaused and the job continues.
///  - Respects the speed limit (token bucket), global/job/file pause, and pauses automatically on low disk space.
/// Thread-safe; events are raised on worker threads (UI must marshal).
/// </summary>
/// <remarks>
/// Progress counts the encoded bytes of segments in a final state (Done, Missing, Failed); a job's totals leave out
/// held-back files. Scheduling is amortized O(1) per segment: per-file cursors hand out fresh segments, and segments
/// that come back (errors, fill servers) wait in per-server queues of their job.
/// </remarks>
public sealed partial class DownloadManager : IAsyncDisposable
{
    private const string LogSource = "Download";
    internal const string IncompleteFolderName = "_incomplete";

    /// <summary>
    /// Flag in <see cref="DownloadSegment.Attempts"/> of a Done segment: its data was kept despite CRC or size errors.
    /// Attempts only counts retries while a segment is Pending, so a Done segment carries flags instead (0: a clean yEnc
    /// part), and a retry after a restart still knows which segments to fetch again.
    /// </summary>
    internal const int KeptWithErrorsMark = 1;

    /// <summary>
    /// Flag in <see cref="DownloadSegment.Attempts"/> of a Done segment: it was UU-encoded. After a restart this tells
    /// how the later segments of a retried file decode (the size of a finished file says nothing about it any more).
    /// </summary>
    internal const int UUEncodedMark = 2;

    /// <summary>
    /// Flag in <see cref="DownloadSegment.Attempts"/> of a Done segment: the file's data was taken back from its finished
    /// output by a retry (<see cref="FileState.FromOutput"/>), so removing the job without deleting files keeps it.
    /// </summary>
    internal const int FromOutputMark = 4;
    private const int MaxWorkersPerServer = 100;
    private const long MegaByte = 1024 * 1024;
    private static readonly TimeSpan MaxEta = TimeSpan.FromDays(365);

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly SemaphoreSlim _postProcessGate = new(1, 1);
    private readonly AppSettings _settings;
    private readonly ServerPoolRegistry _pools;
    private readonly QueueStore? _store;
    private readonly IPostProcessor? _postProcessor;
    private readonly ILog _log;
    private readonly SpeedLimiter _limiter;
    private readonly SpeedMeter _meter;

    private readonly List<JobState> _jobs = new();
    private readonly Dictionary<Guid, JobState> _jobsById = new();
    /// <summary>The jobs of the queue by their folder (<see cref="FolderKeyOf"/>): see <see cref="FolderOfItsOwnLocked"/>.</summary>
    private readonly Dictionary<string, HashSet<JobState>> _jobsByFolder = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per default folder, the first number <see cref="FolderOfItsOwnLocked"/> tries ("name (n)").</summary>
    private readonly Dictionary<string, int> _nextFolderNumber = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Guid> _fileIds = new();
    private readonly Dictionary<Guid, ServerSlot> _servers = new();
    private readonly List<FileState> _toFinalize = new();
    private readonly List<FileState> _toRestore = new();
    private readonly List<JobState> _toComplete = new();
    private readonly HashSet<Task> _background = new();
    private readonly HashSet<Task> _workerTasks = new();
    private ServerSlot[] _activeServers = Array.Empty<ServerSlot>();
    /// <summary>Priority of the best enabled servers: segments only they could provide wait while their login is rejected.</summary>
    private int _primaryLevel;
    /// <summary>Priority of the best servers whose login is not rejected: they take fresh segments; null when there is none.</summary>
    private int? _freshLevel;
    /// <summary>"Waiting for X: login rejected" while a primary server's login is rejected, else null.</summary>
    private string? _loginWaitText;
    private TaskCompletionSource _workSignal = NewSignal();

    // Settings cached by the constructor and ApplySettings (guarded by _lock).
    private int _segmentRetries;
    private long _minFreeBytes;

    private bool _loaded;
    private bool _running;
    private int _disposed;
    private bool _paused;
    private AutoPauseKind _autoPauseKind;
    private string? _autoPauseReason;
    private CancellationTokenSource? _runCts;
    private Task? _maintenance;
    private int _activeRequests;

    // QueueChanged coalescing.
    private int _changePending;
    private long _lastChangeRaised = long.MinValue / 2;

    /// <param name="historyFile">Where the download history is persisted (null = in memory only).</param>
    public DownloadManager(AppSettings settings, ServerPoolRegistry pools, QueueStore? store, IPostProcessor? postProcessor, ILog log,
        string? historyFile = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(pools);
        ArgumentNullException.ThrowIfNull(log);
        _settings = settings;
        _pools = pools;
        _store = store;
        _postProcessor = postProcessor;
        _log = log;
        History = new DownloadHistory(historyFile);
        _limiter = new SpeedLimiter(() => Tuning.Clock(), (delay, ct) => Tuning.Delay(delay, ct));
        _meter = new SpeedMeter(() => Tuning.Clock());
        lock (_lock) ReadSettingsLocked();
    }

    /// <summary>Files downloaded in the past (by first-segment message-id), so header views can mark them.</summary>
    public DownloadHistory History { get; }

    /// <summary>Timing knobs and test hooks (set before <see cref="Start"/>).</summary>
    internal DownloadTuning Tuning { get; } = new();

    /// <summary>Loads the persisted queue (segments marked Done stay done) and starts the workers.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _lifecycle.Wait();
        try
        {
            // Again under the gate: a DisposeAsync that stopped the manager while this call waited must win.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            bool load;
            lock (_lock)
            {
                if (_running) return;
                load = !_loaded || _saveBlocked;
            }

            // File checks of the stored queue happen here, outside the lock (nobody else sees these objects yet).
            bool unreadable = false;
            List<LoadedJob>? stored = load ? LoadStoredQueue(out unreadable, quiet: false) : null;
            var servers = CollectServers();
            int jobCount;
            lock (_lock)
            {
                if (stored is not null)
                {
                    _loaded = true;
                    // A stored queue that cannot be read now is read again later; until then nothing is saved over it.
                    _saveBlocked = unreadable;
                    if (!unreadable) AdoptStoredLocked(stored);
                }
                jobCount = _jobs.Count;
            }

            // Before any worker may pick a segment: low disk space must pause first.
            CheckDiskSpace();

            lock (_lock)
            {
                _runCts = new CancellationTokenSource();
                foreach (var job in _jobs) job.Cts = CancellationTokenSource.CreateLinkedTokenSource(_runCts.Token);
                _running = true;
                _limiter.SetRate(RateFromSettings());
                ApplyServersLocked(servers.Servers, servers.CredentialsChanged);
                RebuildRoutingLocked();
                ScheduleRecoveryLocked();
                var token = _runCts.Token;
                _maintenance = Task.Run(() => MaintenanceLoopAsync(token));
                SignalWorkLocked();
            }
            _log.Info(LogSource, $"Download manager started: {jobCount} job(s) in the queue, {servers.Servers.Count} server(s).");
        }
        finally
        {
            _lifecycle.Release();
        }
        KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>Stops workers, waits for in-flight segments (bounded), saves the queue.</summary>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Downloading was paused with <see cref="Pause"/> (automatic pauses are reported by <see cref="GetStats"/>).</summary>
    public bool IsPaused
    {
        get { lock (_lock) return _paused; }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_paused) return;
            _paused = true;
        }
        _log.Info(LogSource, "Downloads paused.");
        NotifyChanged();
    }

    /// <summary>Resumes after <see cref="Pause"/>; also clears an automatic pause (the disk guard checks again right away).</summary>
    public void Resume()
    {
        bool changed;
        lock (_lock)
        {
            changed = _paused || _autoPauseKind != AutoPauseKind.None;
            _paused = false;
            ClearAutoPauseLocked();
            RequeueFailedFinalizationsLocked();
            SignalWorkLocked();
        }
        Volatile.Write(ref _lastDiskCheck, long.MinValue / 2);
        if (changed) _log.Info(LogSource, "Downloads resumed.");
        KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>Consistent copy of the queue for display.</summary>
    public IReadOnlyList<DownloadJobSnapshot> GetSnapshot()
    {
        lock (_lock)
        {
            var result = new DownloadJobSnapshot[_jobs.Count];
            for (int i = 0; i < _jobs.Count; i++) result[i] = SnapshotLocked(_jobs[i]);
            return result;
        }
    }

    public DownloadStats GetStats()
    {
        long remaining = 0;
        bool paused;
        string? reason;
        lock (_lock)
        {
            foreach (var job in _jobs)
            {
                if (job.Job.Paused || job.IsFinished) continue;
                foreach (var file in job.Files)
                {
                    if (!file.File.Paused && !file.Finalized) remaining += file.TotalBytes - file.FinishedBytes;
                }
            }
            paused = _paused || _autoPauseKind != AutoPauseKind.None;
            reason = _autoPauseReason;
        }
        double speed = _meter.BytesPerSecond();
        TimeSpan? eta = null;
        if (speed > 0 && !paused && remaining > 0)
        {
            double seconds = remaining / speed;
            eta = seconds >= MaxEta.TotalSeconds ? MaxEta : TimeSpan.FromSeconds(seconds);
        }
        return new DownloadStats(speed, remaining, Math.Max(0, Volatile.Read(ref _activeRequests)), eta, paused, reason);
    }

    /// <summary>Re-reads speed limit, retries, disk threshold and server list (pools are synced by the caller).</summary>
    public void ApplySettings()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var servers = CollectServers();
        bool running;
        lock (_lock)
        {
            ReadSettingsLocked();
            _limiter.SetRate(RateFromSettings());
            ApplyServersLocked(servers.Servers, servers.CredentialsChanged);
            SignalWorkLocked();
            running = _running;
        }
        Volatile.Write(ref _lastDiskCheck, long.MinValue / 2);
        if (running) _ = Task.Run(CheckDiskSpace);
        KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>Raised when a job reaches Completed, CompletedWithWarnings or Failed.</summary>
    public event EventHandler<DownloadJobSnapshot>? JobFinished;

    /// <summary>Raised (throttled, at most ~4/s) when queue contents or states change.</summary>
    public event EventHandler? QueueChanged;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
        Timer? timer;
        lock (_lock)
        {
            timer = _saveTimer;
            _saveTimer = null;
        }
        if (timer is not null) await timer.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Test hook (AppSession tests): sets the job's Status and raises JobFinished with its snapshot, nothing else.</summary>
    internal void RaiseJobFinishedForTest(Guid jobId, JobStatus status)
    {
        DownloadJobSnapshot snapshot;
        lock (_lock)
        {
            if (!_jobsById.TryGetValue(jobId, out var job)) return;
            job.Job.Status = status;
            snapshot = SnapshotLocked(job);
        }
        RaiseJobFinished(snapshot);
    }

    // ---- lifecycle internals -----------------------------------------------------------------------------

    private async Task StopCoreAsync()
    {
        CancellationTokenSource? cts = null;
        var waits = new List<Task>();
        lock (_lock)
        {
            if (_running)
            {
                _running = false;
                cts = _runCts;
                _runCts = null;
                foreach (var slot in _servers.Values) slot.Workers.Clear();
                waits.AddRange(_workerTasks);
                if (_maintenance is not null) waits.Add(_maintenance);
                _maintenance = null;
                waits.AddRange(_background);
                SignalWorkLocked();
                // Restores, finalizations and completions scheduled from now on wait in their lists for the next Start.
            }
        }

        if (cts is not null)
        {
            CancelQuietly(cts);
            await WaitBoundedAsync(waits, Tuning.StopTimeout).ConfigureAwait(false);
            CloseAllHandles();
            _log.Info(LogSource, "Download manager stopped.");
        }
        // A stored queue that could not be read at Start gets a last chance, so the jobs of both are saved.
        if (RetryBlockedLoad() is false)
        {
            _log.Warn(LogSource, "The stored download queue still cannot be read; it was left unchanged and the queue of this session was not saved.");
        }
        lock (_lock)
        {
            // The queue is saved in full now: only a job stored as Downloading is one the app ended in the middle of, where
            // a file may have been finished without the queue recording it (HasUnrecordedOutput).
            foreach (var job in _jobs)
            {
                if (job.Job.Status != JobStatus.Downloading) continue;
                job.Job.Status = job.Job.Paused ? JobStatus.Paused : JobStatus.Queued;
                TouchJobLocked(job);
            }
        }
        await SaveAsync().ConfigureAwait(false);
    }

    private static async Task WaitBoundedAsync(List<Task> tasks, TimeSpan timeout)
    {
        if (tasks.Count == 0) return;
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Timed out or a task failed: whatever still runs finishes on its own (results of stopped work are discarded).
        }
    }

    private void CloseAllHandles()
    {
        List<FileState> files = new();
        lock (_lock)
        {
            foreach (var job in _jobs) files.AddRange(job.Files);
        }
        foreach (var file in files) CloseHandle(file);
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
            // A registered callback failed; the token is cancelled anyway.
        }
    }

    private void ReadSettingsLocked()
    {
        _segmentRetries = Math.Clamp(_settings.SegmentRetries, 0, 1000);
        long mb = Math.Clamp(_settings.MinFreeDiskMB, 0, long.MaxValue / MegaByte / 2);
        _minFreeBytes = mb * MegaByte;
    }

    private long RateFromSettings()
    {
        long kb = _settings.SpeedLimitKBps;
        if (kb <= 0) return 0;
        return kb >= long.MaxValue / 1024 ? long.MaxValue / 1024 : kb * 1024;
    }

    private readonly record struct ServerList(List<(ServerConfig Config, NntpConnectionPool? Pool)> Servers, HashSet<Guid> CredentialsChanged);

    /// <summary>
    /// Copies of the enabled servers with their pools, collected outside the lock (the registry has its own lock and
    /// comparing passwords decrypts them).
    /// </summary>
    private ServerList CollectServers()
    {
        ServerConfig[] configured;
        try
        {
            configured = _settings.Servers?.ToArray() ?? Array.Empty<ServerConfig>();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            configured = Array.Empty<ServerConfig>(); // modified concurrently; the next ApplySettings fixes it
        }

        Dictionary<Guid, ServerConfig> current;
        lock (_lock) current = _servers.Values.ToDictionary(s => s.Id, s => s.Config);

        var result = new List<(ServerConfig, NntpConnectionPool?)>();
        var changed = new HashSet<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var server in configured)
        {
            if (server is null || !server.Enabled || string.IsNullOrWhiteSpace(server.Host) || !seen.Add(server.Id)) continue;
            var copy = server.Clone();
            if (current.TryGetValue(copy.Id, out var old) && old.ConnectionSettingsDiffer(copy)) changed.Add(copy.Id);
            NntpConnectionPool? pool = null;
            try
            {
                pool = _pools.GetPool(copy);
            }
            catch (ObjectDisposedException)
            {
                // The registry is shutting down: this server cannot be used any more.
            }
            result.Add((copy, pool));
        }
        return new ServerList(result, changed);
    }

    private void ApplyServersLocked(List<(ServerConfig Config, NntpConnectionPool? Pool)> servers, HashSet<Guid> credentialsChanged)
    {
        bool routingChanged = false;
        var present = new HashSet<Guid>();
        for (int i = 0; i < servers.Count; i++)
        {
            var (config, pool) = servers[i];
            present.Add(config.Id);
            if (!_servers.TryGetValue(config.Id, out var slot))
            {
                slot = new ServerSlot(config);
                _servers.Add(config.Id, slot);
                routingChanged = true;
            }
            else
            {
                if (!slot.Active || slot.Config.Priority != config.Priority) routingChanged = true;
                if (credentialsChanged.Contains(config.Id))
                {
                    // New credentials or host: try again right away (a login still running with the old ones is ignored).
                    if (slot.AuthBlocked) routingChanged = true;
                    slot.AuthEpoch++;
                    slot.AuthBlocked = false;
                    slot.AuthFailures = 0;
                    slot.AuthProbing = false;
                    slot.AuthPausedUntil = 0;
                    slot.AuthErrorLogged = false;
                    Volatile.Write(ref slot.FailureStreak, 0);
                }
                slot.Config = config;
            }
            slot.Order = i;
            slot.Active = true;
            slot.Pool = pool;
        }

        foreach (var slot in _servers.Values.ToList())
        {
            if (present.Contains(slot.Id)) continue;
            routingChanged = true;
            slot.Active = false;
            StopWorkersLocked(slot, keep: 0); // they finish their current segment first
            _servers.Remove(slot.Id);
        }

        _activeServers = _servers.Values.Where(s => s.Active).OrderBy(s => s.Priority).ThenBy(s => s.Order).ToArray();
        UpdateServerLevelsLocked();
        if (routingChanged && _running) RebuildRoutingLocked();
        AdjustWorkersLocked();
    }

    private void AdjustWorkersLocked()
    {
        if (!_running || _runCts is null) return;
        foreach (var slot in _activeServers)
        {
            int desired = Math.Clamp(slot.Config.Connections, 1, MaxWorkersPerServer);
            while (slot.Workers.Count < desired) StartWorkerLocked(slot);
            if (slot.Workers.Count > desired) StopWorkersLocked(slot, desired);
        }
    }

    private void StartWorkerLocked(ServerSlot slot)
    {
        var handle = new WorkerHandle(CancellationTokenSource.CreateLinkedTokenSource(_runCts!.Token));
        slot.Workers.Add(handle);
        var task = Task.Run(() => WorkerLoopAsync(slot, handle));
        handle.Task = task;
        _workerTasks.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (_lock) _workerTasks.Remove(t);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void StopWorkersLocked(ServerSlot slot, int keep)
    {
        for (int i = slot.Workers.Count - 1; i >= keep; i--)
        {
            var worker = slot.Workers[i];
            slot.Workers.RemoveAt(i);
            // Cancelling only interrupts waiting; a segment in flight completes with the job's token.
            CancelQuietly(worker.Cts);
        }
    }

    // ---- notifications -----------------------------------------------------------------------------------

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Wakes every waiting worker: assignable work may have appeared.</summary>
    private void SignalWorkLocked()
    {
        var previous = _workSignal;
        _workSignal = NewSignal();
        previous.TrySetResult();
    }

    /// <summary>Schedules a QueueChanged event: at most one per <see cref="DownloadTuning.QueueChangedInterval"/>, on the thread pool.</summary>
    private void NotifyChanged()
    {
        if (Interlocked.Exchange(ref _changePending, 1) != 0) return;
        _ = Task.Run(RaiseQueueChangedAsync);
    }

    private async Task RaiseQueueChangedAsync()
    {
        try
        {
            long interval = Tuning.QueueChangedInterval.Ticks;
            long wait = interval - (MonotonicClock.Now() - Volatile.Read(ref _lastChangeRaised));
            if (wait > 0) await Task.Delay(TimeSpan.FromTicks(Math.Min(wait, interval))).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _lastChangeRaised, MonotonicClock.Now());
            // Reset before raising: changes made while handlers run schedule the next event.
            Volatile.Write(ref _changePending, 0);
        }
        try
        {
            QueueChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error(LogSource, "A QueueChanged handler failed", ex);
        }
    }

    private void RaiseJobFinished(DownloadJobSnapshot snapshot)
    {
        try
        {
            JobFinished?.Invoke(this, snapshot);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Error(LogSource, "A JobFinished handler failed", ex);
        }
    }

    /// <summary>Starts the restores, finalizations and job completions scheduled under the lock (call outside the lock).</summary>
    private void KickBackgroundWork()
    {
        FileState[]? restores = null;
        FileState[]? files = null;
        JobState[]? jobs = null;
        lock (_lock)
        {
            if (!_running) return;
            if (_toRestore.Count > 0)
            {
                restores = _toRestore.ToArray();
                _toRestore.Clear();
            }
            if (_toFinalize.Count > 0)
            {
                files = _toFinalize.ToArray();
                _toFinalize.Clear();
            }
            if (_toComplete.Count > 0)
            {
                jobs = _toComplete.ToArray();
                _toComplete.Clear();
            }
        }
        if (restores is not null)
        {
            foreach (var file in restores) RunBackground(() => RestoreFileAsync(file));
        }
        if (files is not null)
        {
            foreach (var file in files) RunBackground(() => FinalizeFileAsync(file));
        }
        if (jobs is not null)
        {
            foreach (var job in jobs) RunBackground(() => CompleteJobAsync(job));
        }
    }

    /// <summary>Runs work on the thread pool; StopAsync waits (bounded) for it.</summary>
    private void RunBackground(Func<Task> work)
    {
        var task = Task.Run(work);
        lock (_lock) _background.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (_lock) _background.Remove(t);
            if (t.Exception is { } ex) _log.Error(LogSource, "Background download task failed", ex.GetBaseException());
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ---- snapshots ---------------------------------------------------------------------------------------

    private DownloadJobSnapshot SnapshotLocked(JobState job)
    {
        var files = new DownloadFileSnapshot[job.Files.Count];
        long total = 0, done = 0;
        int filesDone = 0, missing = 0;
        for (int i = 0; i < files.Length; i++)
        {
            var f = job.Files[i];
            var file = f.File;
            files[i] = new DownloadFileSnapshot(file.Id, file.FileName, file.Status, file.Paused, f.TotalBytes, f.FinishedBytes,
                file.Segments.Count, f.Done, f.Missing, file.OutputPath, file.Error);
            if (!file.Paused)
            {
                total += f.TotalBytes;
                done += f.FinishedBytes;
            }
            if (f.Finalized) filesDone++;
            missing += f.Missing;
        }
        var j = job.Job;
        return new DownloadJobSnapshot(j.Id, j.Name, j.Status, j.Paused, j.Folder, total, done, files.Length, filesDone, missing,
            j.Message ?? LoginWaitMessageLocked(job), j.AddedUtc, j.CompletedUtc, files)
        {
            InProgramFolder = job.InProgramFolder,
        };
    }

    /// <summary>
    /// "Waiting for X: login rejected" for a job that cannot go on because a primary server rejects the login: a
    /// segment only that server may provide, or no server left that may download at all. Shown, not stored.
    /// </summary>
    private string? LoginWaitMessageLocked(JobState job)
    {
        if (_loginWaitText is null || job.Removed || job.Job.Paused || job.IsFinished || job.PostProcessing || job.CompletionQueued)
        {
            return null;
        }
        if (job.WaitsForLogin) return _loginWaitText;
        if (_freshLevel is not null) return null;
        foreach (var file in job.Files)
        {
            if (file.Available && file.Pending > 0) return _loginWaitText;
        }
        return null;
    }
}
