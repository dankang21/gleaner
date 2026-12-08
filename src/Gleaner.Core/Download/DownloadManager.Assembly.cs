using System.Buffers;
using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.Download;

// Writing decoded parts and turning finished downloads into files. File I/O happens outside the manager lock;
// per-file assembly state is guarded by FileState.IoGate (lock order: manager lock before IoGate, never the reverse).
public sealed partial class DownloadManager
{
    /// <summary>Files declaring more than this are never pre-allocated.</summary>
    private const long MaxPreallocatedSize = 1L << 40; // 1 TiB
    private const long FreeSpaceReserve = 1L << 30; // 1 GiB
    private const int CopyBufferSize = 1024 * 1024;

    /// <param name="Length">Bytes written (a part longer than its declared range is cut to it).</param>
    private readonly record struct Placement(bool Placed, long Offset, int Length);

    private readonly record struct FilePaths(string Incomplete, string Part, string Spool);

    private static FilePaths PathsFor(string jobFolder, Guid fileId)
    {
        string incomplete = Path.Combine(jobFolder, IncompleteFolderName);
        string id = fileId.ToString("D");
        return new FilePaths(incomplete, Path.Combine(incomplete, id + ".part"), Path.Combine(incomplete, id));
    }

    private static string SpoolFileName(bool numbersUnique, int number, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{(numbersUnique ? number : index)}.seg");

    /// <summary>
    /// Writes a decoded part: at its offset into the pre-sized .part file (yEnc with part offsets, or a single-part
    /// file), else into its own spool file. Returns Placed = false when the part does not fit an offset-mode file.
    /// The returned offset is recorded as DecodedOffset: -1 for spool files, whose data is joined in segment order and
    /// so does not end up at its yEnc offset (the stored queue thereby also tells which mode a file used). A part that
    /// decodes to more bytes than its =ypart range declares is cut to that range in an offset-mode file, so it never
    /// overwrites the part after it. A part of a file finished in place (<see cref="FileState.InPlacePending"/>) is only
    /// placed, not written: it is compared with that file at finalization.
    /// </summary>
    private Placement WritePart(SegmentWork work, DecodedPart part, ReadOnlySpan<byte> data, int segmentCount)
    {
        var file = work.File;
        var paths = PathsFor(work.Job.Job.Folder, file.File.Id);
        SafeFileHandle? handle = null;
        long offset = part.Offset;
        bool compareOnly;
        lock (file.IoGate)
        {
            if (file.Mode == AssemblyMode.Unknown) ChooseModeLocked(file, part, paths, segmentCount, work.Job.Job.Folder);
            compareOnly = file.InPlacePending is not null;
            if (file.Mode == AssemblyMode.Offset)
            {
                if (part.Part > 0 && part.DeclaredSize >= 0 && data.Length > part.DeclaredSize) data = data[..(int)part.DeclaredSize];
                long size = file.AssemblySize;
                if (offset < 0 || (part.FileSize > 0 && part.FileSize != size) || data.Length > size || offset > size - data.Length)
                {
                    return new Placement(false, -1, 0);
                }
                if (compareOnly) return new Placement(true, offset, data.Length);
                handle = AcquireHandleLocked(file, paths);
            }
        }
        if (compareOnly) return new Placement(true, -1, data.Length);

        if (handle is not null)
        {
            try
            {
                RandomAccess.Write(handle, data, offset);
            }
            finally
            {
                ReleaseHandle(file, wrote: true);
            }
            return new Placement(true, offset, data.Length);
        }

        WriteSpoolFile(file, paths, SpoolFileName(file.NumbersUnique, work.Segment.Number, work.Index), data);
        return new Placement(true, -1, data.Length);
    }

    /// <summary>Decides how the file is assembled, from its first stored part.</summary>
    private void ChooseModeLocked(FileState file, DecodedPart part, FilePaths paths, int segmentCount, string folder)
    {
        bool positional = part.Encoding == BodyEncoding.YEnc && part.Offset >= 0 && part.FileSize > 0
            && (part.Part > 0 ? !HasRangeWarning(part) : segmentCount == 1);
        if (positional)
        {
            long size = part.FileSize;
            string? refusal = null;
            if (size > MaxPreallocatedSize)
            {
                refusal = "more than 1 TiB";
            }
            else
            {
                long free = FreeSpaceOrUnknown(folder);
                if (free >= 0 && size > free - FreeSpaceReserve) refusal = $"more than the free disk space ({free / MegaByte} MB) allows";
            }
            if (refusal is null)
            {
                file.Mode = AssemblyMode.Offset;
                file.AssemblySize = size;
                file.FreshPart = true;
                return;
            }
            _log.Warn(LogSource,
                $"\"{FileNames.Sanitize(part.FileName, file.File.Id.ToString("N"))}\" declares {size} bytes, {refusal}; its parts are stored separately.");
        }
        file.Mode = AssemblyMode.Spool;
    }

    private static bool HasRangeWarning(DecodedPart part)
    {
        foreach (string warning in part.Warnings)
        {
            if (warning is "missing =ypart" or "invalid =ypart range") return true;
        }
        return false;
    }

    private long FreeSpaceOrUnknown(string folder)
    {
        try
        {
            return Tuning.FreeSpace(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or InvalidOperationException or System.Security.SecurityException)
        {
            return -1;
        }
    }

    /// <summary>Opens (and pre-sizes) the .part file when needed and counts a writer. Caller holds IoGate.</summary>
    private static SafeFileHandle AcquireHandleLocked(FileState file, FilePaths paths)
    {
        if (file.Handle is null || file.Handle.IsClosed)
        {
            // Data of a file whose mode was just chosen is not in any .part yet: a leftover must not fill the holes.
            var fileMode = file.FreshPart ? FileMode.Create : FileMode.OpenOrCreate;
            SafeFileHandle handle;
            try
            {
                handle = File.OpenHandle(paths.Part, fileMode, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (DirectoryNotFoundException)
            {
                Directory.CreateDirectory(paths.Incomplete);
                handle = File.OpenHandle(paths.Part, fileMode, FileAccess.ReadWrite, FileShare.Read);
            }
            file.FreshPart = false;
            try
            {
                long length = RandomAccess.GetLength(handle);
                if (length != file.AssemblySize)
                {
                    // Sparse first: holes cost nothing and writing far into the file needs no zero-fill.
                    if (length < file.AssemblySize) SparseFiles.TryMarkSparse(handle);
                    RandomAccess.SetLength(handle, file.AssemblySize);
                }
            }
            catch
            {
                handle.Dispose();
                throw;
            }
            file.Handle = handle;
            file.CloseRequested = false;
        }
        file.ActiveWrites++;
        return file.Handle;
    }

    private static void ReleaseHandle(FileState file, bool wrote = false)
    {
        lock (file.IoGate)
        {
            if (wrote) file.Unflushed = true;
            file.ActiveWrites--;
            if (file.ActiveWrites == 0 && file.CloseRequested) CloseHandleLocked(file);
        }
    }

    /// <summary>Longest wait for the last user of a .part handle (a write, or the flush before a queue save) to close it.</summary>
    private static readonly TimeSpan HandleCloseWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Closes the .part handle and waits (bounded) until it is closed: <see cref="CloseHandle"/> leaves that to its last
    /// user (a segment write, or the flush before a queue save), and while the handle is open the file cannot be opened
    /// for writing, moved or deleted. Call outside the lock.
    /// </summary>
    private static void CloseHandleAndWait(FileState file, CancellationToken ct = default)
    {
        CloseHandle(file);
        long deadline = Environment.TickCount64 + (long)HandleCloseWait.TotalMilliseconds;
        while (true)
        {
            lock (file.IoGate)
            {
                if (file.Handle is null) return;
            }
            if (Environment.TickCount64 > deadline) return; // the file operation that follows reports the problem
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(2);
        }
    }

    /// <summary>Closes the .part handle (or lets the last running writer close it).</summary>
    private static void CloseHandle(FileState file)
    {
        lock (file.IoGate)
        {
            if (file.Handle is null) return;
            if (file.ActiveWrites > 0) file.CloseRequested = true;
            else CloseHandleLocked(file);
        }
    }

    private static void CloseHandleLocked(FileState file)
    {
        file.Handle?.Dispose();
        file.Handle = null;
        file.CloseRequested = false;
    }

    private static void WriteSpoolFile(FileState file, FilePaths paths, string name, ReadOnlySpan<byte> data)
    {
        lock (file.IoGate)
        {
            if (!file.SpoolReady)
            {
                Directory.CreateDirectory(paths.Spool);
                file.SpoolReady = true;
            }
        }
        string path = Path.Combine(paths.Spool, name);
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.None);
        }
        catch (DirectoryNotFoundException)
        {
            // Removed meanwhile (cleanup of an empty _incomplete folder): create it again.
            Directory.CreateDirectory(paths.Spool);
            handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.None);
        }
        using (handle)
        {
            RandomAccess.Write(handle, data, 0);
            // On the disk before the queue can record the segment as Done (a spool file is never written again).
            RandomAccess.FlushToDisk(handle);
        }
    }

    /// <summary>Offset-mode files whose .part file is open (their writes may still be in the OS cache).</summary>
    private List<FileState> OpenPartFilesLocked()
    {
        var result = new List<FileState>();
        foreach (var job in _jobs)
        {
            foreach (var file in job.Files)
            {
                lock (file.IoGate)
                {
                    if (file.Unflushed && file.Handle is { IsClosed: false }) result.Add(file);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Flushes the open .part files to disk before the queue is saved: the stored queue must not record a segment as
    /// Done whose data a power loss could still take away. Call outside the lock.
    /// </summary>
    private static void FlushPartFiles(List<FileState> files)
    {
        foreach (var file in files)
        {
            SafeFileHandle? handle = null;
            lock (file.IoGate)
            {
                if (file.Unflushed && file.Handle is { IsClosed: false } open)
                {
                    handle = open;
                    file.Unflushed = false; // writes from now on are flushed by a later save
                    file.ActiveWrites++; // keeps it open while it is flushed
                }
            }
            if (handle is null) continue;
            bool flushed = false;
            try
            {
                RandomAccess.FlushToDisk(handle);
                flushed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // A write error surfaces with the next write; the save goes on.
            }
            finally
            {
                ReleaseHandle(file, wrote: !flushed);
            }
        }
    }

    // ---- finalization ------------------------------------------------------------------------------------

    private sealed class FinalizeInput
    {
        public required string Folder { get; init; }
        public required string FileName { get; init; }
        public required long FileSize { get; init; }
        public required uint? FileCrc { get; init; }
        public required bool HadErrors { get; init; }
        public required bool NumbersUnique { get; init; }
        /// <summary>Check every Done part on disk against its recorded CRC first (parts recorded before a restart).</summary>
        public required bool VerifyParts { get; init; }
        /// <summary>Parts the file has according to its yEnc headers, 0 when unknown.</summary>
        public required int PartsTotal { get; init; }
        public required SegmentState[] States { get; init; }
        public required long[] Offsets { get; init; }
        public required int[] Sizes { get; init; }
        public required uint[] Crcs { get; init; }
        public required int[] Numbers { get; init; }
        public required CancellationToken Token { get; init; }

        /// <summary>
        /// The output is in the job folder already with every part (<see cref="FileState.InPlaceOutput"/>): it is checked
        /// where it is, only read, and not moved.
        /// </summary>
        public string? InPlace { get; init; }

        /// <summary>
        /// <see cref="FileState.InPlacePending"/>: the segments downloaded since the restore found <see cref="InPlace"/>,
        /// whose data was not written: they are compared with it.
        /// </summary>
        public bool[]? InPlacePending { get; init; }
    }

    /// <param name="Lost">Done segments whose spool file had disappeared: the output does not contain them.</param>
    /// <param name="Requeue">
    /// Done segments whose data is not on disk (checked because they were recorded before a restart): nothing was
    /// assembled, they are downloaded again.
    /// </param>
    /// <param name="NotTaken">With Requeue: the file finished in place that does not hold the parts downloaded now (left alone).</param>
    private readonly record struct FinalizeResult(FileStatus Status, string? OutputPath, string? Error, List<int>? Lost = null,
        List<int>? Requeue = null, string? NotTaken = null);

    /// <summary>Assembles a file whose segments are all final, moves it into the job folder and records the result.</summary>
    private async Task FinalizeFileAsync(FileState file)
    {
        await Task.Yield();
        var job = file.Job;
        FinalizeInput input;
        lock (_lock)
        {
            if (job.Removed || !file.Finalizing)
            {
                file.Finalizing = false;
                ReleaseBusyLocked(job);
                return;
            }
            var segments = file.Segments;
            int n = segments.Count;
            var states = new SegmentState[n];
            var offsets = new long[n];
            var sizes = new int[n];
            var crcs = new uint[n];
            var numbers = new int[n];
            for (int i = 0; i < n; i++)
            {
                var s = segments[i];
                states[i] = s.State;
                offsets[i] = s.DecodedOffset;
                sizes[i] = s.DecodedSize;
                crcs[i] = s.DecodedCrc;
                numbers[i] = s.Number;
            }
            bool[]? inPlacePending;
            lock (file.IoGate) inPlacePending = file.InPlacePending;
            input = new FinalizeInput
            {
                Folder = job.Job.Folder,
                FileName = file.File.FileName,
                FileSize = file.File.FileSize,
                FileCrc = file.File.FileCrc,
                HadErrors = file.HadErrors,
                NumbersUnique = file.NumbersUnique,
                VerifyParts = file.VerifyParts,
                PartsTotal = file.PartsTotal,
                States = states,
                Offsets = offsets,
                Sizes = sizes,
                Crcs = crcs,
                Numbers = numbers,
                Token = job.Cts?.Token ?? CancellationToken.None,
                InPlace = file.InPlaceOutput,
                InPlacePending = file.InPlaceOutput is null ? null : inPlacePending,
            };
        }

        FinalizeResult result;
        try
        {
            result = FinalizeCore(file, input);
        }
        catch (Exception ex)
        {
            bool again = false;
            lock (_lock)
            {
                file.Finalizing = false;
                file.NeedsFinalize = true; // tried again by Start or Resume
                ReleaseBusyLocked(job);
                if (ex is OperationCanceledException && input.Token.IsCancellationRequested && _running && !job.Removed)
                {
                    // Cancelled by a Stop that a new Start has already followed: finish it now.
                    ScheduleFinalizeLocked(file);
                    again = true;
                }
            }
            if (again) KickBackgroundWork();
            else if (ex is not OperationCanceledException)
            {
                _log.Error(LogSource, $"Could not finish \"{input.FileName}\"", ex);
                if (ex is IOException or UnauthorizedAccessException) PauseForWriteError(input.Folder, ex);
            }
            return;
        }

        if (result.Requeue is { Count: > 0 } requeue)
        {
            lock (_lock)
            {
                file.Finalizing = false;
                file.NeedsFinalize = false;
                file.VerifyParts = false;
                // Gone meanwhile, or not this file's data: it is assembled from the parts, downloaded again.
                file.InPlaceOutput = null;
                lock (file.IoGate) file.InPlacePending = null;
                if (!job.Removed) RequeueSegmentsLocked(file, requeue);
                ReleaseBusyLocked(job);
            }
            if (result.NotTaken is { } notTaken)
            {
                _log.Warn(LogSource,
                    $"\"{notTaken}\" does not hold the parts of \"{input.FileName}\" downloaded now; it is left as it is, and {requeue.Count} segment(s) are downloaded again.");
            }
            else
            {
                _log.Warn(LogSource,
                    $"\"{input.FileName}\": the data of {requeue.Count} segment(s) recorded as downloaded is not on the disk (the app may have ended before it was written); they are downloaded again.");
            }
            KickBackgroundWork();
            NotifyChanged();
            return;
        }

        bool removed;
        bool lastOpen;
        string firstId = "";
        lock (_lock)
        {
            removed = job.Removed;
            var download = file.File;
            download.Status = result.Status;
            download.OutputPath = result.OutputPath;
            // A new file under the name of an archive extracted (and deleted) before is not that archive: it is extracted.
            if (result.OutputPath is { } finished) ForgetExtractedLocked(job, finished);
            download.Error = result.Error;
            // FileSize stays the declared size (0 for UU): a retry joins the parts again and must not cut them to the
            // length of this attempt.
            if (result.Lost is { Count: > 0 } lost) MarkLostSegmentsLocked(file, lost);
            file.Finalizing = false;
            file.NeedsFinalize = false;
            file.VerifyParts = false;
            file.FromOutput = false; // the data is in the output again
            file.InPlaceOutput = null;
            lock (file.IoGate) file.InPlacePending = null;
            download.RetriedFrom = null;
            if (!download.Paused) job.OpenFiles = Math.Max(0, job.OpenFiles - 1);
            if (file.Segments.Count > 0) firstId = file.Segments[0].MessageId;
            TouchFileLocked(file);
            ReleaseBusyLocked(job);
            CheckJobCompleteLocked(job);
            lastOpen = job.OpenFiles == 0;
        }

        if (lastOpen) TryDeleteEmptyDirectory(Path.Combine(input.Folder, IncompleteFolderName));
        if (!removed && firstId.Length > 0)
        {
            History.Add(firstId, result.OutputPath is null ? input.FileName : Path.GetFileName(result.OutputPath), result.Status);
        }
        string what = result.Error is null ? result.Status.ToString() : $"{result.Status} ({result.Error})";
        if (result.Status == FileStatus.Completed) _log.Info(LogSource, $"\"{Path.GetFileName(result.OutputPath)}\": {what}");
        else _log.Warn(LogSource, $"\"{(result.OutputPath is null ? input.FileName : Path.GetFileName(result.OutputPath))}\": {what}");
        KickBackgroundWork();
        NotifyChanged();
    }

    private FinalizeResult FinalizeCore(FileState file, FinalizeInput input)
    {
        var ct = input.Token;
        ct.ThrowIfCancellationRequested();
        CloseHandleAndWait(file, ct); // a queue save may be flushing it right now
        var paths = PathsFor(input.Folder, file.File.Id);
        AssemblyMode mode;
        lock (file.IoGate) mode = file.Mode;

        int total = input.States.Length;
        int done = 0;
        foreach (var state in input.States)
        {
            if (state == SegmentState.Done) done++;
        }
        int missing = total - done;

        if (done == 0 || mode == AssemblyMode.Unknown)
        {
            DeleteArtifacts(paths);
            return new FinalizeResult(FileStatus.Failed, null,
                missing == 1 ? "The segment could not be downloaded" : $"None of the {total} segments could be downloaded");
        }

        long length;
        uint? crc = null;
        List<int>? lost = null;
        bool sizeRefused = false;
        long uncovered = 0;
        int notCompared = 0;
        if (input.InPlace is { } existing)
        {
            // Finished right before the app ended and found in the job folder by the restore: the same checks as when it
            // was assembled, but the file is only read where it is (a program may have it open).
            SafeFileHandle handle;
            try
            {
                handle = File.OpenHandle(existing, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return Requeue(input, i => true); // gone meanwhile: fetched again
            }
            using (handle)
            {
                // The parts the queue had not recorded were downloaded to be compared with it. A file that does not hold
                // them is not this one's: it is left alone, and the file is assembled again under another name.
                if (input.InPlacePending is { } compared && !HoldsDownloadedParts(handle, input, mode, compared, out notCompared, ct))
                {
                    return Requeue(input, i => true) with { NotTaken = existing };
                }
                length = RandomAccess.GetLength(handle);
                if (input.FileCrc is not null)
                {
                    crc = (mode == AssemblyMode.Offset ? CombineTiledCrc(input, length) : null) ?? ComputeCrc(handle, length, ct);
                }
                uncovered = mode == AssemblyMode.Offset ? UncoveredBytes(input, length) : JoinedShortfall(input);
            }
        }
        else if (mode == AssemblyMode.Offset)
        {
            SafeFileHandle handle;
            try
            {
                handle = File.OpenHandle(paths.Part, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (input.VerifyParts) return Requeue(input, i => true); // recorded before a restart: fetch them again
                DeleteArtifacts(paths);
                return new FinalizeResult(FileStatus.Failed, null, "The partial file disappeared; retry the job to download it again");
            }
            using (handle)
            {
                if (input.VerifyParts && PartsNotOnDisk(handle, input, ct) is { } bad) return new FinalizeResult(FileStatus.Queued, null, null, Requeue: bad);
                length = input.FileSize > 0 ? input.FileSize : RandomAccess.GetLength(handle);
                if (RandomAccess.GetLength(handle) != length) RandomAccess.SetLength(handle, length);
                if (input.FileCrc is not null) crc = CombineTiledCrc(input, length) ?? ComputeCrc(handle, length, ct);
                uncovered = UncoveredBytes(input, length);
                RandomAccess.FlushToDisk(handle);
            }
        }
        else
        {
            if (input.VerifyParts && SpoolPartsNotOnDisk(paths, input, ct) is { } bad) return new FinalizeResult(FileStatus.Queued, null, null, Requeue: bad);
            (length, crc, lost, sizeRefused) = ConcatenateSpool(paths, input, ct);
            if (!sizeRefused) uncovered = JoinedShortfall(input);
        }

        bool crcMismatch = input.FileCrc is uint expected && crc is uint actual && actual != expected;
        missing += (lost?.Count ?? 0) - notCompared;
        // A joined file shows no hole where such a part belongs: the part numbers of its segments skip it.
        long parts = 0;
        int unlisted = 0;
        if (mode != AssemblyMode.Offset) unlisted = UnlistedParts(input.Numbers, input.PartsTotal, out parts, out _);
        var problems = new List<string>(5);
        if (missing > 0) problems.Add($"{missing} of {total} segment(s) missing");
        else if (unlisted > 0)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture, $"{unlisted} of {parts} parts missing (not in the header list)"));
        }
        else if (uncovered > 0 && notCompared == 0)
        {
            // Parts that never made it into the header list (never posted, or expired before the headers were read):
            // every queued segment is there, yet the file has holes (a joined file: its declared size is not reached).
            problems.Add(input.PartsTotal > total
                ? string.Create(CultureInfo.InvariantCulture, $"{input.PartsTotal - total} of {input.PartsTotal} parts missing (not in the header list)")
                : string.Create(CultureInfo.InvariantCulture, $"{uncovered} bytes missing (not covered by any downloaded part)"));
        }
        if (problems.Count > 0 && mode == AssemblyMode.Offset) problems[0] += ", zero-filled";
        // The declared CRC of the whole file vouches for what could not be compared.
        if (notCompared > 0 && !(input.FileCrc is not null && crc == input.FileCrc))
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"{notCompared} of {total} segment(s) could not be downloaded again to check the file finished before the app ended"));
        }
        if (input.HadErrors) problems.Add("segments with CRC or size errors");
        if (sizeRefused)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"declared size {input.FileSize} bytes not reached ({length} bytes downloaded)"));
        }
        if (crcMismatch)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"CRC mismatch (expected {input.FileCrc.GetValueOrDefault():x8}, got {crc.GetValueOrDefault():x8})"));
        }
        var status = problems.Count == 0 ? FileStatus.Completed : FileStatus.Damaged;

        ct.ThrowIfCancellationRequested();
        string output;
        if (input.InPlace is { } kept)
        {
            output = kept;
            DeleteArtifacts(paths);
        }
        else
        {
            Directory.CreateDirectory(input.Folder);
            string fallback = file.File.Id.ToString("N");
            string name = FileNames.Sanitize(input.FileName, fallback);
            output = MoveIntoFolder(paths.Part, input.Folder, name, fallback);
            TryDeleteDirectory(paths.Spool);
        }
        return new FinalizeResult(status, output, problems.Count == 0 ? null : string.Join("; ", problems), lost);
    }

    /// <summary>
    /// Whether a file finished in place holds the Done parts (see <see cref="HoldsParts"/>). The segments that were pending
    /// at the restore and could not be downloaded since (<paramref name="notCompared"/> of them) are not known to be in it.
    /// </summary>
    private static bool HoldsDownloadedParts(SafeFileHandle handle, FinalizeInput input, AssemblyMode mode, bool[] compared,
        out int notCompared, CancellationToken ct)
    {
        var parts = new List<RecordedPart>(input.States.Length);
        int firstGap = -1, lastGap = -1;
        notCompared = 0;
        for (int i = 0; i < input.States.Length; i++)
        {
            if (input.States[i] == SegmentState.Done)
            {
                parts.Add(new RecordedPart(i, input.Numbers[i], input.Offsets[i], input.Sizes[i], input.Crcs[i]));
            }
            else if (i < compared.Length && compared[i])
            {
                if (firstGap < 0) firstGap = i;
                lastGap = i;
                notCompared++;
            }
        }
        return HoldsParts(handle, parts, mode, input.FileSize, firstGap, lastGap, ct);
    }

    private static FinalizeResult Requeue(FinalizeInput input, Func<int, bool> which)
    {
        var bad = new List<int>();
        for (int i = 0; i < input.States.Length; i++)
        {
            if (input.States[i] == SegmentState.Done && which(i)) bad.Add(i);
        }
        return new FinalizeResult(FileStatus.Queued, null, null, Requeue: bad);
    }

    /// <summary>Done parts of an offset-mode file whose bytes on disk do not have the recorded CRC; null when all do.</summary>
    private static List<int>? PartsNotOnDisk(SafeFileHandle handle, FinalizeInput input, CancellationToken ct)
    {
        List<int>? bad = null;
        long length = RandomAccess.GetLength(handle);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            for (int i = 0; i < input.States.Length; i++)
            {
                if (input.States[i] != SegmentState.Done) continue;
                long offset = input.Offsets[i];
                int size = input.Sizes[i];
                bool good = offset >= 0 && size >= 0 && offset <= length - size && RangeCrc(handle, offset, size, buffer, ct) == input.Crcs[i];
                if (!good) (bad ??= new List<int>()).Add(i);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return bad;
    }

    /// <summary>Done parts of a spool-mode file whose spool file is missing or differs from the recorded size and CRC.</summary>
    private static List<int>? SpoolPartsNotOnDisk(FilePaths paths, FinalizeInput input, CancellationToken ct)
    {
        List<int>? bad = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            for (int i = 0; i < input.States.Length; i++)
            {
                if (input.States[i] != SegmentState.Done) continue;
                string path = Path.Combine(paths.Spool, SpoolFileName(input.NumbersUnique, input.Numbers[i], i));
                bool good = false;
                try
                {
                    using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    good = RandomAccess.GetLength(handle) == input.Sizes[i] && RangeCrc(handle, 0, input.Sizes[i], buffer, ct) == input.Crcs[i];
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                }
                if (!good) (bad ??= new List<int>()).Add(i);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return bad;
    }

    /// <summary>
    /// The bytes of the declared size that the Done parts of a joined file do not fill (the join is zero-extended to it):
    /// parts after the last segment that never made it into the header list. Their count is known only from parts
    /// downloaded in this session (=ybegin total= is not stored), their size also after a restart. 0 without a declared size.
    /// </summary>
    private static long JoinedShortfall(FinalizeInput input)
    {
        if (input.FileSize <= 0) return 0;
        long joined = 0;
        for (int i = 0; i < input.States.Length; i++)
        {
            if (input.States[i] == SegmentState.Done) joined += Math.Max(0, input.Sizes[i]);
        }
        return Math.Max(0, input.FileSize - joined);
    }

    /// <summary>Bytes of [0, <paramref name="length"/>) that no Done part covers (offset mode).</summary>
    private static long UncoveredBytes(FinalizeInput input, long length)
    {
        var ranges = new List<(long Start, long End)>(input.States.Length);
        for (int i = 0; i < input.States.Length; i++)
        {
            if (input.States[i] != SegmentState.Done || input.Offsets[i] < 0 || input.Sizes[i] <= 0) continue;
            long start = Math.Min(input.Offsets[i], length);
            long end = Math.Min(input.Offsets[i] + input.Sizes[i], length);
            if (end > start) ranges.Add((start, end));
        }
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        long covered = 0, reach = 0;
        foreach (var (start, end) in ranges)
        {
            if (end <= reach) continue;
            covered += end - Math.Max(start, reach);
            reach = end;
        }
        return Math.Max(0, length - covered);
    }

    /// <summary>
    /// Parts of the post the segments skip (<paramref name="numbers"/>: their part numbers, in segment order, counted from
    /// 1, or from 0 when the first is 0): parts that never made it into the header list or the NZB. A joined file lacks
    /// them, and its data after the first is shifted. <paramref name="partsTotal"/> (0: unknown) also counts parts after
    /// the last segment. <paramref name="parts"/>: the parts of the post as far as known; <paramref name="firstAfterGap"/>:
    /// the first segment (by index) after a skipped part, -1 when there is none. Numbers out of order tell nothing (0).
    /// </summary>
    private static int UnlistedParts(IReadOnlyList<int> numbers, int partsTotal, out long parts, out int firstAfterGap)
    {
        parts = numbers.Count;
        firstAfterGap = -1;
        if (numbers.Count == 0) return 0;
        long first = numbers[0] == 0 ? 0 : 1;
        long previous = first - 1;
        int listed = 0, gapAt = -1;
        for (int i = 0; i < numbers.Count; i++)
        {
            long number = numbers[i];
            if (number < previous) return 0;
            if (number == previous) continue; // the same part twice
            if (number > previous + 1 && gapAt < 0) gapAt = i;
            listed++;
            previous = number;
        }
        long total = Math.Max(previous, first == 1 ? partsTotal : 0) - first + 1;
        parts = total;
        firstAfterGap = gapAt;
        return (int)Math.Min(int.MaxValue, total - listed);
    }

    /// <summary>
    /// Done segments whose data is not on disk go back to Pending (the file downloads them again); the parts that were
    /// checked are trusted from now on.
    /// </summary>
    private void RequeueSegmentsLocked(FileState file, List<int> indexes)
    {
        var segments = file.Segments;
        foreach (int index in indexes)
        {
            if ((uint)index >= (uint)segments.Count || segments[index].State != SegmentState.Done) continue;
            ResetSegment(segments[index]);
            file.ErrorSegments?.Remove(index);
            file.Fallbacks?.Remove(index);
        }
        if (file.ErrorSegments is { Count: 0 }) file.ErrorSegments = null;
        file.HadErrors = file.ErrorSegments is not null || file.ErrorsFromLoad;
        if (!file.ErrorsFromLoad) file.File.Error = file.ErrorSegments is { } errors ? KeptWithErrorsMessage(errors.Count) : null;
        if (segments.Count > 0 && segments[0].State == SegmentState.Pending)
        {
            file.FirstPassDone = false;
            if (file.FirstKind == FirstPartKind.None) file.FirstKind = FirstPartKind.Unknown;
        }
        file.Recount();
        if (file.File.Status == FileStatus.Downloading) file.File.Status = FileStatus.Queued;
        TouchFileLocked(file);
        ReactivateFileLocked(file);
    }

    /// <summary>
    /// Segments whose spool file had disappeared were left out of the output: they become Failed, so the stored state
    /// matches the file (and RetryJob fetches them again).
    /// </summary>
    private static void MarkLostSegmentsLocked(FileState file, List<int> lost)
    {
        var segments = file.Segments;
        foreach (int index in lost)
        {
            if ((uint)index >= (uint)segments.Count || segments[index].State != SegmentState.Done) continue;
            ResetSegment(segments[index]);
            segments[index].State = SegmentState.Failed;
            file.ErrorSegments?.Remove(index);
        }
        file.Recount();
    }

    /// <summary>CRC of the whole file from the part CRCs when the Done parts exactly tile [0, length); null otherwise.</summary>
    private static uint? CombineTiledCrc(FinalizeInput input, long length)
    {
        int n = input.States.Length;
        var order = new int[n];
        var keys = new long[n];
        for (int i = 0; i < n; i++)
        {
            if (input.States[i] != SegmentState.Done || input.Offsets[i] < 0) return null;
            order[i] = i;
            keys[i] = input.Offsets[i];
        }
        Array.Sort(keys, order);
        var combiner = new CrcCombiner();
        uint crc = 0;
        long position = 0;
        foreach (int i in order)
        {
            if (input.Offsets[i] != position) return null;
            crc = combiner.Combine(crc, input.Crcs[i], input.Sizes[i]);
            position += input.Sizes[i];
        }
        return position == length ? crc : null;
    }

    private static uint ComputeCrc(SafeFileHandle handle, long length, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            uint crc = 0;
            long position = 0;
            while (position < length)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buffer.Length, length - position);
                int read = RandomAccess.Read(handle, buffer.AsSpan(0, want), position);
                if (read <= 0) break;
                crc = Crc32.Update(crc, buffer.AsSpan(0, read));
                position += read;
            }
            return crc;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Joins the spool files of the Done segments in segment order into the .part file, then truncates or zero-extends
    /// it to the declared size; an extension that the 1 TiB / free-space rules forbid is skipped (SizeRefused).
    /// </summary>
    private (long Length, uint? Crc, List<int>? Lost, bool SizeRefused) ConcatenateSpool(FilePaths paths, FinalizeInput input,
        CancellationToken ct)
    {
        Directory.CreateDirectory(paths.Incomplete);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        int gaps = 0;
        List<int>? lost = null;
        long position = 0;
        uint crc = 0;
        bool sizeRefused = false;
        try
        {
            using (var output = File.OpenHandle(paths.Part, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                for (int i = 0; i < input.States.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (input.States[i] != SegmentState.Done)
                    {
                        gaps++;
                        continue;
                    }
                    string source = Path.Combine(paths.Spool, SpoolFileName(input.NumbersUnique, input.Numbers[i], i));
                    SafeFileHandle segment;
                    try
                    {
                        segment = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        (lost ??= new List<int>()).Add(i);
                        continue;
                    }
                    using (segment)
                    {
                        long offset = 0;
                        while (true)
                        {
                            int read = RandomAccess.Read(segment, buffer, offset);
                            if (read <= 0) break;
                            RandomAccess.Write(output, buffer.AsSpan(0, read), position);
                            crc = Crc32.Update(crc, buffer.AsSpan(0, read));
                            offset += read;
                            position += read;
                        }
                    }
                }

                if (input.FileSize > 0 && position != input.FileSize)
                {
                    // A hostile or broken header must not make us allocate a huge file.
                    if (input.FileSize < position || IsAllocationAllowed(input.Folder, input.FileSize - position, input.FileSize))
                    {
                        RandomAccess.SetLength(output, input.FileSize);
                        position = input.FileSize;
                        if (input.FileCrc is not null) crc = ComputeCrc(output, position, ct);
                    }
                    else
                    {
                        sizeRefused = true;
                    }
                }
                RandomAccess.FlushToDisk(output);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        int skipped = gaps + (lost?.Count ?? 0);
        if (skipped > 0)
        {
            _log.Warn(LogSource, $"\"{input.FileName}\": {skipped} segment(s) missing; the remaining parts were joined without them.");
        }
        return (position, input.FileCrc is null ? null : crc, lost, sizeRefused);
    }

    /// <summary>The same limits as pre-allocation: at most 1 TiB in total, and the growth must leave 1 GiB of free space.</summary>
    private bool IsAllocationAllowed(string folder, long growth, long totalSize)
    {
        if (totalSize > MaxPreallocatedSize) return false;
        long free = FreeSpaceOrUnknown(folder);
        return free < 0 || growth <= free - FreeSpaceReserve;
    }

    /// <summary>Moves <paramref name="source"/> to a unique name inside <paramref name="folder"/>.</summary>
    private static string MoveIntoFolder(string source, string folder, string name, string fallback)
    {
        for (int attempt = 0; ; attempt++)
        {
            string target = FileNames.MakeUnique(folder, name);
            if (!IsInsideFolder(folder, target)) target = FileNames.MakeUnique(folder, fallback);
            try
            {
                File.Move(source, target, overwrite: false);
                return target;
            }
            catch (IOException) when (attempt < 20 && (File.Exists(target) || Directory.Exists(target)))
            {
                // Another file took the name in the meantime: pick the next one.
            }
        }
    }

    private static void ResetSegment(DownloadSegment segment)
    {
        segment.State = SegmentState.Pending;
        segment.MissingOn = null;
        segment.Attempts = 0;
        segment.DecodedOffset = -1;
        segment.DecodedSize = 0;
        segment.DecodedCrc = 0;
    }

    // ---- file system helpers -----------------------------------------------------------------------------

    private static void DeleteArtifacts(FilePaths paths)
    {
        TryDeleteFile(paths.Part);
        TryDeleteDirectory(paths.Spool);
    }

    private static bool IsInsideFolder(string folder, string path)
    {
        try
        {
            return FileNames.IsInside(folder, path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    /// <summary>Removes the folder only when it is empty.</summary>
    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }
}
