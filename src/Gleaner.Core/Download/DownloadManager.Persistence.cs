using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Core.Download;

// Loading the stored queue and saving it (debounced, from deep copies taken under the lock).
public sealed partial class DownloadManager
{
    private Timer? _saveTimer;
    private bool _saveTimerArmed;
    private bool _saveDirty;
    private bool _saveFailing;

    /// <summary>
    /// The stored queue could not be read at Start (another program held it, a read error...). Nothing is saved over it
    /// until it has been read: the maintenance loop and Stop try again, and its jobs then join the queue.
    /// </summary>
    private bool _saveBlocked;

    /// <param name="ErrorSegments">Done segments marked as kept with errors (<see cref="KeptWithErrorsMark"/>).</param>
    /// <param name="ErrorsFromLoad">An older queue says data was kept with errors without marking the segments.</param>
    /// <param name="NeedsRestore">A retry was interrupted before it took the data back from the output.</param>
    /// <param name="FromOutput">The partial data was taken back from a finished output (<see cref="FromOutputMark"/>).</param>
    /// <param name="VerifyParts">Done segments whose data must be checked on disk before the file is finished.</param>
    /// <param name="Unrecorded">The file may have been finished right before the app ended (<see cref="FileState.UnrecordedOutput"/>).</param>
    private readonly record struct LoadedFile(AssemblyMode Mode, FirstPartKind FirstKind, HashSet<int>? ErrorSegments, bool ErrorsFromLoad,
        bool NeedsRestore, bool FromOutput = false, bool VerifyParts = false, bool Unrecorded = false);

    private sealed class LoadedJob
    {
        public LoadedJob(DownloadJob job, LoadedFile[] files)
        {
            Job = job;
            Files = files;
        }

        public DownloadJob Job { get; }

        public LoadedFile[] Files { get; }

        /// <summary>A post-processing run of the job was going on when the app ended (<see cref="JobState.RunInterrupted"/>).</summary>
        public bool RunInterrupted { get; init; }
    }

    /// <summary>
    /// Reads the stored queue and checks it against the disk (outside the lock): interrupted states are reset, and
    /// Done segments whose data is gone (missing .part file or spool file) are downloaded again. Finished files are
    /// not checked (their output is only read when they are retried). <paramref name="unreadable"/>: the stored queue
    /// exists but cannot be read now (the result is empty then and must not be saved over it).
    /// </summary>
    private List<LoadedJob> LoadStoredQueue(out bool unreadable, bool quiet)
    {
        unreadable = false;
        var result = new List<LoadedJob>();
        if (_store is null) return result;
        List<DownloadJob> jobs;
        try
        {
            jobs = _store.Load();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The file may well be fine (held by a backup or sync program for a moment): an empty queue saved now
            // would replace every stored job.
            unreadable = true;
            if (quiet)
            {
                _log.Debug(LogSource, $"The download queue still cannot be read: {ex.Message}");
            }
            else
            {
                string what = ex is StoreUnreadableException ? ex.Message : $"The download queue cannot be read: {ex.Message}";
                _log.Error(LogSource, $"{what} It is read again shortly; until then changes to the queue are not saved.");
            }
            return result;
        }
        foreach (var job in jobs)
        {
            try
            {
                result.Add(NormalizeStoredJob(job));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log.Error(LogSource, $"Skipped stored download job \"{job.Name}\"", ex);
            }
        }
        return result;
    }

    private LoadedJob NormalizeStoredJob(DownloadJob job)
    {
        job.Folder = NormalizeStoredFolder(job);
        job.ExtractedArchives?.RemoveAll(string.IsNullOrWhiteSpace);
        if (job.ExtractedArchives is { Count: 0 }) job.ExtractedArchives = null;
        // A job that waited for its turn had not started a run yet.
        bool runInterrupted = job.Status is JobStatus.Verifying or JobStatus.Repairing or JobStatus.Extracting
            && job.Message != WaitingForPostProcessing;
        // Only a job that was downloading when the app ended can have finished a file the queue recorded nothing of.
        bool downloading = job.Status == JobStatus.Downloading;
        if (job.Status is JobStatus.Downloading or JobStatus.Verifying or JobStatus.Repairing or JobStatus.Extracting)
        {
            job.Status = JobStatus.Queued;
        }
        bool finished = job.Status is JobStatus.Completed or JobStatus.CompletedWithWarnings or JobStatus.Failed;
        if (!finished) job.Status = job.Paused ? JobStatus.Paused : JobStatus.Queued;

        var infos = new LoadedFile[job.Files.Count];
        for (int f = 0; f < job.Files.Count; f++)
        {
            var file = job.Files[f];
            DeduplicateSegments(file);
            if (file.Status == FileStatus.Downloading) file.Status = FileStatus.Queued;
            bool final = file.Status is FileStatus.Completed or FileStatus.Damaged or FileStatus.Failed;
            if (!final && file.Segments.Count == 0)
            {
                file.Status = FileStatus.Failed;
                file.Error ??= "No segments";
                final = true;
            }
            if (final)
            {
                infos[f] = new LoadedFile(AssemblyMode.Unknown, FirstKindOf(file), KeptWithErrors(file), false, false);
                continue;
            }
            if (file.Paused) file.Status = FileStatus.Skipped;
            else if (file.Status == FileStatus.Skipped) file.Status = FileStatus.Queued;

            if (file.OutputPath is null && HasUnrecordedOutput(job, file, downloading))
            {
                // The app ended right after the file was moved into the job folder, before the queue was saved (the last
                // save may also have come before its last parts): the file there (under its name, or the name it got
                // because that one was taken) is checked part by part against the recorded CRCs and finished where it
                // is, instead of being downloaded a second time.
                string checking = $"\"{file.FileName}\" may have been finished before the app ended; the job folder is checked for it.";
                if (file.Segments.Exists(s => s.State == SegmentState.Done)) _log.Info(LogSource, checking);
                else _log.Debug(LogSource, checking);
                infos[f] = new LoadedFile(AssemblyMode.Unknown, FirstPartKind.Unknown, KeptWithErrors(file), false, true, Unrecorded: true);
                continue;
            }
            if (file.OutputPath is not null)
            {
                // RetryJob reopened the file but had not taken its data back from the output: done after Start.
                infos[f] = new LoadedFile(AssemblyMode.Unknown, FirstPartKind.Unknown, KeptWithErrors(file), false, true);
                continue;
            }
            bool fromOutput = file.Segments.Exists(s => s.State == SegmentState.Done && (s.Attempts & FromOutputMark) != 0);

            var marked = KeptWithErrors(file);
            var mode = AssemblyMode.Unknown;
            int done = 0;
            bool offsets = true;
            foreach (var segment in file.Segments)
            {
                if (segment.State != SegmentState.Done) continue;
                done++;
                if (segment.DecodedOffset < 0) offsets = false;
            }
            if (done > 0)
            {
                var paths = PathsFor(job.Folder, file.Id);
                bool spool = Directory.Exists(paths.Spool);
                bool part = file.FileSize > 0 && File.Exists(paths.Part);
                int lost;
                // Both can exist after a mode change; spool-mode parts are recorded without an offset.
                if (spool && (!part || !offsets))
                {
                    mode = AssemblyMode.Spool;
                    lost = ResetLostSpoolSegments(file, paths);
                }
                else if (part)
                {
                    mode = AssemblyMode.Offset;
                    lost = ResetSegmentsBeyond(file, new FileInfo(paths.Part).Length);
                }
                else
                {
                    lost = ResetSegmentsBeyond(file, -1);
                }
                if (lost > 0)
                {
                    _log.Warn(LogSource,
                        $"\"{file.FileName}\": the partial data of {lost} downloaded segment(s) is missing; they are downloaded again.");
                }
                if (lost == done && mode != AssemblyMode.Offset) mode = AssemblyMode.Unknown;
            }

            // After the resets above (a reset segment is no longer marked). A file's Error is only set while it
            // downloads when segments were kept with errors; an older queue did not mark which ones.
            var errors = KeptWithErrors(file);
            bool anyDone = file.Segments.Exists(s => s.State == SegmentState.Done);
            bool unmarked = marked is null && file.Error is not null && anyDone;
            if (marked is not null) file.Error = errors is null ? null : KeptWithErrorsMessage(errors.Count);
            // Parts recorded Done before the app ended may not have reached the disk (power loss): checked before the
            // file is finished.
            infos[f] = new LoadedFile(mode, FirstKindOf(file), errors, unmarked, false, fromOutput && anyDone, anyDone);
        }
        return new LoadedJob(job, infos) { RunInterrupted = runInterrupted };
    }

    /// <summary>
    /// A file that is not finished may already have its output: nothing of it is in the incomplete folder (any more), and
    /// the job folder has a file under its name or under a name <see cref="FileNames.MakeUnique"/> gives it when that one
    /// is taken. Its last parts may still be pending: the queue is saved a moment after it changes, and a file is moved
    /// into place as soon as its last part is in; a small file (or a big one on a fast line) may be downloaded whole
    /// between two saves. Without a recorded part, the job must have been <paramref name="downloading"/> when the app
    /// ended, and the file must be neither held back nor have anything recorded (not even an article found missing; the
    /// first article of every file is fetched early, so it is a file the job had only just come to): otherwise a file
    /// under its name is another job's (the same post queued twice into the folder) or the user's, not one the job
    /// wrote, and taking it would make it the job's file (Remove and Delete Files would delete it). Then only a file
    /// under its name that is not older than the job counts (or one of the names it gets when that one is taken). Which
    /// of the files (if any) holds the downloaded data is checked by the restore (part by part).
    /// </summary>
    private static bool HasUnrecordedOutput(DownloadJob job, DownloadFile file, bool downloading)
    {
        bool recorded = file.Segments.Exists(s => s.State == SegmentState.Done);
        if (!recorded && (!downloading || file.Paused || !file.Segments.TrueForAll(s => s.State == SegmentState.Pending))) return false;
        try
        {
            var paths = PathsFor(job.Folder, file.Id);
            if (File.Exists(paths.Part) || Directory.Exists(paths.Spool)) return false;
            if (recorded) return UnrecordedCandidates(job.Folder, file.FileName, file.Id).Count > 0;
            // A numbered name is given only when the name is taken: most files that have not started are passed at once.
            if (!File.Exists(Path.Combine(job.Folder, FileNames.Sanitize(file.FileName, file.Id.ToString("N"))))) return false;
            DateTime oldest = job.AddedUtc - FileTimeSlack;
            return UnrecordedCandidates(job.Folder, file.FileName, file.Id).Exists(path => File.GetCreationTimeUtc(path) >= oldest);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException
            or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Where finalization may have put a file: under its name in the job folder, or (the name was taken) under the name
    /// <see cref="FileNames.MakeUnique"/> gave it ("name (2).ext"). Existing files only: the plain name first, then by number.
    /// </summary>
    private static List<string> UnrecordedCandidates(string folder, string fileName, Guid fileId)
    {
        var result = new List<string>();
        if (!Directory.Exists(folder)) return result;
        string name = FileNames.Sanitize(fileName, fileId.ToString("N"));
        string plain = Path.Combine(folder, name);
        if (!IsInsideFolder(folder, plain)) return result;
        if (File.Exists(plain)) result.Add(plain);
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        if (stem.Length == 0)
        {
            stem = name;
            extension = "";
        }
        var numbered = new List<(int Number, string Path)>();
        var options = new EnumerationOptions { MatchType = MatchType.Simple, IgnoreInaccessible = true, RecurseSubdirectories = false };
        string prefix = stem + " (", suffix = ")" + extension;
        foreach (string path in Directory.EnumerateFiles(folder, prefix + "*" + suffix, options))
        {
            string file = Path.GetFileName(path);
            if (file.Length <= prefix.Length + suffix.Length || !file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string digits = file.Substring(prefix.Length, file.Length - prefix.Length - suffix.Length);
            if (digits.Length > 9 || !digits.All(char.IsAsciiDigit) || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                || number < 1)
            {
                continue;
            }
            numbered.Add((number, path));
        }
        numbered.Sort((a, b) => a.Number.CompareTo(b.Number));
        foreach (var (_, path) in numbered) result.Add(path);
        return result;
    }

    /// <summary>
    /// What the first segment was, as far as the stored queue tells: <see cref="UUEncodedMark"/>; a queue stored by an
    /// older version only tells by the size (while downloading, only yEnc has declared one).
    /// </summary>
    private static FirstPartKind FirstKindOf(DownloadFile file)
    {
        if (file.Segments.Count == 0) return FirstPartKind.Unknown;
        var first = file.Segments[0];
        return first.State switch
        {
            SegmentState.Done => (first.Attempts & UUEncodedMark) != 0 || file.FileSize <= 0 ? FirstPartKind.UU : FirstPartKind.YEnc,
            SegmentState.Missing or SegmentState.Failed => FirstPartKind.None,
            _ => FirstPartKind.Unknown,
        };
    }

    /// <summary>Done segments stored with <see cref="KeptWithErrorsMark"/>; null when there are none.</summary>
    private static HashSet<int>? KeptWithErrors(DownloadFile file)
    {
        HashSet<int>? result = null;
        var segments = file.Segments;
        for (int i = 0; i < segments.Count; i++)
        {
            if (segments[i].State == SegmentState.Done && (segments[i].Attempts & KeptWithErrorsMark) != 0) (result ??= new HashSet<int>()).Add(i);
        }
        return result;
    }

    private string NormalizeStoredFolder(DownloadJob job)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(job.Folder) && Path.IsPathFullyQualified(job.Folder)) return Path.GetFullPath(job.Folder);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        string folder = DefaultFolderFor(job.Name);
        _log.Warn(LogSource, $"Stored job \"{job.Name}\" had no valid folder; using \"{folder}\".");
        return folder;
    }

    private static void DeduplicateSegments(DownloadFile file)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        file.Segments.RemoveAll(segment => segment.MessageId.Length == 0 || !seen.Add(segment.MessageId));
    }

    private static int ResetLostSpoolSegments(DownloadFile file, FilePaths paths)
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string path in Directory.EnumerateFiles(paths.Spool, "*.seg")) present.Add(Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        bool unique = AreNumbersUnique(file.Segments);
        int lost = 0;
        for (int i = 0; i < file.Segments.Count; i++)
        {
            var segment = file.Segments[i];
            if (segment.State != SegmentState.Done || present.Contains(SpoolFileName(unique, segment.Number, i))) continue;
            ResetSegment(segment);
            lost++;
        }
        return lost;
    }

    /// <summary>Resets Done segments whose data does not lie within the first <paramref name="length"/> bytes (-1: all).</summary>
    private static int ResetSegmentsBeyond(DownloadFile file, long length)
    {
        int lost = 0;
        foreach (var segment in file.Segments)
        {
            if (segment.State != SegmentState.Done) continue;
            if (length >= 0 && segment.DecodedOffset >= 0 && segment.DecodedOffset + segment.DecodedSize <= length) continue;
            ResetSegment(segment);
            lost++;
        }
        return lost;
    }

    private static bool AreNumbersUnique(List<DownloadSegment> segments)
    {
        var numbers = new HashSet<int>();
        foreach (var segment in segments)
        {
            if (!numbers.Add(segment.Number)) return false;
        }
        return true;
    }

    /// <summary>Puts the stored jobs in front of the jobs enqueued before (Start, or while the stored queue could not be read).</summary>
    private List<JobState> AdoptStoredLocked(List<LoadedJob> stored)
    {
        var states = new List<JobState>(stored.Count);
        foreach (var loaded in stored)
        {
            var job = loaded.Job;
            if (_jobsById.ContainsKey(job.Id)) job.Id = Guid.NewGuid();
            var state = new JobState(job) { RunInterrupted = loaded.RunInterrupted };
            for (int i = 0; i < job.Files.Count; i++)
            {
                var file = job.Files[i];
                var info = loaded.Files[i];
                if (!_fileIds.Add(file.Id))
                {
                    // Its partial data is stored under the old id: start that file over (an output to restore is not).
                    file.Id = Guid.NewGuid();
                    _fileIds.Add(file.Id);
                    if (file.Status is not (FileStatus.Completed or FileStatus.Damaged or FileStatus.Failed) && !info.NeedsRestore)
                    {
                        foreach (var segment in file.Segments) ResetSegment(segment);
                        file.Error = null;
                        info = default;
                    }
                }
                var fileState = new FileState(state, file)
                {
                    Mode = info.Mode,
                    AssemblySize = info.Mode == AssemblyMode.Offset ? file.FileSize : 0,
                    FirstKind = info.FirstKind,
                    ErrorSegments = info.ErrorSegments,
                    HadErrors = info.ErrorSegments is not null || info.ErrorsFromLoad,
                    ErrorsFromLoad = info.ErrorsFromLoad,
                    NeedsRestore = info.NeedsRestore,
                    UnrecordedOutput = info.Unrecorded,
                    FromOutput = info.FromOutput,
                    VerifyParts = info.VerifyParts,
                };
                fileState.NameLearned = fileState.Done > 0;
                fileState.FirstPassDone = file.Segments.Count > 0 && file.Segments[0].State != SegmentState.Pending;
                state.Files.Add(fileState);
                if (fileState.IsIndex) state.IndexFiles.Add(fileState);
            }
            RecountOpenFilesLocked(state);
            // Queued before its folder was refused (an older version, Gleaner moved into the download folder): it fails now.
            bool finished = state.IsFinished;
            if (RefuseProgramFolderLocked(state) && !finished) _log.Warn(LogSource, ProgramFolderLogLine(job));
            states.Add(state);
        }
        _jobs.InsertRange(0, states);
        foreach (var state in states)
        {
            _jobsById[state.Job.Id] = state;
            IndexFolderLocked(state);
        }
        MarkDirtyLocked();
        return states;
    }

    /// <summary>
    /// After Start: completes interrupted retries, finalizes files whose segments are all final and completes jobs whose
    /// files all are.
    /// </summary>
    private void ScheduleRecoveryLocked() => ScheduleRecoveryLocked(_jobs);

    private void ScheduleRecoveryLocked(List<JobState> jobs)
    {
        foreach (var job in jobs)
        {
            if (job.Removed) continue;
            foreach (var file in job.Files)
            {
                if (file.NeedsRestore) ScheduleRestoreLocked(file);
                else if (!file.Finalized && file.Pending == 0 && file.Segments.Count > 0) ScheduleFinalizeLocked(file);
            }
            CheckJobCompleteLocked(job);
        }
    }

    private async Task MaintenanceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var interval = Tuning.DiskCheckInterval;
                await Task.Delay(interval > TimeSpan.Zero ? interval : TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                try
                {
                    CheckDiskSpace();
                    RetryBlockedLoad();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Never end the loop: the next round checks again.
                    _log.Error(LogSource, "Checking the free disk space failed", ex);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Reads the stored queue again when it could not be read at Start. Once it can, its jobs go in front of the queue
    /// and saving resumes. Null when nothing was blocked, false when it still cannot be read. Call outside the lock.
    /// </summary>
    private bool? RetryBlockedLoad()
    {
        lock (_lock)
        {
            if (!_saveBlocked) return null;
        }
        var stored = LoadStoredQueue(out bool unreadable, quiet: true);
        if (unreadable) return false;
        int count;
        lock (_lock)
        {
            if (!_saveBlocked) return null; // done meanwhile
            _saveBlocked = false;
            var states = AdoptStoredLocked(stored);
            count = states.Count;
            if (_running && _runCts is not null)
            {
                foreach (var job in states) job.Cts = CancellationTokenSource.CreateLinkedTokenSource(_runCts.Token);
                RebuildRoutingLocked();
                ScheduleRecoveryLocked(states);
                SignalWorkLocked();
            }
            _saveDirty = true;
            MarkDirtyLocked();
        }
        _log.Info(LogSource, $"The download queue could be read now: {count} stored job(s) added; changes are saved again.");
        KickBackgroundWork();
        NotifyChanged();
        return true;
    }

    // ---- saving ------------------------------------------------------------------------------------------

    /// <summary>Something persistent changed: save within <see cref="DownloadTuning.SaveDelay"/> (at most one save per delay).</summary>
    private void MarkDirtyLocked()
    {
        _saveDirty = true;
        if (_saveTimerArmed || !_loaded || _saveBlocked || _store is null || Volatile.Read(ref _disposed) != 0) return;
        _saveTimerArmed = true;
        _saveTimer ??= new Timer(static state => ((DownloadManager)state!).OnSaveTimer(), this, Timeout.Infinite, Timeout.Infinite);
        var delay = Tuning.SaveDelay;
        _saveTimer.Change(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void OnSaveTimer()
    {
        lock (_lock) _saveTimerArmed = false;
        _ = SaveAsync();
    }

    /// <summary>
    /// Saves the queue when something changed. One save at a time; the copy is taken under the lock, written outside.
    /// Only the jobs that changed since the last save are written (<see cref="QueueStore.SaveChanged"/>), after the
    /// partial files were flushed to disk, so the stored queue never records data that is not on the disk yet.
    /// </summary>
    private async Task SaveAsync()
    {
        if (_store is null) return;
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            List<DownloadJob> copy;
            var changed = new HashSet<Guid>();
            var written = new List<(JobState Job, DownloadJob Copy)>();
            List<FileState> open;
            lock (_lock)
            {
                if (!_loaded || !_saveDirty || _saveBlocked) return;
                copy = BuildSaveCopyLocked();
                _saveDirty = false;
                foreach (var job in _jobs)
                {
                    if (job.Removed || job.SavedCopy is not { } saved || ReferenceEquals(saved, job.PersistedCopy)) continue;
                    changed.Add(saved.Id);
                    written.Add((job, saved));
                }
                open = OpenPartFilesLocked();
            }
            try
            {
                FlushPartFiles(open);
                _store.SaveChanged(copy, changed);
                lock (_lock)
                {
                    foreach (var (job, saved) in written) job.PersistedCopy = saved;
                }
                if (_saveFailing)
                {
                    _saveFailing = false;
                    _log.Info(LogSource, "The download queue is saved again.");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Saving runs in the background (timer, completions): whatever went wrong, keep the queue dirty and retry.
                if (!_saveFailing) _log.Error(LogSource, "Could not save the download queue", ex);
                _saveFailing = true;
                lock (_lock) MarkDirtyLocked(); // try again later
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>
    /// Deep copies for QueueStore.Save. Copies are cached per file and rebuilt only when the file changed, so a big
    /// queue costs little per save; cached copies are never modified afterwards (safe to serialize outside the lock).
    /// </summary>
    private List<DownloadJob> BuildSaveCopyLocked()
    {
        var result = new List<DownloadJob>(_jobs.Count);
        foreach (var job in _jobs)
        {
            if (job.Removed) continue;
            bool filesChanged = false;
            foreach (var file in job.Files)
            {
                if (!file.CopyDirty && file.SavedCopy is not null) continue;
                file.SavedCopy = CopyFile(file);
                file.CopyDirty = false;
                filesChanged = true;
            }
            if (job.CopyDirty || filesChanged || job.SavedCopy is null)
            {
                var source = job.Job;
                var files = new List<DownloadFile>(job.Files.Count);
                foreach (var file in job.Files) files.Add(file.SavedCopy!);
                job.SavedCopy = new DownloadJob
                {
                    Id = source.Id,
                    Name = source.Name,
                    Folder = source.Folder,
                    AddedUtc = source.AddedUtc,
                    CompletedUtc = source.CompletedUtc,
                    Status = StoredStatusLocked(job),
                    Paused = source.Paused,
                    Message = source.Message,
                    SourceKey = source.SourceKey,
                    PostProcessed = source.PostProcessed,
                    ExtractedArchives = source.ExtractedArchives is { Count: > 0 } extracted ? new List<string>(extracted) : null,
                    Files = files,
                };
                job.CopyDirty = false;
            }
            result.Add(job.SavedCopy);
        }
        return result;
    }

    /// <summary>
    /// The status the job is stored with: its own, but downloading while a file the queue recorded nothing of is still
    /// looked for, or compared where it was found, before any of its parts is recorded (a file finished right before the
    /// app ended, or a retry of one that could not be checked then). Only a job stored as downloading has such a file
    /// looked for at the next start (<see cref="HasUnrecordedOutput"/>): after a normal exit in that time, or one before
    /// the job got its turn, the next start looks again instead of downloading the file a second time under another name.
    /// </summary>
    private static JobStatus StoredStatusLocked(JobState job)
    {
        var status = job.Job.Status;
        if (status is not (JobStatus.Queued or JobStatus.Paused)) return status;
        foreach (var file in job.Files)
        {
            if (file.File.OutputPath is null && ((file.UnrecordedOutput && file.NeedsRestore) || file.InPlaceOutput is not null)
                && !file.Segments.Exists(s => s.State == SegmentState.Done))
            {
                return JobStatus.Downloading;
            }
        }
        return status;
    }

    /// <summary>
    /// Deep copy of the file. A segment kept with errors that a retry fetches again (or whose damaged copy waits while
    /// another server is asked) is stored with the data it already has (Done, kept with errors): what a restart finds if
    /// no better copy comes. Done segments of a file whose data came back from its output carry <see cref="FromOutputMark"/>.
    /// </summary>
    private static DownloadFile CopyFile(FileState state)
    {
        var source = state.File;
        var fallbacks = state.Fallbacks;
        int fromOutput = state.FromOutput ? FromOutputMark : 0;
        var segments = new List<DownloadSegment>(source.Segments.Count);
        for (int i = 0; i < source.Segments.Count; i++)
        {
            var s = source.Segments[i];
            if (fallbacks is not null && s.State == SegmentState.Pending && fallbacks.TryGetValue(i, out var old))
            {
                segments.Add(new DownloadSegment
                {
                    Number = s.Number,
                    Bytes = s.Bytes,
                    MessageId = s.MessageId,
                    State = SegmentState.Done,
                    Attempts = KeptWithErrorsMark | (old.Encoding == BodyEncoding.UUEncode ? UUEncodedMark : 0) | fromOutput,
                    DecodedOffset = old.Offset,
                    DecodedSize = old.Size,
                    DecodedCrc = old.Crc,
                });
                continue;
            }
            segments.Add(new DownloadSegment
            {
                Number = s.Number,
                Bytes = s.Bytes,
                MessageId = s.MessageId,
                State = s.State,
                Attempts = s.State == SegmentState.Done ? (s.Attempts & ~FromOutputMark) | fromOutput : s.Attempts,
                MissingOn = s.MissingOn is { Count: > 0 } missing ? new List<Guid>(missing) : null,
                DecodedOffset = s.DecodedOffset,
                DecodedSize = s.DecodedSize,
                DecodedCrc = s.DecodedCrc,
            });
        }
        return new DownloadFile
        {
            Id = source.Id,
            Subject = source.Subject,
            Poster = source.Poster,
            PostedUtc = source.PostedUtc,
            Groups = new List<string>(source.Groups),
            FileName = source.FileName,
            FileSize = source.FileSize,
            FileCrc = source.FileCrc,
            Segments = segments,
            Status = source.Status,
            Paused = source.Paused,
            OutputPath = source.OutputPath,
            Error = source.Error,
            RetriedFrom = source.RetriedFrom,
        };
    }
}
