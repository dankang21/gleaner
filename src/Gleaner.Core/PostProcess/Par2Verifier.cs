using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.PostProcess;

/// <summary>
/// Verification: for each file, check "folder\Name" (sanitized) by full MD5; when missing or wrong, scan the other
/// files in the folder by length + 16k MD5 to find renamed copies; for damaged files find bad blocks with IFSC
/// (MD5 + CRC32 per slice, last slice zero-padded); without IFSC the whole file counts as bad. A file that is neither
/// intact anywhere nor present under its own name with a good slice may have a damaged copy under another name (an
/// obfuscated download with a bad article): files of its length are checked slice by slice at the PAR2 positions, those
/// sharing its 16k MD5 first, the others (damage within the first 16 KiB) up to a byte budget. Such a copy is reported
/// Damaged with FoundPath set to it, so only its bad slices need recovery blocks. A file under its name none of whose
/// slices matches is its damaged copy only as a last resort (see step 3).
/// </summary>
public static class Par2Verifier
{
    /// <summary>Most zero padding hashed per verification (see <see cref="PaddingBudget"/>).</summary>
    internal const long DefaultPaddingBudget = 4L << 30;

    /// <summary>Copies examined per missing file among the files sharing its length (and 16k MD5).</summary>
    private const int MaxCopiesPerFile = 4;

    /// <summary>Bytes of same-length files with another 16k MD5 scanned beyond twice the size of the missing files.</summary>
    private const long ExtraScanBytes = 64L << 20;

    private static readonly byte[] Zero16KMd5 = MD5.HashData(new byte[FileHashing.First16K]);

    public static Par2VerifyResult Verify(Par2Set set, string folder, IProgress<double>? progress = null, CancellationToken ct = default) =>
        Verify(set, folder, progress, DefaultPaddingBudget, null, null, ct);

    internal static Par2VerifyResult Verify(Par2Set set, string folder, IProgress<double>? progress, long paddingBudget, CancellationToken ct) =>
        Verify(set, folder, progress, paddingBudget, null, null, ct);

    /// <param name="own">
    /// When set, tells the files the caller may change (a download job's files) from the others (the folder may be shared
    /// with other downloads and the user's own files): only its files are taken for renamed copies (which get moved to
    /// their PAR2 names) and examined as damaged files under their PAR2 names (which get repaired in place). Any other file
    /// is used read-only: an intact file under its PAR2 name, a damaged copy under another name. Null: every file counts.
    /// </param>
    /// <param name="savedDamaged">
    /// With <paramref name="own"/>: the caller's files that were saved with data missing or damaged. A file of the caller's
    /// under the name of a file of the set, of that file's length but without one matching slice, is taken for its damaged
    /// copy only when it is one of these: any other such file may be another file of the same size (another download that
    /// has the name, the file of another PAR2 set).
    /// </param>
    internal static Par2VerifyResult Verify(Par2Set set, string folder, IProgress<double>? progress, long paddingBudget, Func<string, bool>? own,
        Func<string, bool>? savedDamaged, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        string root = Path.GetFullPath(folder);
        IReadOnlyList<Par2FileDescription> files = set.Files;
        var result = new Par2VerifyResult
        {
            TotalBlocks = set.TotalBlocks,
            RecoveryBlocksAvailable = set.IsComplete ? set.RecoverySlices.Count : 0,
        };

        string[] targets = Par2Format.TargetPaths(files, root);
        var results = new Par2FileResult[files.Count];
        for (int i = 0; i < files.Count; i++) results[i] = new Par2FileResult { File = files[i], State = Par2FileState.Missing };

        var par2Files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in set.Par2Files)
        {
            string? full = Par2Format.TryGetFullPath(p);
            if (full is not null) par2Files.Add(full);
        }

        double totalBytes = files.Sum(f => (double)Math.Max(0, f.Length));
        var tracker = new ProgressTracker(progress is null ? null : progress.Report, totalBytes);
        var fullHashes = new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var po = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = HashParallelism };

        // 1) Files under their own (sanitized) names.
        Parallel.For(0, files.Count, po, i =>
        {
            string path = targets[i];
            if (par2Files.Contains(path)) return;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != files[i].Length) return;
            byte[]? md5 = FileHashing.TryMd5(path, tracker, ct);
            if (md5 is null) return;
            fullHashes[path] = md5;
            if (md5.AsSpan().SequenceEqual(files[i].Md5))
            {
                results[i].State = Par2FileState.Ok;
                results[i].FoundPath = path;
            }
        });

        // 2) Intact copies under other names (obfuscated posts, renamed files).
        var pending = new List<int>();
        for (int i = 0; i < files.Count; i++)
        {
            if (results[i].State != Par2FileState.Ok) pending.Add(i);
        }
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Candidates? candidates = pending.Count > 0
            ? FindRenamedCopies(files, results, pending, root, par2Files, fullHashes, claimed, own, tracker, po, ct)
            : null;

        // 3) Damaged copies under their own names: locate the bad slices. A file of which no slice matches holds none of the
        //    file's data where it is looked for: it may be an unrelated file that must never be replaced. Of another length
        //    it is not taken for a copy (the file is missing); of the file's length (and, for a caller that tells its files
        //    from others, saved damaged) it is, but only when no copy with a good slice turns up under another name (step 4).
        //    A file that is not the caller's is never repaired in place (step 4 may still read it as a damaged copy).
        var damaged = pending.Where(i => results[i].State == Par2FileState.Missing
            && !par2Files.Contains(targets[i]) && !claimed.Contains(targets[i]) && (own is null || own(targets[i])) && File.Exists(targets[i])).ToList();
        var padding = new PaddingBudget(paddingBudget);
        var noGoodSlice = new List<int>?[files.Count];
        Parallel.ForEach(damaged, po, i =>
        {
            List<int> bad = FindBadBlocks(files[i], targets[i], set.SliceSize, tracker, ct, padding);
            if (bad.Count >= files[i].BlockCount)
            {
                bool sameLength = FileHashing.TryGetLength(targets[i]) == files[i].Length;
                if (sameLength && (own is null || savedDamaged?.Invoke(targets[i]) == true)) noGoodSlice[i] = bad;
                return;
            }
            results[i].State = Par2FileState.Damaged;
            results[i].FoundPath = targets[i];
            results[i].BadBlocks.AddRange(bad);
        });

        // 4) Damaged copies under other names.
        if (candidates is not null) FindDamagedCopies(set, results, candidates, own, tracker, padding, po, ct);

        // 5) Last resort: the file under its name that holds none of the file's data where it is looked for (unless step 4
        //    found it to be a damaged copy of another file of the set).
        var found = new HashSet<string>(results.Where(r => r.FoundPath is not null).Select(r => r.FoundPath!), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            if (noGoodSlice[i] is not { } bad || results[i].State != Par2FileState.Missing || found.Contains(targets[i])) continue;
            results[i].State = Par2FileState.Damaged;
            results[i].FoundPath = targets[i];
            results[i].BadBlocks.AddRange(bad);
        }

        result.Files.AddRange(results);
        progress?.Report(1.0);
        return result;
    }

    /// <summary>Renames intact renamed files back to their PAR2 names (when the target name is free). Returns count.</summary>
    public static int RestoreRenamedFiles(Par2VerifyResult result, string folder) => RestoreRenamedFiles(result, folder, replaceDamagedOccupants: false);

    /// <summary>
    /// Renames Renamed files to their PAR2 names. Swapped names (a target held by another renamed file) are resolved via a
    /// temporary name. With <paramref name="replaceDamagedOccupants"/>, a target occupied by a file that is not intact data
    /// of any file of the set, not a PAR2 file, and plausibly a damaged copy (<see cref="IsPlausibleCopy"/>, or the caller's
    /// download saved damaged) is moved aside, the intact copy moved in, and the damaged copy deleted afterwards. Any other
    /// occupant is left alone (the file stays Renamed). Updates the results (State Ok, FoundPath).
    /// </summary>
    internal static int RestoreRenamedFiles(Par2VerifyResult result, string folder, bool replaceDamagedOccupants, long sliceSize = 0) =>
        RestoreRenamedFiles(result, folder, replaceDamagedOccupants, sliceSize, null, null);

    /// <param name="own">
    /// When set, only the files it accepts are moved, and only an occupant it accepts is replaced: a renamed copy that is
    /// not the caller's stays where it is, and a target held by a file that is not the caller's keeps that file (the copy
    /// stays Renamed). See <see cref="Verify(Par2Set, string, IProgress{double}?, long, Func{string, bool}?, Func{string, bool}?, CancellationToken)"/>.
    /// </param>
    /// <param name="savedDamaged">
    /// With <paramref name="own"/>: the caller's files saved damaged. Such an occupant is the file's damaged download, whatever
    /// its length (parts joined without a missing one), and is replaced; any other occupant only when a slice of it matches.
    /// </param>
    internal static int RestoreRenamedFiles(Par2VerifyResult result, string folder, bool replaceDamagedOccupants, long sliceSize,
        Func<string, bool>? own, Func<string, bool>? savedDamaged)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        string root = Path.GetFullPath(folder);
        List<Par2FileResult> all = result.Files;
        string[] targets = Par2Format.TargetPaths(all.Select(r => r.File).ToList(), root);
        var pending = new List<int>();
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].State == Par2FileState.Renamed && all[i].FoundPath is not null && (own is null || own(all[i].FoundPath!))) pending.Add(i);
        }

        int renamed = 0;
        int guard = (pending.Count * 4) + 8;
        while (pending.Count > 0 && guard-- > 0)
        {
            bool progress = false;
            for (int n = pending.Count - 1; n >= 0; n--)
            {
                int i = pending[n];
                Par2FileResult r = all[i];
                string target = targets[i];
                if (Par2Format.PathEquals(r.FoundPath, target))
                {
                    r.State = Par2FileState.Ok;
                    r.FoundPath = target;
                    pending.RemoveAt(n);
                    progress = true;
                }
                else if (!File.Exists(target) && !Directory.Exists(target) && TryMove(r.FoundPath!, target))
                {
                    r.State = Par2FileState.Ok;
                    r.FoundPath = target;
                    pending.RemoveAt(n);
                    renamed++;
                    progress = true;
                }
            }
            if (progress) continue;

            // A target held by another pending file's data (swapped names): move that data to a temporary name first.
            foreach (int i in pending)
            {
                int holder = pending.FirstOrDefault(j => j != i && Par2Format.PathEquals(all[j].FoundPath, targets[i]), -1);
                if (holder < 0) continue;
                Par2FileResult h = all[holder];
                string temp = FileNames.MakeUnique(root, Path.GetFileName(h.FoundPath!) + ".gleaner-rename");
                if (TryMove(h.FoundPath!, temp))
                {
                    h.FoundPath = temp;
                    progress = true;
                    break;
                }
            }
            if (progress || !replaceDamagedOccupants) continue;

            for (int n = 0; n < pending.Count && !progress; n++)
            {
                int i = pending[n];
                string target = targets[i];
                if (!File.Exists(target) || all.Any(o => Par2Format.PathEquals(o.FoundPath, target))) continue;
                if (own is not null && !own(target)) continue;
                if (Par2Format.IsPar2FileName(target) || FileHashing.HasPar2Magic(target)) continue;
                bool download = own is not null && savedDamaged?.Invoke(target) == true;
                if (!download && !IsPlausibleCopy(all[i].File, target, sliceSize, sameLength: own is null)) continue;
                string backup = FileNames.MakeUnique(root, Path.GetFileName(target) + ".damaged");
                if (!TryMove(target, backup)) continue;
                if (!TryMove(all[i].FoundPath!, target))
                {
                    TryMove(backup, target);
                    continue;
                }
                TryDelete(backup);
                all[i].State = Par2FileState.Ok;
                all[i].FoundPath = target;
                pending.RemoveAt(n);
                renamed++;
                progress = true;
            }
            if (!progress) break;
        }
        return renamed;
    }

    /// <summary>
    /// True when <paramref name="path"/> looks like a (damaged) copy of <paramref name="file"/>: at least one slice matching
    /// its IFSC checksum, or the same length when <paramref name="sameLength"/> says that is enough. Anything else may be an
    /// unrelated file and is never replaced or deleted.
    /// </summary>
    internal static bool IsPlausibleCopy(Par2FileDescription file, string path, long sliceSize, bool sameLength)
    {
        long length = FileHashing.TryGetLength(path);
        if (length < 0) return false;
        if (sameLength && length == file.Length) return true;
        return sliceSize > 0 && file.BlockCount > 0
            && FindBadBlocks(file, path, sliceSize, null, CancellationToken.None, new PaddingBudget(256L << 20)).Count < file.BlockCount;
    }

    internal static int HashParallelism => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>Files of the folder whose length is that of a file not found intact under its own name, sorted by path.</summary>
    private sealed class Candidates(List<(string Path, long Length)> files, ConcurrentDictionary<string, Id16> first16K)
    {
        public List<(string Path, long Length)> Files { get; } = files;
        /// <summary>MD5 of the first 16 KiB of each readable candidate.</summary>
        public ConcurrentDictionary<string, Id16> First16K { get; } = first16K;
    }

    /// <summary>
    /// Finds intact copies under other names (only the caller's files when <paramref name="own"/> is set: they get moved)
    /// and returns every file of a wanted length, which <see cref="FindDamagedCopies"/> examines next.
    /// </summary>
    private static Candidates? FindRenamedCopies(IReadOnlyList<Par2FileDescription> files, Par2FileResult[] results, List<int> pending, string root,
        HashSet<string> par2Files, ConcurrentDictionary<string, byte[]> fullHashes, HashSet<string> claimed, Func<string, bool>? own,
        ProgressTracker tracker, ParallelOptions po, CancellationToken ct)
    {
        var wanted = new HashSet<(long Length, Id16 Hash16K)>();
        foreach (int i in pending)
        {
            if (files[i].Md5First16K.Length == 16) wanted.Add((files[i].Length, Id16.Read(files[i].Md5First16K)));
        }
        if (wanted.Count == 0) return null;
        var lengths = new HashSet<long>(wanted.Select(w => w.Length));

        var okPaths = new HashSet<string>(results.Where(r => r.State == Par2FileState.Ok && r.FoundPath is not null).Select(r => r.FoundPath!),
            StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string Path, long Length)>();
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = FileAttributes.Directory };
            foreach (FileInfo info in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                string path = info.FullName;
                if (!lengths.Contains(info.Length) || Par2Format.IsPar2FileName(path) || par2Files.Contains(path) || okPaths.Contains(path)) continue;
                // A repair's temporary file (being written, or left by a crash for the next repair to remove) is no copy.
                if (path.EndsWith(Par2Repairer.TempSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                candidates.Add((path, info.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        candidates.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));

        var first16K = new ConcurrentDictionary<string, Id16>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(candidates, po, c =>
        {
            byte[]? h = FileHashing.TryMd5First16K(c.Path);
            if (h is not null) first16K[c.Path] = Id16.Read(h);
        });

        var byKey = new Dictionary<(long, Id16), List<string>>();
        foreach ((string path, long length) in candidates)
        {
            if (!first16K.TryGetValue(path, out Id16 h16) || !wanted.Contains((length, h16))) continue;
            if (own is not null && !own(path)) continue;
            if (!byKey.TryGetValue((length, h16), out List<string>? list)) byKey[(length, h16)] = list = new List<string>();
            list.Add(path);
        }

        var toHash = byKey.Values.SelectMany(l => l).Where(p => !fullHashes.ContainsKey(p)).ToList();
        Parallel.ForEach(toHash, po, path =>
        {
            byte[]? h = FileHashing.TryMd5(path, tracker, ct);
            if (h is not null) fullHashes[path] = h;
        });

        foreach (int i in pending)
        {
            Par2FileDescription f = files[i];
            if (f.Md5First16K.Length != 16 || !byKey.TryGetValue((f.Length, Id16.Read(f.Md5First16K)), out List<string>? list)) continue;
            foreach (string path in list)
            {
                if (claimed.Contains(path) || !fullHashes.TryGetValue(path, out byte[]? h) || !h.AsSpan().SequenceEqual(f.Md5)) continue;
                results[i].State = Par2FileState.Renamed;
                results[i].FoundPath = path;
                claimed.Add(path);
                break;
            }
        }
        return new Candidates(candidates, first16K);
    }

    /// <summary>
    /// Finds damaged copies under other names for the files that are still missing (they have IFSC checksums): every
    /// candidate of a missing file's length is read once, its slices hashed at their positions and compared with the
    /// checksums of each missing file of that length. Candidates sharing a missing file's 16k MD5 are examined first (up
    /// to <see cref="MaxCopiesPerFile"/> per file); the others (up to as many) only within twice the size of the missing
    /// files plus <see cref="ExtraScanBytes"/>, so a download folder full of unrelated files of the same size costs a
    /// bounded amount of reading, and the checksums held stay below 8 × the set's input slices (at most 32768). Each file
    /// gets the copy with the most good slices and each copy serves one file. A copy needs at least one good slice that is
    /// not all zeros, or a matching 16 KiB hash of data that is not all zeros (then it may have no good slice at all: all its
    /// slices are rebuilt): zero-filled regions alone identify nothing. With <paramref name="own"/>, the caller's files are
    /// examined and matched first: a copy the job downloaded is the one repaired (and superseded), another file only when
    /// the job has none.
    /// </summary>
    private static void FindDamagedCopies(Par2Set set, Par2FileResult[] results, Candidates candidates, Func<string, bool>? own,
        ProgressTracker tracker, PaddingBudget padding, ParallelOptions po, CancellationToken ct)
    {
        IReadOnlyList<Par2FileDescription> files = set.Files;
        long sliceSize = set.SliceSize;
        var byLength = new Dictionary<long, List<int>>();
        var keys = new Dictionary<(long Length, Id16 Hash16K), int>();
        long missingBytes = 0;
        for (int i = 0; i < files.Count; i++)
        {
            Par2FileDescription f = files[i];
            if (results[i].State != Par2FileState.Missing || f.BlockCount <= 0 || f.Blocks is null || f.Blocks.Length != f.BlockCount
                || f.Md5First16K.Length != 16)
            {
                continue;
            }
            if (!byLength.TryGetValue(f.Length, out List<int>? list)) byLength[f.Length] = list = new List<int>();
            list.Add(i);
            (long, Id16) key = (f.Length, Id16.Read(f.Md5First16K));
            keys[key] = keys.GetValueOrDefault(key) + 1;
            missingBytes = Math.Min(missingBytes + f.Length, long.MaxValue / 4);
        }
        if (byLength.Count == 0 || sliceSize <= 0) return;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Par2FileResult r in results)
        {
            if (r.FoundPath is not null) used.Add(r.FoundPath);
        }

        // Same 16 KiB hash first (a damaged copy almost certainly), then the rest within the budget.
        var scan = new List<(string Path, long Length)>();
        var others = new List<(string Path, long Length)>();
        var perKey = new Dictionary<(long, Id16), int>();
        var perLength = new Dictionary<long, int>();
        IEnumerable<(string Path, long Length)> ordered = own is null
            ? candidates.Files
            : candidates.Files.Where(c => own(c.Path)).Concat(candidates.Files.Where(c => !own(c.Path)));
        foreach ((string path, long length) in ordered)
        {
            if (!byLength.TryGetValue(length, out List<int>? ofLength) || used.Contains(path)) continue;
            if (candidates.First16K.TryGetValue(path, out Id16 h16) && keys.TryGetValue((length, h16), out int sharing))
            {
                int seen = perKey.GetValueOrDefault((length, h16));
                if (seen >= MaxCopiesPerFile * sharing) continue;
                perKey[(length, h16)] = seen + 1;
                scan.Add((path, length));
            }
            else
            {
                int seen = perLength.GetValueOrDefault(length);
                if (seen >= MaxCopiesPerFile * ofLength.Count) continue;
                perLength[length] = seen + 1;
                others.Add((path, length));
            }
        }
        long budget = (2 * missingBytes) + ExtraScanBytes;
        foreach ((string path, long length) in others)
        {
            if (length > budget) continue;
            budget -= length;
            scan.Add((path, length));
        }
        if (scan.Count == 0) return;

        // CRCs of the (zero-padded) last slices: the padding is hashed for the MD5 only when the CRC already matches.
        var lastSliceCrcs = new Dictionary<long, HashSet<uint>>();
        foreach ((long length, List<int> ofLength) in byLength)
        {
            if (length % sliceSize != 0) lastSliceCrcs[length] = ofLength.Select(i => files[i].Blocks![^1].Crc32).ToHashSet();
        }

        var sums = new Par2BlockChecksum[]?[scan.Count];
        Parallel.For(0, scan.Count, po, n =>
            sums[n] = ReadSliceChecksums(scan[n].Path, scan[n].Length, sliceSize, lastSliceCrcs.GetValueOrDefault(scan[n].Length), padding,
                tracker, ct));

        uint zeroSlice = ZeroCrc(sliceSize);
        var matches = new List<(int File, int Copy, int Good)>();
        for (int n = 0; n < scan.Count; n++)
        {
            if (sums[n] is not { } actual) continue;
            bool hasHead = candidates.First16K.TryGetValue(scan[n].Path, out Id16 head);
            foreach (int i in byLength[scan[n].Length])
            {
                Par2BlockChecksum[] expected = files[i].Blocks!;
                if (actual.Length != expected.Length) continue;
                int good = 0;
                int goodData = 0;
                for (int k = 0; k < expected.Length; k++)
                {
                    if (actual[k].Crc32 != expected[k].Crc32 || !actual[k].Md5.AsSpan().SequenceEqual(expected[k].Md5)) continue;
                    good++;
                    if (expected[k].Crc32 != zeroSlice) goodData++;
                }
                // All slices good but the MD5 differed: the checksums cannot tell where the damage is.
                if (good == expected.Length) continue;
                // Without a good slice of data (a file of one slice, damage in every slice) the first 16 KiB tell.
                bool headMatches = hasHead && head == Id16.Read(files[i].Md5First16K) && !HasZeroHead(files[i]);
                if (goodData > 0 || headMatches) matches.Add((i, n, good));
            }
        }

        bool[] mine = scan.Select(s => own is null || own(s.Path)).ToArray();
        matches.Sort((a, b) => mine[a.Copy] != mine[b.Copy] ? (mine[a.Copy] ? -1 : 1)
            : a.Good != b.Good ? b.Good.CompareTo(a.Good) : a.File != b.File ? a.File.CompareTo(b.File) : a.Copy.CompareTo(b.Copy));
        var taken = new HashSet<int>();
        foreach ((int i, int n, _) in matches)
        {
            if (results[i].State != Par2FileState.Missing || taken.Contains(n)) continue;
            taken.Add(n);
            Par2BlockChecksum[] expected = files[i].Blocks!;
            Par2BlockChecksum[] actual = sums[n]!;
            results[i].State = Par2FileState.Damaged;
            results[i].FoundPath = scan[n].Path;
            for (int k = 0; k < expected.Length; k++)
            {
                if (actual[k].Crc32 != expected[k].Crc32 || !actual[k].Md5.AsSpan().SequenceEqual(expected[k].Md5)) results[i].BadBlocks.Add(k);
            }
        }
    }

    /// <summary>True when the first 16 KiB of <paramref name="file"/> (all of it when shorter) are zeros.</summary>
    private static bool HasZeroHead(Par2FileDescription file)
    {
        if (file.Length >= FileHashing.First16K) return file.Md5First16K.AsSpan().SequenceEqual(Zero16KMd5);
        return file.Length >= 0 && file.Md5First16K.AsSpan().SequenceEqual(MD5.HashData(new byte[file.Length]));
    }

    /// <summary>
    /// CRC-32 and MD5 of every slice of a file that is exactly <paramref name="length"/> bytes long (the last slice
    /// zero-padded). The MD5 of a short last slice is computed only when its CRC is in <paramref name="lastSliceCrcs"/> and
    /// the padding budget allows it, else it is left empty. Null when the file cannot be read or its length changed.
    /// </summary>
    private static Par2BlockChecksum[]? ReadSliceChecksums(string path, long length, long sliceSize, HashSet<uint>? lastSliceCrcs,
        PaddingBudget padding, ProgressTracker tracker, CancellationToken ct)
    {
        long count = (length / sliceSize) + (length % sliceSize != 0 ? 1 : 0);
        if (count <= 0 || count > Gf16.MaxInputSlices) return null;
        var sums = new Par2BlockChecksum[count];
        try
        {
            using SafeFileHandle handle = FileHashing.OpenRead(path);
            if (RandomAccess.GetLength(handle) != length) return null;
            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(sliceSize, FileHashing.BufferSize));
            try
            {
                using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                for (int k = 0; k < count; k++)
                {
                    long start = k * sliceSize;
                    long valid = Math.Min(sliceSize, length - start);
                    uint crc = 0;
                    if (!HashRange(handle, buffer, start, valid, md5, ref crc, ct)) return null;
                    tracker.Add(valid);
                    long zeros = sliceSize - valid;
                    if (zeros > 0)
                    {
                        crc = Crc32.Combine(crc, ZeroCrc(zeros), zeros);
                        if (lastSliceCrcs is null || !lastSliceCrcs.Contains(crc) || !padding.TryTake(zeros))
                        {
                            md5.GetHashAndReset();
                            sums[k] = new Par2BlockChecksum(Array.Empty<byte>(), crc);
                            continue;
                        }
                        HashZeros(md5, buffer, zeros, ct);
                    }
                    sums[k] = new Par2BlockChecksum(md5.GetHashAndReset(), crc);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return sums;
    }

    /// <summary>
    /// Indices of the slices of <paramref name="file"/> whose data at their position in <paramref name="path"/> is wrong.
    /// A slice whose bytes are not all present (truncated file) is bad without being read.
    /// </summary>
    internal static List<int> FindBadBlocks(Par2FileDescription file, string path, long sliceSize, ProgressTracker? tracker, CancellationToken ct,
        PaddingBudget? padding = null)
    {
        int count = file.BlockCount;
        var bad = new List<int>();
        if (count <= 0) return bad;
        Par2BlockChecksum[]? checksums = file.Blocks;
        if (checksums is null || checksums.Length != count || sliceSize <= 0)
        {
            tracker?.Add(file.Length);
            return Enumerable.Range(0, count).ToList();
        }

        try
        {
            using SafeFileHandle handle = FileHashing.OpenRead(path);
            long actual = RandomAccess.GetLength(handle);
            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(sliceSize, FileHashing.BufferSize));
            try
            {
                for (int k = 0; k < count; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    long start = k * sliceSize;
                    long valid = Math.Min(sliceSize, file.Length - start);
                    bool good = actual - start >= valid && CheckBlock(handle, buffer, start, valid, sliceSize, checksums[k], padding, ct);
                    if (!good) bad.Add(k);
                    tracker?.Add(valid);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            // Same length, wrong MD5, yet every slice matches: the checksums cannot localize the damage.
            if (bad.Count == 0 && actual == file.Length) return Enumerable.Range(0, count).ToList();
            return bad;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Enumerable.Range(0, count).ToList();
        }
    }

    /// <summary>
    /// Checks one slice: CRC-32 first, with the zero padding of a short last slice folded in arithmetically
    /// (<see cref="ZeroCrc"/>), then MD5. Hashing that padding for the MD5 draws on <paramref name="padding"/>; once the
    /// budget is spent such slices count as bad (a hostile set of many tiny files with a huge slice size could otherwise
    /// make verification hash terabytes of zeros).
    /// </summary>
    private static bool CheckBlock(SafeFileHandle handle, byte[] buffer, long start, long valid, long sliceSize, Par2BlockChecksum expected,
        PaddingBudget? padding, CancellationToken ct)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        uint crc = 0;
        if (!HashRange(handle, buffer, start, valid, md5, ref crc, ct)) return false;

        long zeros = sliceSize - valid;
        if (zeros > 0) crc = Crc32.Combine(crc, ZeroCrc(zeros), zeros);
        if (crc != expected.Crc32) return false;
        if (zeros > 0)
        {
            if (padding is not null && !padding.TryTake(zeros)) return false;
            HashZeros(md5, buffer, zeros, ct);
        }
        Span<byte> hash = stackalloc byte[16];
        md5.GetHashAndReset(hash);
        return hash.SequenceEqual(expected.Md5);
    }

    /// <summary>Adds <paramref name="valid"/> bytes at <paramref name="start"/> to the MD5 and the CRC; false when the file is shorter.</summary>
    private static bool HashRange(SafeFileHandle handle, byte[] buffer, long start, long valid, IncrementalHash md5, ref uint crc, CancellationToken ct)
    {
        for (long done = 0; done < valid;)
        {
            ct.ThrowIfCancellationRequested();
            Span<byte> chunk = buffer.AsSpan(0, (int)Math.Min(buffer.Length, valid - done));
            if (FileHashing.ReadFully(handle, chunk, start + done) < chunk.Length) return false;
            crc = Crc32.Update(crc, chunk);
            md5.AppendData(chunk);
            done += chunk.Length;
        }
        return true;
    }

    /// <summary>Adds <paramref name="zeros"/> zero bytes (the padding of a short last slice) to the MD5.</summary>
    private static void HashZeros(IncrementalHash md5, byte[] buffer, long zeros, CancellationToken ct)
    {
        buffer.AsSpan(0, (int)Math.Min(buffer.Length, zeros)).Clear();
        for (long left = zeros; left > 0;)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, left);
            md5.AppendData(buffer, 0, n);
            left -= n;
        }
    }

    /// <summary>CRC-32 of <paramref name="length"/> zero bytes in O(log length): the initial register advanced over zeros.</summary>
    internal static uint ZeroCrc(long length) => length <= 0 ? 0 : Crc32.Combine(0xFFFFFFFFu, 0, length) ^ 0xFFFFFFFFu;

    /// <summary>Thread-safe allowance of zero-padding bytes that may still be hashed.</summary>
    internal sealed class PaddingBudget(long bytes)
    {
        private long _left = bytes;

        public bool TryTake(long amount) => Interlocked.Add(ref _left, -amount) >= 0;
    }

    internal static bool TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leftover backup; harmless.
        }
    }
}
