using System.Buffers;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.Download;

// RetryJob for finished files. The data already downloaded is taken back from the output and checked against the CRC
// recorded for every part, so only what is missing (or was kept with errors) is fetched again, and nothing is deleted
// before its data is safe. Only the file the job saved is taken back: every part at its place, nothing else in it, and
// no other file of the queue whose data is there has it. A retry that is interrupted (Stop, crash) is completed after
// the next Start: the stored queue then has a file that is not finished but still has an OutputPath.
public sealed partial class DownloadManager
{
    /// <summary>A Done segment as recorded when the restore was planned.</summary>
    private readonly record struct RecordedPart(int Index, int Number, long Offset, int Size, uint Crc);

    private const string ClaimedByAnother = "another download in the queue has it as its file";
    private const string NotTheSavedFile = "it no longer holds exactly the data downloaded for it";

    private sealed class RestorePlan
    {
        public required string Folder { get; init; }
        public required Guid FileId { get; init; }
        public required string FileName { get; init; }
        public required string? Output { get; init; }
        public required AssemblyMode Mode { get; init; }
        public required long FileSize { get; init; }
        public required bool NumbersUnique { get; init; }

        /// <summary>The Done segments, in segment order.</summary>
        public required RecordedPart[] Parts { get; init; }

        public required CancellationToken Token { get; init; }

        /// <summary>Outputs of the queue's other files (but one whose record is out of date, see ClaimIsStale): never taken.</summary>
        public required HashSet<string> Claimed { get; init; }

        /// <summary>The file may have been finished right before the app ended (<see cref="FileState.UnrecordedOutput"/>).</summary>
        public bool Unrecorded { get; init; }

        /// <summary>
        /// A retry asked for the restore of an unrecorded output and segments are to be fetched again
        /// (<see cref="FileState.UnrecordedRetry"/>): the output found is taken back like a recorded one.
        /// </summary>
        public bool Refetch { get; init; }

        /// <summary>When the job was added: a file created before is not one it finished.</summary>
        public DateTime AddedUtc { get; init; }

        /// <summary>Segments not downloaded yet.</summary>
        public int Pending { get; init; }

        /// <summary>The first and the last of the segments not downloaded yet (by index); -1 when there is none.</summary>
        public int FirstPending { get; init; } = -1;

        public int LastPending { get; init; } = -1;
    }

    private enum RestoreKind : byte
    {
        /// <summary>The verified parts are back in the incomplete folder.</summary>
        Restored,
        /// <summary>Nothing usable is left: the file is downloaded again.</summary>
        StartOver,
        /// <summary>The data could not be taken back (e.g. the output is in use): the file stays finished, untouched.</summary>
        Failed,
        /// <summary>
        /// A file finished right before the app ended is in the job folder with every recorded part
        /// (<see cref="RestoreResult.Detail"/>): it is finished there, untouched, after the parts the queue had not recorded
        /// were downloaded and compared with it.
        /// </summary>
        InPlace,
    }

    /// <param name="Verified">Parallel to <see cref="RestorePlan.Parts"/> (Restored only).</param>
    /// <param name="Detail">
    /// Restored: the output the data was taken from (null when it was in the incomplete folder already); Failed: the
    /// reason; InPlace: the output.
    /// </param>
    /// <param name="LeftAlone">An output that was not taken back (<paramref name="Why"/>): it keeps its name and content.</param>
    private readonly record struct RestoreResult(RestoreKind Kind, AssemblyMode Mode, bool[]? Verified, string? Detail,
        string? LeftAlone = null, string? Why = null);

    private readonly record struct RestoreSummary(int Kept, int ToFetch, int Unverified);

    /// <summary>Caller holds the lock and has set NeedsRestore; the restore starts with the next KickBackgroundWork while running.</summary>
    private void ScheduleRestoreLocked(FileState file)
    {
        if (!file.NeedsRestore || file.Restoring || file.Job.Removed || file.Job.InProgramFolder) return;
        file.Restoring = true;
        file.Job.Busy++;
        _toRestore.Add(file);
    }

    private async Task RestoreFileAsync(FileState file)
    {
        await Task.Yield();
        var job = file.Job;
        RestorePlan plan;
        List<OutputProbe?>? claimants = null;
        lock (_lock)
        {
            if (job.Removed || !file.Restoring || !file.NeedsRestore)
            {
                file.Restoring = false;
                ReleaseBusyLocked(job);
                return;
            }
            var claimed = ClaimedOutputsLocked(except: file);
            if (file.File.OutputPath is { } own && IsClaimed(claimed, own)) claimants = ClaimantsLocked(own, except: file);
            plan = PlanRestoreLocked(file, claimed);
        }

        RestoreResult result;
        try
        {
            // The stored queue shows the retry (a file that is not finished but has an output) before anything on disk
            // changes, so a crash in between is completed after the next Start instead of losing track of the data.
            await SaveAsync().ConfigureAwait(false);
            // The other files that record its output too keep it only while their data is there (the user may have moved
            // theirs away, and the file was saved under the freed name). Taking it back still checks every part.
            if (plan.Output is { } output && ClaimIsStale(output, claimants, plan.Token))
            {
                plan.Claimed.Remove(output);
                if (FullPathOrNull(output) is { } full) plan.Claimed.Remove(full);
            }
            result = RestoreData(plan);
        }
        catch (OperationCanceledException) when (plan.Token.IsCancellationRequested)
        {
            // Stopped or removed before anything was moved. A stopped restore runs again after the next Start
            // (right away when a new Start already happened).
            bool again;
            lock (_lock)
            {
                file.Restoring = false;
                ReleaseBusyLocked(job);
                again = _running && !job.Removed;
                if (again) ScheduleRestoreLocked(file);
            }
            if (again) KickBackgroundWork();
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = new RestoreResult(RestoreKind.Failed, AssemblyMode.Unknown, null, ex.Message);
        }

        RestoreSummary? summary;
        lock (_lock) summary = ApplyRestoreLocked(file, plan, result);
        if (summary is { } applied) LogRestore(plan, result, applied);
        KickBackgroundWork();
        NotifyChanged();
    }

    private static RestorePlan PlanRestoreLocked(FileState file, HashSet<string> claimed)
    {
        var segments = file.Segments;
        var parts = new List<RecordedPart>();
        int firstPending = -1, lastPending = -1;
        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            if (s.State == SegmentState.Done)
            {
                parts.Add(new RecordedPart(i, s.Number, s.DecodedOffset, s.DecodedSize, s.DecodedCrc));
            }
            else if (s.State == SegmentState.Pending)
            {
                if (firstPending < 0) firstPending = i;
                lastPending = i;
            }
        }
        AssemblyMode mode;
        lock (file.IoGate) mode = file.Mode;
        var download = file.File;
        return new RestorePlan
        {
            Folder = file.Job.Job.Folder,
            FileId = download.Id,
            FileName = download.FileName,
            Output = download.OutputPath,
            Mode = mode,
            FileSize = download.FileSize,
            NumbersUnique = file.NumbersUnique,
            Parts = parts.ToArray(),
            Token = file.Job.Cts?.Token ?? CancellationToken.None,
            Claimed = claimed,
            Unrecorded = file.UnrecordedOutput,
            Refetch = file.UnrecordedRetry && (file.Missing > 0 || file.ErrorSegments is { Count: > 0 }),
            AddedUtc = file.Job.Job.AddedUtc,
            Pending = file.Pending,
            FirstPending = firstPending,
            LastPending = lastPending,
        };
    }

    /// <summary>
    /// Finds the file's data and puts its parts back where a download in progress keeps them. The source is the output;
    /// after an interrupted retry it may already be the .part file or the spool folder (then the parts that still match
    /// their recorded CRC are kept). Runs outside the lock. Throws when the data cannot be moved; the output is then left
    /// as it was.
    /// </summary>
    private static RestoreResult RestoreData(RestorePlan plan)
    {
        var ct = plan.Token;
        ct.ThrowIfCancellationRequested();
        var paths = PathsFor(plan.Folder, plan.FileId);
        var layout = RestoreLayout(plan);
        string? output;
        if (plan.Unrecorded)
        {
            // The app ended right after finalization moved the file into the job folder. Found there, it is finished
            // where it is and never changed (a program may have opened it since): the parts the stored queue lacks are
            // downloaded only to be compared with it (how they lie in it is learned from the first one when none was
            // recorded). A retry that fetches parts again takes it back like a recorded output.
            output = FindUnrecordedOutput(plan, layout, ct);
            if (output is not null && (!plan.Refetch || plan.Pending > 0))
            {
                return new RestoreResult(RestoreKind.InPlace, plan.Parts.Length > 0 ? layout : AssemblyMode.Unknown, null, output);
            }
        }
        else
        {
            output = plan.Output is { } o && IsInsideFolder(plan.Folder, o) && File.Exists(o) ? o : null;
        }
        string? why = null;
        if (output is not null)
        {
            if (IsClaimed(plan.Claimed, output)) why = ClaimedByAnother;
            else if (TakeBack(output, plan, layout, paths, ct) is { } taken) return taken;
            else why = NotTheSavedFile;
        }
        string? leftAlone = why is null ? null : output;
        if (plan.Parts.Length > 0)
        {
            if (layout == AssemblyMode.Offset && File.Exists(paths.Part))
            {
                // A retry was interrupted after it had moved the output.
                var verified = VerifyAtOffsets(paths.Part, plan, ct);
                if (AnyTrue(verified))
                {
                    TryDeleteDirectory(paths.Spool);
                    return new RestoreResult(RestoreKind.Restored, AssemblyMode.Offset, verified, null, leftAlone, why);
                }
            }
            else if (layout == AssemblyMode.Spool && Directory.Exists(paths.Spool))
            {
                // A retry was interrupted after it had split the output.
                var verified = VerifySpoolFiles(plan, paths, ct);
                if (AnyTrue(verified))
                {
                    TryDeleteFile(paths.Part);
                    return new RestoreResult(RestoreKind.Restored, AssemblyMode.Spool, verified, null, leftAlone, why);
                }
            }
        }
        // Nothing usable: the file is downloaded again from its first segment.
        DeleteArtifacts(paths);
        return new RestoreResult(RestoreKind.StartOver, AssemblyMode.Unknown, null, null, leftAlone, why);
    }

    /// <summary>
    /// Takes the output back into the incomplete folder when it is evidently the file the job saved there: every Done
    /// part at its place with its recorded CRC and nothing else in it (offset layout: the declared size; spool layout:
    /// the parts joined, then zeros up to the declared size). Null, with the output left as it is, when it is not: a file
    /// that took the name since, or the job's file changed since, may share parts with it.
    /// </summary>
    private static RestoreResult? TakeBack(string output, RestorePlan plan, AssemblyMode layout, FilePaths paths, CancellationToken ct)
    {
        if (plan.Parts.Length == 0) return null;
        // A link in the file's place is not the file: the download would write where it points.
        if ((File.GetAttributes(output) & FileAttributes.ReparsePoint) != 0) return null;
        if (layout == AssemblyMode.Offset)
        {
            var verified = VerifyAtOffsets(output, plan, ct);
            if (!Array.TrueForAll(verified, v => v) || new FileInfo(output).Length != plan.FileSize) return null;
            Directory.CreateDirectory(paths.Incomplete);
            TryDeleteDirectory(paths.Spool);
            File.Move(output, paths.Part, overwrite: true);
            return new RestoreResult(RestoreKind.Restored, AssemblyMode.Offset, verified, output);
        }
        if (!IsJoinedOutput(output, plan, ct)) return null;
        try
        {
            var verified = SplitIntoSpool(output, plan, paths, ct);
            if (!Array.TrueForAll(verified, v => v))
            {
                TryDeleteDirectory(paths.Spool);
                return null;
            }
            File.Delete(output); // its data is in the spool folder now
            TryDeleteFile(paths.Part);
            return new RestoreResult(RestoreKind.Restored, AssemblyMode.Spool, verified, output);
        }
        catch
        {
            // Stopped, disk full, output in use...: the output stays the only copy, no partial copies are left.
            TryDeleteDirectory(paths.Spool);
            throw;
        }
    }

    /// <summary>
    /// The file is as long as the Done parts joined, or zero-extended from there to the declared size, as finalization
    /// leaves a spool-mode file: splitting it into the parts loses nothing. Only reads.
    /// </summary>
    private static bool IsJoinedOutput(string path, RestorePlan plan, CancellationToken ct)
    {
        long joined = JoinedLength(plan.Parts);
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = RandomAccess.GetLength(handle);
        return length == joined || (plan.FileSize > joined && length == plan.FileSize && IsZeroFilled(handle, joined, length, ct));
    }

    private static long JoinedLength(IReadOnlyList<RecordedPart> parts)
    {
        long length = 0;
        foreach (var part in parts) length += Math.Max(0, part.Size);
        return length;
    }

    private static bool IsZeroFilled(SafeFileHandle handle, long from, long to, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            for (long position = from; position < to;)
            {
                ct.ThrowIfCancellationRequested();
                int read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, to - position)), position);
                if (read <= 0) return false;
                if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0)) return false;
                position += read;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// How the parts lie in the output: at their recorded offsets (offset mode) or joined in segment order (spool mode).
    /// After a restart the mode is not known any more, but spool-mode parts are recorded without an offset.
    /// </summary>
    private static AssemblyMode RestoreLayout(RestorePlan plan)
    {
        if (plan.FileSize <= 0) return AssemblyMode.Spool; // offset mode always knows the size
        if (plan.Mode != AssemblyMode.Unknown) return plan.Mode;
        foreach (var part in plan.Parts)
        {
            if (part.Offset < 0) return AssemblyMode.Spool;
        }
        return AssemblyMode.Offset;
    }

    private static bool AnyTrue(bool[] values) => Array.IndexOf(values, true) >= 0;

    /// <summary>
    /// The file finalization moved into the job folder right before the app ended, among the files under the file's name
    /// or a name <see cref="FileNames.MakeUnique"/> gives it (<see cref="UnrecordedCandidates"/>): one that no other file of
    /// the queue has as its output, not older than the job and not a link, that holds the downloaded parts at their places
    /// with their recorded CRC and has the finished length (see <see cref="HoldsParts"/>; pending segments hold data of
    /// unknown length). Without a recorded part (it was downloaded whole between two queue saves) only the length tells,
    /// when it is known; every part is then downloaded to be compared with the file found. When several fit (copies of the
    /// same post downloaded before, e.g. by jobs cleared from the queue since), the one written last: finalization comes
    /// after every other copy got its name. Null when none does or which one cannot be told; throws when a file that could
    /// not be read may be it and a part was recorded (downloading it again would make a second copy).
    /// </summary>
    private static string? FindUnrecordedOutput(RestorePlan plan, AssemblyMode layout, CancellationToken ct)
    {
        bool recorded = plan.Parts.Length > 0;
        DateTime oldest = plan.AddedUtc - FileTimeSlack;
        string? best = null;
        DateTime bestWritten = DateTime.MinValue;
        bool tie = false;
        Exception? unreadable = null;
        DateTime unreadableWritten = DateTime.MinValue;
        foreach (string candidate in UnrecordedCandidates(plan.Folder, plan.FileName, plan.FileId))
        {
            if (IsClaimed(plan.Claimed, candidate)) continue;
            var info = new FileInfo(candidate);
            DateTime written = DateTime.MaxValue; // not known: it may be the newest
            bool whole;
            try
            {
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (info.CreationTimeUtc < oldest) continue; // there before the job
                written = info.LastWriteTimeUtc;
                if (recorded)
                {
                    using var handle = File.OpenHandle(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    whole = HoldsParts(handle, plan.Parts, layout, plan.FileSize, plan.FirstPending, plan.LastPending, ct);
                }
                else
                {
                    whole = plan.FileSize > 0 ? info.Length == plan.FileSize : info.Length > 0;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (recorded && (unreadable is null || written > unreadableWritten))
                {
                    unreadable = ex;
                    unreadableWritten = written;
                }
                continue;
            }
            if (!whole) continue;
            if (best is null || written > bestWritten)
            {
                best = candidate;
                bestWritten = written;
                tie = false;
            }
            else if (written == bestWritten)
            {
                tie = true;
            }
        }
        if (unreadable is not null && (best is null || unreadableWritten >= bestWritten)) throw new IOException(unreadable.Message, unreadable);
        return tie ? null : best;
    }

    /// <summary>
    /// Whether the file holds the Done <paramref name="parts"/> (in segment order) at their places with their recorded
    /// CRC and has the length finalization gives it. Offset layout: every part at its offset, the declared size. Spool
    /// layout: the parts joined in segment order (missing segments are left out), the declared size or else the parts'
    /// total. The segments from <paramref name="firstGap"/> to <paramref name="lastGap"/> (-1: none) hold data of unknown
    /// length in a spool-mode file (it was finished with them, the queue does not know them): only the parts before and
    /// after them can be placed (from the start and from the end), and without a declared size the file is longer than
    /// the parts. Every part that can be placed must match, and one at least. Only reads.
    /// </summary>
    private static bool HoldsParts(SafeFileHandle handle, IReadOnlyList<RecordedPart> parts, AssemblyMode layout, long fileSize,
        int firstGap, int lastGap, CancellationToken ct)
    {
        long length = RandomAccess.GetLength(handle);
        bool gaps = firstGap >= 0;
        long joined = JoinedLength(parts);
        bool fits = layout == AssemblyMode.Offset || fileSize > 0 ? length == fileSize : gaps ? length > joined : length == joined;
        if (!fits) return false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        int placed = 0;
        try
        {
            if (layout == AssemblyMode.Offset)
            {
                foreach (var part in parts)
                {
                    if (!IsAt(part.Offset, part)) return false;
                }
                return placed > 0;
            }
            long head = 0;
            int k = 0;
            for (; k < parts.Count && (!gaps || parts[k].Index < firstGap); k++)
            {
                if (!IsAt(head, parts[k])) return false;
                head += parts[k].Size;
            }
            long tail = length;
            for (int j = parts.Count - 1; gaps && j >= k && parts[j].Index > lastGap; j--)
            {
                tail -= Math.Max(0, parts[j].Size);
                if (tail < head || !IsAt(tail, parts[j])) return false;
            }
            return placed > 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        bool IsAt(long offset, RecordedPart part)
        {
            if (offset < 0 || part.Size < 0 || offset > length - part.Size || RangeCrc(handle, offset, part.Size, buffer, ct) != part.Crc) return false;
            placed++;
            return true;
        }
    }

    /// <summary>Which parts lie at their recorded offset in <paramref name="path"/> with their recorded CRC.</summary>
    private static bool[] VerifyAtOffsets(string path, RestorePlan plan, CancellationToken ct)
    {
        var parts = plan.Parts;
        var verified = new bool[parts.Length];
        var order = new int[parts.Length];
        var offsets = new long[parts.Length];
        for (int k = 0; k < parts.Length; k++)
        {
            order[k] = k;
            offsets[k] = parts[k].Offset;
        }
        Array.Sort(offsets, order); // read front to back
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = Math.Min(RandomAccess.GetLength(handle), plan.FileSize);
            foreach (int k in order)
            {
                var part = parts[k];
                if (part.Offset < 0 || part.Size < 0 || part.Offset > length - part.Size) continue;
                verified[k] = RangeCrc(handle, part.Offset, part.Size, buffer, ct) == part.Crc;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return verified;
    }

    /// <summary>CRC of <paramref name="size"/> bytes at <paramref name="offset"/>; null when the file ends before.</summary>
    private static uint? RangeCrc(SafeFileHandle handle, long offset, int size, byte[] buffer, CancellationToken ct)
    {
        uint crc = 0;
        long position = offset, end = offset + size;
        while (position < end)
        {
            ct.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - position)), position);
            if (read <= 0) return null;
            crc = Crc32.Update(crc, buffer.AsSpan(0, read));
            position += read;
        }
        return crc;
    }

    /// <summary>
    /// Copies the parts of a spool-mode output (the Done segments joined in segment order) back into their spool files;
    /// a part whose CRC does not match is not kept.
    /// </summary>
    private static bool[] SplitIntoSpool(string path, RestorePlan plan, FilePaths paths, CancellationToken ct)
    {
        var parts = plan.Parts;
        var verified = new bool[parts.Length];
        TryDeleteDirectory(paths.Spool); // leftovers of an interrupted attempt
        Directory.CreateDirectory(paths.Spool);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using var source = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = RandomAccess.GetLength(source);
            long position = 0;
            for (int k = 0; k < parts.Length; k++)
            {
                var part = parts[k];
                if (part.Size < 0) continue;
                long start = position;
                position += part.Size;
                if (start > length - part.Size) continue;
                string target = Path.Combine(paths.Spool, SpoolFileName(plan.NumbersUnique, part.Number, part.Index));
                if (CopyRange(source, start, part.Size, target, buffer, ct) == part.Crc) verified[k] = true;
                else TryDeleteFile(target);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return verified;
    }

    /// <summary>Copies a range into a new file and returns its CRC; null when the source ends before.</summary>
    private static uint? CopyRange(SafeFileHandle source, long offset, int size, string target, byte[] buffer, CancellationToken ct)
    {
        using var output = File.OpenHandle(target, FileMode.Create, FileAccess.Write, FileShare.None);
        uint crc = 0;
        long copied = 0;
        while (copied < size)
        {
            ct.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(source, buffer.AsSpan(0, (int)Math.Min(buffer.Length, size - copied)), offset + copied);
            if (read <= 0) return null;
            RandomAccess.Write(output, buffer.AsSpan(0, read), copied);
            crc = Crc32.Update(crc, buffer.AsSpan(0, read));
            copied += read;
        }
        return crc;
    }

    /// <summary>Which parts are in the spool folder with their recorded size and CRC (the others are removed).</summary>
    private static bool[] VerifySpoolFiles(RestorePlan plan, FilePaths paths, CancellationToken ct)
    {
        var parts = plan.Parts;
        var verified = new bool[parts.Length];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            for (int k = 0; k < parts.Length; k++)
            {
                var part = parts[k];
                string path = Path.Combine(paths.Spool, SpoolFileName(plan.NumbersUnique, part.Number, part.Index));
                try
                {
                    using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    verified[k] = RandomAccess.GetLength(handle) == part.Size && RangeCrc(handle, 0, part.Size, buffer, ct) == part.Crc;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                }
                if (!verified[k]) TryDeleteFile(path);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return verified;
    }

    /// <summary>Applies the restore: verified parts stay Done, everything else downloads again. Null when the job was removed.</summary>
    private RestoreSummary? ApplyRestoreLocked(FileState file, RestorePlan plan, RestoreResult result)
    {
        var job = file.Job;
        file.Restoring = false;
        ReleaseBusyLocked(job);
        if (job.Removed || !file.NeedsRestore) return null;
        file.NeedsRestore = false;
        bool unrecorded = file.UnrecordedOutput;
        file.UnrecordedOutput = false;
        file.UnrecordedRetry = false;
        var download = file.File;
        if (result.Kind == RestoreKind.Failed)
        {
            // Nothing was changed on disk: back to the finished state; the user can retry once the output is free.
            download.Status = file.RestoreFrom;
            if (unrecorded && download.Error is null)
            {
                download.Error = $"It was finished before the app ended, but could not be checked ({result.Detail}); retry the job";
            }
            if (!download.Paused) job.OpenFiles = Math.Max(0, job.OpenFiles - 1);
            TouchFileLocked(file);
            CheckJobCompleteLocked(job);
            return new RestoreSummary(0, 0, 0);
        }
        if (result is { Kind: RestoreKind.InPlace, Detail: { } inPlace })
        {
            // Finished right before the app ended and found where it was put: finalization checks it there, after the
            // segments the queue had not recorded were downloaded to be compared with it.
            var segments = file.Segments;
            bool[]? pending = null;
            for (int i = 0; i < segments.Count; i++)
            {
                if (segments[i].State == SegmentState.Pending) (pending ??= new bool[segments.Count])[i] = true;
            }
            lock (file.IoGate)
            {
                file.Mode = result.Mode;
                file.AssemblySize = result.Mode == AssemblyMode.Offset ? download.FileSize : 0;
                file.SpoolReady = false;
                file.FreshPart = true;
                file.InPlacePending = pending;
            }
            if (pending is not null) file.FirstKind = KeptFirstKind(file);
            file.InPlaceOutput = inPlace;
            file.VerifyParts = false; // every part was just checked
            FinishResetLocked(file);
            return new RestoreSummary(file.Done, file.Pending, 0);
        }

        int unverified = 0;
        if (result is { Kind: RestoreKind.Restored, Verified: { } verified })
        {
            var segments = file.Segments;
            var good = new bool[segments.Count];
            for (int k = 0; k < plan.Parts.Length; k++)
            {
                if (verified[k]) good[plan.Parts[k].Index] = true;
                else unverified++;
            }
            var errors = file.ErrorSegments;
            file.Fallbacks = null;
            for (int i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];
                if (segment.State == SegmentState.Pending) continue;
                if (good[i])
                {
                    if (errors is null || !errors.Contains(i)) continue; // intact: stays Done
                    // Kept with errors: fetched again, its data stays in reserve in case no server has a better copy.
                    (file.Fallbacks ??= new Dictionary<int, SegmentFallback>())[i] = FallbackOf(segment);
                }
                ResetSegment(segment);
            }
            lock (file.IoGate)
            {
                file.Mode = result.Mode;
                file.AssemblySize = result.Mode == AssemblyMode.Offset ? download.FileSize : 0;
                file.SpoolReady = false;
                file.FreshPart = false;
            }
            file.FirstKind = KeptFirstKind(file);
            file.Deferred = null;
            file.ErrorSegments = null;
            file.HadErrors = false;
            file.ErrorsFromLoad = false;
            file.VerifyParts = false; // every kept part was just checked
            file.FromOutput = true; // the user had this data as a file: removing the job without its files keeps it
            // ... under the name it had (post-processing may have given the file its real name).
            if (result.Detail is { } from) download.RetriedFrom = from;
            download.Error = null;
            download.OutputPath = null;
        }
        else
        {
            StartOverLocked(file);
        }
        FinishResetLocked(file);
        return new RestoreSummary(file.Done, file.Pending, unverified);
    }

    /// <summary>Forgets everything downloaded for the file: it is fetched again from its first segment.</summary>
    private static void StartOverLocked(FileState file)
    {
        foreach (var segment in file.Segments) ResetSegment(segment);
        lock (file.IoGate)
        {
            file.Mode = AssemblyMode.Unknown;
            file.AssemblySize = 0;
            file.SpoolReady = false;
            file.FreshPart = false;
            file.InPlacePending = null;
        }
        file.Epoch++;
        file.FirstKind = FirstPartKind.Unknown;
        file.NameLearned = false;
        file.Deferred = null;
        file.Fallbacks = null;
        file.ErrorSegments = null;
        file.HadErrors = false;
        file.ErrorsFromLoad = false;
        file.VerifyParts = false;
        file.FromOutput = false;
        file.InPlaceOutput = null;
        file.PartsTotal = 0;
        var download = file.File;
        download.FileSize = 0;
        download.FileCrc = null;
        download.Error = null;
        download.OutputPath = null;
        download.RetriedFrom = null;
    }

    /// <summary>The file downloads again: status, counters, cursors and routing are brought up to date.</summary>
    private void FinishResetLocked(FileState file)
    {
        var download = file.File;
        var segments = file.Segments;
        download.Status = download.Paused ? FileStatus.Skipped : FileStatus.Queued;
        file.FirstPassDone = segments.Count > 0 && segments[0].State != SegmentState.Pending;
        file.Recount();
        TouchFileLocked(file);
        ReactivateFileLocked(file);
        if (file.Pending == 0) ScheduleFinalizeLocked(file);
    }

    /// <summary>
    /// Encoding of the first part when the restore kept it (Unknown when it is fetched again): as seen in this session,
    /// else as stored.
    /// </summary>
    private static FirstPartKind KeptFirstKind(FileState file)
    {
        var segments = file.Segments;
        if (segments.Count == 0 || segments[0].State != SegmentState.Done) return FirstPartKind.Unknown;
        return file.FirstKind is FirstPartKind.YEnc or FirstPartKind.UU ? file.FirstKind : FirstKindOf(file.File);
    }

    /// <summary>The data of a Done segment, kept in reserve while a retry fetches it again.</summary>
    private static SegmentFallback FallbackOf(DownloadSegment segment) =>
        new(segment.DecodedOffset, segment.DecodedSize, segment.DecodedCrc,
            (segment.Attempts & UUEncodedMark) != 0 ? BodyEncoding.UUEncode : BodyEncoding.YEnc);

    private void LogRestore(RestorePlan plan, RestoreResult result, RestoreSummary summary)
    {
        string name = plan.FileName;
        switch (result.Kind)
        {
            case RestoreKind.InPlace when plan.Parts.Length == 0:
                _log.Info(LogSource,
                    $"\"{name}\" may have been finished before the app ended, before the queue saved any of its parts: \"{Path.GetFileName(result.Detail)}\" is kept as it is, and its {summary.ToFetch} segment(s) are downloaded to check it.");
                break;
            case RestoreKind.StartOver when plan.Unrecorded && plan.Parts.Length == 0 && result.LeftAlone is null:
                _log.Debug(LogSource, $"\"{name}\": no file in the job folder holds its data; it is downloaded.");
                break;
            case RestoreKind.InPlace when summary.ToFetch > 0:
                _log.Info(LogSource,
                    $"\"{name}\" was finished before the app ended, but the queue had not saved all of its parts: \"{Path.GetFileName(result.Detail)}\" is kept as it is, and the {summary.ToFetch} segment(s) the queue lacks are downloaded to check it.");
                break;
            case RestoreKind.InPlace:
                _log.Info(LogSource, $"\"{name}\" was finished before the app ended: \"{Path.GetFileName(result.Detail)}\" holds every downloaded part and is kept.");
                break;
            case RestoreKind.Failed when plan.Unrecorded:
                _log.Warn(LogSource, $"\"{name}\" was finished before the app ended, but could not be checked ({result.Detail}); close programs that use it and retry the job.");
                break;
            case RestoreKind.StartOver when result.LeftAlone is { } kept:
                _log.Warn(LogSource, $"\"{kept}\" is left as it is ({result.Why}); \"{name}\" is downloaded again.");
                break;
            case RestoreKind.StartOver when plan.Unrecorded:
                _log.Info(LogSource, $"\"{name}\": no file in the job folder holds the data downloaded before the app ended; it is downloaded again.");
                break;
            case RestoreKind.Failed:
                _log.Warn(LogSource, $"Could not retry \"{name}\" ({result.Detail}); close programs that use it and retry.");
                break;
            case RestoreKind.StartOver:
                _log.Info(LogSource, $"Retrying \"{name}\": nothing downloaded is left, so it is downloaded again.");
                break;
            default:
                if (result.LeftAlone is { } left) _log.Warn(LogSource, $"\"{left}\" is left as it is ({result.Why}).");
                if (summary.Unverified > 0)
                {
                    _log.Warn(LogSource,
                        $"\"{name}\": {summary.Unverified} downloaded segment(s) no longer match the saved file; they are downloaded again.");
                }
                _log.Info(LogSource, $"Retrying \"{name}\": {summary.Kept} segment(s) kept, {summary.ToFetch} to download.");
                break;
        }
    }
}
