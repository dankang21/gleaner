using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.Download;

/// <summary>How a file's decoded parts are assembled.</summary>
internal enum AssemblyMode : byte
{
    /// <summary>Not decided yet (nothing written).</summary>
    Unknown,
    /// <summary>yEnc parts written at their offset into the pre-sized "_incomplete\&lt;id&gt;.part".</summary>
    Offset,
    /// <summary>Each decoded segment in "_incomplete\&lt;id&gt;\&lt;index&gt;.seg", concatenated at the end.</summary>
    Spool,
}

/// <summary>What the first segment of a file turned out to be (decides headerless UU decoding of later segments).</summary>
internal enum FirstPartKind : byte
{
    /// <summary>The first segment has not finished yet.</summary>
    Unknown,
    YEnc,
    UU,
    /// <summary>The first segment finished without data (missing) or its kind is not known after a restart.</summary>
    None,
}

internal enum AutoPauseKind : byte
{
    None,
    LowDisk,
    DiskFull,
    WriteError,
}

/// <summary>A segment of a file, by index into <see cref="DownloadFile.Segments"/>.</summary>
internal readonly record struct SegRef(FileState File, int Index);

/// <summary>Runtime state of a queued job. Guarded by the manager lock unless noted.</summary>
internal sealed class JobState
{
    public JobState(DownloadJob job) => Job = job;

    public DownloadJob Job { get; }

    /// <summary>Parallel to Job.Files.</summary>
    public List<FileState> Files { get; } = new();

    /// <summary>PAR2 index files (downloaded first).</summary>
    public List<FileState> IndexFiles { get; } = new();

    /// <summary>Cancels the job's in-flight work (linked to the manager's run token; recreated by Start).</summary>
    public CancellationTokenSource? Cts { get; set; }

    public bool Removed { get; set; }

    /// <summary>In-flight segments, running finalizations, restores and post-processing of this job.</summary>
    public int Busy { get; set; }

    /// <summary>Files that are neither held back (paused) nor finalized: the job is complete when this is zero.</summary>
    public int OpenFiles { get; set; }

    /// <summary>Completed when <see cref="Busy"/> drops to zero after removal.</summary>
    public TaskCompletionSource? Drained { get; set; }

    /// <summary>Next file for the "first segment of every file" pass.</summary>
    public int FirstPassCursor { get; set; }

    /// <summary>Next file for the "remaining segments in file order" pass.</summary>
    public int RestCursor { get; set; }

    /// <summary>Segments returned to Pending (errors, fill servers), per server that may take them. Lazily validated.</summary>
    public Dictionary<ServerSlot, Queue<SegRef>>? Queues { get; set; }

    /// <summary>Completion (and post-processing) is scheduled or running.</summary>
    public bool CompletionQueued { get; set; }

    public bool PostProcessing { get; set; }

    /// <summary>
    /// The stored queue showed a post-processing run of the job going on when the app ended: before the next run, the
    /// outputs it moved without reporting it are found again (FollowLostOutputs). Not stored.
    /// </summary>
    public bool RunInterrupted { get; set; }

    /// <summary>Bumped when files are added, retried or unpaused: a post-processing result of an older version is stale.</summary>
    public int Version { get; set; }

    // Persistence: cached deep copy, rebuilt only when something changed.
    public bool CopyDirty { get; set; } = true;
    public DownloadJob? SavedCopy { get; set; }

    /// <summary>The <see cref="SavedCopy"/> the last successful save wrote (null: not written by this manager yet).</summary>
    public DownloadJob? PersistedCopy { get; set; }

    /// <summary>
    /// A segment of the job waits for a primary server whose login is rejected (no other server may provide it).
    /// Recomputed by RebuildRoutingLocked.
    /// </summary>
    public bool WaitsForLogin { get; set; }

    /// <summary>The job's folder as the manager's folder index has it while the job is in the queue (null: not indexed).</summary>
    public string? FolderKey { get; set; }

    /// <summary>
    /// The job's folder is Gleaner's program folder or a folder above it: nothing is written there, and nothing reopens the
    /// job (RefuseProgramFolderLocked). Not stored: decided again when the queue is loaded.
    /// </summary>
    public bool InProgramFolder { get; set; }

    public bool IsFinished => Job.Status is JobStatus.Completed or JobStatus.CompletedWithWarnings or JobStatus.Failed;
}

/// <summary>Runtime state of a file. Guarded by the manager lock, except the assembly fields (guarded by <see cref="IoGate"/>).</summary>
internal sealed class FileState
{
    private bool[]? _inFlight;

    public FileState(JobState job, DownloadFile file)
    {
        Job = job;
        File = file;
        IsIndex = file.IsPar2 && !file.IsPar2Volume;
        var numbers = new HashSet<int>();
        bool unique = true;
        foreach (var segment in file.Segments)
        {
            if (!numbers.Add(segment.Number))
            {
                unique = false;
                break;
            }
        }
        NumbersUnique = unique;
        Recount();
    }

    public JobState Job { get; }

    public DownloadFile File { get; }

    public List<DownloadSegment> Segments => File.Segments;

    public bool IsIndex { get; }

    /// <summary>Segment numbers are distinct, so spool files can be named after them.</summary>
    public bool NumbersUnique { get; }

    /// <summary>Sum of the encoded sizes of all segments.</summary>
    public long TotalBytes { get; private set; }

    /// <summary>Encoded bytes of segments in a final state (Done, Missing, Failed).</summary>
    public long FinishedBytes { get; set; }

    /// <summary>Segments in state Pending (in-flight ones included).</summary>
    public int Pending { get; set; }

    public int Done { get; set; }

    /// <summary>Segments in state Missing or Failed.</summary>
    public int Missing { get; set; }

    public int InFlightCount { get; private set; }

    /// <summary>Next segment for the fresh-segment pass (segments behind it were handed out or skipped).</summary>
    public int Cursor { get; set; }

    public bool FirstPassDone { get; set; }

    public FirstPartKind FirstKind { get; set; }

    /// <summary>Later segments that decoded to nothing before the first segment was known (possible UU continuations).</summary>
    public HashSet<int>? Deferred { get; set; }

    /// <summary>
    /// Segments kept despite CRC/size errors. Stored in the queue as a flag in <see cref="DownloadSegment.Attempts"/> of a
    /// Done segment (see <see cref="DownloadManager.KeptWithErrorsMark"/>), so they survive a restart.
    /// </summary>
    public HashSet<int>? ErrorSegments { get; set; }

    /// <summary>Some data was kept despite errors: the file can only end Damaged.</summary>
    public bool HadErrors { get; set; }

    /// <summary>
    /// A queue stored by an older version says data was kept despite errors, but not which segments (they cannot be
    /// retried).
    /// </summary>
    public bool ErrorsFromLoad { get; set; }

    /// <summary>The name came from a decoded part (yEnc/UU) and is not replaced again.</summary>
    public bool NameLearned { get; set; }

    public bool Finalizing { get; set; }

    /// <summary>Finalization failed (e.g. the folder is not writable); retried on Resume.</summary>
    public bool NeedsFinalize { get; set; }

    /// <summary>
    /// RetryJob reopened the finished file: its downloaded data must be taken back from the output before it can
    /// download. Persisted implicitly: a file that is not finished but still has an OutputPath.
    /// </summary>
    public bool NeedsRestore { get; set; }

    /// <summary>The restore is scheduled or running.</summary>
    public bool Restoring { get; set; }

    /// <summary>Status the file returns to when its output cannot be taken back (e.g. it is open in another program).</summary>
    public FileStatus RestoreFrom { get; set; } = FileStatus.Damaged;

    /// <summary>
    /// The file has neither an output nor partial data, but downloaded parts or a new file under its name in the job
    /// folder: the app may have ended right after the file was moved there, before the queue was saved (the stored queue
    /// may also lack its last parts, or all of them). The restore looks for the file there (with
    /// <see cref="NeedsRestore"/>; a retry looks again when it could not be checked then). Not stored: the next start
    /// finds the same state again.
    /// </summary>
    public bool UnrecordedOutput { get; set; }

    /// <summary>
    /// The restore of an <see cref="UnrecordedOutput"/> was asked for by a retry: an output found whole is taken back like
    /// a recorded one when segments are to be fetched again (missing, or kept with errors). Not stored.
    /// </summary>
    public bool UnrecordedRetry { get; set; }

    /// <summary>
    /// The file in the job folder that the restore found holding every downloaded part of a file finished before the app
    /// ended (without one: under its name, with its length): finalization checks it where it is (a program may have it
    /// open) instead of assembling the file again. It is never changed (see <see cref="InPlacePending"/>).
    /// </summary>
    public string? InPlaceOutput { get; set; }

    /// <summary>
    /// Segments kept with errors that a retry fetches again, with their old data: when no server has a better copy
    /// they are Done (with errors) again instead of Missing, so a retry never makes the file worse.
    /// </summary>
    public Dictionary<int, SegmentFallback>? Fallbacks { get; set; }

    /// <summary>Bumped when the file is reset; in-flight results of an older epoch are discarded.</summary>
    public int Epoch { get; set; }

    /// <summary>
    /// The partial data was taken back from the file's finished output by RetryJob: the user had that file, so removing
    /// the job without deleting files puts the data back into the job folder. Stored in the queue as a flag in
    /// <see cref="DownloadSegment.Attempts"/> of its Done segments (see <see cref="DownloadManager.FromOutputMark"/>).
    /// </summary>
    public bool FromOutput { get; set; }

    /// <summary>
    /// Segments were already Done in the stored queue: their data may not have reached the disk before the app ended
    /// (power loss), so finalization checks every part against its recorded CRC first.
    /// </summary>
    public bool VerifyParts { get; set; }

    /// <summary>Parts the file has according to its yEnc headers (=ybegin total=), 0 when unknown. Not stored.</summary>
    public int PartsTotal { get; set; }

    public bool Finalized => File.Status is FileStatus.Completed or FileStatus.Damaged or FileStatus.Failed;

    /// <summary>Can hand out segments now.</summary>
    public bool Available => !File.Paused && !Finalized && !Finalizing && !NeedsRestore;

    // ---- assembly (guarded by IoGate) ----

    public object IoGate { get; } = new();

    public AssemblyMode Mode { get; set; }

    /// <summary>Length the .part file was sized to (offset mode).</summary>
    public long AssemblySize { get; set; }

    public SafeFileHandle? Handle { get; set; }

    public int ActiveWrites { get; set; }

    /// <summary>The handle is closed by the last writer (a close was requested while writes were running).</summary>
    public bool CloseRequested { get; set; }

    /// <summary>Data was written through <see cref="Handle"/> since it was last flushed to disk (before a queue save).</summary>
    public bool Unflushed { get; set; }

    /// <summary>The spool folder has been created (spool mode).</summary>
    public bool SpoolReady { get; set; }

    /// <summary>The mode was just chosen: the .part file is created afresh (a leftover never fills the holes).</summary>
    public bool FreshPart { get; set; }

    /// <summary>
    /// The segments that were still pending (by index) when the restore found <see cref="InPlaceOutput"/>: they are
    /// downloaded only to be compared with that file at finalization, and nothing is written. Null when none was.
    /// </summary>
    public bool[]? InPlacePending { get; set; }

    // ---- persistence ----

    public bool CopyDirty { get; set; } = true;
    public DownloadFile? SavedCopy { get; set; }

    public bool IsInFlight(int index) => _inFlight is { } a && (uint)index < (uint)a.Length && a[index];

    public void SetInFlight(int index, bool value)
    {
        var a = _inFlight ??= new bool[Segments.Count];
        if (a.Length < Segments.Count)
        {
            Array.Resize(ref a, Segments.Count);
            _inFlight = a;
        }
        if (a[index] == value) return;
        a[index] = value;
        InFlightCount += value ? 1 : -1;
    }

    public bool IsDeferred(int index) => Deferred is { } d && d.Contains(index);

    /// <summary>Recomputes the counters from the segment states.</summary>
    public void Recount()
    {
        long total = 0, finished = 0;
        int pending = 0, done = 0, missing = 0;
        foreach (var s in Segments)
        {
            total += s.Bytes;
            switch (s.State)
            {
                case SegmentState.Pending:
                    pending++;
                    break;
                case SegmentState.Done:
                    done++;
                    finished += s.Bytes;
                    break;
                default:
                    missing++;
                    finished += s.Bytes;
                    break;
            }
        }
        TotalBytes = total;
        FinishedBytes = finished;
        Pending = pending;
        Done = done;
        Missing = missing;
    }

    public override string ToString() => File.FileName;
}

/// <summary>A configured server as seen by the download manager. Guarded by the manager lock.</summary>
internal sealed class ServerSlot
{
    public ServerSlot(ServerConfig config) => Config = config;

    /// <summary>Private copy of the settings.</summary>
    public ServerConfig Config { get; set; }

    public Guid Id => Config.Id;

    public int Priority => Config.Priority;

    public string Name => Config.DisplayName;

    /// <summary>Position in the settings list (tie-breaker for equal priorities).</summary>
    public int Order { get; set; }

    /// <summary>Enabled and present in the settings.</summary>
    public bool Active { get; set; }

    public NntpConnectionPool? Pool { get; set; }

    public List<WorkerHandle> Workers { get; } = new();

    /// <summary>Consecutive failures (back-off exponent); reset by a successful exchange. Interlocked.</summary>
    public int FailureStreak;

    /// <summary>
    /// Clock ticks (<see cref="DownloadTuning.Clock"/>) of the last warning about a transient failure of the server, or
    /// null before the first; see <see cref="DownloadTuning.TransientWarningInterval"/>.
    /// </summary>
    public long? TransientWarnedAt { get; set; }

    /// <summary>Transient failures logged at Debug level only since the last warning.</summary>
    public int TransientQuieted { get; set; }

    /// <summary>Monotonic ticks until which the workers rest after a rejected login.</summary>
    public long AuthPausedUntil { get; set; }

    public bool AuthErrorLogged { get; set; }

    /// <summary>
    /// The last login was rejected: the server takes no segments (other servers stand in) until a login works again or
    /// its credentials change.
    /// </summary>
    public bool AuthBlocked { get; set; }

    /// <summary>Consecutive rejected logins (the pause before the next try doubles with each).</summary>
    public int AuthFailures { get; set; }

    /// <summary>One worker is trying to log in after the pause; the others wait for its result.</summary>
    public bool AuthProbing { get; set; }

    /// <summary>Bumped when the credentials change: login results of an older epoch are ignored.</summary>
    public int AuthEpoch { get; set; }

    public override string ToString() => Name;
}

/// <summary>One worker loop of a server.</summary>
internal sealed class WorkerHandle
{
    public WorkerHandle(CancellationTokenSource cts) => Cts = cts;

    public CancellationTokenSource Cts { get; }

    public Task? Task { get; set; }
}

/// <summary>A segment handed to a worker.</summary>
internal sealed class SegmentWork
{
    public required JobState Job { get; init; }
    public required FileState File { get; init; }
    public required int Index { get; init; }
    public required DownloadSegment Segment { get; init; }
    public required ServerSlot Server { get; init; }
    public required int Epoch { get; init; }
    public required bool AllowHeaderlessUU { get; init; }
    public required CancellationToken Token { get; init; }

    /// <summary><see cref="ServerSlot.AuthEpoch"/> when the segment was handed out.</summary>
    public int AuthEpoch { get; init; }
}

/// <summary>What happened to a segment on a server.</summary>
internal enum SegmentOutcome
{
    /// <summary>Decoded and stored.</summary>
    Done,
    /// <summary>430/423 or nothing decodable: try the next server.</summary>
    NotFound,
    /// <summary>
    /// CRC/size problem while another server may have a good copy. The damaged data is stored when it could be placed
    /// (<see cref="DoneInfo.Written"/>): it is kept in reserve in case no other server has a better copy.
    /// </summary>
    Corrupt,
    /// <summary>Network/protocol error: retry (counts an attempt).</summary>
    Transient,
    /// <summary>Back to Pending without counting an attempt (cancelled, login rejected, write error).</summary>
    Requeue,
    /// <summary>Nothing decodable before the first segment's encoding is known: wait for it (possible UU continuation).</summary>
    Deferred,
    /// <summary>The data cannot be placed and no other server is left: the segment fails.</summary>
    Failed,
}

/// <summary>Where the data of a segment kept with errors lies (as recorded when it was Done), for <see cref="FileState.Fallbacks"/>.</summary>
internal readonly record struct SegmentFallback(long Offset, int Size, uint Crc, BodyEncoding Encoding);

/// <summary>Decoded metadata needed when a segment is marked Done (the data itself is already written).</summary>
/// <param name="Total">Parts of the file according to the yEnc header (=ybegin total=), 0 when unknown.</param>
internal readonly record struct DoneInfo(
    long Offset,
    int Size,
    uint Crc,
    string? FileName,
    long FileSize,
    uint? FileCrc,
    BodyEncoding Encoding,
    bool HadErrors,
    int Total = 0)
{
    /// <summary>Data was written (a decoded part always has an encoding; <c>default</c> has none).</summary>
    public bool Written => Encoding != BodyEncoding.None;
}
