using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;

namespace Gleaner.Core.Download;

// Picking, routing and segment bookkeeping. Every method here runs under _lock and does no I/O.
public sealed partial class DownloadManager
{
    private const long ResumeMarginBytes = 100 * MegaByte;

    // Disk guard (MonotonicClock ticks of the last check; Interlocked flag so only one check runs at a time).
    private long _lastDiskCheck = long.MinValue / 2;
    private int _diskCheckRunning;

    private bool CanAssignLocked() => _running && !_paused && _autoPauseKind == AutoPauseKind.None;

    /// <summary>
    /// The next segment <paramref name="slot"/> may download: jobs in queue order, inside a job first the segments
    /// returned to this server, then (the best servers whose login works only) PAR2 index files, the first segment of
    /// every file and the rest in file order. With <paramref name="take"/> false nothing is handed out (cursors may still
    /// skip spent entries). A server whose login is rejected gets nothing.
    /// </summary>
    private SegRef? FindWorkLocked(ServerSlot slot, bool take)
    {
        if (!slot.Active || slot.AuthBlocked) return null;
        bool primary = slot.Priority == _freshLevel;
        foreach (var job in _jobs)
        {
            if (job.Removed || job.Job.Paused || job.IsFinished || job.InProgramFolder) continue;
            var found = FindInJobLocked(job, slot, primary, take);
            if (found is not null) return found;
        }
        return null;
    }

    private SegRef? FindInJobLocked(JobState job, ServerSlot slot, bool primary, bool take)
    {
        if (job.Queues is not null && job.Queues.TryGetValue(slot, out var queue))
        {
            while (queue.Count > 0)
            {
                var candidate = queue.Peek();
                if (IsAssignableLocked(candidate, slot))
                {
                    if (take) queue.Dequeue();
                    return candidate;
                }
                queue.Dequeue();
            }
        }
        if (!primary) return null;

        foreach (var index in job.IndexFiles)
        {
            var found = ScanFileLocked(index, take);
            if (found is not null) return found;
        }

        var files = job.Files;
        while (job.FirstPassCursor < files.Count)
        {
            var file = files[job.FirstPassCursor];
            if (!file.FirstPassDone && !file.IsIndex && file.Available && file.Segments.Count > 0)
            {
                if (IsFreshLocked(file, 0))
                {
                    if (take)
                    {
                        file.FirstPassDone = true;
                        if (file.Cursor == 0) file.Cursor = 1;
                        job.FirstPassCursor++;
                    }
                    return new SegRef(file, 0);
                }
                file.FirstPassDone = true;
            }
            job.FirstPassCursor++;
        }

        while (job.RestCursor < files.Count)
        {
            var found = ScanFileLocked(files[job.RestCursor], take);
            if (found is not null) return found;
            job.RestCursor++;
        }
        return null;
    }

    /// <summary>Next fresh segment of the file from its cursor (segments behind the cursor come back through queues).</summary>
    private static SegRef? ScanFileLocked(FileState file, bool take)
    {
        if (!file.Available) return null;
        int count = file.Segments.Count;
        while (file.Cursor < count)
        {
            int index = file.Cursor;
            if (IsFreshLocked(file, index))
            {
                if (take) file.Cursor = index + 1;
                return new SegRef(file, index);
            }
            file.Cursor = index + 1;
        }
        return null;
    }

    /// <summary>Pending, not handed out and not tried anywhere yet: any primary server may take it.</summary>
    private static bool IsFreshLocked(FileState file, int index)
    {
        var segment = file.Segments[index];
        return segment.State == SegmentState.Pending && segment.MissingOn is not { Count: > 0 }
            && !file.IsInFlight(index) && !file.IsDeferred(index);
    }

    private bool IsAssignableLocked(SegRef candidate, ServerSlot slot)
    {
        var file = candidate.File;
        int index = candidate.Index;
        if (file.Job.Removed || !file.Available || (uint)index >= (uint)file.Segments.Count) return false;
        var segment = file.Segments[index];
        return segment.State == SegmentState.Pending && !file.IsInFlight(index) && !file.IsDeferred(index)
            && IsEligibleLocked(segment, slot);
    }

    /// <summary>
    /// A server may take a segment it has not failed when every enabled server with a lower Priority number has
    /// already put it in MissingOn (fill servers only download what better servers lack). Servers whose login is
    /// rejected take nothing and hold nobody back; <paramref name="gaveUp"/> counts as having failed the segment.
    /// </summary>
    private bool IsEligibleLocked(DownloadSegment segment, ServerSlot slot, ServerSlot? gaveUp = null)
    {
        if (slot.AuthBlocked || slot == gaveUp) return false;
        var missing = segment.MissingOn;
        if (missing is not null && missing.Contains(slot.Id)) return false;
        foreach (var other in _activeServers)
        {
            if (other.Priority >= slot.Priority) break; // sorted by priority
            if (other.AuthBlocked || other == gaveUp) continue;
            if (missing is null || !missing.Contains(other.Id)) return false;
        }
        return true;
    }

    /// <summary>What becomes of a pending segment that is not fresh any more (see <see cref="FateLocked"/>).</summary>
    private enum SegmentFate : byte
    {
        /// <summary>A server whose login works may take it.</summary>
        Route,
        /// <summary>Only a primary server whose login is rejected could provide it: it waits for that login to work.</summary>
        WaitForLogin,
        /// <summary>No server is enabled: it waits (ApplySettings routes it again).</summary>
        NoServer,
        /// <summary>No enabled server can provide it.</summary>
        Missing,
    }

    /// <summary>
    /// Where a segment goes given the servers that failed it (MissingOn, and <paramref name="gaveUp"/>). A fill or
    /// backup server whose login is rejected is not waited for: the segment is Missing then, so the job can finish.
    /// </summary>
    private SegmentFate FateLocked(DownloadSegment segment, ServerSlot? gaveUp = null)
    {
        if (_activeServers.Length == 0) return SegmentFate.NoServer;
        var missing = segment.MissingOn;
        bool waitForLogin = false;
        foreach (var slot in _activeServers)
        {
            if (slot == gaveUp || (missing is not null && missing.Contains(slot.Id))) continue;
            if (slot.AuthBlocked)
            {
                if (slot.Priority == _primaryLevel) waitForLogin = true;
                continue;
            }
            if (IsEligibleLocked(segment, slot, gaveUp)) return SegmentFate.Route;
        }
        return waitForLogin ? SegmentFate.WaitForLogin : SegmentFate.Missing;
    }

    /// <summary>Would another enabled server be asked for the segment (now or once its login works) if <paramref name="slot"/> gave up on it?</summary>
    private bool HasOtherCandidateLocked(DownloadSegment segment, ServerSlot slot) =>
        FateLocked(segment, slot) is SegmentFate.Route or SegmentFate.WaitForLogin;

    /// <summary>Recomputes the server levels after the server set or a login block changed.</summary>
    private void UpdateServerLevelsLocked()
    {
        _primaryLevel = _activeServers.Length > 0 ? _activeServers[0].Priority : 0;
        _freshLevel = null;
        string? waitingFor = null;
        foreach (var slot in _activeServers)
        {
            if (!slot.AuthBlocked) _freshLevel ??= slot.Priority;
            else if (slot.Priority == _primaryLevel) waitingFor = waitingFor is null ? slot.Name : $"{waitingFor}, {slot.Name}";
        }
        _loginWaitText = waitingFor is null ? null : $"Waiting for {waitingFor}: login rejected";
    }

    /// <summary>Something could be downloaded if a server's login worked (decides whether a blocked server tries again).</summary>
    private bool HasPendingWorkLocked()
    {
        foreach (var job in _jobs)
        {
            if (job.Removed || job.Job.Paused || job.IsFinished || job.InProgramFolder) continue;
            foreach (var file in job.Files)
            {
                if (file.Available && file.Pending > file.InFlightCount) return true;
            }
        }
        return false;
    }

    /// <summary>Puts a pending segment that is not fresh any more into the queues of the servers that may take it.</summary>
    private void RouteLocked(FileState file, int index)
    {
        if (!file.Available || file.Job.Removed) return; // re-routed when the file becomes available again
        var segment = file.Segments[index];
        if (segment.State != SegmentState.Pending || file.IsInFlight(index) || file.IsDeferred(index)) return;
        var job = file.Job;
        foreach (var slot in _activeServers)
        {
            if (!IsEligibleLocked(segment, slot)) continue;
            job.Queues ??= new Dictionary<ServerSlot, Queue<SegRef>>();
            if (!job.Queues.TryGetValue(slot, out var queue))
            {
                queue = new Queue<SegRef>();
                job.Queues.Add(slot, queue);
            }
            queue.Enqueue(new SegRef(file, index));
        }
    }

    /// <summary>
    /// Rebuilds all routing after the server set changed (or on Start): cursors restart (cheap skips over finished
    /// segments) and segments some server already failed are routed again; those no enabled server can provide any
    /// more become Missing.
    /// </summary>
    private void RebuildRoutingLocked()
    {
        foreach (var job in _jobs)
        {
            job.Queues = null;
            job.FirstPassCursor = 0;
            job.RestCursor = 0;
            job.WaitsForLogin = false;
            foreach (var file in job.Files)
            {
                file.Cursor = 0;
                if (file.Pending > 0) RouteReturnedSegmentsLocked(file);
            }
        }
    }

    /// <summary>The file can hand out segments again (unpaused, restored): restart its cursors and route tried segments.</summary>
    private void ReactivateFileLocked(FileState file)
    {
        file.Cursor = 0;
        file.Job.FirstPassCursor = 0;
        file.Job.RestCursor = 0;
        if (file.Pending > 0) RouteReturnedSegmentsLocked(file);
        SignalWorkLocked();
    }

    private void RouteReturnedSegmentsLocked(FileState file)
    {
        if (!file.Available) return;
        var segments = file.Segments;
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.State != SegmentState.Pending || segment.MissingOn is not { Count: > 0 } || file.IsInFlight(i)
                || file.IsDeferred(i))
            {
                continue;
            }
            switch (FateLocked(segment))
            {
                case SegmentFate.Route:
                    RouteLocked(file, i);
                    break;
                case SegmentFate.WaitForLogin:
                    file.Job.WaitsForLogin = true;
                    break;
                case SegmentFate.Missing:
                    MarkFinalLocked(file, i, SegmentState.Missing);
                    break;
            }
        }
    }

    private SegmentWork TakeLocked(SegRef found, ServerSlot slot)
    {
        var file = found.File;
        var job = file.Job;
        file.SetInFlight(found.Index, true);
        job.Busy++;
        if (file.File.Status is FileStatus.Queued or FileStatus.Skipped)
        {
            file.File.Status = FileStatus.Downloading;
            TouchFileLocked(file);
        }
        if (job.Job.Status is JobStatus.Queued or JobStatus.Paused)
        {
            job.Job.Status = JobStatus.Downloading;
            TouchJobLocked(job);
        }
        return new SegmentWork
        {
            Job = job,
            File = file,
            Index = found.Index,
            Segment = file.Segments[found.Index],
            Server = slot,
            Epoch = file.Epoch,
            AllowHeaderlessUU = found.Index > 0 && file.FirstKind == FirstPartKind.UU,
            Token = job.Cts?.Token ?? CancellationToken.None,
            AuthEpoch = slot.AuthEpoch,
        };
    }

    /// <summary>Applies the result of a segment a worker handled. Results of removed jobs or reset files are discarded.</summary>
    private void CompleteSegmentLocked(SegmentWork work, SegmentOutcome outcome, in DoneInfo info)
    {
        var file = work.File;
        var job = work.Job;
        int index = work.Index;
        var segment = work.Segment;
        file.SetInFlight(index, false);
        try
        {
            if (job.Removed || file.Epoch != work.Epoch || segment.State != SegmentState.Pending) return;
            switch (outcome)
            {
                case SegmentOutcome.Done:
                    MarkDoneLocked(file, index, info);
                    work.Server.AuthErrorLogged = false;
                    break;
                case SegmentOutcome.NotFound:
                    work.Server.AuthErrorLogged = false;
                    GiveUpOnServerLocked(file, index, work.Server);
                    break;
                case SegmentOutcome.Corrupt:
                    work.Server.AuthErrorLogged = false;
                    if (info.Written)
                    {
                        // The damaged copy is in place: it stays in reserve while the other servers are asked, and is
                        // kept (with errors) when none of them has a better one.
                        (file.Fallbacks ??= new Dictionary<int, SegmentFallback>())[index] =
                            new SegmentFallback(info.Offset, info.Size, info.Crc, info.Encoding);
                        LearnFromPartLocked(file, info);
                        TouchFileLocked(file);
                    }
                    GiveUpOnServerLocked(file, index, work.Server);
                    break;
                case SegmentOutcome.Transient:
                    segment.Attempts++;
                    if (segment.Attempts > _segmentRetries)
                    {
                        GiveUpOnServerLocked(file, index, work.Server);
                    }
                    else
                    {
                        RouteLocked(file, index);
                        SignalWorkLocked();
                    }
                    TouchFileLocked(file);
                    break;
                case SegmentOutcome.Deferred:
                    if (file.FirstKind == FirstPartKind.Unknown)
                    {
                        (file.Deferred ??= new HashSet<int>()).Add(index);
                    }
                    else
                    {
                        RouteLocked(file, index);
                        SignalWorkLocked();
                    }
                    break;
                case SegmentOutcome.Failed:
                    MarkFinalLocked(file, index, SegmentState.Failed);
                    break;
                default: // Requeue
                    RouteLocked(file, index);
                    SignalWorkLocked();
                    break;
            }
        }
        finally
        {
            ReleaseBusyLocked(job);
        }
    }

    private void MarkDoneLocked(FileState file, int index, in DoneInfo info)
    {
        var segment = file.Segments[index];
        segment.State = SegmentState.Done;
        segment.DecodedOffset = info.Offset;
        segment.DecodedSize = info.Size;
        segment.DecodedCrc = info.Crc;
        segment.Attempts = (info.HadErrors ? KeptWithErrorsMark : 0) | (info.Encoding == BodyEncoding.UUEncode ? UUEncodedMark : 0);
        file.Fallbacks?.Remove(index); // newer data replaces what a retry kept in reserve
        file.Pending--;
        file.Done++;
        file.FinishedBytes += segment.Bytes;

        var download = file.File;
        if (info.HadErrors)
        {
            (file.ErrorSegments ??= new HashSet<int>()).Add(index);
            file.HadErrors = true;
            download.Error = KeptWithErrorsMessage(file.ErrorSegments.Count);
        }
        LearnFromPartLocked(file, info);
        if (index == 0) SetFirstKindLocked(file, info.Encoding == BodyEncoding.UUEncode ? FirstPartKind.UU : FirstPartKind.YEnc);

        TouchFileLocked(file);
        if (file.Pending == 0) ScheduleFinalizeLocked(file);
    }

    /// <summary>What the headers of a stored part tell about the file: name, size, CRC and number of parts.</summary>
    private static void LearnFromPartLocked(FileState file, in DoneInfo info)
    {
        var download = file.File;
        if (info.FileName is not null && !file.NameLearned)
        {
            download.FileName = info.FileName;
            file.NameLearned = true;
        }
        if (info.FileSize > 0 && download.FileSize == 0) download.FileSize = info.FileSize;
        if (info.FileCrc is uint crc && download.FileCrc is null) download.FileCrc = crc;
        if (info.Total > file.PartsTotal) file.PartsTotal = info.Total;
    }

    private static string KeptWithErrorsMessage(int count) => $"{count} segment(s) kept despite CRC or size errors";

    /// <summary>
    /// The server does not have (a usable copy of) the segment: the next server tries, it waits for a primary server's
    /// login to work, or it is Missing.
    /// </summary>
    private void GiveUpOnServerLocked(FileState file, int index, ServerSlot slot)
    {
        var segment = file.Segments[index];
        var missing = segment.MissingOn ??= new List<Guid>(2);
        if (!missing.Contains(slot.Id)) missing.Add(slot.Id);
        segment.Attempts = 0;
        TouchFileLocked(file);
        switch (FateLocked(segment))
        {
            case SegmentFate.Route:
                RouteLocked(file, index);
                SignalWorkLocked();
                break;
            case SegmentFate.WaitForLogin:
                file.Job.WaitsForLogin = true; // routed again when the login works (RebuildRoutingLocked)
                break;
            case SegmentFate.Missing:
                MarkFinalLocked(file, index, SegmentState.Missing);
                break;
            // NoServer: without any enabled server the segment waits; ApplySettings routes it again.
        }
    }

    private void MarkFinalLocked(FileState file, int index, SegmentState state)
    {
        if (file.Fallbacks is { } fallbacks && fallbacks.Remove(index, out var old))
        {
            // A retry found no better copy: the data the segment had before is still in place, keep it.
            MarkDoneLocked(file, index, new DoneInfo(old.Offset, old.Size, old.Crc, null, 0, null, old.Encoding, HadErrors: true));
            return;
        }
        var segment = file.Segments[index];
        segment.State = state;
        file.Pending--;
        file.Missing++;
        file.FinishedBytes += segment.Bytes;
        if (index == 0) SetFirstKindLocked(file, FirstPartKind.None);
        TouchFileLocked(file);
        if (file.Pending == 0) ScheduleFinalizeLocked(file);
    }

    /// <summary>The first segment's encoding is known: segments deferred until then are routed again.</summary>
    private void SetFirstKindLocked(FileState file, FirstPartKind kind)
    {
        if (file.FirstKind != FirstPartKind.Unknown) return;
        file.FirstKind = kind;
        if (file.Deferred is not { Count: > 0 } deferred) return;
        file.Deferred = null;
        foreach (int index in deferred) RouteLocked(file, index);
        SignalWorkLocked();
    }

    private void ScheduleFinalizeLocked(FileState file)
    {
        if (file.Finalizing || file.Finalized || file.NeedsRestore || file.Job.Removed || file.Job.InProgramFolder) return;
        file.Finalizing = true;
        file.NeedsFinalize = false;
        file.Job.Busy++;
        _toFinalize.Add(file);
    }

    /// <summary>Finalizations that failed (e.g. folder not writable) are tried again.</summary>
    private void RequeueFailedFinalizationsLocked()
    {
        foreach (var job in _jobs)
        {
            foreach (var file in job.Files)
            {
                if (file.NeedsFinalize && file.Pending == 0) ScheduleFinalizeLocked(file);
            }
        }
    }

    /// <summary>
    /// Schedules completion (post-processing) when no file of the job is open any more. Never for a job whose folder holds
    /// Gleaner's program files (RefuseProgramFolderLocked).
    /// </summary>
    private void CheckJobCompleteLocked(JobState job)
    {
        if (job.Removed || job.CompletionQueued || job.PostProcessing || job.OpenFiles > 0 || job.IsFinished || job.InProgramFolder) return;
        job.CompletionQueued = true;
        job.Busy++;
        _toComplete.Add(job);
    }

    private static void ReleaseBusyLocked(JobState job)
    {
        job.Busy--;
        if (job.Busy > 0) return;
        job.Busy = 0;
        if (job.Removed) job.Drained?.TrySetResult();
    }

    private static void RecountOpenFilesLocked(JobState job)
    {
        int open = 0;
        foreach (var file in job.Files)
        {
            if (!file.File.Paused && !file.Finalized) open++;
        }
        job.OpenFiles = open;
    }

    // ---- automatic pause and disk guard ------------------------------------------------------------------

    private void ClearAutoPauseLocked()
    {
        _autoPauseKind = AutoPauseKind.None;
        _autoPauseReason = null;
    }

    /// <summary>
    /// Checks the free space of the drives downloads are written to. Below MinFreeDiskMB downloading pauses
    /// automatically ("Low disk space: 312 MB free on D:"); it resumes above MinFreeDiskMB + 100 MB. Call outside the lock.
    /// </summary>
    private void CheckDiskSpace()
    {
        if (Interlocked.Exchange(ref _diskCheckRunning, 1) != 0) return;
        try
        {
            List<string> folders;
            long minFree;
            lock (_lock)
            {
                folders = DiskFoldersLocked();
                minFree = _minFreeBytes;
            }

            long lowest = long.MaxValue;
            string lowestFolder = "";
            bool known = false;
            foreach (string folder in folders)
            {
                long free;
                try
                {
                    free = Tuning.FreeSpace(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                    or NotSupportedException or InvalidOperationException or System.Security.SecurityException)
                {
                    continue; // unknown (network share, removed drive...): no decision
                }
                if (free < 0) continue;
                known = true;
                if (free < lowest)
                {
                    lowest = free;
                    lowestFolder = folder;
                }
            }

            string? paused = null;
            string? resumed = null;
            bool changed = false;
            lock (_lock)
            {
                Volatile.Write(ref _lastDiskCheck, MonotonicClock.Now());
                if (!known) return;
                string reason = LowDiskReason(lowest, lowestFolder);
                if (_autoPauseKind == AutoPauseKind.None)
                {
                    if (minFree > 0 && lowest < minFree)
                    {
                        _autoPauseKind = AutoPauseKind.LowDisk;
                        _autoPauseReason = reason;
                        paused = reason;
                        changed = true;
                    }
                }
                else if (_autoPauseKind is AutoPauseKind.LowDisk or AutoPauseKind.DiskFull)
                {
                    if (lowest > minFree + ResumeMarginBytes)
                    {
                        resumed = $"{lowest / MegaByte} MB free on {DriveLabel(lowestFolder)}";
                        ClearAutoPauseLocked();
                        SignalWorkLocked();
                        changed = true;
                    }
                    else if (_autoPauseKind == AutoPauseKind.LowDisk && reason != _autoPauseReason)
                    {
                        _autoPauseReason = reason;
                        changed = true;
                    }
                }
            }
            if (paused is not null) _log.Warn(LogSource, $"Downloads paused automatically. {paused}");
            if (resumed is not null) _log.Info(LogSource, $"Free disk space is back ({resumed}); downloads resume.");
            if (changed) NotifyChanged();
        }
        finally
        {
            Volatile.Write(ref _diskCheckRunning, 0);
        }
    }

    /// <summary>The download folder plus the folders of active jobs, one per drive.</summary>
    private List<string> DiskFoldersLocked()
    {
        var result = new List<string>(2);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Add(_settings.DownloadFolder);
        foreach (var job in _jobs)
        {
            if (!job.Removed && !job.Job.Paused && !job.IsFinished) Add(job.Job.Folder);
        }
        return result;

        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            string root;
            try
            {
                root = Path.GetPathRoot(folder) ?? "";
            }
            catch (ArgumentException)
            {
                return;
            }
            if (roots.Add(root)) result.Add(folder);
        }
    }

    private static string LowDiskReason(long freeBytes, string folder) =>
        $"Low disk space: {freeBytes / MegaByte} MB free on {DriveLabel(folder)}";

    private static string DriveLabel(string folder)
    {
        string? root = null;
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        if (string.IsNullOrEmpty(root)) return folder;
        string label = root.TrimEnd('\\', '/');
        return label.Length == 0 ? root : label;
    }

    /// <summary>A write failed: pause automatically (disk full resumes by itself once space is back).</summary>
    private void PauseForWriteError(string folder, Exception ex)
    {
        bool full = IsDiskFull(ex);
        string reason = full ? $"Disk full on {DriveLabel(folder)}" : $"Cannot write to {folder}: {ex.Message}";
        bool changed;
        lock (_lock)
        {
            changed = _autoPauseKind == AutoPauseKind.None;
            if (changed)
            {
                _autoPauseKind = full ? AutoPauseKind.DiskFull : AutoPauseKind.WriteError;
                _autoPauseReason = reason;
            }
        }
        if (!changed) return;
        _log.Error(LogSource, $"Downloads paused automatically. {reason}");
        NotifyChanged();
    }

    private static bool IsDiskFull(Exception ex) =>
        ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027); // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL

    // ---- change tracking ---------------------------------------------------------------------------------

    private void TouchFileLocked(FileState file)
    {
        file.CopyDirty = true;
        file.Job.CopyDirty = true;
        MarkDirtyLocked();
    }

    private void TouchJobLocked(JobState job)
    {
        job.CopyDirty = true;
        MarkDirtyLocked();
    }
}
