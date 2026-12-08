using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Core.Download;

// Public queue operations. Everything is prepared outside the lock; the lock is held only for list updates.
public sealed partial class DownloadManager
{
    private static readonly TimeSpan RemoveDrainTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Adds a job. <paramref name="folder"/>: absolute output folder; null → DownloadFolder (+ sanitized job name when
    /// SubfolderPerJob, numbered when another job in the queue saves there, unless those jobs have finished and their files
    /// are gone, or the job has nothing but PAR2 files: see <see cref="FolderOfItsOwnLocked"/>).
    /// PAR2 volumes are held back when DownloadPar2VolumesOnDemand is on and the job has a PAR2 index file.
    /// <paramref name="sourceKey"/> is stored in <see cref="DownloadJob.SourceKey"/>; <paramref name="top"/> puts the job
    /// first in the queue. Returns the job object (treat as read-only; use the manager's methods to change it). A job whose
    /// folder is Gleaner's program folder or a folder above it fails at once (<see cref="RefuseProgramFolderLocked"/>).
    /// </summary>
    /// <remarks>
    /// The files are copied (segments sorted by number, duplicate message-ids dropped, download state reset), so the
    /// caller's objects are never modified. Files without segments are Failed right away.
    /// </remarks>
    public DownloadJob Enqueue(string name, IReadOnlyList<DownloadFile> files, string? folder = null, bool paused = false,
        string? sourceKey = null, bool top = false) => Enqueue(name, files, folder, paused, sourceKey, top, logQueued: true);

    /// <summary>
    /// <see cref="Enqueue(string, IReadOnlyList{DownloadFile}, string?, bool, string?, bool)"/>; with
    /// <paramref name="logQueued"/> false the "Queued" log line is left to the caller (one summary for many jobs).
    /// </summary>
    public DownloadJob Enqueue(string name, IReadOnlyList<DownloadFile> files, string? folder, bool paused, string? sourceKey, bool top,
        bool logQueued)
    {
        ArgumentNullException.ThrowIfNull(files);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        name ??= "";
        string jobFolder = ResolveFolder(name, folder);
        var copies = PrepareFiles(files);
        // A job of nothing but PAR2 files (picked after the files they repair, or a fill another poster posted) has no file
        // that could take the name of another job's file, and its set's files are in its default folder: it saves there.
        bool ofItsOwn = string.IsNullOrWhiteSpace(folder) && !(copies.Count > 0 && copies.TrueForAll(f => f.IsPar2));
        // Whether the jobs that save into the default folder have left it (their files are looked for outside the lock).
        var shareable = ofItsOwn ? JobsThatLeftFolder(jobFolder) : null;
        ApplyHoldBack(copies, existing: null);
        var job = new DownloadJob
        {
            Name = name,
            Folder = jobFolder,
            Paused = paused,
            SourceKey = sourceKey,
            Status = paused ? JobStatus.Paused : JobStatus.Queued,
            Files = copies,
        };

        DownloadJobSnapshot? refused = null;
        lock (_lock)
        {
            // Again under the lock: a DisposeAsync that ran while the files were prepared has saved the queue for the
            // last time, so a job added now would be lost without notice.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (ofItsOwn) job.Folder = jobFolder = FolderOfItsOwnLocked(jobFolder, shareable);
            var state = new JobState(job);
            foreach (var file in copies) AddFileLocked(state, file);
            if (_running && _runCts is not null) state.Cts = CancellationTokenSource.CreateLinkedTokenSource(_runCts.Token);
            if (top) _jobs.Insert(0, state);
            else _jobs.Add(state);
            _jobsById[job.Id] = state;
            IndexFolderLocked(state);
            MarkDirtyLocked();
            if (RefuseProgramFolderLocked(state)) refused = SnapshotLocked(state);
            CheckJobCompleteLocked(state);
            SignalWorkLocked();
        }
        if (refused is { } finished)
        {
            // Shown like any failed job; raised on another thread, as the manager raises it otherwise.
            _log.Warn(LogSource, ProgramFolderLogLine(job));
            RunBackground(() =>
            {
                RaiseJobFinished(finished);
                return Task.CompletedTask;
            });
        }
        else if (logQueued)
        {
            _log.Info(LogSource, $"Queued \"{name}\": {copies.Count} file(s) in \"{jobFolder}\".");
        }
        KickBackgroundWork();
        NotifyChanged();
        return job;
    }

    /// <summary>
    /// Adds files to an existing job (files whose first segment message-id is already in the job are skipped). A finished
    /// job is reopened (same folder; post-processing runs again when the new files are done; archives it extracted
    /// before are not extracted again). Returns false when the job does not exist, its folder holds Gleaner's program
    /// files (nothing is added: see <see cref="RefuseProgramFolderLocked"/>) or the manager was disposed.
    /// </summary>
    public bool AddFiles(Guid jobId, IReadOnlyList<DownloadFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (Volatile.Read(ref _disposed) != 0) return false;
        var copies = PrepareFiles(files);
        int added = 0;
        string name;
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0) return false; // the queue was saved for the last time meanwhile
            if (!_jobsById.TryGetValue(jobId, out var job) || job.Removed || job.InProgramFolder) return false;
            name = job.Job.Name;
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in job.Files)
            {
                if (file.Segments.Count > 0) known.Add(file.Segments[0].MessageId);
            }
            var accepted = new List<DownloadFile>(copies.Count);
            foreach (var copy in copies)
            {
                if (copy.Segments.Count > 0 && !known.Add(copy.Segments[0].MessageId)) continue;
                accepted.Add(copy);
            }
            if (accepted.Count > 0)
            {
                ApplyHoldBack(accepted, job.Job.Files);
                foreach (var copy in accepted)
                {
                    job.Job.Files.Add(copy);
                    AddFileLocked(job, copy);
                }
                added = accepted.Count;
                job.Version++;
                job.Job.PostProcessed = false;
                if (job.IsFinished || job.Job.Status is JobStatus.Verifying or JobStatus.Repairing or JobStatus.Extracting)
                {
                    job.Job.Status = job.Job.Paused ? JobStatus.Paused : JobStatus.Queued;
                    job.Job.CompletedUtc = null;
                    job.Job.Message = null;
                }
                TouchJobLocked(job);
                CheckJobCompleteLocked(job);
                SignalWorkLocked();
            }
        }
        if (added > 0)
        {
            _log.Info(LogSource, $"Added {added} file(s) to \"{name}\".");
            KickBackgroundWork();
            NotifyChanged();
        }
        return true;
    }

    /// <summary>The newest job with this <see cref="DownloadJob.SourceKey"/>, or null.</summary>
    public Guid? FindJobBySourceKey(string sourceKey)
    {
        if (string.IsNullOrEmpty(sourceKey)) return null;
        lock (_lock)
        {
            JobState? newest = null;
            foreach (var job in _jobs)
            {
                if (!string.Equals(job.Job.SourceKey, sourceKey, StringComparison.Ordinal)) continue;
                if (newest is null || job.Job.AddedUtc >= newest.Job.AddedUtc) newest = job;
            }
            return newest?.Job.Id;
        }
    }

    /// <summary>
    /// State of every file currently in the queue, keyed by the message-id of its first segment. A file that more than
    /// one job holds (queued again after a failed or finished download, perhaps at the top of the queue) takes the state
    /// of the job that still works on it: downloading before waiting before a result, and of the results the best one.
    /// The position of the jobs in the queue does not matter.
    /// </summary>
    public IReadOnlyDictionary<string, FileStatus> GetFileStatesByMessageId()
    {
        lock (_lock)
        {
            int count = 0;
            foreach (var job in _jobs) count += job.Files.Count;
            var result = new Dictionary<string, FileStatus>(count, StringComparer.Ordinal);
            foreach (var job in _jobs)
            {
                foreach (var file in job.Files)
                {
                    if (file.Segments.Count == 0) continue;
                    string id = file.Segments[0].MessageId;
                    var status = file.File.Status;
                    if (!result.TryGetValue(id, out var known) || QueueStateRank(status) > QueueStateRank(known)) result[id] = status;
                }
            }
            return result;
        }
    }

    /// <summary>Which state of a file held by several jobs is reported (higher wins).</summary>
    private static int QueueStateRank(FileStatus status) => status switch
    {
        FileStatus.Downloading => 5,
        FileStatus.Queued => 4,
        FileStatus.Completed => 3,
        FileStatus.Damaged => 2,
        FileStatus.Skipped => 1,
        _ => 0,
    };

    public void PauseJob(Guid jobId)
    {
        lock (_lock)
        {
            if (!_jobsById.TryGetValue(jobId, out var job) || job.Job.Paused) return;
            job.Job.Paused = true;
            if (job.Job.Status is JobStatus.Queued or JobStatus.Downloading) job.Job.Status = JobStatus.Paused;
            TouchJobLocked(job);
        }
        NotifyChanged();
    }

    public void ResumeJob(Guid jobId)
    {
        lock (_lock)
        {
            if (!_jobsById.TryGetValue(jobId, out var job) || !job.Job.Paused) return;
            job.Job.Paused = false;
            if (job.Job.Status == JobStatus.Paused) job.Job.Status = JobStatus.Queued;
            job.FirstPassCursor = 0;
            job.RestCursor = 0;
            TouchJobLocked(job);
            SignalWorkLocked();
        }
        NotifyChanged();
    }

    /// <summary>Removes the job (cancelling its in-flight segments); optionally deletes its partial and finished files.</summary>
    public void RemoveJob(Guid jobId, bool deleteFiles)
    {
        JobState? job;
        Task drained;
        lock (_lock)
        {
            if (!_jobsById.Remove(jobId, out job)) return;
            job.Removed = true;
            _jobs.Remove(job);
            UnindexFolderLocked(job);
            foreach (var file in job.Files) _fileIds.Remove(file.File.Id);
            // Scheduled work of this job that has not started is dropped.
            for (int i = _toFinalize.Count - 1; i >= 0; i--)
            {
                var file = _toFinalize[i];
                if (file.Job != job) continue;
                _toFinalize.RemoveAt(i);
                file.Finalizing = false;
                job.Busy--;
            }
            for (int i = _toRestore.Count - 1; i >= 0; i--)
            {
                var file = _toRestore[i];
                if (file.Job != job) continue;
                _toRestore.RemoveAt(i);
                file.Restoring = false;
                job.Busy--;
            }
            if (_toComplete.Remove(job))
            {
                job.CompletionQueued = false;
                job.Busy--;
            }
            job.Queues = null;
            if (job.Busy > 0)
            {
                job.Drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = job.Drained.Task;
            }
            else
            {
                job.Busy = 0;
                drained = Task.CompletedTask;
            }
            MarkDirtyLocked();
        }
        CancelQuietly(job.Cts);
        _log.Info(LogSource, $"Removed \"{job.Job.Name}\"{(deleteFiles ? " and its files" : "")}.");
        RunBackground(() => CleanUpRemovedJobAsync(job, deleteFiles, drained));
        NotifyChanged();
    }

    /// <summary>Moves a job to a new queue position (0 = top, clamped).</summary>
    public void MoveJob(Guid jobId, int newIndex)
    {
        lock (_lock)
        {
            if (!_jobsById.TryGetValue(jobId, out var job)) return;
            int index = _jobs.IndexOf(job);
            if (index < 0) return;
            _jobs.RemoveAt(index);
            int target = Math.Clamp(newIndex, 0, _jobs.Count);
            _jobs.Insert(target, job);
            if (target == index) return;
            MarkDirtyLocked();
            SignalWorkLocked();
        }
        NotifyChanged();
    }

    /// <summary>Resets Missing/Failed segments of the job to Pending (e.g. after adding a server) and requeues it.</summary>
    /// <remarks>
    /// Damaged/Failed files keep what was downloaded, also after a restart: their output goes back to the incomplete
    /// folder (offset mode: as the .part file; spool mode: split into its segments), every part checked against its
    /// recorded CRC, so only the segments that are not Done, or were kept with CRC/size errors, are fetched. A segment
    /// kept with errors keeps its old data when no server has a better copy. Only the file the job saved is taken back:
    /// an output that another download of the queue has as its file, or that no longer holds exactly the downloaded
    /// data, is left alone and the file is downloaded again (under another name); an output that cannot be moved (open
    /// in another program) leaves the file as it was. A retry interrupted by Stop or a crash is completed after the next
    /// Start. Files with nothing to fetch again (no segment missing or kept with errors) stay as they are. Ignored while
    /// the job is being post-processed, and for a job whose folder holds Gleaner's program files.
    /// </remarks>
    public void RetryJob(Guid jobId)
    {
        bool changed = false;
        lock (_lock)
        {
            if (!_jobsById.TryGetValue(jobId, out var job)) return;
            if (job.InProgramFolder)
            {
                _log.Warn(LogSource, ProgramFolderLogLine(job.Job));
                return;
            }
            if (job.PostProcessing)
            {
                _log.Info(LogSource, $"\"{job.Job.Name}\" is being post-processed; retry it afterwards.");
                return;
            }
            foreach (var file in job.Files)
            {
                if (file.File.Paused || file.Finalizing || file.NeedsRestore) continue;
                if (!file.Finalized)
                {
                    if (ResetGivenUpSegmentsLocked(file)) changed = true;
                    continue;
                }
                if (file.File.Status == FileStatus.Completed || file.Segments.Count == 0) continue;
                if (RetryFinishedFileLocked(job, file)) changed = true;
            }
            if (changed)
            {
                var download = job.Job;
                download.PostProcessed = false;
                download.Status = download.Paused ? JobStatus.Paused : JobStatus.Queued;
                download.CompletedUtc = null;
                download.Message = null;
                job.Version++;
                job.FirstPassCursor = 0;
                job.RestCursor = 0;
                TouchJobLocked(job);
                CheckJobCompleteLocked(job);
                SignalWorkLocked();
            }
        }
        if (!changed) return;
        KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>
    /// Retries a Damaged or Failed file (see <see cref="RetryJob"/>): false when there is nothing to fetch again (the
    /// output stays as it is).
    /// </summary>
    private bool RetryFinishedFileLocked(JobState job, FileState file)
    {
        var download = file.File;
        // Nothing to fetch again (e.g. only the whole-file CRC failed): the output stays as it is.
        if (download.OutputPath is not null && file.Missing == 0 && file.ErrorSegments is not { Count: > 0 } && file.Pending == 0) return false;

        job.OpenFiles++;
        // An archive among the retried files is extracted again once it is complete.
        if (download.OutputPath is { } retried) ForgetExtractedLocked(job, retried);
        // A file finished right before the app ended that could not be checked at the next start (another program held
        // it) is damaged without an output: the restore looks for it in the job folder again.
        bool unrecorded = download.OutputPath is null && download.Status == FileStatus.Damaged;
        if (download.OutputPath is null && !unrecorded)
        {
            // Nothing was saved (Failed): download it again.
            StartOverLocked(file);
            FinishResetLocked(file);
            return true;
        }
        // Until the restore has taken the data back, the stored queue shows a file that is not finished but has an output
        // (or downloaded parts and no partial data): a restart completes the retry.
        file.UnrecordedOutput = unrecorded;
        file.UnrecordedRetry = unrecorded;
        file.RestoreFrom = download.Status;
        file.NeedsRestore = true;
        download.Status = FileStatus.Queued;
        TouchFileLocked(file);
        ScheduleRestoreLocked(file);
        return true;
    }

    /// <summary>
    /// Missing/Failed segments (and segments kept with errors) of a file that is still downloading get another chance.
    /// The data of a segment kept with errors is still in place (.part or spool file): it stays in reserve. Not while the
    /// file finished before the app ended is compared with the parts the queue lacked (<see cref="FileState.InPlaceOutput"/>):
    /// that file never held what was given up, and nothing is written to it; the file is retried once it is finished.
    /// </summary>
    private bool ResetGivenUpSegmentsLocked(FileState file)
    {
        if (file.InPlaceOutput is not null)
        {
            if (file.Missing > 0 || file.ErrorSegments is { Count: > 0 })
            {
                _log.Info(LogSource,
                    $"\"{file.File.FileName}\" is being checked against the file finished before the app ended; retry it once that is done.");
            }
            return false;
        }
        bool any = false;
        var segments = file.Segments;
        var errors = file.ErrorSegments;
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            bool kept = segment.State == SegmentState.Done && errors is not null && errors.Contains(i);
            if (!kept && segment.State is not (SegmentState.Missing or SegmentState.Failed)) continue;
            if (kept) (file.Fallbacks ??= new Dictionary<int, SegmentFallback>())[i] = FallbackOf(segment);
            ResetSegment(segment);
            any = true;
        }
        if (!any) return false;
        if (errors is not null)
        {
            file.ErrorSegments = null;
            file.HadErrors = file.ErrorsFromLoad;
            if (!file.ErrorsFromLoad) file.File.Error = null;
        }
        if (segments.Count > 0 && segments[0].State == SegmentState.Pending)
        {
            if (file.FirstKind == FirstPartKind.None) file.FirstKind = FirstPartKind.Unknown;
            file.FirstPassDone = false;
        }
        file.Recount();
        TouchFileLocked(file);
        ReactivateFileLocked(file);
        return true;
    }

    /// <summary>Runs post-processing again for a finished job (not for one whose folder holds Gleaner's program files).</summary>
    public void ReprocessJob(Guid jobId)
    {
        lock (_lock)
        {
            if (!_jobsById.TryGetValue(jobId, out var job) || job.PostProcessing || job.CompletionQueued) return;
            if (job.InProgramFolder)
            {
                _log.Warn(LogSource, ProgramFolderLogLine(job.Job));
                return;
            }
            job.Job.PostProcessed = false;
            job.Version++;
            if (job.OpenFiles == 0)
            {
                job.Job.Status = job.Job.Paused ? JobStatus.Paused : JobStatus.Queued;
                job.Job.CompletedUtc = null;
                CheckJobCompleteLocked(job);
            }
            TouchJobLocked(job);
        }
        KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>Removes all finished jobs from the queue (files are kept).</summary>
    public void ClearFinished()
    {
        int removed = 0;
        List<CancellationTokenSource>? tokens = null;
        lock (_lock)
        {
            for (int i = _jobs.Count - 1; i >= 0; i--)
            {
                var job = _jobs[i];
                if (!job.IsFinished || job.PostProcessing || job.CompletionQueued || job.Busy > 0) continue;
                job.Removed = true;
                _jobs.RemoveAt(i);
                _jobsById.Remove(job.Job.Id);
                UnindexFolderLocked(job);
                foreach (var file in job.Files) _fileIds.Remove(file.File.Id);
                if (job.Cts is { } cts) (tokens ??= new()).Add(cts);
                job.Cts = null; // no work of a finished job is running
                removed++;
            }
            if (removed > 0) MarkDirtyLocked();
        }
        if (tokens is not null)
        {
            foreach (var cts in tokens) cts.Dispose();
        }
        if (removed > 0) NotifyChanged();
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private void AddFileLocked(JobState job, DownloadFile file)
    {
        if (!_fileIds.Add(file.Id))
        {
            file.Id = Guid.NewGuid();
            _fileIds.Add(file.Id);
        }
        var state = new FileState(job, file);
        job.Files.Add(state);
        if (state.IsIndex) job.IndexFiles.Add(state);
        if (!file.Paused && !state.Finalized) job.OpenFiles++;
    }

    /// <summary>The Message of a job whose folder is Gleaner's program folder or holds it, and the Error of its files.</summary>
    internal const string ProgramFolderError =
        "The folder is or contains Gleaner's program folder; choose another download folder in Tools > Options, or another folder " +
        "with Download To, and queue the files again";

    private string ProgramFolderLogLine(DownloadJob job) =>
        $"\"{job.Name}\" is not downloaded: its folder \"{job.Folder}\" is or contains Gleaner's program folder " +
        $"\"{Path.TrimEndingDirectorySeparator(Tuning.ProgramFolder)}\", where a downloaded file could be loaded as part of Gleaner. " +
        "Choose another download folder in Tools > Options, or another folder with Download To, and queue the files again.";

    /// <summary>
    /// A job whose folder is Gleaner's program folder or a folder above it (<see cref="ProgramFolder"/>) is not downloaded:
    /// a DLL saved next to Gleaner.exe, or an archive extracted above it, would be loaded the next time Gleaner starts. A
    /// job that is not finished fails at once, with its files that are not finished (<see cref="ProgramFolderError"/>), so
    /// no download, restore, finalization or post-processing writes there; nothing reopens the job. True when its folder is
    /// such a folder. Under _lock.
    /// </summary>
    private bool RefuseProgramFolderLocked(JobState job)
    {
        if (!ProgramFolder.IsOrContains(job.Job.Folder, Tuning.ProgramFolder)) return false;
        job.InProgramFolder = true;
        if (job.IsFinished) return true;
        foreach (var file in job.Files)
        {
            if (file.Finalized) continue;
            file.NeedsRestore = false;
            file.File.Status = FileStatus.Failed;
            file.File.Error = ProgramFolderError;
            TouchFileLocked(file);
        }
        RecountOpenFilesLocked(job);
        var download = job.Job;
        download.Status = JobStatus.Failed;
        download.Message = ProgramFolderError;
        download.CompletedUtc = DateTime.UtcNow;
        TouchJobLocked(job);
        return true;
    }

    private string ResolveFolder(string name, string? folder)
    {
        string path = string.IsNullOrWhiteSpace(folder) ? DefaultFolderFor(name) : folder;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"Invalid download folder \"{path}\".", nameof(folder), ex);
        }
    }

    /// <summary>DownloadFolder, plus the sanitized job name when SubfolderPerJob.</summary>
    private string DefaultFolderFor(string name)
    {
        string root = string.IsNullOrWhiteSpace(_settings.DownloadFolder) ? AppSettings.DefaultDownloadFolder() : _settings.DownloadFolder;
        if (!_settings.SubfolderPerJob) return root;
        string display = (name ?? "").Replace('/', '_').Replace('\\', '_');
        return Path.Combine(root, FileNames.SanitizeFolderName(display));
    }

    /// <summary>
    /// The default folder of a new job (<paramref name="folder"/>, a folder per job), or the first of "name (2)",
    /// "name (3)", ... that no job in the queue uses when another job saves into it: a repost or a second NZB of a release
    /// then saves its files under their real names (numbered copies break PAR2 renaming and multi-volume archives), and
    /// neither job's files are mistaken for the other's. It is shared when the jobs there have all finished and none of
    /// the files they saved is there any more (<paramref name="shareable"/>, see <see cref="JobsThatLeftFolder"/>, still the
    /// jobs there): the release downloaded again after the user moved or deleted the first download goes where that went.
    /// The flat layout (no folder per job) stays shared, and so does the default folder of a job of nothing but PAR2 files
    /// (not called for it). A lookup in <see cref="_jobsByFolder"/>, not a search of the queue.
    /// </summary>
    private string FolderOfItsOwnLocked(string folder, HashSet<JobState>? shareable)
    {
        if (!_settings.SubfolderPerJob || FolderKeyOf(folder) is not { } key || !_jobsByFolder.TryGetValue(key, out var jobs)) return folder;
        if (shareable is not null && jobs.SetEquals(shareable) && jobs.All(job => job.IsFinished)) return folder;
        string parent = Path.GetDirectoryName(key) ?? key;
        string name = Path.GetFileName(key);
        int first = Math.Max(2, _nextFolderNumber.GetValueOrDefault(key));
        for (int n = first; n < first + 10_000; n++)
        {
            string candidate = Path.Combine(parent, $"{name} ({n})");
            if (FolderKeyOf(candidate) is { } taken && _jobsByFolder.ContainsKey(taken)) continue;
            _nextFolderNumber[key] = n + 1;
            return candidate;
        }
        return folder;
    }

    /// <summary>
    /// For a job given no folder (a folder per job): the jobs in the queue that save into its default folder
    /// <paramref name="folder"/>, when they have left it: each has finished and none of the files it saved is there any
    /// more (the user moved or deleted them). Null when no job saves there, or one of them is not finished or still has a
    /// file there: the new job then gets a folder of its own (<see cref="FolderOfItsOwnLocked"/>). Takes the lock; the
    /// files are looked for outside it.
    /// </summary>
    private HashSet<JobState>? JobsThatLeftFolder(string folder)
    {
        if (!_settings.SubfolderPerJob || FolderKeyOf(folder) is not { } key) return null;
        HashSet<JobState> jobs;
        var outputs = new List<string>();
        lock (_lock)
        {
            if (!_jobsByFolder.TryGetValue(key, out var there)) return null;
            foreach (var job in there)
            {
                if (!job.IsFinished) return null;
                foreach (var file in job.Files)
                {
                    if (file.File.OutputPath is { } output) outputs.Add(output);
                }
            }
            jobs = new HashSet<JobState>(there);
        }
        foreach (string output in outputs)
        {
            if (File.Exists(output)) return null;
        }
        return jobs;
    }

    /// <summary>Adds a job that joins the queue to <see cref="_jobsByFolder"/>.</summary>
    private void IndexFolderLocked(JobState job)
    {
        if (FolderKeyOf(job.Job.Folder) is not { } key) return;
        job.FolderKey = key;
        if (!_jobsByFolder.TryGetValue(key, out var jobs)) _jobsByFolder[key] = jobs = new HashSet<JobState>();
        jobs.Add(job);
    }

    /// <summary>Takes a job that leaves the queue out of <see cref="_jobsByFolder"/>.</summary>
    private void UnindexFolderLocked(JobState job)
    {
        if (job.FolderKey is not { } key) return;
        job.FolderKey = null;
        if (_jobsByFolder.TryGetValue(key, out var jobs) && jobs.Remove(job) && jobs.Count == 0) _jobsByFolder.Remove(key);
    }

    /// <summary>A folder as <see cref="_jobsByFolder"/> has it: its full path without a trailing separator (case is ignored).</summary>
    private static string? FolderKeyOf(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return folder;
        }
    }

    /// <summary>Copies of the caller's files with fresh download state.</summary>
    private static List<DownloadFile> PrepareFiles(IReadOnlyList<DownloadFile> files)
    {
        var result = new List<DownloadFile>(files.Count);
        int index = 0;
        foreach (var source in files)
        {
            index++;
            if (source is null) continue;
            var segments = new List<DownloadSegment>(source.Segments?.Count ?? 0);
            if (source.Segments is not null)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var segment in source.Segments.Where(s => s is not null).OrderBy(s => s.Number))
                {
                    string id = NormalizeMessageId(segment.MessageId);
                    if (id.Length == 0 || !seen.Add(id)) continue;
                    segments.Add(new DownloadSegment { Number = segment.Number, Bytes = Math.Max(0, segment.Bytes), MessageId = id });
                }
            }
            // A subject is display text: its slashes are not path separators.
            string fileName = string.IsNullOrWhiteSpace(source.FileName)
                ? FileNames.Sanitize(source.Subject?.Replace('/', '_').Replace('\\', '_'), $"file{index}")
                : source.FileName;
            var copy = new DownloadFile
            {
                Id = source.Id == Guid.Empty ? Guid.NewGuid() : source.Id,
                Subject = source.Subject ?? "",
                Poster = source.Poster ?? "",
                PostedUtc = source.PostedUtc,
                Groups = source.Groups?.Where(g => g is not null).ToList() ?? new List<string>(),
                FileName = fileName,
                Segments = segments,
                Paused = source.Paused && segments.Count > 0,
            };
            if (segments.Count == 0)
            {
                copy.Status = FileStatus.Failed;
                copy.Error = "No segments";
            }
            else if (copy.Paused)
            {
                copy.Status = FileStatus.Skipped;
            }
            result.Add(copy);
        }
        return result;
    }

    private static string NormalizeMessageId(string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return "";
        var id = messageId.AsSpan().Trim();
        if (id.Length >= 2 && id[0] == '<' && id[^1] == '>') id = id[1..^1].Trim();
        // Nothing trimmed (ids are stored without brackets): share the caller's string, since a large queue holds one id
        // per segment.
        return id.Length == messageId.Length ? messageId : id.ToString();
    }

    /// <summary>
    /// PAR2 volumes on demand: with an index file in the job every volume is held back; without one, the smallest
    /// volume stays active (it carries the critical packets) unless the job already downloads a volume.
    /// </summary>
    private void ApplyHoldBack(List<DownloadFile> added, List<DownloadFile>? existing)
    {
        if (!_settings.DownloadPar2VolumesOnDemand) return;
        bool hasIndex = added.Exists(IsIndexFile) || (existing?.Exists(IsIndexFile) ?? false);
        var volumes = added.FindAll(f => f.IsPar2Volume && f.Segments.Count > 0 && !f.Paused);
        if (volumes.Count == 0) return;
        DownloadFile? keep = null;
        if (!hasIndex && !(existing?.Exists(f => f.IsPar2Volume && !f.Paused) ?? false))
        {
            keep = volumes.MinBy(v => (v.TotalBytes, PostProcessor.RecoveryBlocksFromName(v.FileName)));
        }
        foreach (var volume in volumes)
        {
            if (volume == keep) continue;
            volume.Paused = true;
            volume.Status = FileStatus.Skipped;
        }

        static bool IsIndexFile(DownloadFile f) => f.IsPar2 && !f.IsPar2Volume;
    }

    private async Task CleanUpRemovedJobAsync(JobState job, bool deleteFiles, Task drained)
    {
        try
        {
            await drained.WaitAsync(RemoveDrainTimeout).ConfigureAwait(false);
            DisposeJobToken(job); // nothing uses it any more
        }
        catch (TimeoutException)
        {
            _log.Warn(LogSource, $"\"{job.Job.Name}\": work still running after removal; cleaning up anyway.");
        }

        string folder;
        var outputs = new List<(string Path, Func<OutputCheck> Check)>();
        HashSet<string>? claimed = null;
        Dictionary<FileState, KeptData>? keep = null;
        lock (_lock)
        {
            folder = job.Job.Folder;
            foreach (var file in job.Files)
            {
                if (file.File.OutputPath is { } output)
                {
                    var probe = ProbeOf(file, output, DeleteCheckParts);
                    outputs.Add((output, () => CheckOutput(output, probe)));
                }
                // Finished before the app ended, about to be recorded: checked as the restore found it.
                else if (file.InPlaceOutput is { } inPlace)
                {
                    outputs.Add((inPlace, InPlaceCheckLocked(file, inPlace)));
                }
                // A retry took this data back from a file the user had: without "delete files" it stays theirs.
                if (!deleteFiles && !file.Finalized && (file.FromOutput || file.NeedsRestore)) (keep ??= new())[file] = KeptDataOf(file);
            }
            if (deleteFiles) claimed = ClaimedOutputsLocked(); // the job has left the queue
        }
        foreach (var file in job.Files)
        {
            CloseHandleAndWait(file); // a queue save may be flushing it right now
            var paths = PathsFor(folder, file.File.Id);
            if (keep is not null && keep.TryGetValue(file, out var kept)) KeepPartialData(paths, folder, kept);
            DeleteArtifacts(paths);
        }
        TryDeleteEmptyDirectory(Path.Combine(folder, IncompleteFolderName));
        if (!deleteFiles) return;
        foreach (var (output, check) in outputs)
        {
            if (!IsInsideFolder(folder, output) || !File.Exists(output)) continue;
            // The name may have been freed and taken again since (the user moved the file away, then another download or
            // the user saved a file under it): only the file the job saved there is deleted, recognised by its content
            // (see CheckOutput); a file nothing identifies is kept.
            string? keptBecause = IsClaimed(claimed, output) ? "a download in the queue has it as its file"
                : check() switch
                {
                    OutputCheck.Same => null,
                    OutputCheck.Different => "it is not the file the job saved there",
                    _ => "it cannot be told to be the file the job saved there",
                };
            // Open in a program that does not share delete access, read-only...: kept, and the user is told.
            if (keptBecause is null && DeleteFailure(output) is { } failure) keptBecause = $"it could not be deleted ({failure})";
            if (keptBecause is not null) _log.Warn(LogSource, $"\"{output}\" was not deleted with \"{job.Job.Name}\": {keptBecause}.");
        }
        if (!IsSameFolder(folder, _settings.DownloadFolder)) TryDeleteEmptyDirectory(folder);
    }

    /// <summary>
    /// How to tell that a file being finished in place (<see cref="FileState.InPlaceOutput"/>) is the job's, as the restore
    /// found it: it holds the parts downloaded for it, the segments still to be compared holding data of unknown length
    /// (see <see cref="HoldsParts"/>). The parts are taken now; the check runs outside the lock.
    /// </summary>
    private static Func<OutputCheck> InPlaceCheckLocked(FileState file, string output)
    {
        bool[]? pending;
        AssemblyMode mode;
        lock (file.IoGate)
        {
            pending = file.InPlacePending;
            mode = file.Mode;
        }
        var segments = file.Segments;
        var parts = new List<RecordedPart>();
        int firstGap = -1, lastGap = -1;
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.State == SegmentState.Done)
            {
                parts.Add(new RecordedPart(i, segment.Number, segment.DecodedOffset, segment.DecodedSize, segment.DecodedCrc));
            }
            else if (pending is not null && i < pending.Length && pending[i])
            {
                if (firstGap < 0) firstGap = i;
                lastGap = i;
            }
        }
        long size = file.File.FileSize;
        return () =>
        {
            if (parts.Count == 0) return OutputCheck.Unknown;
            try
            {
                using var handle = File.OpenHandle(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return HoldsParts(handle, parts, mode, size, firstGap, lastGap, CancellationToken.None) ? OutputCheck.Same : OutputCheck.Different;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return OutputCheck.Unknown;
            }
        };
    }

    /// <summary>What is needed to put a removed file's partial data back into its job folder.</summary>
    /// <param name="RetriedFrom">The output the retry took the data from (<see cref="DownloadFile.RetriedFrom"/>).</param>
    private sealed record KeptData(Guid FileId, string Name, string? Output, AssemblyMode Mode, string[] SpoolNames, string? RetriedFrom);

    private static KeptData KeptDataOf(FileState file)
    {
        var segments = file.Segments;
        var names = new string[segments.Count];
        for (int i = 0; i < names.Length; i++) names[i] = SpoolFileName(file.NumbersUnique, segments[i].Number, i);
        AssemblyMode mode;
        lock (file.IoGate) mode = file.Mode;
        var download = file.File;
        return new KeptData(download.Id, FileNames.Sanitize(download.FileName, download.Id.ToString("N")), download.OutputPath, mode, names,
            download.RetriedFrom);
    }

    /// <summary>
    /// Moves the partial data of a removed file back into the job folder as a file (holes zero-filled, spool parts
    /// joined in order): under the name the user had it as before the retry (post-processing may have given it its real
    /// name) when that is still free, else a unique variant of it. Nothing to do while the output still holds it (the
    /// retry had not taken it back yet).
    /// </summary>
    private void KeepPartialData(FilePaths paths, string folder, KeptData kept)
    {
        if (kept.Output is { } output && File.Exists(output)) return;
        string fallback = kept.FileId.ToString("N");
        string keptName = kept.Name;
        string targetFolder = folder;
        if (kept.RetriedFrom is { } before && IsInsideFolder(folder, before) && Path.GetDirectoryName(Path.GetFullPath(before)) is { } beforeFolder
            && Path.GetFileName(before) is { Length: > 0 } beforeName)
        {
            targetFolder = beforeFolder;
            keptName = beforeName;
        }
        string? target = null;
        try
        {
            if (kept.Mode != AssemblyMode.Spool && File.Exists(paths.Part))
            {
                Directory.CreateDirectory(targetFolder);
                target = MoveIntoFolder(paths.Part, targetFolder, keptName, fallback);
            }
            else if (Directory.Exists(paths.Spool))
            {
                string joined = Path.Combine(paths.Incomplete, kept.FileId.ToString("D") + ".kept");
                using (var stream = new FileStream(joined, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    foreach (string name in kept.SpoolNames)
                    {
                        string part = Path.Combine(paths.Spool, name);
                        if (!File.Exists(part)) continue;
                        using var source = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read);
                        source.CopyTo(stream);
                    }
                    stream.Flush(flushToDisk: true);
                }
                Directory.CreateDirectory(targetFolder);
                target = MoveIntoFolder(joined, targetFolder, keptName, fallback);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn(LogSource, $"Could not keep the downloaded data of \"{kept.Name}\": {ex.Message}");
            return;
        }
        if (target is not null) _log.Info(LogSource, $"The data downloaded for \"{kept.Name}\" was kept as \"{Path.GetFileName(target)}\".");
    }

    /// <summary>Deletes the file: null when it is gone, else why it could not be deleted.</summary>
    private static string? DeleteFailure(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return File.Exists(path) ? ex.Message.TrimEnd('.', ' ') : null; // gone meanwhile (its folder too): nothing kept
        }
    }

    /// <summary>Disposes the token source of a job that left the queue and has no work left (unlinks it from the run's token).</summary>
    private void DisposeJobToken(JobState job)
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = job.Cts;
            job.Cts = null;
        }
        cts?.Dispose();
    }

    private static bool IsSameFolder(string a, string? b)
    {
        if (string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true; // when in doubt, keep the folder
        }
    }
}
