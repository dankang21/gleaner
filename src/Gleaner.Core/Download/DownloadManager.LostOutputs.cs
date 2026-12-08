using System.Buffers;
using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.Download;

// Outputs of finished files that a post-processing run moved without reporting it (the run was stopped or failed, or the
// app ended while it ran, after PAR2 had given files their real names or repaired them under those names) are found
// again in the job folder. Only such a run can have moved them: an output missing at any other time was moved or deleted
// by the user, and the queue leaves that alone.
public sealed partial class DownloadManager
{
    /// <summary>Files looked at in a job folder when outputs are searched for: a bigger folder is not searched.</summary>
    private const int MaxOutputSearchEntries = 20_000;

    /// <summary>Downloaded parts read to recognise an output by its content.</summary>
    private const int OutputSampleParts = 8;

    /// <summary>Downloaded parts read to make sure the file at an output is the one the job saved there.</summary>
    private const int DeleteCheckParts = 3;

    /// <summary>
    /// How much earlier than a moment a file may be stamped and still count as created after it: file systems keep
    /// coarser times than the clock (FAT, network shares).
    /// </summary>
    private static readonly TimeSpan FileTimeSlack = TimeSpan.FromSeconds(2);

    /// <summary>A finished file's output and what recognises its data.</summary>
    private sealed class OutputProbe
    {
        /// <summary>The output as the queue has it.</summary>
        public required string Path { get; init; }

        public required long Length { get; init; }

        /// <summary>Downloaded parts without errors (offset in the output, size, recorded CRC), spread over the file.</summary>
        public required (long Offset, int Size, uint Crc)[] Sample { get; init; }

        /// <summary>The CRC of the whole file PAR2 made whole (see <see cref="MarkRebuiltLocked"/>); null when not known.</summary>
        public uint? Crc { get; init; }
    }

    private enum OutputCheck : byte
    {
        /// <summary>The file holds the job's data.</summary>
        Same,
        Different,
        /// <summary>Nothing tells (no part to compare and no CRC, or the file could not be read).</summary>
        Unknown,
    }

    /// <summary>A post-processing run that may have moved outputs: when it started, and the outputs' creation times then (by path as given).</summary>
    private sealed record RunTrace(DateTime StartedUtc, IReadOnlyDictionary<string, DateTime> Created);

    /// <summary>Creation times of the existing files among <paramref name="paths"/>, by path as given. Call outside the lock.</summary>
    private static Dictionary<string, DateTime> CreationTimesOf(IReadOnlyList<string> paths)
    {
        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (string? path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || result.ContainsKey(path)) continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Exists) result[path] = info.CreationTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
        return result;
    }

    /// <summary>
    /// Points the job's finished files whose outputs a post-processing run moved without reporting it to the files in the
    /// job folder that hold their data now (see <see cref="MatchLostOutputs"/>). <paramref name="run"/>: the run that was
    /// stopped or failed (only outputs that were there when it started are looked for); null when the app ended while a
    /// run went on. Runs outside the lock.
    /// </summary>
    private void FollowLostOutputs(JobState job, RunTrace? run)
    {
        var outputs = new List<string>();
        lock (_lock)
        {
            if (job.Removed && job.Busy == 0) return; // cleaned up already, or about to be
            HashSet<string>? extracted = null;
            if (job.Job.ExtractedArchives is { Count: > 0 } archives)
            {
                extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string archive in archives)
                {
                    extracted.Add(archive);
                    if (FullPathOrNull(archive) is { } full) extracted.Add(full);
                }
            }
            foreach (var file in job.Files)
            {
                var download = file.File;
                if (download.OutputPath is not { } output || download.IsPar2 || download.Status is not (FileStatus.Completed or FileStatus.Damaged))
                {
                    continue;
                }
                if (run is not null && !run.Created.ContainsKey(output)) continue; // gone before the run started
                // An archive deleted after its extraction is gone on purpose.
                if (extracted is not null && (extracted.Contains(output) || (FullPathOrNull(output) is { } full && extracted.Contains(full)))) continue;
                outputs.Add(output);
            }
        }
        if (outputs.Count == 0) return;
        HashSet<string>? missing = null;
        foreach (string output in outputs)
        {
            if (!File.Exists(output)) (missing ??= new HashSet<string>(StringComparer.Ordinal)).Add(output);
        }
        if (missing is null) return;

        var lost = new List<OutputProbe>();
        HashSet<string> claimed;
        string folder;
        DateTime added;
        lock (_lock)
        {
            folder = job.Job.Folder;
            added = job.Job.AddedUtc;
            foreach (var file in job.Files)
            {
                if (file.File.OutputPath is { } output && missing.Contains(output) && file.Finalized && ProbeOf(file, output) is { } probe) lost.Add(probe);
            }
            claimed = ClaimedOutputsLocked(alsoOf: job);
        }
        if (lost.Count == 0) return;

        Dictionary<string, string>? found;
        try
        {
            found = MatchLostOutputs(folder, lost, claimed, run, added);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            _log.Debug(LogSource, $"Could not look for moved files in \"{folder}\": {ex.Message}");
            return;
        }
        if (found is null) return;

        lock (_lock)
        {
            // Taken meanwhile by a file that finished there: not followed.
            var now = ClaimedOutputsLocked(alsoOf: job);
            foreach (var (from, to) in found.ToList())
            {
                if (now.Contains(to)) found.Remove(from);
            }
            FollowMovedFilesLocked(job, found);
        }
        foreach (var (from, to) in found)
        {
            _log.Info(LogSource, $"\"{Path.GetFileName(from)}\" is \"{Path.GetFileName(to)}\" now (moved by post-processing); the queue follows it.");
        }
        if (found.Count > 0) NotifyChanged();
    }

    /// <summary>
    /// The outputs (as recorded and as full paths) of the queue's files except <paramref name="except"/> and the files of
    /// <paramref name="exceptJob"/>: those recorded and those found for files finished right before the app ended.
    /// <paramref name="alsoOf"/>: a job whose outputs count too when it has left the queue.
    /// </summary>
    private HashSet<string> ClaimedOutputsLocked(FileState? except = null, JobState? alsoOf = null, JobState? exceptJob = null)
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in _jobs)
        {
            if (other != exceptJob) AddOutputs(other);
        }
        if (alsoOf is { Removed: true }) AddOutputs(alsoOf);
        return claimed;

        void AddOutputs(JobState state)
        {
            foreach (var file in state.Files)
            {
                if (file == except) continue;
                Add(file.File.OutputPath);
                Add(file.InPlaceOutput);
            }
        }

        void Add(string? output)
        {
            if (output is null) return;
            claimed.Add(output);
            if (FullPathOrNull(output) is { } full) claimed.Add(full);
        }
    }

    private static bool IsClaimed(HashSet<string>? claimed, string path) =>
        claimed is not null && (claimed.Contains(path) || (FullPathOrNull(path) is { } full && claimed.Contains(full)));

    /// <summary>
    /// What recognises the data of each other file of the queue that records <paramref name="path"/> as its output (every
    /// part, see <see cref="ProbeOf"/>), for <see cref="ClaimIsStale"/>: all files but <paramref name="except"/> and the
    /// files of <paramref name="exceptJob"/>. Null when a file is being finished in place there: that claim stands.
    /// </summary>
    private List<OutputProbe?>? ClaimantsLocked(string path, FileState? except = null, JobState? exceptJob = null)
    {
        string? full = FullPathOrNull(path);
        var claimants = new List<OutputProbe?>();
        foreach (var job in _jobs)
        {
            if (job == exceptJob) continue;
            foreach (var file in job.Files)
            {
                if (file == except) continue;
                if (Names(file.InPlaceOutput)) return null;
                if (Names(file.File.OutputPath)) claimants.Add(ProbeOf(file, path, int.MaxValue));
            }
        }
        return claimants;

        bool Names(string? output) =>
            output is not null && (string.Equals(output, path, StringComparison.OrdinalIgnoreCase)
                || (full is not null && FullPathOrNull(output) is { } at && string.Equals(at, full, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Whether the other files that record <paramref name="path"/> (<see cref="ClaimantsLocked"/>) are out of date: the
    /// file there holds the data of none of them (the user moved their file away, and the name was taken since). For a
    /// file PAR2 made whole that includes the CRC of the whole file when it is known: a copy with the parts it downloaded
    /// but not what PAR2 rebuilt (the same release downloaded again, damaged at the same place) is not that file. Their
    /// claim then does not keep the file from the job whose data it holds. Call outside the lock.
    /// </summary>
    private static bool ClaimIsStale(string path, List<OutputProbe?>? claimants, CancellationToken ct) =>
        claimants is { Count: > 0 } && claimants.TrueForAll(probe => CheckOutput(path, probe, ct, wholeCrc: true) == OutputCheck.Different);

    /// <summary>
    /// What recognises the file's data in <paramref name="output"/>: its length and the recorded CRC of at most
    /// <paramref name="sampleParts"/> downloaded parts; for a file PAR2 made whole, the CRC of the whole file when known.
    /// Null when the length is not known.
    /// </summary>
    private static OutputProbe? ProbeOf(FileState file, string output, int sampleParts = OutputSampleParts)
    {
        var download = file.File;
        var segments = file.Segments;
        var errors = file.ErrorSegments;
        // Offset mode always knows the size and records every part at its offset; a spool-mode output is the Done parts
        // joined in segment order, cut or zero-extended to the declared size when there is one.
        bool offsets = download.FileSize > 0;
        int firstGap = -1;
        for (int i = 0; i < segments.Count; i++)
        {
            if (segments[i].State == SegmentState.Done && segments[i].DecodedOffset < 0) offsets = false;
            if (firstGap < 0 && !IsClean(i)) firstGap = i;
        }
        // A part that was never listed (not in the header list or the NZB) is left out of the join like a missing one.
        if (!offsets && UnlistedParts(segments.ConvertAll(s => s.Number), 0, out _, out int afterGap) > 0 && (firstGap < 0 || afterGap < firstGap))
        {
            firstGap = afterGap;
        }
        // Completed with a part missing or kept with errors: PAR2 made it whole, with the length it verified (see
        // MarkRebuiltLocked). In a joined file only the parts before the first gap are still where the join put them.
        bool rebuilt = download.Status == FileStatus.Completed && firstGap >= 0;
        if (rebuilt && !offsets && download.FileSize <= 0) return null;
        var parts = new List<(long Offset, int Size, uint Crc)>();
        long position = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (rebuilt && !offsets && i >= firstGap) break;
            if (segment.State != SegmentState.Done) continue;
            long offset = offsets ? segment.DecodedOffset : position;
            position += Math.Max(0, segment.DecodedSize);
            if (IsClean(i) && segment.DecodedSize > 0) parts.Add((offset, segment.DecodedSize, segment.DecodedCrc));
        }
        long length = download.FileSize > 0 ? download.FileSize : position;
        if (length <= 0) return null;
        if (offsets) parts.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        else if (position > length) parts.RemoveAll(p => p.Offset + p.Size > length); // cut off by the declared size
        return new OutputProbe { Path = output, Length = length, Sample = SampleOf(parts, sampleParts), Crc = rebuilt ? download.FileCrc : null };

        bool IsClean(int i) =>
            segments[i].State == SegmentState.Done && (segments[i].Attempts & KeptWithErrorsMark) == 0 && (errors is null || !errors.Contains(i));
    }

    /// <summary>
    /// Whether <paramref name="probe"/> (of every part of the file) covers the whole file: it was saved whole, every part
    /// downloaded without errors and together the whole file. A file that holds them all holds every byte the job saved
    /// there. False for any other file (a part missing or kept with errors, a file PAR2 rebuilt, data cut or zero-extended
    /// to the declared size).
    /// </summary>
    private static bool IsWholeFile(FileState file, OutputProbe? probe)
    {
        if (file.File.Status != FileStatus.Completed || probe is null) return false;
        long at = 0;
        foreach (var (offset, size, _) in probe.Sample)
        {
            if (offset != at) return false;
            at += size;
        }
        return at == probe.Length;
    }

    /// <summary>At most <paramref name="count"/> parts: the first, the last and others evenly in between.</summary>
    private static (long Offset, int Size, uint Crc)[] SampleOf(List<(long Offset, int Size, uint Crc)> parts, int count)
    {
        if (parts.Count <= count) return parts.ToArray();
        var sample = new (long Offset, int Size, uint Crc)[count];
        for (int k = 0; k < sample.Length; k++) sample[k] = parts[count == 1 ? 0 : (int)((long)k * (parts.Count - 1) / (count - 1))];
        return sample;
    }

    /// <summary>
    /// The files directly in <paramref name="folder"/> (where PAR2 puts the files it renames or rebuilds) that hold the
    /// data of the lost outputs: old path → new path. A file counts when no file of the queue has it as its output, it
    /// has the output's length, and it can be the run's work: with <paramref name="run"/>, it has the creation time the
    /// output had when the run started (a rename keeps it) or was created since (a rewrite); after the app ended during
    /// a run, it is not older than the job (<paramref name="added"/>). It must also hold the recorded CRC of every
    /// sampled part at its place (with no clean part to compare: only a rename counts, with the CRC of the whole file
    /// when it is known). Every file of the output's length is compared (the first sampled part of each is read once, so
    /// a set of many equal-sized volumes is searched quickly). An output that more than one file fits, or a file that
    /// fits more than one output, is not followed; nothing is when the folder is too big to search whole. Call outside
    /// the lock.
    /// </summary>
    private static Dictionary<string, string>? MatchLostOutputs(string folder, List<OutputProbe> lost, HashSet<string> claimed, RunTrace? run,
        DateTime added)
    {
        if (!Directory.Exists(folder)) return null;
        var byLength = new Dictionary<long, List<OutputProbe>>();
        foreach (var probe in lost)
        {
            if (!byLength.TryGetValue(probe.Length, out var list)) byLength[probe.Length] = list = new List<OutputProbe>();
            list.Add(probe);
        }
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        DateTime oldest = (run?.StartedUtc ?? added) - FileTimeSlack;
        var candidates = new Dictionary<OutputProbe, List<(string Path, bool Renamed)>>();
        int seen = 0;
        foreach (var info in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            if (++seen > MaxOutputSearchEntries) return null;
            if (!byLength.TryGetValue(info.Length, out var probes)) continue;
            string path = info.FullName;
            if (claimed.Contains(path)) continue;
            DateTime creation = info.CreationTimeUtc;
            foreach (var probe in probes)
            {
                bool renamed = run is not null && run.Created.TryGetValue(probe.Path, out var before) && before == creation;
                if (!renamed && creation < oldest) continue; // there before the run (or the job): not its work
                if (!candidates.TryGetValue(probe, out var list)) candidates[probe] = list = new List<(string, bool)>();
                list.Add((path, renamed));
            }
        }

        var choice = new Dictionary<OutputProbe, string>();
        var takers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var firstParts = new Dictionary<(string Path, long Offset, int Size), uint?>();
        foreach (var (probe, list) in candidates)
        {
            var fits = new List<(string Path, bool Renamed)>();
            foreach (var candidate in list)
            {
                bool fit = probe.Sample.Length == 0
                    ? candidate.Renamed && (probe.Crc is null || CheckOutput(candidate.Path, probe) == OutputCheck.Same)
                    : FirstPartFits(candidate.Path, probe) && CheckOutput(candidate.Path, probe) == OutputCheck.Same;
                if (fit) fits.Add(candidate);
            }
            int renamedFits = fits.Count(f => f.Renamed);
            string? pick = renamedFits == 1 ? fits.First(f => f.Renamed).Path
                : renamedFits == 0 && fits.Count == 1 ? fits[0].Path
                : null;
            if (pick is null) continue;
            choice[probe] = pick;
            takers[pick] = takers.GetValueOrDefault(pick) + 1;
        }

        Dictionary<string, string>? found = null;
        foreach (var (probe, pick) in choice)
        {
            if (takers[pick] == 1) (found ??= new Dictionary<string, string>(StringComparer.Ordinal))[probe.Path] = pick;
        }
        return found;

        bool FirstPartFits(string path, OutputProbe probe)
        {
            var (offset, size, crc) = probe.Sample[0];
            if (!firstParts.TryGetValue((path, offset, size), out uint? read)) firstParts[(path, offset, size)] = read = CrcOfRange(path, offset, size);
            return read == crc;
        }
    }

    /// <summary>
    /// Whether the file at <paramref name="path"/> holds the data <paramref name="probe"/> describes: its length and every
    /// sampled part with its recorded CRC at its place; without a part to compare (or with <paramref name="wholeCrc"/>),
    /// also the CRC of the whole file when it is known. Call outside the lock.
    /// </summary>
    private static OutputCheck CheckOutput(string path, OutputProbe? probe, CancellationToken ct = default, bool wholeCrc = false)
    {
        if (probe is null) return OutputCheck.Unknown;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = RandomAccess.GetLength(handle);
            if (length != probe.Length) return OutputCheck.Different;
            if (probe.Sample.Length == 0)
            {
                if (probe.Crc is not { } whole) return OutputCheck.Unknown;
                return ComputeCrc(handle, length, ct) == whole ? OutputCheck.Same : OutputCheck.Different;
            }
            foreach (var (offset, size, crc) in probe.Sample)
            {
                if (offset < 0 || size < 0 || offset > length - size) return OutputCheck.Different;
                if (RangeCrc(handle, offset, size, buffer, ct) != crc) return OutputCheck.Different;
            }
            if (wholeCrc && probe.Crc is { } all && ComputeCrc(handle, length, ct) != all) return OutputCheck.Different;
            return OutputCheck.Same;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return OutputCheck.Unknown;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The CRC of <paramref name="size"/> bytes at <paramref name="offset"/> of a file; null when it ends before or cannot be read.</summary>
    private static uint? CrcOfRange(string path, long offset, int size)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return offset < 0 || size < 0 ? null : RangeCrc(handle, offset, size, buffer, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
