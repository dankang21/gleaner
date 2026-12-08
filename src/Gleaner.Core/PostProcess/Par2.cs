using System.Text;

namespace Gleaner.Core.PostProcess;

/// <summary>Per-block checksums from an IFSC packet.</summary>
public readonly record struct Par2BlockChecksum(byte[] Md5, uint Crc32);

/// <summary>A file of the recovery set (File Description packet + optional IFSC packet).</summary>
public sealed class Par2FileDescription
{
    public byte[] FileId { get; init; } = Array.Empty<byte>();
    /// <summary>MD5 of the whole file.</summary>
    public byte[] Md5 { get; init; } = Array.Empty<byte>();
    /// <summary>MD5 of the first 16 KiB (used to find renamed/obfuscated files).</summary>
    public byte[] Md5First16K { get; init; } = Array.Empty<byte>();
    public long Length { get; init; }
    /// <summary>Name as stored in the PAR2 file (sanitize before using as a path).</summary>
    public string Name { get; init; } = "";
    /// <summary>IFSC block checksums, null when no IFSC packet was found.</summary>
    public Par2BlockChecksum[]? Blocks { get; set; }
    /// <summary>Number of slices this file occupies: ceil(Length / SliceSize).</summary>
    public int BlockCount { get; set; }
}

/// <summary>Location of one recovery slice inside a .par2 volume.</summary>
public readonly record struct Par2RecoverySlice(string Path, long DataOffset, int Exponent);

/// <summary>
/// A PAR2 recovery set loaded from one or more .par2 files (packets: Main, File Description, IFSC, Recovery Slice,
/// Creator). Packets are validated by their MD5 (bad/truncated packets skipped). Only packets with the chosen
/// recovery set id are used.
/// </summary>
public sealed class Par2Set
{
    public byte[] RecoverySetId { get; init; } = Array.Empty<byte>();
    public long SliceSize { get; init; }
    /// <summary>Recoverable files in Main-packet order (this order defines input slice numbering).</summary>
    public IReadOnlyList<Par2FileDescription> Files { get; init; } = Array.Empty<Par2FileDescription>();
    public IReadOnlyList<Par2FileDescription> NonRecoverableFiles { get; init; } = Array.Empty<Par2FileDescription>();
    /// <summary>Distinct recovery slices found (by exponent).</summary>
    public IReadOnlyList<Par2RecoverySlice> RecoverySlices { get; init; } = Array.Empty<Par2RecoverySlice>();
    public IReadOnlyList<string> Par2Files { get; init; } = Array.Empty<string>();
    public string? Creator { get; init; }

    /// <summary>
    /// True when every recoverable file listed in the Main packet has a File Description packet. Repair requires it (the
    /// input slice numbering depends on all file lengths); verification works on the described files either way.
    /// </summary>
    public bool IsComplete { get; init; } = true;

    public int TotalBlocks => Files.Sum(f => f.BlockCount);

    /// <summary>Loads the given .par2 files; picks the recovery set with the most files when several are mixed.</summary>
    /// <exception cref="InvalidDataException">No usable recovery set (no valid Main packet with described files).</exception>
    public static Par2Set Load(IEnumerable<string> par2Paths) => Load(par2Paths, null);

    /// <summary>
    /// Like <see cref="Load(IEnumerable{string})"/>; file names that are not valid UTF-8 are decoded with
    /// <paramref name="nameFallback"/> (null = the system ANSI code page), then as Windows-1252.
    /// </summary>
    /// <exception cref="InvalidDataException">No usable recovery set (no valid Main packet with described files).</exception>
    public static Par2Set Load(IEnumerable<string> par2Paths, Encoding? nameFallback)
    {
        IReadOnlyList<Par2Set> sets = LoadAll(par2Paths, nameFallback);
        return sets.Count > 0 ? sets[0] : throw new InvalidDataException("No usable PAR2 recovery set found.");
    }

    /// <summary>
    /// Loads every recovery set found in the given files (a download can contain several, e.g. one per CD), best first.
    /// Unreadable files are skipped. Empty when there is no usable set.
    /// </summary>
    public static IReadOnlyList<Par2Set> LoadAll(IEnumerable<string> par2Paths) => LoadAll(par2Paths, null);

    /// <summary>
    /// Like <see cref="LoadAll(IEnumerable{string})"/>. File names are decoded as DESIGN prescribes for name bytes: strict
    /// UTF-8, then <paramref name="nameFallback"/> (AppSettings.FallbackCharset; null = the system ANSI code page), then
    /// Windows-1252. A Unicode Filename packet (UTF-16) overrides the name of its file.
    /// </summary>
    public static IReadOnlyList<Par2Set> LoadAll(IEnumerable<string> par2Paths, Encoding? nameFallback)
    {
        ArgumentNullException.ThrowIfNull(par2Paths);
        var collector = new Par2PacketCollector(nameFallback);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? path in par2Paths)
        {
            string? full = Par2Format.TryGetFullPath(path);
            if (full is null || !seen.Add(full)) continue;
            try
            {
                Par2PacketReader.ReadFile(full, collector);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Missing, locked or unreadable volume: use what the other files provide.
            }
        }
        return collector.BuildSets();
    }

    /// <summary>
    /// Finds the *.par2 files in <paramref name="folder"/> (optionally only those whose name starts with
    /// <paramref name="baseName"/>), and loads the set. Null when there is no usable PAR2 data.
    /// </summary>
    public static Par2Set? LoadFromFolder(string folder, string? baseName = null) => LoadFromFolder(folder, baseName, null);

    /// <summary>Like <see cref="LoadFromFolder(string, string?)"/>, decoding names as <see cref="LoadAll(IEnumerable{string}, Encoding?)"/>.</summary>
    public static Par2Set? LoadFromFolder(string folder, string? baseName, Encoding? nameFallback)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
        List<string> paths;
        try
        {
            paths = Directory.EnumerateFiles(folder)
                .Where(p => Par2Format.IsPar2FileName(p)
                    && (string.IsNullOrEmpty(baseName) || Path.GetFileName(p).StartsWith(baseName, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (paths.Count == 0) return null;
        IReadOnlyList<Par2Set> sets = LoadAll(paths, nameFallback);
        return sets.Count > 0 ? sets[0] : null;
    }
}

public enum Par2FileState
{
    Ok,
    Missing,
    Damaged,
    /// <summary>Intact copy found under another name (obfuscated/renamed); fixed by renaming.</summary>
    Renamed,
}

public sealed class Par2FileResult
{
    public required Par2FileDescription File { get; init; }
    public Par2FileState State { get; set; }
    /// <summary>
    /// Path of the file on disk that holds this file's data (null when missing). For a Damaged file: the damaged copy whose
    /// good slices the repair uses, which may be a file under another name (an obfuscated download); the repair writes the
    /// rebuilt file under the PAR2 name and leaves such a copy alone.
    /// </summary>
    public string? FoundPath { get; set; }
    /// <summary>Blocks that are missing/damaged (indices within this file).</summary>
    public List<int> BadBlocks { get; } = new();
}

public sealed class Par2VerifyResult
{
    public List<Par2FileResult> Files { get; } = new();
    public int TotalBlocks { get; set; }
    public int MissingBlocks => Files.Sum(f => f.State == Par2FileState.Missing ? f.File.BlockCount : f.BadBlocks.Count);
    public int RecoveryBlocksAvailable { get; set; }
    public bool AllOk => Files.All(f => f.State is Par2FileState.Ok);
    public bool NeedsRenameOnly => !AllOk && Files.All(f => f.State is Par2FileState.Ok or Par2FileState.Renamed);
    public bool Repairable => MissingBlocks <= RecoveryBlocksAvailable;
}
