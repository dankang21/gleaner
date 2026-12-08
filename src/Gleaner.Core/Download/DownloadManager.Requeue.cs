using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.Download;

// Picking files again that a job already has (Space on a held-back PAR2 volume or a failed file of a finished job), and
// saving the queue on demand. Added for AppSession; the rest of the manager does not use it.
public sealed partial class DownloadManager
{
    /// <summary>
    /// <see cref="AddFiles"/> for files picked again: files the job already has (same first message-id) are queued again
    /// when they are not waiting (a held-back PAR2 volume is downloaded now, a Failed or Damaged file is retried the way
    /// <see cref="RetryJob"/> retries it, with the parts a Damaged file lacked because the header list did not have them
    /// when the pick now has them; Completed files and files still waiting stay as they are), and the others are added.
    /// <paramref name="added"/> and <paramref name="requeued"/> say how many files that were; both 0 means nothing
    /// will be downloaded (everything is waiting or done already, or the job is being post-processed). Returns false when
    /// the job does not exist, its folder holds Gleaner's program files (nothing is queued: see RefuseProgramFolderLocked)
    /// or the manager was disposed.
    /// </summary>
    public bool AddOrRequeueFiles(Guid jobId, IReadOnlyList<DownloadFile> files, out int added, out int requeued)
    {
        ArgumentNullException.ThrowIfNull(files);
        added = 0;
        requeued = 0;
        if (Volatile.Read(ref _disposed) != 0) return false;

        var fresh = new List<DownloadFile>(files.Count);
        string name;
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (!_jobsById.TryGetValue(jobId, out var job) || job.Removed || job.InProgramFolder) return false;
            name = job.Job.Name;
            var known = new Dictionary<string, FileState>(StringComparer.Ordinal);
            foreach (var file in job.Files)
            {
                if (file.Segments.Count > 0) known.TryAdd(file.Segments[0].MessageId, file);
            }
            var again = new List<(FileState File, DownloadFile Picked)>();
            foreach (var file in files)
            {
                if (file is null) continue;
                string? first = FirstMessageIdOf(file);
                if (first is not null && known.TryGetValue(first, out var existing))
                {
                    if (!again.Exists(a => a.File == existing)) again.Add((existing, file));
                }
                else
                {
                    fresh.Add(file);
                }
            }
            if (again.Count > 0)
            {
                if (job.PostProcessing)
                {
                    _log.Info(LogSource, $"\"{job.Job.Name}\" is being post-processed; queue its files again afterwards.");
                }
                else
                {
                    foreach (var (file, picked) in again)
                    {
                        if (RequeueFileLocked(job, file, picked)) requeued++;
                    }
                    if (requeued > 0) ReopenJobLocked(job);
                }
            }
        }
        if (requeued > 0)
        {
            _log.Info(LogSource, $"Queued {requeued} file(s) of \"{name}\" again.");
            KickBackgroundWork();
            NotifyChanged();
        }
        if (fresh.Count > 0)
        {
            if (!AddFiles(jobId, fresh)) return requeued > 0;
            added = fresh.Count;
        }
        return true;
    }

    /// <summary>
    /// Saves the queue now when anything changed (after a save that is running) and returns whether the stored queue
    /// holds everything queued before the call: false while it cannot be written (the save failed) or must not be (it
    /// could not be read at Start, or the manager was not started). Without a store there is nothing to save: true.
    /// </summary>
    public async Task<bool> SaveNowAsync()
    {
        if (_store is null) return true;
        await SaveAsync().ConfigureAwait(false);
        // A save that took its copy after the caller's change has run by now (one save at a time): the flags tell how it went.
        lock (_lock) return _loaded && !_saveBlocked && !_saveFailing;
    }

    /// <summary>The message-id of the file's first segment as the queue keys it (see PrepareFiles: lowest number first).</summary>
    private static string? FirstMessageIdOf(DownloadFile file)
    {
        if (file.Segments is null) return null;
        string? first = null;
        int number = int.MaxValue;
        foreach (var segment in file.Segments)
        {
            if (segment is null || (first is not null && segment.Number >= number)) continue;
            string id = NormalizeMessageId(segment.MessageId);
            if (id.Length == 0) continue;
            first = id;
            number = segment.Number;
        }
        return first;
    }

    /// <summary>One file of the job picked again (as <paramref name="picked"/>): true when it will be downloaded (again). Under _lock.</summary>
    private bool RequeueFileLocked(JobState job, FileState file, DownloadFile picked)
    {
        var download = file.File;
        if (file.Finalizing || file.NeedsRestore || file.Segments.Count == 0) return false;
        if (download.Paused)
        {
            if (file.Finalized) return false;
            // A held-back PAR2 volume (or a paused file): download it now.
            download.Paused = false;
            if (download.Status == FileStatus.Skipped) download.Status = FileStatus.Queued;
            job.OpenFiles++;
            TouchFileLocked(file);
            ReactivateFileLocked(file);
            return true;
        }
        if (!file.Finalized) return ResetGivenUpSegmentsLocked(file); // still downloading: given-up segments get another chance
        if (download.Status == FileStatus.Completed) return false;
        if (download.Status == FileStatus.Damaged && download.OutputPath is not null) AddUnlistedPartsLocked(file, picked);
        return RetryFinishedFileLocked(job, file);
    }

    /// <summary>
    /// A file saved damaged because the header list lacked some of its parts, picked again from a header list that has
    /// them now: the parts after its first one that it lacks join its segments in part order, pending, and the retry
    /// downloads them into the data taken back from its output. Only when nothing of the file is kept by segment position
    /// but the segments kept with errors (renumbered here), and its part numbers are distinct and in order (spool files
    /// are named after them). A part before its first one makes the pick another file (it is keyed by that part). Under _lock.
    /// </summary>
    private static void AddUnlistedPartsLocked(FileState file, DownloadFile picked)
    {
        var segments = file.Segments;
        if (picked.Segments is null || segments.Count == 0 || !file.NumbersUnique || file.InFlightCount > 0
            || file.Fallbacks is { Count: > 0 } || file.Deferred is { Count: > 0 } || file.InPlacePending is not null
            || file.InPlaceOutput is not null)
        {
            return;
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new HashSet<int>();
        for (int i = 0; i < segments.Count; i++)
        {
            if (i > 0 && segments[i].Number <= segments[i - 1].Number) return;
            ids.Add(segments[i].MessageId);
            numbers.Add(segments[i].Number);
        }
        var gained = new List<DownloadSegment>();
        foreach (var segment in picked.Segments.Where(s => s is not null).OrderBy(s => s.Number))
        {
            string id = NormalizeMessageId(segment.MessageId);
            if (id.Length == 0 || segment.Number <= segments[0].Number || ids.Contains(id) || !numbers.Add(segment.Number)) continue;
            ids.Add(id);
            gained.Add(new DownloadSegment { Number = segment.Number, Bytes = Math.Max(0, segment.Bytes), MessageId = id });
        }
        if (gained.Count == 0) return;

        var merged = new List<DownloadSegment>(segments.Count + gained.Count);
        var moved = new int[segments.Count];
        int next = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            while (next < gained.Count && gained[next].Number < segments[i].Number) merged.Add(gained[next++]);
            moved[i] = merged.Count;
            merged.Add(segments[i]);
        }
        while (next < gained.Count) merged.Add(gained[next++]);
        segments.Clear();
        segments.AddRange(merged);
        if (file.ErrorSegments is { Count: > 0 } errors)
        {
            var renumbered = new HashSet<int>();
            foreach (int index in errors)
            {
                if ((uint)index < (uint)moved.Length) renumbered.Add(moved[index]);
            }
            file.ErrorSegments = renumbered;
        }
        file.Recount();
    }

    /// <summary>Files of the job are waiting again: the job is open (queued or paused) until they are done. Under _lock.</summary>
    private void ReopenJobLocked(JobState job)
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
