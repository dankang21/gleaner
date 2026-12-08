using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Core.Download;

// Job completion: post-processing (one job at a time), PAR2 volumes on demand, final status and JobFinished.
public sealed partial class DownloadManager
{
    private const int MaxMessageLength = 500;

    /// <summary>The message of a job whose files are done while another job is post-processed (no run of its own yet).</summary>
    private const string WaitingForPostProcessing = "Waiting for post-processing";

    /// <summary>The message of a job whose run was skipped: every data file of the job was left out of it (see LeaveOutForeignOutputs).</summary>
    private const string NotPostProcessed = "Not post-processed: its files were left out (see the log)";

    /// <summary>
    /// How much closer the best fit of a rebuilt file's length must be than the next one for the two to be told apart
    /// (relative to the encoded size): files of about the same size, like equal-sized volumes of two sets, are not.
    /// </summary>
    private const double RebuiltFitMargin = 0.02;

    private sealed class CompletionPlan
    {
        public required int Version { get; init; }
        public required string Folder { get; init; }
        public required PostProcessRequest? Request { get; init; }
        public required bool HasPar2 { get; init; }
        public required CancellationToken Token { get; init; }

        /// <summary>
        /// The request's <see cref="PostProcessRequest.Files"/> and what recognises the data the job saved in each (by
        /// file of the job), checked before the run (see <see cref="LeaveOutForeignOutputs"/>).
        /// </summary>
        public List<string>? Outputs { get; init; }

        public List<(string Path, OutputProbe? Probe, FileState File)>? Probes { get; init; }
    }

    /// <summary>The length of a file PAR2 verified or rebuilt, and the CRC of its content when it was read (see <see cref="IdentifyVerifiedFiles"/>).</summary>
    private readonly record struct VerifiedFile(long Length, uint? Crc);

    /// <summary>Reports post-processing progress synchronously into the job's Status and Message.</summary>
    private sealed class PostProcessStatus : IProgress<string>
    {
        private readonly DownloadManager _owner;
        private readonly JobState _job;
        private readonly int _version;

        public PostProcessStatus(DownloadManager owner, JobState job, int version)
        {
            _owner = owner;
            _job = job;
            _version = version;
        }

        public void Report(string value) => _owner.OnPostProcessStatus(_job, _version, value);
    }

    private async Task CompleteJobAsync(JobState job)
    {
        await Task.Yield();
        bool interrupted;
        lock (_lock)
        {
            interrupted = job.RunInterrupted;
            job.RunInterrupted = false;
        }
        // The app ended while a run went on, maybe after PAR2 had given files their real names: the outputs it moved are
        // found again first, so this run and the queue's file actions use the real files.
        if (interrupted) FollowLostOutputs(job, null);
        CompletionPlan? plan;
        lock (_lock) plan = PlanCompletionLocked(job);
        if (plan is null) return;
        // Every file is finished: the incomplete folder has no use any more (kept when something is still in it).
        TryDeleteEmptyDirectory(Path.Combine(plan.Folder, IncompleteFolderName));

        PostProcessResult? result = null;
        bool cancelled = false, threw = false, skipped = false;
        RunTrace? run = null;
        if (plan.Request is not null)
        {
            bool entered = false;
            try
            {
                if (!_postProcessGate.Wait(0))
                {
                    // Another job is being post-processed: show that this one waits for its turn.
                    bool waiting;
                    lock (_lock)
                    {
                        waiting = !job.Removed && job.Version == plan.Version && job.OpenFiles == 0;
                        if (waiting)
                        {
                            job.Job.Status = JobStatus.Verifying;
                            job.Job.Message = WaitingForPostProcessing;
                            TouchJobLocked(job);
                        }
                    }
                    if (waiting) NotifyChanged();
                    await _postProcessGate.WaitAsync(plan.Token).ConfigureAwait(false);
                }
                entered = true;
                bool proceed;
                lock (_lock)
                {
                    proceed = !job.Removed && job.Version == plan.Version && job.OpenFiles == 0;
                    if (proceed)
                    {
                        job.PostProcessing = true;
                        job.Job.Status = JobStatus.Verifying;
                        job.Job.Message = "Post-processing";
                        TouchJobLocked(job);
                    }
                }
                if (proceed)
                {
                    NotifyChanged();
                    skipped = !LeaveOutForeignOutputs(job, plan);
                }
                if (proceed && !skipped)
                {
                    // The stored queue shows the run before it touches a file: when the app ends while it runs, the next
                    // start looks for the files it moved.
                    await SaveAsync().ConfigureAwait(false);
                    // How the outputs were before the run: a file it renames keeps its creation time and length; one it
                    // writes anew is created after this.
                    var started = DateTime.UtcNow;
                    run = new RunTrace(started, CreationTimesOf(plan.Request.Files));
                    // The post-processor logs the start itself ("Post-processing <folder> (n file(s))").
                    result = await _postProcessor!.ProcessAsync(plan.Request, new PostProcessStatus(this, job, plan.Version), plan.Token)
                        .ConfigureAwait(false);
                    result ??= new PostProcessResult { Outcome = PostProcessOutcome.Failed, Summary = "Post-processing returned no result" };
                    // A run that was stopped may also end with what it did so far instead of throwing: that is never the
                    // job's result.
                    cancelled = plan.Token.IsCancellationRequested;
                }
            }
            catch (OperationCanceledException ex) when (plan.Token.IsCancellationRequested)
            {
                cancelled = true;
                // What the run did before it was stopped stays done: the files it moved, the archives it extracted
                // completely and the files PAR2 verified or rebuilt.
                if (ex is PostProcessCanceledException { Partial: { } partial }) result = partial;
            }
            catch (Exception ex)
            {
                _log.Error(LogSource, $"Post-processing of \"{plan.Request.Folder}\" failed", ex);
                result = new PostProcessResult { Outcome = PostProcessOutcome.Failed, Summary = $"Post-processing error: {ex.Message}" };
                threw = true;
            }
            finally
            {
                if (entered) _postProcessGate.Release();
            }
        }
        // A run that threw may have moved files before, without reporting them.
        if (threw && run is not null) FollowLostOutputs(job, run);

        var verified = IdentifyVerifiedFiles(job, result, plan.Token);
        var repaired = new List<(string FirstId, string Name)>();
        if (cancelled)
        {
            OnPostProcessingCancelled(job, plan, result, verified, run, repaired);
            return;
        }

        DownloadJobSnapshot? finished;
        lock (_lock) finished = ApplyCompletionLocked(job, plan, result, verified, repaired, skipped);
        // The download history (shown with the posts) follows: a file PAR2 made whole is no longer damaged there either.
        foreach (var (firstId, name) in repaired) History.Add(firstId, name, FileStatus.Completed);
        if (finished is not null)
        {
            await SaveAsync().ConfigureAwait(false);
            _log.Info(LogSource, $"Job \"{finished.Name}\" finished: {finished.Status}{(finished.Message is null ? "" : " - " + finished.Message)}");
            RaiseJobFinished(finished);
        }
        KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>
    /// A post-processing run that was stopped or whose job was removed (<paramref name="run"/>: null when it was stopped
    /// before it started): what it reported (if it returned at all) is kept, and outputs it moved without reporting are
    /// found again, before the job is released. "Remove and delete files" then deletes the real files; a stopped job is
    /// post-processed again after the next Start (or now, when that Start came before this cancellation was seen and so
    /// could not schedule it), with the real files.
    /// </summary>
    private void OnPostProcessingCancelled(JobState job, CompletionPlan plan, PostProcessResult? result,
        IReadOnlyDictionary<string, VerifiedFile>? verified, RunTrace? run, List<(string FirstId, string Name)> repaired)
    {
        if (result is not null)
        {
            lock (_lock) ApplyRunReportLocked(job, plan, result, verified, repaired);
        }
        if (run is not null) FollowLostOutputs(job, run);
        bool again, removed;
        lock (_lock)
        {
            job.PostProcessing = false;
            job.CompletionQueued = false;
            if (job.Job.Status is JobStatus.Verifying or JobStatus.Repairing or JobStatus.Extracting)
            {
                job.Job.Status = job.Job.Paused ? JobStatus.Paused : JobStatus.Queued;
                job.Job.Message = null;
            }
            TouchJobLocked(job);
            ReleaseBusyLocked(job);
            removed = job.Removed;
            again = _running && !removed;
            if (again) CheckJobCompleteLocked(job);
        }
        if (!removed)
        {
            foreach (var (firstId, name) in repaired) History.Add(firstId, name, FileStatus.Completed);
        }
        if (again) KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>
    /// What a run reported about the job's files, taken whatever happens next (also when the job was removed meanwhile,
    /// files were added or retried meanwhile, or recovery volumes are fetched now): the queue follows the files it moved,
    /// remembers the archives it extracted, and takes the files PAR2 verified or rebuilt. A later run would not report
    /// them again: a file it did not create or was not given is not the job's file to it.
    /// </summary>
    private void ApplyRunReportLocked(JobState job, CompletionPlan plan, PostProcessResult result,
        IReadOnlyDictionary<string, VerifiedFile>? identities, List<(string FirstId, string Name)> repaired)
    {
        FollowMovedFilesLocked(job, result.MovedFiles);
        RecordExtractedLocked(job, result.ExtractedArchives);
        if (result.VerifiedFiles is { } verified) MarkVerifiedFilesLocked(job, plan.Folder, verified, identities, repaired);
    }

    /// <summary>What completing the job involves; null (and the completion released) when there is nothing to do yet.</summary>
    private CompletionPlan? PlanCompletionLocked(JobState job)
    {
        bool anyFinal = false, anyData = false, hasPar2 = false;
        var outputs = new List<string>();
        var probed = new List<(string Path, FileState File)>();
        var damagedOutputs = new List<string>();
        var failedNames = new List<string>();
        var heldBack = new List<string>();
        int heldBackBlocks = 0;
        foreach (var file in job.Files)
        {
            var download = file.File;
            if (download.Paused)
            {
                if (download.IsPar2Volume && !file.Finalized)
                {
                    heldBackBlocks += Math.Max(0, PostProcessor.RecoveryBlocksFromName(download.FileName));
                    heldBack.Add(download.FileName);
                }
                continue;
            }
            if (!file.Finalized) continue;
            anyFinal = true;
            if (download.Status is FileStatus.Completed or FileStatus.Damaged)
            {
                anyData = true;
                if (download.IsPar2) hasPar2 = true;
                if (download.OutputPath is { } output)
                {
                    outputs.Add(output);
                    probed.Add((output, file));
                    if (download.Status == FileStatus.Damaged) damagedOutputs.Add(output);
                }
            }
            else if (!download.IsPar2 && !string.IsNullOrWhiteSpace(download.FileName))
            {
                // Could not be downloaded: PAR2 may rebuild it.
                failedNames.Add(download.FileName);
            }
        }

        if (job.Removed || job.OpenFiles > 0 || !anyFinal)
        {
            // Changed meanwhile, or every file is held back: nothing to complete.
            job.CompletionQueued = false;
            ReleaseBusyLocked(job);
            return null;
        }

        PostProcessRequest? request = null;
        List<(string Path, OutputProbe? Probe, FileState File)>? probes = null;
        if (!job.Job.PostProcessed && _postProcessor is not null && anyData)
        {
            probes = probed.ConvertAll(p => (p.Path, ProbeOf(p.File, p.Path, DeleteCheckParts), p.File));
            request = new PostProcessRequest
            {
                Folder = job.Job.Folder,
                Files = outputs,
                Verify = _settings.AutoVerifyPar2,
                Repair = _settings.AutoRepair,
                Extract = _settings.AutoExtract,
                DeleteArchivesAfterExtract = _settings.DeleteArchivesAfterExtract,
                DeletePar2AfterSuccess = _settings.DeletePar2AfterSuccess,
                RecoveryBlocksOnServer = heldBackBlocks,
                FailedFiles = failedNames,
                // A joined file that lacks a part is still the download of its name for PAR2 (its data is shifted).
                DamagedFiles = damagedOutputs,
                HeldBackVolumes = heldBack,
                // A file added to a finished job runs post-processing again: what was extracted then is not extracted twice.
                AlreadyExtracted = job.Job.ExtractedArchives is { Count: > 0 } extracted ? extracted.ToArray() : Array.Empty<string>(),
            };
        }
        return new CompletionPlan
        {
            Version = job.Version,
            Folder = job.Job.Folder,
            Request = request,
            HasPar2 = hasPar2,
            Token = job.Cts?.Token ?? CancellationToken.None,
            Outputs = outputs,
            Probes = probes,
        };
    }

    /// <summary>
    /// Leaves out of the run the outputs that are not the job's files any more: another job's file is there, or the file
    /// there no longer holds the data the job saved (the user moved the job's file away and another took its name).
    /// Post-processing repairs, replaces, extracts and deletes the files it is given; a file it is not given is only read.
    /// An output that cannot be checked (gone, unreadable, nothing to compare) is given as before. An output another file
    /// of the queue records too is given only when it holds every part the job saved there, and that is all it holds (the
    /// job's file was saved whole) or the other record is out of date (see <see cref="ClaimIsStale"/>). False when the run
    /// has nothing of the job's to work on: every data file was left out and none failed, and only PAR2 files are left (on
    /// their own they would take the files left out for damaged copies of theirs and rebuild them under other names). Call
    /// outside the lock.
    /// </summary>
    private bool LeaveOutForeignOutputs(JobState job, CompletionPlan plan)
    {
        if (plan.Outputs is not { Count: > 0 } outputs || plan.Probes is not { } probes) return true;
        // As the queue is now (the run may have waited for its turn): the outputs other files record too, with every part
        // the job saved there and what recognises the other files' data.
        var contested = new Dictionary<int, (OutputProbe? Full, bool Whole, List<OutputProbe?>? Claimants)>();
        var data = new bool[probes.Count];
        lock (_lock)
        {
            var others = ClaimedOutputsLocked(exceptJob: job);
            for (int k = 0; k < probes.Count; k++)
            {
                var (path, _, file) = probes[k];
                data[k] = !file.File.IsPar2;
                if (!IsClaimed(others, path)) continue;
                var full = ProbeOf(file, path, int.MaxValue);
                contested[k] = (full, IsWholeFile(file, full), ClaimantsLocked(path, exceptJob: job));
            }
        }
        var ct = plan.Token;
        // Path → why it is left out; null when a file of the job has its data there.
        var verdicts = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (int k = 0; k < probes.Count; k++)
        {
            var (path, probe, _) = probes[k];
            if (verdicts.TryGetValue(path, out string? given) && given is null) continue;
            if (contested.TryGetValue(k, out var claim))
            {
                bool own = CheckOutput(path, claim.Full, ct) == OutputCheck.Same && (claim.Whole || ClaimIsStale(path, claim.Claimants, ct));
                verdicts[path] = own ? null : ClaimedByAnother;
            }
            else
            {
                verdicts[path] = CheckOutput(path, probe, ct) == OutputCheck.Different ? NotTheSavedFile : null;
            }
        }
        foreach (var (path, why) in verdicts)
        {
            if (why is null) continue;
            outputs.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            _log.Warn(LogSource, $"\"{path}\" is left out of post-processing \"{job.Job.Name}\": {why}.");
        }
        bool dataGiven = false, dataLeftOut = false, par2Given = false;
        for (int k = 0; k < probes.Count; k++)
        {
            bool given = verdicts[probes[k].Path] is null;
            if (!data[k]) par2Given |= given;
            else if (given) dataGiven = true;
            else dataLeftOut = true;
        }
        return dataGiven || !dataLeftOut || !par2Given || plan.Request is { FailedFiles.Count: > 0 };
    }

    /// <summary>
    /// Sets the final status (or fetches recovery volumes). Returns the snapshot for JobFinished when the job finished.
    /// Files PAR2 made whole again are added to <paramref name="repaired"/> (first message-id, name) for the history.
    /// <paramref name="skipped"/>: the run was not started, as every data file of the job was left out of it.
    /// </summary>
    private DownloadJobSnapshot? ApplyCompletionLocked(JobState job, CompletionPlan plan, PostProcessResult? result,
        IReadOnlyDictionary<string, VerifiedFile>? identities, List<(string FirstId, string Name)> repaired, bool skipped)
    {
        if (result is not null) ApplyRunReportLocked(job, plan, result, identities, repaired);
        job.PostProcessing = false;
        job.CompletionQueued = false;
        ReleaseBusyLocked(job);
        if (job.Removed)
        {
            repaired.Clear(); // the history is not written for a job that left the queue
            return null;
        }
        if (job.Version != plan.Version || job.OpenFiles > 0)
        {
            // Files were added, retried or unpaused meanwhile: evaluate again when they are done.
            if (job.Job.Status is JobStatus.Verifying or JobStatus.Repairing or JobStatus.Extracting)
            {
                job.Job.Status = job.Job.Paused ? JobStatus.Paused : JobStatus.Queued;
                job.Job.Message = null;
            }
            TouchJobLocked(job);
            CheckJobCompleteLocked(job);
            return null;
        }

        int needed = 0, available = 0;
        if (result is { Outcome: PostProcessOutcome.NeedRecoveryBlocks })
        {
            needed = Math.Max(1, result.AdditionalBlocksNeeded);
            if (TryUnpauseRecoveryVolumesLocked(job, needed, result.VolumesToFetch, out available)) return null;
        }
        if (result is { Outcome: PostProcessOutcome.Success, VerifiedFiles: null } && plan.HasPar2 && plan.Request is { Verify: true, Repair: true })
        {
            // A post-processor that does not name the files it verified vouches for the job as a whole: its damaged files
            // were verified and repaired.
            MarkVerifiedFilesLocked(job, plan.Folder, null, null, repaired);
        }

        // The data files on their own: once PAR2 has verified the job's data, the state of its PAR2 files (a recovery
        // volume that lost an article, an index that could not be downloaded) is no problem of the job any more. Without
        // a verified file (no usable PAR2 file, or a set that describes none of the job's files) they still are.
        int completed = 0, damaged = 0, failed = 0, damagedData = 0, failedData = 0, notGiven = 0;
        foreach (var file in job.Files)
        {
            if (file.File.Paused || !file.Finalized) continue;
            bool data = !file.File.IsPar2;
            switch (file.File.Status)
            {
                case FileStatus.Completed:
                    completed++;
                    break;
                case FileStatus.Damaged:
                    damaged++;
                    if (data) damagedData++;
                    // Damaged without an output (finished before the app ended, not checked since): not in the request.
                    if (data && file.File.OutputPath is null) notGiven++;
                    break;
                default:
                    failed++;
                    if (data) failedData++;
                    break;
            }
        }

        JobStatus status;
        string? message;
        if (result is null)
        {
            if (completed + damaged == 0)
            {
                status = JobStatus.Failed;
                message = "No file could be downloaded";
            }
            else if (damaged + failed > 0)
            {
                status = JobStatus.CompletedWithWarnings;
                message = DescribeProblems(damaged, failed);
            }
            else
            {
                status = JobStatus.Completed;
                message = job.Job.PostProcessed ? job.Job.Message : null;
            }
            if (skipped) message = message is null ? NotPostProcessed : $"{NotPostProcessed}; {message}";
        }
        else
        {
            switch (result.Outcome)
            {
                case PostProcessOutcome.NeedRecoveryBlocks:
                    status = JobStatus.CompletedWithWarnings;
                    message = $"Not enough recovery blocks: need {needed}, have {available}";
                    break;
                case PostProcessOutcome.Success:
                {
                    // Damaged or failed files are fine only when PAR2 verified and repaired them: those named as verified
                    // are Completed by now; a post-processor that names none (also a run that found the job's PAR2 files
                    // gone) vouches for the whole job it was given: a damaged file without an output was not among it.
                    // With the data verified, damaged or missing PAR2 files do not count.
                    bool vouched = result.VerifiedFiles is null && plan.HasPar2 && plan.Request is { Verify: true, Repair: true } && notGiven == 0;
                    bool par2Checked = result.VerifiedFiles is { Count: > 0 };
                    int badDamaged = par2Checked ? damagedData : damaged;
                    int badFailed = par2Checked ? failedData : failed;
                    bool problems = badDamaged + badFailed > 0 && !vouched;
                    status = problems ? JobStatus.CompletedWithWarnings : JobStatus.Completed;
                    message = CleanMessage(result.Summary);
                    if (problems)
                    {
                        string details = DescribeProblems(badDamaged, badFailed);
                        message = message is null ? details : $"{message}; {details}";
                    }
                    break;
                }
                default:
                    status = completed + damaged > 0 ? JobStatus.CompletedWithWarnings : JobStatus.Failed;
                    message = CleanMessage(result.Summary) ?? "Post-processing failed";
                    break;
            }
        }

        var download = job.Job;
        download.Status = status;
        download.Message = message;
        download.PostProcessed = true;
        download.CompletedUtc = DateTime.UtcNow;
        TouchJobLocked(job);
        return SnapshotLocked(job);
    }

    /// <summary>
    /// Points the outputs of files post-processing moved (PAR2 restored their names, a repair replaced a copy) to their new
    /// paths. A file moved under the name of an archive extracted before is not that archive: it is extracted.
    /// </summary>
    private void FollowMovedFilesLocked(JobState job, IReadOnlyDictionary<string, string>? moved)
    {
        if (moved is not { Count: > 0 }) return;
        foreach (var file in job.Files)
        {
            if (file.File.OutputPath is not { } output) continue;
            if ((!moved.TryGetValue(output, out string? now) && (FullPathOrNull(output) is not { } full || !moved.TryGetValue(full, out now)))
                || string.IsNullOrWhiteSpace(now) || string.Equals(now, output, StringComparison.Ordinal))
            {
                continue;
            }
            file.File.OutputPath = now;
            ForgetExtractedLocked(job, now);
            TouchFileLocked(file);
        }
    }

    /// <summary>Remembers the archive files a run extracted (they are not extracted again when the job is post-processed again).</summary>
    private void RecordExtractedLocked(JobState job, IReadOnlyList<string>? extracted)
    {
        if (extracted is not { Count: > 0 }) return;
        var list = job.Job.ExtractedArchives ??= new List<string>();
        foreach (string? path in extracted)
        {
            if (string.IsNullOrWhiteSpace(path) || list.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            list.Add(path);
        }
        TouchJobLocked(job);
    }

    /// <summary>A file of the job is at <paramref name="path"/> now (finished, retried or moved there): an archive extracted there before is not it.</summary>
    private void ForgetExtractedLocked(JobState job, string path)
    {
        if (job.Job.ExtractedArchives is not { Count: > 0 } extracted) return;
        string? full = FullPathOrNull(path);
        int removed = extracted.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)
            || (full is not null && string.Equals(FullPathOrNull(p), full, StringComparison.OrdinalIgnoreCase)));
        if (removed > 0) TouchJobLocked(job);
    }

    /// <summary>
    /// Damaged or failed files whose data PAR2 verified (or rebuilt) are Completed now. With <paramref name="verified"/>
    /// null every damaged file counts as verified (a post-processor that vouches for the whole job). A file that could
    /// not be downloaded is rebuilt under its name when PAR2 knows that name, else (an obfuscated post: only the PAR2 files
    /// carry the real names) under a name of the PAR2 set: see <see cref="AdoptRebuiltFilesLocked"/>.
    /// </summary>
    private void MarkVerifiedFilesLocked(JobState job, string folder, IReadOnlyList<string>? verified,
        IReadOnlyDictionary<string, VerifiedFile>? identities, List<(string FirstId, string Name)> repaired)
    {
        HashSet<string>? whole = null;
        if (verified is not null)
        {
            whole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? path in verified)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                whole.Add(path);
                if (FullPathOrNull(path) is { } full) whole.Add(full);
            }
            if (whole.Count == 0) return;
        }
        List<FileState>? unmatched = null;
        foreach (var file in job.Files)
        {
            var download = file.File;
            if (download.Paused || !file.Finalized || download.Status is not (FileStatus.Damaged or FileStatus.Failed)) continue;
            string? path = download.OutputPath;
            if (whole is null)
            {
                if (download.Status != FileStatus.Damaged || path is null) continue;
            }
            else
            {
                // A file that could not be downloaded is where PAR2 rebuilds it: under its name in the job folder.
                bool lost = path is null && !download.IsPar2;
                if (lost) path = FullPathOrNull(Path.Combine(folder, FileNames.Sanitize(download.FileName, download.Id.ToString("N"))));
                if (path is null || !(whole.Contains(path) || (FullPathOrNull(path) is { } full && whole.Contains(full))))
                {
                    if (lost && download.Status == FileStatus.Failed) (unmatched ??= new List<FileState>()).Add(file);
                    continue;
                }
            }
            MarkRebuiltLocked(file, path, repaired, "verified by PAR2", IdentityOf(identities, path));
        }
        if (unmatched is not null && verified is not null) AdoptRebuiltFilesLocked(job, unmatched, verified, identities, repaired);
    }

    /// <summary>
    /// The file holds what PAR2 verified: Completed at <paramref name="path"/>. With <paramref name="identity"/> its
    /// length and CRC are recorded as the file's size and CRC: they recognise its data from now on (see ProbeOf), also
    /// when no downloaded part is in it.
    /// </summary>
    private void MarkRebuiltLocked(FileState file, string path, List<(string FirstId, string Name)> repaired, string how, VerifiedFile? identity)
    {
        var download = file.File;
        download.Status = FileStatus.Completed;
        download.Error = null;
        download.OutputPath = path;
        if (identity is { } data)
        {
            download.FileSize = data.Length;
            if (data.Crc is { } crc) download.FileCrc = crc;
        }
        TouchFileLocked(file);
        if (file.Segments.Count > 0) repaired.Add((file.Segments[0].MessageId, Path.GetFileName(path)));
        _log.Info(LogSource, $"\"{Path.GetFileName(path)}\": Completed ({how})");
    }

    private static VerifiedFile? IdentityOf(IReadOnlyDictionary<string, VerifiedFile>? identities, string path) =>
        identities is not null && FullPathOrNull(path) is { } full && identities.TryGetValue(full, out var identity) ? identity : null;

    /// <summary>
    /// Files that could not be downloaded and whose names PAR2 does not know (an obfuscated post: the PAR2 files carry the
    /// real names) were rebuilt under the PAR2 names: a verified file that no file of the job has as its output is one of
    /// them. Each takes the one whose length fits its size best (its articles are a little larger than its data: yEnc
    /// escapes and line ends, headers; exactly the declared size when it is known); a file that fits none stays Failed.
    /// When a file left without one fits the same rebuilt file about as well (or a rebuilt file left over fits the same
    /// file), which is which cannot be told (equal-sized volumes of two sets, of which PAR2 rebuilt one): both stay Failed.
    /// </summary>
    private void AdoptRebuiltFilesLocked(JobState job, List<FileState> unmatched, IReadOnlyList<string> verified,
        IReadOnlyDictionary<string, VerifiedFile>? identities, List<(string FirstId, string Name)> repaired)
    {
        if (identities is null) return;
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in job.Files)
        {
            if (file.File.OutputPath is not { } output) continue;
            claimed.Add(output);
            if (FullPathOrNull(output) is { } full) claimed.Add(full);
        }
        var free = new List<(string Path, long Length)>();
        foreach (string? path in verified)
        {
            if (string.IsNullOrWhiteSpace(path) || FullPathOrNull(path) is not { } full || claimed.Contains(path) || claimed.Contains(full)) continue;
            if (DownloadFile.IsPar2VolumeName(full) || full.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)) continue;
            if (!identities.TryGetValue(full, out var identity) || free.Exists(f => string.Equals(f.Path, full, StringComparison.OrdinalIgnoreCase))) continue;
            free.Add((full, identity.Length));
        }
        if (free.Count == 0) return;

        var distances = new double?[unmatched.Count, free.Count];
        var pairs = new List<(int File, int Path, double Distance)>();
        for (int i = 0; i < unmatched.Count; i++)
        {
            for (int j = 0; j < free.Count; j++)
            {
                if (RebuiltSizeDistance(unmatched[i].File, free[j].Length, unmatched.Count == 1 && free.Count == 1) is { } distance)
                {
                    distances[i, j] = distance;
                    pairs.Add((i, j, distance));
                }
            }
        }
        pairs.Sort((a, b) => a.Distance != b.Distance ? a.Distance.CompareTo(b.Distance) : a.File != b.File ? a.File.CompareTo(b.File) : a.Path.CompareTo(b.Path));
        var fileTaken = new bool[unmatched.Count];
        var pathTaken = new bool[free.Count];
        var matched = new List<(int File, int Path, double Distance)>();
        foreach (var pair in pairs)
        {
            if (fileTaken[pair.File] || pathTaken[pair.Path]) continue;
            fileTaken[pair.File] = pathTaken[pair.Path] = true;
            matched.Add(pair);
        }
        // A refused pair leaves its file and its rebuilt file without a partner, which can make another pair ambiguous.
        int refused;
        while ((refused = matched.FindIndex(IsAmbiguous)) >= 0)
        {
            fileTaken[matched[refused].File] = pathTaken[matched[refused].Path] = false;
            matched.RemoveAt(refused);
        }
        foreach (var (i, j, _) in matched) MarkRebuiltLocked(unmatched[i], free[j].Path, repaired, "rebuilt by PAR2", identities[free[j].Path]);

        bool IsAmbiguous((int File, int Path, double Distance) pair)
        {
            for (int k = 0; k < unmatched.Count; k++)
            {
                if (!fileTaken[k] && distances[k, pair.Path] < pair.Distance + RebuiltFitMargin) return true;
            }
            for (int k = 0; k < free.Count; k++)
            {
                if (!pathTaken[k] && distances[pair.File, k] < pair.Distance + RebuiltFitMargin) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// How far the length of a rebuilt file is from what a file that could not be downloaded should have (0 is a perfect
    /// fit); null when it cannot be that file. Without a size to go by it fits only when it is the only choice.
    /// </summary>
    private static double? RebuiltSizeDistance(DownloadFile file, long length, bool onlyChoice)
    {
        if (length < 0) return null;
        if (file.FileSize > 0) return length == file.FileSize ? 0 : null;
        long encoded = file.TotalBytes;
        if (encoded <= 0) return onlyChoice ? 1 : null;
        // Data is never larger than its encoding (a little slack for sizes that were given as data sizes); UU encoding
        // and the headers of small articles make the encoding up to about twice the data (more for tiny files, which
        // only the only choice may be).
        if (length > encoded + encoded / 50 + 64 || (!onlyChoice && length < encoded / 2 - 4096)) return null;
        return Math.Abs(encoded * 0.97 - length) / encoded;
    }

    /// <summary>
    /// What identifies the existing files PAR2 vouched for, by full path, read right after the run outside the lock: the
    /// length (a file rebuilt under a name the queue does not know is matched with the file that could not be downloaded
    /// by it), and the CRC of the content of those the queue may now take as made whole (see MarkRebuiltLocked): not the
    /// output of a file that is Completed already, not a PAR2 file. A run that was stopped leaves the CRCs out.
    /// </summary>
    private Dictionary<string, VerifiedFile>? IdentifyVerifiedFiles(JobState job, PostProcessResult? result, CancellationToken ct)
    {
        if (result?.VerifiedFiles is not { Count: > 0 } verified) return null;
        var whole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            foreach (var file in job.Files)
            {
                if (file.File.Status != FileStatus.Completed || file.File.OutputPath is not { } output) continue;
                if (result.MovedFiles is { } moved && moved.TryGetValue(output, out string? now) && !string.IsNullOrWhiteSpace(now)) output = now;
                if (FullPathOrNull(output) is { } full) whole.Add(full);
            }
        }
        var identities = new Dictionary<string, VerifiedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (string? path in verified)
        {
            if (string.IsNullOrWhiteSpace(path) || FullPathOrNull(path) is not { } full || identities.ContainsKey(full)) continue;
            long length = -1;
            uint? crc = null;
            try
            {
                using var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                length = RandomAccess.GetLength(handle);
                if (!whole.Contains(full) && !full.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)) crc = ComputeCrc(handle, length, ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
            if (length >= 0) identities[full] = new VerifiedFile(length, crc);
        }
        return identities;
    }

    private static string? FullPathOrNull(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string DescribeProblems(int damaged, int failed)
    {
        var parts = new List<string>(2);
        if (damaged > 0) parts.Add($"{damaged} damaged file(s)");
        if (failed > 0) parts.Add($"{failed} file(s) could not be downloaded");
        return string.Join(", ", parts);
    }

    /// <summary>
    /// Unpauses the held-back PAR2 volumes post-processing named (<paramref name="named"/>: each set's own volumes), else
    /// the cheapest combination that supplies <paramref name="needed"/> recovery blocks. False (with the blocks that are
    /// available) when the held-back volumes are not enough.
    /// </summary>
    private bool TryUnpauseRecoveryVolumesLocked(JobState job, int needed, IReadOnlyList<string>? named, out int available)
    {
        var held = new List<FileState>();
        var volumes = new List<(int Blocks, long Bytes)>();
        available = 0;
        foreach (var file in job.Files)
        {
            if (!file.File.Paused || !file.File.IsPar2Volume || file.Finalized) continue;
            int blocks = Math.Max(0, PostProcessor.RecoveryBlocksFromName(file.File.FileName));
            held.Add(file);
            volumes.Add((blocks, file.TotalBytes));
            available = (int)Math.Min(int.MaxValue, (long)available + blocks);
        }
        var choice = named is { Count: > 0 } ? ChooseNamedVolumes(held, named) : null;
        choice ??= ChooseRecoveryVolumes(volumes, needed);
        if (choice is null || choice.Length == 0) return false;

        int chosenBlocks = 0;
        foreach (int index in choice)
        {
            var file = held[index];
            chosenBlocks += volumes[index].Blocks;
            file.File.Paused = false;
            if (file.File.Status == FileStatus.Skipped) file.File.Status = FileStatus.Queued;
            job.OpenFiles++;
            TouchFileLocked(file);
            ReactivateFileLocked(file);
        }
        job.Version++;
        job.Job.Status = job.Job.Paused ? JobStatus.Paused : JobStatus.Queued;
        job.Job.Message = string.Create(CultureInfo.InvariantCulture,
            $"Downloading {choice.Length} PAR2 volume(s) with {chosenBlocks} recovery block(s) (need {needed})");
        TouchJobLocked(job);
        SignalWorkLocked();
        _log.Info(LogSource, $"\"{job.Job.Name}\": {job.Job.Message}");
        return true;
    }

    /// <summary>The held-back volumes (by index) with the names post-processing gave (each name as often as given); null when none is held back.</summary>
    private static int[]? ChooseNamedVolumes(List<FileState> held, IReadOnlyList<string> names)
    {
        var wanted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string? name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            wanted[name] = wanted.GetValueOrDefault(name) + 1;
        }
        var chosen = new List<int>();
        for (int i = 0; i < held.Count; i++)
        {
            string name = held[i].File.FileName;
            if (!wanted.TryGetValue(name, out int count) || count == 0) continue;
            wanted[name] = count - 1;
            chosen.Add(i);
        }
        return chosen.Count > 0 ? chosen.ToArray() : null;
    }

    /// <summary>
    /// Picks volumes (by index) with the fewest total bytes whose blocks add up to at least <paramref name="needed"/>;
    /// ties prefer exact fits, then fewer volumes. Null when all volumes together are not enough. Exhaustive for a few
    /// volumes, dynamic programming for more, greedy for very large inputs.
    /// </summary>
    internal static int[]? ChooseRecoveryVolumes(IReadOnlyList<(int Blocks, long Bytes)> volumes, int needed)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        if (needed <= 0) return Array.Empty<int>();
        var candidates = new List<int>();
        long totalBlocks = 0;
        for (int i = 0; i < volumes.Count; i++)
        {
            if (volumes[i].Blocks <= 0) continue;
            candidates.Add(i);
            totalBlocks += volumes[i].Blocks;
        }
        if (totalBlocks < needed) return null;

        int n = candidates.Count;
        if (n <= 16) return ChooseExhaustive(volumes, candidates, needed);
        if ((long)n * (needed + 1) <= 1_000_000) return ChooseByDynamicProgramming(volumes, candidates, needed);
        return ChooseGreedy(volumes, candidates, needed);
    }

    private static int[] ChooseExhaustive(IReadOnlyList<(int Blocks, long Bytes)> volumes, List<int> candidates, int needed)
    {
        int n = candidates.Count;
        int bestMask = 0;
        long bestBytes = long.MaxValue, bestOver = long.MaxValue;
        int bestCount = int.MaxValue;
        for (int mask = 1; mask < 1 << n; mask++)
        {
            long blocks = 0, bytes = 0;
            for (int i = 0; i < n; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                var v = volumes[candidates[i]];
                blocks += v.Blocks;
                bytes += Math.Max(0, v.Bytes);
            }
            if (blocks < needed) continue;
            long over = blocks - needed;
            int count = System.Numerics.BitOperations.PopCount((uint)mask);
            if (bytes < bestBytes || (bytes == bestBytes && (over < bestOver || (over == bestOver && count < bestCount))))
            {
                bestMask = mask;
                bestBytes = bytes;
                bestOver = over;
                bestCount = count;
            }
        }
        var result = new List<int>();
        for (int i = 0; i < n; i++)
        {
            if ((bestMask & (1 << i)) != 0) result.Add(candidates[i]);
        }
        return result.ToArray();
    }

    /// <summary>0/1 knapsack over blocks (capped at <paramref name="needed"/>) minimizing bytes, then the block overshoot.</summary>
    private static int[] ChooseByDynamicProgramming(IReadOnlyList<(int Blocks, long Bytes)> volumes, List<int> candidates, int needed)
    {
        int n = candidates.Count;
        int width = needed + 1;
        const long Unreachable = long.MaxValue;
        // cost[b]: fewest bytes reaching exactly b blocks (b == needed means "needed or more"); over[b]: blocks beyond needed.
        var cost = new long[width];
        var over = new long[width];
        Array.Fill(cost, Unreachable);
        cost[0] = 0;
        var parent = new int[n * width]; // previous block count + 1 when item i improved state b (0 = not taken)
        for (int i = 0; i < n; i++)
        {
            var (blocks, rawBytes) = volumes[candidates[i]];
            long bytes = Math.Max(0, rawBytes);
            for (int b = needed; b >= 0; b--)
            {
                if (cost[b] == Unreachable) continue;
                long reach = (long)b + blocks;
                int next = (int)Math.Min(needed, reach);
                long nextCost = cost[b] + bytes;
                long nextOver = reach > needed ? over[b] + (reach - needed) : 0;
                if (next == b) continue;
                if (nextCost < cost[next] || (nextCost == cost[next] && nextOver < over[next]))
                {
                    cost[next] = nextCost;
                    over[next] = nextOver;
                    parent[(i * width) + next] = b + 1;
                }
            }
        }

        // Walk back: the last item that improved a state is the one the final value came from.
        var chosen = new List<int>();
        int state = needed;
        for (int i = n - 1; i >= 0 && state > 0; i--)
        {
            int from = parent[(i * width) + state];
            if (from == 0) continue;
            chosen.Add(candidates[i]);
            state = from - 1;
        }
        if (state != 0) return ChooseGreedy(volumes, candidates, needed);
        chosen.Reverse();
        return chosen.ToArray();
    }

    private static int[] ChooseGreedy(IReadOnlyList<(int Blocks, long Bytes)> volumes, List<int> candidates, int needed)
    {
        // Cheapest bytes per block first, then drop volumes that turned out unnecessary (largest first).
        var order = candidates.OrderBy(i => (double)Math.Max(0, volumes[i].Bytes) / volumes[i].Blocks).ThenBy(i => volumes[i].Bytes).ToList();
        var chosen = new List<int>();
        long blocks = 0;
        foreach (int i in order)
        {
            if (blocks >= needed) break;
            chosen.Add(i);
            blocks += volumes[i].Blocks;
        }
        foreach (int i in chosen.OrderByDescending(i => volumes[i].Bytes).ToList())
        {
            if (blocks - volumes[i].Blocks >= needed)
            {
                chosen.Remove(i);
                blocks -= volumes[i].Blocks;
            }
        }
        chosen.Sort();
        return chosen.ToArray();
    }

    private void OnPostProcessStatus(JobState job, int version, string? text)
    {
        string? message = CleanMessage(text);
        if (message is null) return;
        lock (_lock)
        {
            if (job.Removed || !job.PostProcessing || job.Version != version) return;
            job.Job.Message = message;
            if (StatusFromText(message) is JobStatus status) job.Job.Status = status;
            TouchJobLocked(job);
        }
        NotifyChanged();
    }

    private static JobStatus? StatusFromText(string text)
    {
        if (text.StartsWith("Verifying", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Reading", StringComparison.OrdinalIgnoreCase))
        {
            return JobStatus.Verifying;
        }
        if (text.StartsWith("Repairing", StringComparison.OrdinalIgnoreCase)) return JobStatus.Repairing;
        if (text.StartsWith("Extracting", StringComparison.OrdinalIgnoreCase)) return JobStatus.Extracting;
        return null;
    }

    /// <summary>One line without control characters, at most 500 characters; null when empty.</summary>
    private static string? CleanMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var span = text.AsSpan().Trim();
        if (span.Length > MaxMessageLength) span = span[..MaxMessageLength];
        return string.Create(span.Length, span.ToString(), static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++) dst[i] = char.IsControl(src[i]) ? ' ' : src[i];
        });
    }
}
