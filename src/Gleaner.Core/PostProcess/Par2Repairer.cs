using System.Buffers;
using System.Runtime.InteropServices;
using Gleaner.Core.Common;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.PostProcess;

/// <summary>
/// Native PAR2 Reed-Solomon repair over GF(2^16) (generator 0x1100B), following the PAR 2.0 spec: input slice i gets
/// constant c_i = 2^n_i where n_i is the i-th exponent with gcd(n, 65535) == 1 (skip n divisible by 3, 5, 17, 257);
/// recovery slice with exponent e = Σ c_i^e · D_i (16-bit little-endian words). Missing slices are solved with Gaussian
/// elimination using as many recovery slices as missing input slices. Repaired files are written to temporary files,
/// verified by full MD5, and only then moved into place (damaged originals kept as "*.damaged" until success). The
/// temporary files a repair of the same files left when the process ended during it (a crash) are removed first.
/// Multi-threaded; reports progress 0..1.
/// </summary>
public static class Par2Repairer
{
    /// <summary>Most missing slices solved at once (bounds the matrix: 6·n² bytes, ~400 MB at the limit).</summary>
    internal const int MaxRepairSlices = 8192;

    internal const string TempSuffix = ".gleaner-repair";

    private const int MaxMatrixAttempts = 8;

    /// <summary>Temporary files of the repairs running in this process (a cleanup of leftovers must not take them).</summary>
    private static readonly HashSet<string> ActiveTemps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rebuilds the Missing/Damaged files of <paramref name="verify"/> (a result of <see cref="Par2Verifier.Verify"/> for
    /// <paramref name="set"/>) and restores Renamed files. Returns false, leaving all files untouched, when the data
    /// cannot be repaired (not enough recovery slices, singular matrix, result failing its MD5 check). On success the
    /// verify result is updated (State Ok, FoundPath); the rebuilt file takes the place of its damaged copy under its name,
    /// or of another file there of its length that is no PAR2 file (also when the good slices were read from a copy under
    /// another name); next to any other file there it gets another name (State Renamed). I/O errors and cancellation
    /// throw; temporary files are removed.
    /// </summary>
    public static Task<bool> RepairAsync(Par2Set set, Par2VerifyResult verify, string folder, IProgress<double>? progress = null,
        CancellationToken ct = default) => RepairAsync(set, verify, folder, progress, RsOptions.Default, ct);

    internal static Task<bool> RepairAsync(Par2Set set, Par2VerifyResult verify, string folder, IProgress<double>? progress,
        RsOptions options, CancellationToken ct) => RepairAsync(set, verify, folder, progress, options, null, null, null, ct);

    /// <param name="own">
    /// When set, the files that may be moved or replaced (a download job's files): only such a renamed copy is moved, and
    /// only such a file at a target name is replaced by its repaired data; a file that is not accepted keeps its name and
    /// the repaired file gets another one. Null: every file.
    /// </param>
    /// <param name="savedDamaged">
    /// With <paramref name="own"/>: the caller's files saved damaged. Such a file under a target name is that file's damaged
    /// download, whatever its length: the rebuilt file (or a renamed copy) replaces it.
    /// </param>
    /// <param name="only">
    /// When set, the indices of the Missing/Damaged files to rebuild (the files a job has; null = all). The others are
    /// neither written nor waited for, but their missing slices are unknowns of the same equations: the recovery slices
    /// must cover them too, and the good slices of their damaged copies are read.
    /// </param>
    internal static async Task<bool> RepairAsync(Par2Set set, Par2VerifyResult verify, string folder, IProgress<double>? progress,
        RsOptions options, Func<string, bool>? own, Func<string, bool>? savedDamaged, IReadOnlyCollection<int>? only, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(options);
        IReadOnlyList<Par2FileDescription> files = set.Files;
        if (verify.Files.Count != files.Count) throw new ArgumentException("The verification result does not belong to this PAR2 set.", nameof(verify));
        for (int i = 0; i < files.Count; i++)
        {
            Par2FileDescription f = verify.Files[i].File;
            if (!ReferenceEquals(f, files[i]) && !f.FileId.AsSpan().SequenceEqual(files[i].FileId))
                throw new ArgumentException("The verification result does not belong to this PAR2 set.", nameof(verify));
        }

        string root = Path.GetFullPath(folder);
        var unknown = new List<int>();
        var rebuild = new List<int>();
        var write = new bool[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            if (verify.Files[i].State is not (Par2FileState.Missing or Par2FileState.Damaged)) continue;
            unknown.Add(i);
            if (only is not null && !only.Contains(i)) continue;
            rebuild.Add(i);
            write[i] = true;
        }
        if (rebuild.Count == 0)
        {
            Par2Verifier.RestoreRenamedFiles(verify, root, replaceDamagedOccupants: true, set.SliceSize, own, savedDamaged);
            progress?.Report(1.0);
            return true;
        }

        long sliceSize = set.SliceSize;
        if (!set.IsComplete || sliceSize < 4 || (sliceSize & 3) != 0 || sliceSize > Par2Format.MaxSliceSize) return false;

        // Global input slice numbering: files in Main-packet order, each file's slices in order.
        var first = new int[files.Count];
        int total = 0;
        for (int i = 0; i < files.Count; i++)
        {
            long expected = (files[i].Length / sliceSize) + (files[i].Length % sliceSize != 0 ? 1 : 0);
            if (files[i].Length < 0 || files[i].BlockCount != expected) return false;
            first[i] = total;
            total += files[i].BlockCount;
            if (total > Gf16.MaxInputSlices) return false;
        }

        var isMissing = new bool[total];
        var missing = new List<(int File, int Block)>();
        foreach (int i in unknown)
        {
            Par2FileResult r = verify.Files[i];
            IEnumerable<int> blocks = r.State == Par2FileState.Missing ? Enumerable.Range(0, files[i].BlockCount) : r.BadBlocks.Distinct().Order();
            foreach (int b in blocks)
            {
                if (b < 0 || b >= files[i].BlockCount) return false;
                isMissing[first[i] + b] = true;
                missing.Add((i, b));
            }
        }
        int m = missing.Count;
        if (m > MaxRepairSlices || m > set.RecoverySlices.Count) return false;

        // Present slices: Ok/Renamed files in full, the good slices of damaged files.
        var inputs = new List<RsInput>();
        var inputSlice = new List<int>();
        for (int i = 0; i < files.Count; i++)
        {
            Par2FileResult r = verify.Files[i];
            if (r.State == Par2FileState.Missing) continue;
            string? source = Par2Format.TryGetFullPath(r.FoundPath);
            if (source is null) return false;
            var info = new FileInfo(source);
            if (!info.Exists || (r.State != Par2FileState.Damaged && info.Length != files[i].Length)) return false;
            for (int b = 0; b < files[i].BlockCount; b++)
            {
                if (isMissing[first[i] + b]) continue;
                long offset = b * sliceSize;
                inputs.Add(new RsInput(source, offset, Math.Min(sliceSize, files[i].Length - offset)));
                inputSlice.Add(first[i] + b);
            }
        }
        int present = inputs.Count;

        // The slices to write: all unknowns, or those of the files to rebuild.
        int[] wanted = Enumerable.Range(0, m).Where(k => write[missing[k].File]).ToArray();
        int outputs = wanted.Length;
        bool everything = outputs == m;

        int[] exponents = Array.Empty<int>();
        ushort[][] inverseT = Array.Empty<ushort[]>();
        if (outputs > 0)
        {
            int[] missingSlices = missing.Select(x => first[x.File] + x.Block).ToArray();
            (Par2RecoverySlice[] Chosen, ushort[][] InverseT)? solved = Solve(set.RecoverySlices, missingSlices, sliceSize, ct);
            if (solved is null) return false;
            inverseT = solved.Value.InverseT;
            exponents = solved.Value.Chosen.Select(c => c.Exponent).ToArray();
            foreach (Par2RecoverySlice c in solved.Value.Chosen) inputs.Add(new RsInput(c.Path, c.DataOffset, sliceSize));
        }

        string[] targets = Par2Format.TargetPaths(files, root);
        RemoveLeftoverTemps(root, files, targets);
        var temps = new Dictionary<int, string>();
        var reserved = new List<string>();
        var handles = new Dictionary<int, SafeFileHandle>();
        bool success = false;
        try
        {
            foreach (int i in rebuild)
            {
                // A new file: never truncate one that is there (another download's, in a shared folder).
                (string temp, SafeFileHandle h) = CreateTemp(root, targets[i]);
                reserved.Add(temp);
                temps[i] = temp;
                handles[i] = h;
                RandomAccess.SetLength(h, files[i].Length);
            }

            Action<double>? copyProgress = FileHashing.Range(progress, 0.0, 0.05);
            for (int n = 0; n < rebuild.Count; n++)
            {
                int i = rebuild[n];
                if (verify.Files[i].State == Par2FileState.Damaged) CopyGoodBlocks(verify.Files[i], files[i], sliceSize, handles[i], ct);
                copyProgress?.Invoke((n + 1.0) / rebuild.Count);
            }

            if (outputs > 0)
            {
                void Coefficients(int input, Span<ushort> coefs)
                {
                    if (everything)
                    {
                        AllCoefficients(input, coefs);
                        return;
                    }
                    ushort[] buffer = ArrayPool<ushort>.Shared.Rent(m);
                    try
                    {
                        Span<ushort> all = buffer.AsSpan(0, m);
                        all.Clear();
                        AllCoefficients(input, all);
                        for (int k = 0; k < outputs; k++) coefs[k] = all[wanted[k]];
                    }
                    finally
                    {
                        ArrayPool<ushort>.Shared.Return(buffer);
                    }
                }

                // The coefficients of one input for every unknown slice (coefs is zeroed).
                void AllCoefficients(int input, Span<ushort> coefs)
                {
                    if (input >= present)
                    {
                        inverseT[input - present].CopyTo(coefs);
                        return;
                    }
                    int slice = inputSlice[input];
                    if (m < 16)
                    {
                        for (int k = 0; k < m; k++)
                        {
                            ushort acc = 0;
                            for (int j = 0; j < m; j++) acc ^= Gf16.Multiply(inverseT[j][k], Gf16.SliceFactor(slice, exponents[j]));
                            coefs[k] = acc;
                        }
                        return;
                    }
                    // coefs = Σ_j c_slice^e_j · (column j of the inverse)
                    Span<byte> dst = MemoryMarshal.AsBytes(coefs);
                    for (int j = 0; j < m; j++) Gf16.MulAdd(dst, MemoryMarshal.AsBytes(inverseT[j].AsSpan()), Gf16.SliceFactor(slice, exponents[j]));
                }

                void Sink(int output, long offset, ReadOnlySpan<byte> data)
                {
                    (int file, int block) = missing[everything ? output : wanted[output]];
                    long position = (block * sliceSize) + offset;
                    long remaining = files[file].Length - position;
                    if (remaining <= 0) return;
                    RandomAccess.Write(handles[file], data[..(int)Math.Min(data.Length, remaining)], position);
                }

                await RsEngine.ComputeAsync(inputs, outputs, sliceSize, Coefficients, Sink, options, FileHashing.Range(progress, 0.05, 0.9), ct)
                    .ConfigureAwait(false);
            }

            foreach (SafeFileHandle h in handles.Values) h.Dispose();
            handles.Clear();

            double rebuiltBytes = rebuild.Sum(i => (double)files[i].Length);
            var tracker = new ProgressTracker(FileHashing.Range(progress, 0.9, 1.0), rebuiltBytes);
            foreach (int i in rebuild)
            {
                byte[] md5 = FileHashing.Md5(temps[i], tracker, ct);
                if (!md5.AsSpan().SequenceEqual(files[i].Md5)) return false;
            }

            // Move renamed files first: one of them may occupy the name of a file rebuilt here.
            Par2Verifier.RestoreRenamedFiles(verify, root, replaceDamagedOccupants: true, sliceSize, own, savedDamaged);
            foreach (int i in rebuild)
            {
                Par2FileResult r = verify.Files[i];
                string placed = Place(temps[i], targets[i], r, verify, root, own, savedDamaged);
                temps.Remove(i);
                r.State = Par2Format.PathEquals(placed, targets[i]) ? Par2FileState.Ok : Par2FileState.Renamed;
                r.FoundPath = placed;
                r.BadBlocks.Clear();
            }
            success = true;
            progress?.Report(1.0);
            return true;
        }
        finally
        {
            foreach (SafeFileHandle h in handles.Values) h.Dispose();
            if (!success)
            {
                foreach (string t in temps.Values) Par2Verifier.TryDelete(t);
            }
            lock (ActiveTemps)
            {
                foreach (string t in reserved) ActiveTemps.Remove(t);
            }
        }
    }

    /// <summary>
    /// Creates the temporary file for <paramref name="target"/> ("name.gleaner-repair", else "name (n).gleaner-repair" or
    /// "name (guid).gleaner-repair"), marked in use (<see cref="ActiveTemps"/>) before it exists; the caller releases it.
    /// </summary>
    private static (string Path, SafeFileHandle Handle) CreateTemp(string root, string target)
    {
        string name = Path.GetFileName(target);
        for (int attempt = 0; attempt < 100; attempt++)
        {
            string temp = attempt switch
            {
                0 => target + TempSuffix,
                1 => FileNames.MakeUnique(root, name + TempSuffix),
                _ => Path.Combine(root, $"{name} ({Guid.NewGuid():N}){TempSuffix}"),
            };
            if (File.Exists(temp) || Directory.Exists(temp)) continue;
            lock (ActiveTemps)
            {
                if (!ActiveTemps.Add(temp)) continue;
            }
            try
            {
                return (temp, File.OpenHandle(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read));
            }
            catch (IOException) when (File.Exists(temp) || Directory.Exists(temp))
            {
                // Taken meanwhile: another name.
                lock (ActiveTemps) ActiveTemps.Remove(temp);
            }
            catch
            {
                lock (ActiveTemps) ActiveTemps.Remove(temp);
                throw;
            }
        }
        throw new IOException($"No free name for a temporary file for {Path.GetFileName(target)}.");
    }

    /// <summary>
    /// Removes the temporary files that a repair of these files left when the process ended during it (a crash, a power
    /// cut): "name.gleaner-repair" or "name (n).gleaner-repair" of a file of the set, a regular file of that file's length
    /// (or empty: created, not yet sized) that nothing has open. Those of repairs running in this process are left alone.
    /// Best effort.
    /// </summary>
    internal static void RemoveLeftoverTemps(string root, IReadOnlyList<Par2FileDescription> files, string[] targets)
    {
        var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count && i < targets.Length; i++) lengths.TryAdd(Path.GetFileName(targets[i]), files[i].Length);
        List<FileInfo> candidates;
        try
        {
            candidates = new DirectoryInfo(root).EnumerateFiles("*" + TempSuffix, new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true })
                .Where(f => f.Name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (FileInfo leftover in candidates)
        {
            string stem = leftover.Name[..^TempSuffix.Length];
            if (!IsLeftoverOf(stem, leftover.Length, lengths)) continue;
            string path = leftover.FullName;
            lock (ActiveTemps)
            {
                if (!ActiveTemps.Add(path)) continue; // in use by a repair of this process
            }
            try
            {
                if ((leftover.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.ReadOnly)) != 0) continue;
                // Opened only when nothing else has it open; deleted while it is held, so the length checked is the one deleted.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete, 1, FileOptions.None);
                if (IsLeftoverOf(stem, stream.Length, lengths)) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or not ours to delete: left alone.
            }
            finally
            {
                lock (ActiveTemps) ActiveTemps.Remove(path);
            }
        }
    }

    /// <summary>
    /// Whether a "<paramref name="stem"/>.gleaner-repair" file of <paramref name="length"/> bytes is a temporary file of a
    /// repair of one of the files (name → length): "name" or "name (n)", and of that file's length or empty.
    /// </summary>
    private static bool IsLeftoverOf(string stem, long length, Dictionary<string, long> lengths)
    {
        if (Matches(stem)) return true;
        if (!stem.EndsWith(')')) return false;
        int open = stem.LastIndexOf(" (", StringComparison.Ordinal);
        if (open <= 0) return false;
        ReadOnlySpan<char> number = stem.AsSpan(open + 2, stem.Length - open - 3);
        bool unique = number.Length is > 0 and <= 6 ? IsAll(number, char.IsAsciiDigit) : number.Length == 32 && IsAll(number, char.IsAsciiHexDigit);
        return unique && Matches(stem[..open]);

        bool Matches(string name) => lengths.TryGetValue(name, out long expected) && (length == 0 || length == expected);

        static bool IsAll(ReadOnlySpan<char> text, Func<char, bool> test)
        {
            foreach (char c in text)
            {
                if (!test(c)) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Picks recovery slices (lowest exponents first, then random subsets) whose matrix A[j][k] = c_missing[k]^e_j is
    /// invertible. Returns the chosen slices and the transposed inverse (row j = column j of A^-1).
    /// </summary>
    private static (Par2RecoverySlice[] Chosen, ushort[][] InverseT)? Solve(IReadOnlyList<Par2RecoverySlice> recovery, int[] missing,
        long sliceSize, CancellationToken ct)
    {
        int m = missing.Length;
        var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        bool Exists(Par2RecoverySlice s)
        {
            if (string.IsNullOrEmpty(s.Path)) return false;
            if (!lengths.TryGetValue(s.Path, out long length)) lengths[s.Path] = length = FileHashing.TryGetLength(s.Path);
            return s.DataOffset >= 0 && length - s.DataOffset >= sliceSize;
        }

        Par2RecoverySlice[] available = recovery
            .Where(s => s.Exponent is >= 0 and < Gf16.Order && Exists(s))
            .GroupBy(s => s.Exponent).Select(g => g.First())
            .OrderBy(s => s.Exponent).ToArray();
        if (available.Length < m) return null;

        var random = new Random(unchecked((m * 7919) + available.Length));
        for (int attempt = 0; attempt < MaxMatrixAttempts; attempt++)
        {
            if (attempt > 0 && available.Length == m) break;
            Par2RecoverySlice[] chosen = attempt == 0 ? available[..m] : RandomSubset(available, m, random);
            var matrix = new ushort[m][];
            for (int j = 0; j < m; j++)
            {
                var row = new ushort[m];
                for (int k = 0; k < m; k++) row[k] = Gf16.SliceFactor(missing[k], chosen[j].Exponent);
                matrix[j] = row;
            }
            ushort[][]? inverse = Gf16.Invert(matrix, ct);
            if (inverse is null) continue;
            var transposed = new ushort[m][];
            for (int j = 0; j < m; j++)
            {
                var column = new ushort[m];
                for (int k = 0; k < m; k++) column[k] = inverse[k][j];
                transposed[j] = column;
            }
            return (chosen, transposed);
        }
        return null;
    }

    private static Par2RecoverySlice[] RandomSubset(Par2RecoverySlice[] available, int m, Random random)
    {
        var copy = (Par2RecoverySlice[])available.Clone();
        for (int i = 0; i < m; i++)
        {
            int j = random.Next(i, copy.Length);
            (copy[i], copy[j]) = (copy[j], copy[i]);
        }
        Par2RecoverySlice[] chosen = copy[..m];
        Array.Sort(chosen, (a, b) => a.Exponent.CompareTo(b.Exponent));
        return chosen;
    }

    private static void CopyGoodBlocks(Par2FileResult result, Par2FileDescription file, long sliceSize, SafeFileHandle destination, CancellationToken ct)
    {
        var bad = new HashSet<int>(result.BadBlocks);
        using SafeFileHandle source = FileHashing.OpenRead(result.FoundPath!);
        long end = Math.Min(file.Length, RandomAccess.GetLength(source));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(FileHashing.BufferSize);
        try
        {
            for (int b = 0; b < file.BlockCount; b++)
            {
                if (bad.Contains(b)) continue;
                long position = b * sliceSize;
                long blockEnd = Math.Min(position + sliceSize, end);
                while (position < blockEnd)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = FileHashing.ReadFully(source, buffer.AsSpan(0, (int)Math.Min(buffer.Length, blockEnd - position)), position);
                    if (n <= 0) break;
                    RandomAccess.Write(destination, buffer.AsSpan(0, n), position);
                    position += n;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Moves a verified temp file to its target. A file at the target that is this file's damaged copy or download (see
    /// <see cref="IsReplaceable"/>) is kept as "*.damaged" until the move succeeded, then deleted; any other occupant is
    /// left alone and the repaired file gets a unique name instead.
    /// </summary>
    private static string Place(string temp, string target, Par2FileResult result, Par2VerifyResult verify, string root, Func<string, bool>? own,
        Func<string, bool>? savedDamaged)
    {
        if (!File.Exists(target) && !Directory.Exists(target))
        {
            File.Move(temp, target);
            return target;
        }
        if (File.Exists(target) && IsReplaceable(target, result, verify, own, savedDamaged))
        {
            string backup = FileNames.MakeUnique(root, Path.GetFileName(target) + ".damaged");
            File.Move(target, backup);
            try
            {
                File.Move(temp, target);
            }
            catch
            {
                Par2Verifier.TryMove(backup, target);
                throw;
            }
            Par2Verifier.TryDelete(backup);
            return target;
        }
        string alternative = FileNames.MakeUnique(root, Path.GetFileName(target));
        File.Move(temp, alternative);
        return alternative;
    }

    /// <summary>
    /// Whether the rebuilt file may replace the file at <paramref name="target"/>, its name: the damaged copy the
    /// verification found there, or (when no other file of the set was found there) its damaged download: with
    /// <paramref name="own"/> the caller's download saved damaged (<paramref name="savedDamaged"/>), without it a file of
    /// its length that is not a PAR2 file. Never a file <paramref name="own"/> does not accept.
    /// </summary>
    private static bool IsReplaceable(string target, Par2FileResult result, Par2VerifyResult verify, Func<string, bool>? own,
        Func<string, bool>? savedDamaged)
    {
        if (own is not null && !own(target)) return false;
        if (result.State == Par2FileState.Damaged && Par2Format.PathEquals(result.FoundPath, target)) return true;
        if (verify.Files.Any(f => !ReferenceEquals(f, result) && Par2Format.PathEquals(f.FoundPath, target))) return false;
        if (own is not null) return savedDamaged?.Invoke(target) == true;
        return FileHashing.TryGetLength(target) == result.File.Length && !Par2Format.IsPar2FileName(target) && !FileHashing.HasPar2Magic(target);
    }
}
