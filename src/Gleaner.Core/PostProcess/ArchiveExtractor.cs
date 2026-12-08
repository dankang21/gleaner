using System.Buffers;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.PostProcess;

public sealed class ExtractResult
{
    public bool Success { get; set; }
    /// <summary>No archives were found (not an error).</summary>
    public bool NothingToExtract { get; set; }
    public bool PasswordRequired { get; set; }
    public List<string> ExtractedArchives { get; } = new();
    /// <summary>All archive volume files that belonged to successfully extracted archives (candidates for deletion).</summary>
    public List<string> ArchiveFiles { get; } = new();

    /// <summary>
    /// The volumes of the archives that are done with: extracted, together with every archive found among their files
    /// (a nested archive that failed, or an extraction cancelled before it was done, leaves its archive out, so that it is
    /// extracted again next time), and the nested archives extracted. Set also when the extraction is cancelled.
    /// </summary>
    public List<string> CompleteArchiveFiles { get; } = new();

    /// <summary>
    /// The files the extraction put into place (up to a limit). A file that was there already with the same content (an
    /// extraction interrupted before) is not listed: it is not known to be the extraction's.
    /// </summary>
    public List<string> CreatedFiles { get; } = new();

    public string Message { get; set; } = "";
}

internal enum ArchiveKind
{
    Zip,
    Rar,
    SevenZip,
}

/// <summary>An archive found in a folder: its first volume (the one passed to the tool) and all its volumes.</summary>
internal sealed record ArchiveSet(string FirstVolume, ArchiveKind Kind, IReadOnlyList<string> Volumes, bool SplitZip = false);

/// <summary>Resolved extractor programs (null = not available).</summary>
internal readonly record struct ExtractorTools(string? SevenZip, string? Unrar)
{
    /// <summary>The 7-Zip path of the settings when it is ignored because it is not a full path (<see cref="ExternalTools.IgnoredPath"/>).</summary>
    public string? IgnoredSevenZipPath { get; init; }

    /// <summary>The UnRAR path of the settings when it is ignored because it is not a full path.</summary>
    public string? IgnoredUnrarPath { get; init; }

    /// <summary>The programs of <paramref name="settings"/>, or those found automatically.</summary>
    public static ExtractorTools From(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new ExtractorTools(ExternalTools.FindSevenZip(settings), ExternalTools.FindUnrar(settings))
        {
            IgnoredSevenZipPath = ExternalTools.IgnoredPath(settings.SevenZipPath),
            IgnoredUnrarPath = ExternalTools.IgnoredPath(settings.UnrarPath),
        };
    }
}

/// <summary>The free-space policy of an extraction (injectable for tests).</summary>
internal sealed class ExtractLimits
{
    public static ExtractLimits Default { get; } = new();

    /// <summary>
    /// Space an extraction leaves free: this, or half the free space at its start when that is less. An archive declaring
    /// more than the rest is refused before anything is written; an extraction program that brings the free space below
    /// it is stopped (an archive can hold more than it declares, or declare nothing).
    /// </summary>
    public long MinFreeBytes { get; init; } = 64L << 20;

    /// <summary>Free bytes on the volume of a folder; -1 when unknown (a network share, an error).</summary>
    public Func<string, long> FreeSpace { get; init; } = ArchiveExtractor.FreeSpace;

    /// <summary>The space to leave free, set at the start of a run (<see cref="ForRun"/>); null: from the free space at hand.</summary>
    private long? RunFloor { get; init; }

    /// <summary>The space to leave free when <paramref name="free"/> bytes are free (0 when unknown).</summary>
    public long Floor(long free) => RunFloor ?? (free <= 0 ? 0 : Math.Min(Math.Max(0, MinFreeBytes), free / 2));

    /// <summary>
    /// The policy of one extraction (all its archives): the space to leave free is set by the free space at its start,
    /// so that archive after archive cannot bring the disk ever closer to full.
    /// </summary>
    public ExtractLimits ForRun(string folder) =>
        RunFloor is not null ? this : new ExtractLimits { MinFreeBytes = MinFreeBytes, FreeSpace = FreeSpace, RunFloor = Floor(FreeSpace(folder)) };

    /// <summary>Whether <paramref name="declared"/> bytes fit when <paramref name="free"/> are free (unknown: yes).</summary>
    public bool Fits(long declared, long free) => free < 0 || declared <= free - Floor(free);
}

/// <summary>
/// Finds archives in a folder and extracts them in place: .zip natively (System.IO.Compression, with zip-slip
/// protection; entry names without the UTF-8 flag are decoded as strict UTF-8, else with the fallback charset, else as
/// Windows-1252); .rar / .partNN.rar / .rNN multi-volume via UnRAR (the reference implementation, preferred) or 7-Zip,
/// and when one of them fails for another reason than a password the other one is tried; .7z / .7z.001 (and zips
/// System.IO.Compression cannot read) via 7-Zip. 7za.exe and 7zr.exe, which cannot read RAR (7zr.exe: nothing but 7z),
/// are not used for what they cannot read. Only the first volume of each archive is passed to the tool, and its exit
/// code decides success: the output, which echoes paths, only explains a failure. Each archive is extracted into a new
/// private folder next to it ("_gleaner-unpack-…") and the result is then moved into place: folders are merged and a
/// name that is taken gets " (n)", so existing files are never overwritten. A failed or cancelled extraction leaves
/// nothing behind (no partial files mixed with the download, no duplicate names when it is retried); one that a crash
/// left behind is removed when the folder is extracted into again (not one in use: an extraction holds a file in its
/// private folder open from start to end, so that another Gleaner extracting into the same folder can tell), and a file
/// that is already in place with the same
/// content (moved there before the crash) is not added a second time. Archives among the extracted files (also those
/// already in place with the same content: an extraction stopped before it got to them) are extracted once more (one
/// level); an archive counts as done only together with them. Password-protected archives are reported, not guessed.
/// Disk space: a zip is checked against the free space by the sizes its entries declare (all of them, also when 7-Zip
/// has to extract it), a RAR or 7z archive by the sizes its program lists, and a program that brings the free space
/// close to zero is stopped (<see cref="ExtractLimits"/>).
/// </summary>
public static partial class ArchiveExtractor
{
    private const string Source = "Extract";
    private const string StagingPrefix = "_gleaner-unpack-";

    /// <summary>
    /// The file an extraction holds open (no sharing, deleted when closed) in its private folder from start to end: a
    /// folder whose owner file is open belongs to a running extraction, of this process or another one.
    /// </summary>
    internal const string OwnerFile = ".gleaner-lock";

    /// <summary>Private extraction folders in use by this process (a cleanup of leftovers must not take them).</summary>
    private static readonly HashSet<string> ActiveStaging = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxZipEntries = 1_000_000;
    /// <summary>Extracted files remembered to look for nested archives.</summary>
    private const int MaxCreatedFiles = 200_000;
    /// <summary>More nested archives than this (an archive of archives) are left for the user.</summary>
    private const int MaxNestedArchives = 100;

    /// <summary>Every entry of one folder, hidden and system ones included.</summary>
    private static readonly EnumerationOptions AllEntries = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    /// <summary>Extracts every archive of <paramref name="folder"/> with the programs and the fallback charset of <paramref name="settings"/>.</summary>
    public static Task<ExtractResult> ExtractAllAsync(string folder, AppSettings settings, ILog log, IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(log);
        return ExtractAsync(folder, null, ExtractorTools.From(settings), Charsets.Resolve(settings.FallbackCharset), log, status, ct);
    }

    /// <summary>Like the overload with a name charset, decoding zip entry names with the system ANSI code page as fallback.</summary>
    internal static Task<ExtractResult> ExtractAsync(string folder, IReadOnlyCollection<string>? jobFiles, ExtractorTools tools, ILog log,
        IProgress<string>? status, CancellationToken ct) =>
        ExtractAsync(folder, jobFiles, tools, null, log, status, ct);

    /// <summary>
    /// Extracts the archives of <paramref name="folder"/>; with <paramref name="jobFiles"/>, only archives having at
    /// least one volume in that list (the folder may be shared by several downloads). Zip entry names that are neither
    /// flagged nor valid as UTF-8 are decoded with <paramref name="names"/> (AppSettings.FallbackCharset; null = the
    /// system ANSI code page), else as Windows-1252.
    /// </summary>
    internal static Task<ExtractResult> ExtractAsync(string folder, IReadOnlyCollection<string>? jobFiles, ExtractorTools tools, Encoding? names,
        ILog log, IProgress<string>? status, CancellationToken ct) =>
        ExtractAsync(folder, jobFiles, null, tools, names, ExtractLimits.Default, log, status, ct);

    /// <summary>
    /// Like the overload above; archives having a volume among <paramref name="exclude"/> (files whose data is known to be
    /// damaged) are left alone, and <paramref name="limits"/> sets the free-space policy.
    /// </summary>
    internal static Task<ExtractResult> ExtractAsync(string folder, IReadOnlyCollection<string>? jobFiles, IReadOnlyCollection<string>? exclude,
        ExtractorTools tools, Encoding? names, ExtractLimits limits, ILog log, IProgress<string>? status, CancellationToken ct) =>
        ExtractAsync(new ExtractResult(), folder, jobFiles, exclude, null, tools, names, limits, log, status, ct);

    /// <summary>
    /// Like the overload above, into <paramref name="result"/>: what was done is there also when the extraction is
    /// cancelled (<see cref="ExtractResult.CompleteArchiveFiles"/>, <see cref="ExtractResult.CreatedFiles"/>). A nested
    /// archive all of whose volumes are among <paramref name="extractedBefore"/> (an earlier run extracted it) and were
    /// found in place with the same content is not extracted again; one this extraction put into place is.
    /// </summary>
    internal static async Task<ExtractResult> ExtractAsync(ExtractResult result, string folder, IReadOnlyCollection<string>? jobFiles,
        IReadOnlyCollection<string>? exclude, IReadOnlyCollection<string>? extractedBefore, ExtractorTools tools, Encoding? names, ExtractLimits limits,
        ILog log, IProgress<string>? status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(limits);
        Encoding nameFallback = Charsets.Strict(names);
        string? root = Par2Format.TryGetFullPath(folder);
        if (root is null || !Directory.Exists(root))
        {
            result.Message = $"Folder not found: {folder}";
            return result;
        }

        HashSet<string>? only = jobFiles is null ? null : FullPaths(jobFiles);
        List<ArchiveSet> archives = FindArchives(ListFiles(root));
        if (only is not null) archives = archives.Where(a => a.Volumes.Any(only.Contains)).ToList();
        if (exclude is { Count: > 0 })
        {
            HashSet<string> damaged = FullPaths(exclude);
            foreach (ArchiveSet archive in archives.Where(a => a.Volumes.Any(damaged.Contains)))
                log.Warn(Source, $"Not extracting {Path.GetFileName(archive.FirstVolume)}: its data is damaged");
            archives = archives.Where(a => !a.Volumes.Any(damaged.Contains)).ToList();
        }
        if (archives.Count == 0)
        {
            result.Success = true;
            result.NothingToExtract = true;
            result.Message = "Nothing to extract";
            return result;
        }

        var extraction = new Extraction(result, tools, nameFallback, limits.ForRun(root), log, status,
            extractedBefore is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : FullPaths(extractedBefore));
        try
        {
            await extraction.RunAsync(archives, ct).ConfigureAwait(false);
        }
        finally
        {
            // Also when cancelled: the archives done with so far need not be extracted again.
            extraction.Complete();
        }

        List<string> problems = extraction.Problems;
        result.Success = problems.Count == 0;
        string extracted = result.ExtractedArchives.Count == 1 ? "Extracted 1 archive" : $"Extracted {result.ExtractedArchives.Count} archives";
        result.Message = problems.Count == 0 ? extracted : string.Join("; ", problems) + (result.ExtractedArchives.Count > 0 ? $" ({extracted.ToLowerInvariant()})" : "");
        return result;
    }

    private static HashSet<string> FullPaths(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in paths)
        {
            string? full = Par2Format.TryGetFullPath(f);
            if (full is not null) set.Add(full);
        }
        return set;
    }

    /// <summary>
    /// One extraction: the archives, then the archives found among their files (one level), and which archives are done
    /// with (<see cref="ExtractResult.CompleteArchiveFiles"/>).
    /// </summary>
    private sealed class Extraction(ExtractResult result, ExtractorTools tools, Encoding names, ExtractLimits limits, ILog log,
        IProgress<string>? status, HashSet<string> extractedBefore)
    {
        private readonly List<ArchiveSet> _archives = new();
        /// <summary>First volumes of the archives (also nested ones) extracted.</summary>
        private readonly HashSet<string> _extracted = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Each file an archive put into place, or found there with the same content → that archive's first volume.</summary>
        private readonly Dictionary<string, string> _producedBy = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>First volumes of nested archives that are not extracted on purpose (too many, extracted before).</summary>
        private readonly HashSet<string> _left = new(StringComparer.OrdinalIgnoreCase);
        private List<ArchiveSet>? _nested;

        public List<string> Problems { get; } = new();

        public async Task RunAsync(List<ArchiveSet> archives, CancellationToken ct)
        {
            _archives.AddRange(archives);
            await ExtractListAsync(archives, topLevel: true, ct).ConfigureAwait(false);

            // Nested archives are looked for only among the files the extraction produced (or found in place with the
            // same content), never among files that appeared meanwhile (another download finishing in a shared folder).
            List<ArchiveSet> nested = _nested = FindNested();
            List<ArchiveSet> pending = nested.Where(a => !_left.Contains(a.FirstVolume)).ToList();
            if (pending.Count > MaxNestedArchives)
            {
                log.Warn(Source, $"{pending.Count} archives found among the extracted files are left as they are (more than {MaxNestedArchives})");
                _left.UnionWith(pending.Select(a => a.FirstVolume));
            }
            else if (pending.Count > 0)
            {
                log.Info(Source, $"Extracting {pending.Count} nested archive(s)");
                await ExtractListAsync(pending, topLevel: false, ct).ConfigureAwait(false);
            }
        }

        /// <summary>Fills <see cref="ExtractResult.CompleteArchiveFiles"/> with what was done so far.</summary>
        public void Complete()
        {
            List<ArchiveSet> nested = _nested ?? FindNested();
            var unfinished = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ArchiveSet archive in nested)
            {
                if (_extracted.Contains(archive.FirstVolume) || _left.Contains(archive.FirstVolume)) continue;
                foreach (string volume in archive.Volumes)
                {
                    if (_producedBy.TryGetValue(volume, out string? parent)) unfinished.Add(parent);
                }
            }
            result.CompleteArchiveFiles.Clear();
            foreach (ArchiveSet archive in _archives)
            {
                if (_extracted.Contains(archive.FirstVolume) && !unfinished.Contains(archive.FirstVolume)) result.CompleteArchiveFiles.AddRange(archive.Volumes);
            }
            foreach (ArchiveSet archive in nested)
            {
                if (_extracted.Contains(archive.FirstVolume)) result.CompleteArchiveFiles.AddRange(archive.Volumes);
            }
        }

        /// <summary>
        /// The archives among the files the archives produced. Those an earlier run extracted are left: found in place
        /// with the same content, under the names of archives it extracted. One this run put into place is new data, also
        /// under such a name (the earlier one was deleted after its extraction).
        /// </summary>
        private List<ArchiveSet> FindNested()
        {
            var processed = new HashSet<string>(_archives.Select(a => a.FirstVolume), StringComparer.OrdinalIgnoreCase);
            List<ArchiveSet> nested = FindArchives(_producedBy.Keys).Where(a => !processed.Contains(a.FirstVolume)).ToList();
            // Beyond the limit of files remembered, a volume may have been put into place without being known as such.
            if (extractedBefore.Count == 0 || result.CreatedFiles.Count >= MaxCreatedFiles) return nested;
            var created = new HashSet<string>(result.CreatedFiles, StringComparer.OrdinalIgnoreCase);
            foreach (ArchiveSet archive in nested)
            {
                if (archive.Volumes.All(v => extractedBefore.Contains(v) && !created.Contains(v))) _left.Add(archive.FirstVolume);
            }
            return nested;
        }

        private async Task ExtractListAsync(List<ArchiveSet> archives, bool topLevel, CancellationToken ct)
        {
            foreach (ArchiveSet archive in archives)
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(archive.FirstVolume);
                status?.Report($"Extracting {name}");
                log.Info(Source, $"Extracting {name} ({archive.Volumes.Count} volume(s))");
                Outcome outcome = await ExtractOneAsync(archive, tools, names, limits, log, ct).ConfigureAwait(false);
                if (outcome.Success)
                {
                    _extracted.Add(archive.FirstVolume);
                    result.ExtractedArchives.Add(archive.FirstVolume);
                    result.ArchiveFiles.AddRange(archive.Volumes);
                    foreach (string file in outcome.Files ?? Array.Empty<string>())
                    {
                        if (result.CreatedFiles.Count < MaxCreatedFiles) result.CreatedFiles.Add(file);
                        if (topLevel) Produced(file, archive);
                    }
                    if (topLevel)
                    {
                        foreach (string file in outcome.Present ?? Array.Empty<string>()) Produced(file, archive);
                    }
                    log.Info(Source, $"{name}: OK");
                }
                else
                {
                    if (outcome.PasswordRequired) result.PasswordRequired = true;
                    Problems.Add(outcome.Message);
                    log.Warn(Source, outcome.Message);
                }
            }
        }

        private void Produced(string file, ArchiveSet archive)
        {
            if (_producedBy.Count < MaxCreatedFiles) _producedBy.TryAdd(file, archive.FirstVolume);
        }
    }

    /// <param name="Files">On success: the final path of every extracted file (up to a limit).</param>
    /// <param name="DiskFull">The disk space does not suffice: no other program is tried.</param>
    /// <param name="Present">On success: the files that were in place already with the same content (up to a limit).</param>
    private readonly record struct Outcome(bool Success, bool PasswordRequired, string Message, IReadOnlyList<string>? Files = null,
        bool DiskFull = false, IReadOnlyList<string>? Present = null);

    /// <summary>Extracts one archive into a new private folder next to it, then moves the result into place.</summary>
    private static async Task<Outcome> ExtractOneAsync(ArchiveSet archive, ExtractorTools tools, Encoding names, ExtractLimits limits, ILog log,
        CancellationToken ct)
    {
        string name = Path.GetFileName(archive.FirstVolume);
        string destination = Path.GetDirectoryName(archive.FirstVolume)!;
        string? missing = MissingTool(archive, tools);
        if (missing is not null) return new Outcome(false, false, $"{name}: {missing}");

        string staging;
        FileStream owner;
        try
        {
            RemoveLeftoverStagingFolders(destination, log);
            staging = CreateStagingFolder(destination, out owner);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Outcome(false, false, $"{name}: cannot create a folder in {destination}: {ex.Message}");
        }

        bool keepStaging = false;
        try
        {
            Outcome outcome = await ExtractToAsync(archive, staging, tools, names, limits, log, ct).ConfigureAwait(false);
            if (!outcome.Success) return outcome;
            var moved = new List<string>();
            var present = new List<string>();
            string? error = await Task.Run(() => MoveContents(staging, destination, moved, present), CancellationToken.None).ConfigureAwait(false);
            if (error is null) return outcome with { Files = moved, Present = present };
            // Part of the result is still in the private folder: keep it rather than delete extracted files.
            keepStaging = true;
            return new Outcome(false, false, $"{name}: the extracted files could not all be moved out of {staging}: {error}");
        }
        finally
        {
            owner.Dispose();
            if (!keepStaging) DeleteFolder(staging, log);
            ReleaseStagingFolder(staging);
        }
    }

    private static string? MissingTool(ArchiveSet archive, ExtractorTools tools)
    {
        if (archive.Kind == ArchiveKind.Zip && !archive.SplitZip) return null;
        if (archive.Kind == ArchiveKind.Rar && !string.IsNullOrWhiteSpace(tools.Unrar)) return null;
        if (CanRead(tools.SevenZip, archive.Kind)) return null;
        string install = IgnoredPaths(archive, tools) ?? (archive.Kind == ArchiveKind.Rar
            ? "install 7-Zip or set the 7-Zip/UnRAR path in the settings"
            : "install it or set its path in the settings");
        if (tools.SevenZip is not null)
            return $"{Path.GetFileName(tools.SevenZip)} cannot read {KindName(archive)} archives (the full 7-Zip, 7z.exe, can; {install})";
        return archive.Kind == ArchiveKind.Rar
            ? $"no RAR extractor found ({install})"
            : $"7-Zip is required for this archive ({install})";
    }

    /// <summary>
    /// Names the 7-Zip and UnRAR paths of the settings that could have read <paramref name="archive"/> but are ignored
    /// because they are not full paths (UnRAR reads RAR only); null when there is none.
    /// </summary>
    private static string? IgnoredPaths(ArchiveSet archive, ExtractorTools tools)
    {
        var ignored = new List<string>(2);
        if (tools.IgnoredSevenZipPath is { } sevenZip) ignored.Add($"the 7-Zip path \"{sevenZip}\"");
        if (archive.Kind == ArchiveKind.Rar && tools.IgnoredUnrarPath is { } unrar) ignored.Add($"the UnRAR path \"{unrar}\"");
        return ignored.Count switch
        {
            0 => null,
            1 => $"{ignored[0]} in the settings is ignored because it is not a full path; enter a full path or install 7-Zip",
            _ => $"{ignored[0]} and {ignored[1]} in the settings are ignored because they are not full paths; enter full paths or install 7-Zip",
        };
    }

    private static string KindName(ArchiveSet archive) => archive.Kind switch
    {
        ArchiveKind.Rar => "RAR",
        ArchiveKind.Zip => archive.SplitZip ? "split zip" : "zip",
        _ => "7z",
    };

    /// <summary>
    /// Whether the 7-Zip program at <paramref name="exe"/> reads <paramref name="kind"/>: 7za.exe (the standalone
    /// console version) has no RAR support, 7zr.exe reads 7z only; 7z.exe (with 7z.dll) and other names read all three.
    /// </summary>
    internal static bool CanRead([NotNullWhen(true)] string? exe, ArchiveKind kind)
    {
        if (string.IsNullOrWhiteSpace(exe)) return false;
        string program = Path.GetFileNameWithoutExtension(exe.Trim().Trim('"'));
        if (program.Equals("7zr", StringComparison.OrdinalIgnoreCase)) return kind == ArchiveKind.SevenZip;
        if (program.Equals("7za", StringComparison.OrdinalIgnoreCase)) return kind != ArchiveKind.Rar;
        return true;
    }

    private static async Task<Outcome> ExtractToAsync(ArchiveSet archive, string folder, ExtractorTools tools, Encoding names, ExtractLimits limits,
        ILog log, CancellationToken ct)
    {
        string name = Path.GetFileName(archive.FirstVolume);
        if (archive.Kind == ArchiveKind.Zip && !archive.SplitZip)
        {
            (Outcome outcome, bool unsupported) = await Task.Run(() => ExtractZip(archive.FirstVolume, folder, names, limits, log, ct), ct)
                .ConfigureAwait(false);
            // A compression method System.IO.Compression cannot decode is detected before anything is written, once the
            // sizes of all entries passed the free-space check.
            if (!unsupported || !CanRead(tools.SevenZip, ArchiveKind.Zip)) return outcome;
        }
        else
        {
            Outcome? refused = await CheckListedSizeAsync(archive, folder, tools, limits, log, ct).ConfigureAwait(false);
            if (refused is not null) return refused.Value;
        }

        // A program that fills the disk is stopped: an archive can hold more than it declares.
        long floor = limits.Floor(limits.FreeSpace(folder));
        Func<bool>? diskFull = floor <= 0 ? null : () =>
        {
            long free = limits.FreeSpace(folder);
            return free >= 0 && free < floor;
        };

        Outcome? failed = null;
        foreach ((string exe, bool unrar) in Extractors(archive.Kind, tools))
        {
            if (failed is not null)
            {
                log.Info(Source, $"{failed.Value.Message}; trying {(unrar ? "UnRAR" : "7-Zip")}");
                // Start again from an empty folder: no partial files of the failed attempt, no " (1)" duplicates.
                if (!TryEmptyFolder(folder, log)) break;
            }
            Outcome outcome = unrar
                ? await RunUnrarAsync(exe, archive.FirstVolume, folder, diskFull, ct).ConfigureAwait(false)
                : await RunSevenZipAsync(exe, archive.FirstVolume, folder, diskFull, ct).ConfigureAwait(false);
            if (outcome.Success || outcome.PasswordRequired || outcome.DiskFull) return outcome;
            failed = failed is null ? outcome : outcome with { Message = failed.Value.Message + "; " + WithoutName(outcome.Message, name) };
        }
        return failed ?? new Outcome(false, false, $"{name}: {MissingTool(archive, tools) ?? "no program to extract it"}");
    }

    /// <summary>
    /// Lists an archive that a program extracts (RAR, 7z, split zip) with that program and refuses it when the sizes listed
    /// do not fit in the free space (<see cref="ExtractLimits.Fits"/>). Null when they fit or nothing could be learned (the
    /// listing failed or is in an unknown format, the free space is unknown): the extraction is still watched.
    /// </summary>
    private static async Task<Outcome?> CheckListedSizeAsync(ArchiveSet archive, string folder, ExtractorTools tools, ExtractLimits limits, ILog log,
        CancellationToken ct)
    {
        long free = limits.FreeSpace(folder);
        List<(string Exe, bool Unrar)> programs = Extractors(archive.Kind, tools);
        if (free < 0 || programs.Count == 0) return null;
        (string exe, bool unrar) = programs[0];
        ToolRun listing;
        try
        {
            listing = await ExternalTools.RunAsync(exe, unrar ? UnrarListArguments(archive.FirstVolume) : SevenZipListArguments(archive.FirstVolume),
                folder, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
        long declared = unrar ? ListedSizeUnrar(listing.Output) : ListedSizeSevenZip(listing.Output);
        if (declared <= 0 || limits.Fits(declared, free)) return null;
        string name = Path.GetFileName(archive.FirstVolume);
        log.Warn(Source, $"{name}: its files take {Fmt.Bytes(declared)}, {Fmt.Bytes(free)} free");
        return new Outcome(false, false, $"{name}: not enough disk space ({Fmt.Bytes(declared)} needed)", DiskFull: true);
    }

    /// <summary>7-Zip's technical listing: l = list, -slt = one "Name = value" line per property; never prompts.</summary>
    internal static string[] SevenZipListArguments(string archive) => ["l", "-slt", "-p-", "--", archive];

    /// <summary>
    /// UnRAR's technical listing: lt = one "Name: value" line per property; -v = of every volume (else only the files
    /// whose headers are in the first one count); -p- and -c- as for extraction.
    /// </summary>
    internal static string[] UnrarListArguments(string archive) => ["lt", "-v", "-p-", "-c-", "--", archive];

    /// <summary>
    /// The total of the "Size = n" lines of a 7-Zip technical listing, counted after the "----------" line that ends the
    /// archive's own properties (whose comment could hold any text); a path listed twice counts once. A lower bound when
    /// the output was cut. 0 when nothing was listed.
    /// </summary>
    internal static long ListedSizeSevenZip(string output) => ListedSize(output, "----------", "Path = ", "Size = ");

    /// <summary>The total of the "Size: n" lines of UnRAR's technical listing ("Name: x" before each); see <see cref="ListedSizeSevenZip"/>.</summary>
    internal static long ListedSizeUnrar(string output) => ListedSize(output, null, "Name: ", "Size: ");

    private static long ListedSize(string output, string? start, string namePrefix, string sizePrefix)
    {
        if (string.IsNullOrEmpty(output)) return 0;
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        bool listing = start is null;
        string? name = null;
        int unnamed = 0;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (!listing)
            {
                listing = line.StartsWith(start!, StringComparison.Ordinal);
                continue;
            }
            if (line.StartsWith(namePrefix, StringComparison.Ordinal))
            {
                name = line[namePrefix.Length..];
            }
            else if (line.StartsWith(sizePrefix, StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(sizePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                string key = name ?? "\0" + (unnamed++).ToString(CultureInfo.InvariantCulture);
                sizes[key] = Math.Max(size, sizes.GetValueOrDefault(key));
                name = null;
            }
        }
        long total = 0;
        foreach (long size in sizes.Values) total = total > long.MaxValue - size ? long.MaxValue : total + size;
        return total;
    }

    private static Outcome StoppedForSpace(string name, string program) =>
        new(false, false, $"{name}: not enough disk space ({program} was stopped before the disk was full)", DiskFull: true);

    /// <summary>The programs to try, in order: for RAR UnRAR (the reference implementation) then 7-Zip; else 7-Zip.</summary>
    private static List<(string Exe, bool Unrar)> Extractors(ArchiveKind kind, ExtractorTools tools)
    {
        var list = new List<(string Exe, bool Unrar)>(2);
        if (kind == ArchiveKind.Rar && !string.IsNullOrWhiteSpace(tools.Unrar)) list.Add((tools.Unrar, true));
        if (CanRead(tools.SevenZip, kind)) list.Add((tools.SevenZip, false));
        return list;
    }

    private static string WithoutName(string message, string name) =>
        message.StartsWith(name + ": ", StringComparison.Ordinal) ? message[(name.Length + 2)..] : message;

    /// <summary>
    /// Deletes what a failed attempt left in the private extraction folder (not its owner file: the folder stays marked in
    /// use); links inside are removed, never followed. False when that did not work.
    /// </summary>
    private static bool TryEmptyFolder(string folder, ILog log)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                foreach (FileSystemInfo entry in new DirectoryInfo(folder).GetFileSystemInfos("*", AllEntries))
                {
                    if (entry.Name.Equals(OwnerFile, StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry is DirectoryInfo) Directory.Delete(entry.FullName, recursive: true);
                    else if (!TryDeleteStaged(entry.FullName)) throw new IOException($"{entry.Name} cannot be deleted");
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 3)
                {
                    log.Warn(Source, $"Could not empty the temporary folder {folder}: {ex.Message}");
                    return false;
                }
                ClearReadOnly(folder);
                Thread.Sleep(100 * attempt);
            }
        }
    }

    /// <summary>7-Zip exit codes: 0 = success, 1 = warnings only (files extracted), 2 = fatal error, 7 = command line error, 8 = out of memory.</summary>
    private static async Task<Outcome> RunSevenZipAsync(string exe, string archive, string destination, Func<bool>? diskFull, CancellationToken ct)
    {
        string name = Path.GetFileName(archive);
        ToolRun result;
        try
        {
            result = await ExternalTools.RunAsync(exe, SevenZipArguments(archive, destination), destination, diskFull, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new Outcome(false, false, $"{name}: could not run 7-Zip: {ex.Message}");
        }
        if (result.Aborted) return StoppedForSpace(name, "7-Zip");
        if (result.ExitCode is 0 or 1) return new Outcome(true, false, "");
        if (LooksLikePasswordProblem(result.Output, archive, destination, Path.GetDirectoryName(archive) ?? "", name))
            return new Outcome(false, true, $"{name}: password required");
        return new Outcome(false, false, $"{name}: 7-Zip failed (exit code {result.ExitCode}): {LastLines(result.Output)}");
    }

    /// <summary>UnRAR exit codes: 0 = success, 1 = warnings only, 2 = fatal, 3 = CRC error, ..., 10 = no files, 11 = wrong password.</summary>
    private static async Task<Outcome> RunUnrarAsync(string exe, string archive, string destination, Func<bool>? diskFull, CancellationToken ct)
    {
        string name = Path.GetFileName(archive);
        ToolRun result;
        try
        {
            result = await ExternalTools.RunAsync(exe, UnrarArguments(archive, destination), destination, diskFull, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new Outcome(false, false, $"{name}: could not run UnRAR: {ex.Message}");
        }
        if (result.Aborted) return StoppedForSpace(name, "UnRAR");
        if (result.ExitCode is 0 or 1) return new Outcome(true, false, "");
        if (result.ExitCode == 11 || LooksLikePasswordProblem(result.Output, archive, destination, Path.GetDirectoryName(archive) ?? "", name))
            return new Outcome(false, true, $"{name}: password required");
        return new Outcome(false, false, $"{name}: UnRAR failed (exit code {result.ExitCode}): {LastLines(result.Output)}");
    }

    /// <summary>
    /// 7-Zip: x = full paths; -y = no queries; -aou = rename extracted files that already exist; -p- = a dummy password
    /// instead of a prompt; -bd = no progress indicator; "--" = the archive name is never parsed as a switch.
    /// </summary>
    internal static string[] SevenZipArguments(string archive, string destination) =>
        ["x", "-y", "-aou", "-p-", "-bd", "-o" + destination, "--", archive];

    /// <summary>
    /// UnRAR: -or = rename extracted files that already exist; -p- = never ask for a password; -c- = no comments;
    /// -idp = no percentages; the destination ends with a backslash so it is taken as a folder.
    /// </summary>
    internal static string[] UnrarArguments(string archive, string destination) =>
        ["x", "-y", "-or", "-p-", "-c-", "-idp", "--", archive, destination.TrimEnd('\\') + "\\"];

    private static readonly string[] PasswordMarkers =
    [
        "wrong password", "incorrect password", "password is incorrect", "password incorrect", "enter password",
        "can not open encrypted archive", "cannot open encrypted archive",
    ];

    /// <summary>Starts of the lines in which the tools list what they process (archive, file and folder names).</summary>
    private static readonly string[] ListingPrefixes = ["Extracting", "Creating", "Skipping", "Path =", "- "];

    /// <summary>
    /// True when a line of a tool's output reports a missing or wrong password (7-Zip: "Can not open encrypted archive.
    /// Wrong password?", "ERROR: Wrong password : x"; UnRAR: "The specified password is incorrect.", "(password
    /// incorrect ?)"). Names must not count, so a folder called "Encrypted Password Vault" is no password problem: the
    /// <paramref name="echoed"/> texts (the archive path, the folders) are removed from each line, the lines listing
    /// archives, files and folders ("Extracting  x", "Creating  x", ...) are skipped, and of a 7-Zip error line
    /// "ERROR: message : file name" only the message is read. Only consulted after a failure.
    /// </summary>
    internal static bool LooksLikePasswordProblem(string output, params ReadOnlySpan<string> echoed)
    {
        if (string.IsNullOrEmpty(output)) return false;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (StartsWithAny(line, ListingPrefixes)) continue;
            foreach (string text in echoed)
            {
                if (!string.IsNullOrEmpty(text)) line = line.Replace(text, " ", StringComparison.OrdinalIgnoreCase);
            }
            if (line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                int name = line.LastIndexOf(" : ", StringComparison.Ordinal);
                if (name > 0) line = line[..name];
            }
            foreach (string marker in PasswordMarkers)
            {
                if (line.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (line.Contains("encrypted", StringComparison.OrdinalIgnoreCase) && line.Contains("password", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;

        static bool StartsWithAny(string line, string[] prefixes)
        {
            foreach (string prefix in prefixes)
            {
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    private static string LastLines(string output)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string text = string.Join(" | ", lines.Skip(Math.Max(0, lines.Length - 3)));
        return text.Length > 300 ? text[..300] : text;
    }

    // ---- native zip ----------------------------------------------------------------------------------------------

    private static (Outcome Outcome, bool Unsupported) ExtractZip(string zipPath, string destination, Encoding names, ExtractLimits limits, ILog log,
        CancellationToken ct)
    {
        string name = Path.GetFileName(zipPath);
        try
        {
            using ZipArchive zip = OpenZip(zipPath, names);
            IReadOnlyList<ZipArchiveEntry> entries = zip.Entries;
            if (entries.Count > MaxZipEntries) return (new Outcome(false, false, $"{name}: too many entries"), false);
            if (entries.Any(e => e.IsEncrypted)) return (new Outcome(false, true, $"{name}: password required"), false);

            // Check every entry before writing anything: its path (zip-slip), its compression method, the disk space. All of
            // them, also after one System.IO.Compression cannot decode: such an archive goes to 7-Zip, which must not get
            // one declaring more than the disk holds either.
            var targets = new string[entries.Count];
            long declared = 0;
            string? unsupported = null;
            for (int i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                ZipArchiveEntry entry = entries[i];
                string? relative = SafeRelativePath(entry.FullName);
                string? target = relative is null ? null : Path.GetFullPath(Path.Combine(destination, relative));
                if (target is null || !FileNames.IsInside(destination, target))
                {
                    log.Warn(Source, $"{name}: unsafe entry path: {Display(entry.FullName)}");
                    return (new Outcome(false, false, $"{name}: unsafe entry path ({Display(entry.FullName)}), nothing extracted"), false);
                }
                targets[i] = target;
                if (IsDirectoryEntry(entry)) continue;
                declared = declared > long.MaxValue - entry.Length ? long.MaxValue : declared + entry.Length;
                if (unsupported is not null) continue;
                try
                {
                    using Stream probe = entry.Open();
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    unsupported = $"{name}: {ex.Message}";
                }
            }
            long free = limits.FreeSpace(destination);
            if (!limits.Fits(declared, free))
            {
                log.Warn(Source, $"{name}: its entries declare {Fmt.Bytes(declared)}, {Fmt.Bytes(free)} free");
                return (new Outcome(false, false, $"{name}: not enough disk space ({Fmt.Bytes(declared)} needed)", DiskFull: true), false);
            }
            if (unsupported is not null) return (new Outcome(false, false, unsupported), true);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
            try
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    ZipArchiveEntry entry = entries[i];
                    try
                    {
                        if (IsDirectoryEntry(entry)) Directory.CreateDirectory(targets[i]);
                        else ExtractEntry(entry, targets[i], buffer, ct);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
                    {
                        log.Warn(Source, $"{name}: {Display(entry.FullName)}: {ex.Message}");
                        return (new Outcome(false, false, $"{name}: {Display(entry.FullName)}: {ex.Message}"), false);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return (new Outcome(true, false, ""), false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return (new Outcome(false, false, $"{name}: {ex.Message}"), false);
        }
    }

    /// <summary>
    /// Opens a zip for reading with its entry names decoded as DESIGN prescribes for name bytes: names flagged as UTF-8 as
    /// UTF-8; the others as strict UTF-8 when they all are valid UTF-8, else with the strict fallback charset
    /// <paramref name="names"/> when it decodes them all, else as Windows-1252. One charset per archive: the program that
    /// made it used one.
    /// </summary>
    private static ZipArchive OpenZip(string path, Encoding names)
    {
        Encoding[] chain = Charsets.Chain(names);
        for (int i = 0; ; i++)
        {
            ZipArchive? zip = null;
            try
            {
                zip = ZipFile.Open(path, ZipArchiveMode.Read, chain[i]);
                _ = zip.Entries; // decodes every name; a strict charset throws on bytes it cannot decode
                ZipArchive opened = zip;
                zip = null;
                return opened;
            }
            catch (DecoderFallbackException) when (i < chain.Length - 1)
            {
                // Not this charset: try the next one.
            }
            finally
            {
                zip?.Dispose();
            }
        }
    }

    private static void ExtractEntry(ZipArchiveEntry entry, string target, byte[] buffer, CancellationToken ct)
    {
        string directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        if (File.Exists(target) || Directory.Exists(target)) target = FileNames.MakeUnique(directory, Path.GetFileName(target));
        bool complete = false;
        try
        {
            using (Stream source = entry.Open())
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                long remaining = entry.Length;
                uint crc = 0;
                int n;
                while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (n > remaining) throw new InvalidDataException("Entry is larger than declared.");
                    output.Write(buffer, 0, n);
                    crc = Crc32.Update(crc, buffer.AsSpan(0, n));
                    remaining -= n;
                }
                if (remaining != 0) throw new InvalidDataException("Entry is shorter than declared.");
                if (crc != entry.Crc32) throw new InvalidDataException("CRC error.");
            }
            complete = true;
        }
        finally
        {
            if (!complete) Par2Verifier.TryDelete(target);
        }
        try
        {
            File.SetLastWriteTime(target, entry.LastWriteTime.LocalDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Timestamps are cosmetic.
        }
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry) =>
        entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');

    /// <summary>
    /// Relative output path for a zip entry name, or null when it is unsafe: absolute, drive-qualified, UNC, containing
    /// ".." (or other dot-only components) or ':' (alternate data streams). Components are sanitized.
    /// </summary>
    internal static string? SafeRelativePath(string entryName)
    {
        if (string.IsNullOrEmpty(entryName)) return null;
        string name = entryName.Replace('\\', '/');
        if (name.StartsWith('/') || (name.Length >= 2 && name[1] == ':')) return null;
        var parts = new List<string>();
        foreach (string part in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part.Contains(':') || part.Trim().Trim('.').Length == 0) return null;
            parts.Add(FileNames.Sanitize(part, "_"));
        }
        return parts.Count == 0 ? null : string.Join(Path.DirectorySeparatorChar, parts);
    }

    /// <summary>A name taken from an archive, shortened and without control characters, for a one-line message.</summary>
    private static string Display(string text)
    {
        if (text.Length > 120) text = string.Concat(text.AsSpan(0, 120), "...");
        return string.Create(text.Length, text, static (span, s) =>
        {
            for (int i = 0; i < s.Length; i++) span[i] = char.IsControl(s[i]) ? '?' : s[i];
        });
    }

    internal static long FreeSpace(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(folder);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return -1;
        }
    }

    // ---- private extraction folder -------------------------------------------------------------------------------

    /// <summary>
    /// Creates a new private extraction folder, marked in use for this process (until <see cref="ReleaseStagingFolder"/>)
    /// before it exists and for others by its <see cref="OwnerFile"/>, which <paramref name="owner"/> holds open: dispose it
    /// before the folder is deleted.
    /// </summary>
    private static string CreateStagingFolder(string parent, out FileStream owner)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            string path = Path.Combine(parent, StagingPrefix + Guid.NewGuid().ToString("N")[..8]);
            if (Directory.Exists(path) || File.Exists(path)) continue;
            lock (ActiveStaging)
            {
                if (!ActiveStaging.Add(path)) continue;
            }
            try
            {
                Directory.CreateDirectory(path);
            }
            catch
            {
                ReleaseStagingFolder(path);
                throw;
            }
            try
            {
                owner = new FileStream(Path.Combine(path, OwnerFile), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                return path;
            }
            catch (IOException) when (attempt < 99 && (!Directory.Exists(path) || File.Exists(Path.Combine(path, OwnerFile))))
            {
                // Removed right after it was created, still empty, by another process's cleanup of leftovers, or another
                // process took the same name at the same moment (its owner file is there): another name.
                ReleaseStagingFolder(path);
            }
            catch
            {
                TryRemoveEmptyFolder(path);
                ReleaseStagingFolder(path);
                throw;
            }
        }
        throw new IOException("No free name for a temporary folder.");
    }

    private static void TryRemoveEmptyFolder(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not empty (not ours alone) or gone: left as it is.
        }
    }

    private static void ReleaseStagingFolder(string path)
    {
        lock (ActiveStaging) ActiveStaging.Remove(path);
    }

    /// <summary>
    /// Removes the private extraction folders ("_gleaner-unpack-" and 8 hex digits) that an extraction interrupted by a
    /// crash left in <paramref name="folder"/>: the archive is extracted again, and the partial result would stay there
    /// for good. Folders this process is using, links, and folders in use by another process (<see cref="InUse"/>: another
    /// Gleaner extracting into the same folder) are left alone. Best effort.
    /// </summary>
    internal static void RemoveLeftoverStagingFolders(string folder, ILog log)
    {
        List<DirectoryInfo> leftovers;
        try
        {
            leftovers = new DirectoryInfo(folder).EnumerateDirectories(StagingPrefix + "*", AllEntries)
                .Where(d => StagingNameRegex().IsMatch(d.Name)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (DirectoryInfo leftover in leftovers)
        {
            string path = leftover.FullName;
            lock (ActiveStaging)
            {
                if (!ActiveStaging.Add(path)) continue; // in use by an extraction of this process
            }
            try
            {
                if (IsLink(leftover, assumeLink: true) || InUse(path)) continue;
                DeleteFolder(path, log);
                if (!Directory.Exists(path)) log.Info(Source, $"Removed {leftover.Name}, left in {folder} by an interrupted extraction");
            }
            finally
            {
                ReleaseStagingFolder(path);
            }
        }
    }

    /// <summary>
    /// Whether a private extraction folder may be in use: its <see cref="OwnerFile"/> is open (a running extraction holds it
    /// from start to end), or, without one, a file in it is open (an extraction of an older version writing it), or it
    /// cannot be told. What a crash left has nothing open: the owner file is deleted when the process ends.
    /// </summary>
    private static bool InUse(string folder)
    {
        try
        {
            string owner = Path.Combine(folder, OwnerFile);
            if (File.Exists(owner)) return IsOpen(owner);
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            int count = 0;
            foreach (string file in Directory.EnumerateFiles(folder, "*", options))
            {
                if (++count > MaxCreatedFiles || IsOpen(file)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Whether a program has the file open (it cannot be opened without sharing); a file that is gone is not.</summary>
    private static bool IsOpen(string file)
    {
        try
        {
            using SafeFileHandle handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Delete);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Moves everything inside <paramref name="source"/> into <paramref name="destination"/>: folders are merged (never
    /// into a symbolic link or junction, which would write wherever it points), a name that is taken gets " (n)" unless the
    /// file there has the same content (moved there by an extraction a crash interrupted: the copy is dropped), nothing is
    /// overwritten, and links (and the private folder's <see cref="OwnerFile"/>) are left behind. The final path of every
    /// moved file is added to <paramref name="moved"/>, that of every file found in place with the same content to
    /// <paramref name="present"/> (up to a limit). Returns null, or the error that stopped the move.
    /// </summary>
    internal static string? MoveContents(string source, string destination, List<string> moved, List<string>? present = null)
    {
        var pending = new Stack<(string From, string To)>();
        pending.Push((source, destination));
        try
        {
            while (pending.Count > 0)
            {
                (string from, string to) = pending.Pop();
                Directory.CreateDirectory(to);
                foreach (FileSystemInfo entry in new DirectoryInfo(from).GetFileSystemInfos("*", AllEntries))
                {
                    if (IsLink(entry, assumeLink: false)) continue;
                    if (string.Equals(from, source, StringComparison.Ordinal) && entry.Name.Equals(OwnerFile, StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry is DirectoryInfo)
                    {
                        string target = Path.Combine(to, entry.Name);
                        if (File.Exists(target) || (Directory.Exists(target) && IsLink(new DirectoryInfo(target), assumeLink: true)))
                            target = FileNames.MakeUnique(to, entry.Name);
                        pending.Push((entry.FullName, target));
                    }
                    else
                    {
                        string target = MoveFile(entry.FullName, to, out bool created);
                        if (created && moved.Count < MaxCreatedFiles) moved.Add(target);
                        else if (!created && present is not null && present.Count < MaxCreatedFiles) present.Add(target);
                    }
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>A symbolic link or junction (not other reparse points, such as cloud-file placeholders, which hold data).</summary>
    private static bool IsLink(FileSystemInfo entry, bool assumeLink)
    {
        try
        {
            return (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return assumeLink;
        }
    }

    /// <summary>
    /// Moves a file into <paramref name="folder"/> (see <see cref="MoveContents"/>). <paramref name="created"/> is false when
    /// a file with the same content was there already: the staged copy is deleted and that file's path returned.
    /// </summary>
    private static string MoveFile(string path, string folder, out bool created)
    {
        string name = Path.GetFileName(path);
        for (int attempt = 1; ; attempt++)
        {
            string target = Path.Combine(folder, name);
            if (File.Exists(target) || Directory.Exists(target))
            {
                if (SameContent(path, target) && TryDeleteStaged(path))
                {
                    created = false;
                    return target;
                }
                target = FileNames.MakeUnique(folder, name);
            }
            try
            {
                File.Move(path, target, overwrite: false);
                created = true;
                return target;
            }
            catch (IOException) when (attempt < 4)
            {
                // The name was taken meanwhile, or a virus scanner still holds the new file: try again shortly.
                Thread.Sleep(100 * attempt);
            }
        }
    }

    /// <summary>True when both are regular files (no links) of the same length and the same bytes.</summary>
    private static bool SameContent(string staged, string existing)
    {
        const int Chunk = 1 << 16;
        byte[]? a = null;
        byte[]? b = null;
        try
        {
            var first = new FileInfo(staged);
            var second = new FileInfo(existing);
            if (!first.Exists || !second.Exists || first.Length != second.Length) return false;
            if (IsLink(first, assumeLink: true) || IsLink(second, assumeLink: true)) return false;
            using var x = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            using var y = new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan);
            a = ArrayPool<byte>.Shared.Rent(Chunk);
            b = ArrayPool<byte>.Shared.Rent(Chunk);
            while (true)
            {
                int n = x.ReadAtLeast(a.AsSpan(0, Chunk), Chunk, throwOnEndOfStream: false);
                int m = y.ReadAtLeast(b.AsSpan(0, Chunk), Chunk, throwOnEndOfStream: false);
                if (n != m || !a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, m))) return false;
                if (n == 0) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (a is not null) ArrayPool<byte>.Shared.Return(a);
            if (b is not null) ArrayPool<byte>.Shared.Return(b);
        }
    }

    /// <summary>Deletes an extracted file from the private folder (read-only ones too); false when that failed.</summary>
    private static bool TryDeleteStaged(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReadOnly) != 0) info.Attributes &= ~FileAttributes.ReadOnly;
            info.Delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes a private extraction folder; links inside are removed, never followed. Best effort.</summary>
    private static void DeleteFolder(string path, ILog log)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 3)
                {
                    log.Warn(Source, $"Could not remove the temporary folder {path}: {ex.Message}");
                    return;
                }
                ClearReadOnly(path);
                Thread.Sleep(100 * attempt);
            }
        }
    }

    private static void ClearReadOnly(string folder)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (FileSystemInfo entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
            {
                if ((entry.Attributes & FileAttributes.ReadOnly) != 0) entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the caller retries the deletion and reports it.
        }
    }

    // ---- archive detection ---------------------------------------------------------------------------------------

    /// <summary>
    /// Groups archive volumes and picks the first volume of each archive: *.part1.rar / *.part01.rar / *.part001.rar
    /// (never partN with N &gt; 1), plain *.rar (+ .r00, .r01, ... / .s00 ...), *.7z, *.7z.001 (+ .002, ...), *.zip
    /// (+ .z01, ... for split zips). Linear in the number of files (volumes are indexed by archive name first).
    /// </summary>
    internal static List<ArchiveSet> FindArchives(IEnumerable<string> paths)
    {
        var result = new List<ArchiveSet>();
        foreach (IGrouping<string, string> group in paths.GroupBy(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            var names = group.Select(p => (Path: p, Name: Path.GetFileName(p)))
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();

            var rarParts = new Dictionary<string, List<(long Number, string Path)>>(StringComparer.OrdinalIgnoreCase);
            var sevenZipParts = new Dictionary<string, List<(long Number, string Path)>>(StringComparer.OrdinalIgnoreCase);
            var oldRarVolumes = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var zipVolumes = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach ((string path, string name) in names)
            {
                Match m;
                if ((m = RarPartRegex().Match(name)).Success) Add(rarParts, m.Groups["base"].Value, (ParseNumber(m.Groups["num"].Value), path));
                else if ((m = SevenZipSplitRegex().Match(name)).Success) Add(sevenZipParts, m.Groups["base"].Value, (ParseNumber(m.Groups["num"].Value), path));
                if ((m = OldRarVolumeRegex().Match(name)).Success) Add(oldRarVolumes, m.Groups["base"].Value, path);
                if ((m = ZipSplitVolumeRegex().Match(name)).Success) Add(zipVolumes, m.Groups["base"].Value, path);
            }

            foreach ((string path, string name) in names)
            {
                Match m;
                if ((m = RarPartRegex().Match(name)).Success)
                {
                    if (ParseNumber(m.Groups["num"].Value) == 1)
                        result.Add(new ArchiveSet(path, ArchiveKind.Rar, ByNumber(rarParts[m.Groups["base"].Value])));
                }
                else if ((m = RarRegex().Match(name)).Success)
                {
                    var volumes = new List<string> { path };
                    if (oldRarVolumes.TryGetValue(m.Groups["base"].Value, out List<string>? more)) volumes.AddRange(more);
                    result.Add(new ArchiveSet(path, ArchiveKind.Rar, volumes));
                }
                else if ((m = SevenZipSplitRegex().Match(name)).Success)
                {
                    if (ParseNumber(m.Groups["num"].Value) == 1)
                        result.Add(new ArchiveSet(path, ArchiveKind.SevenZip, ByNumber(sevenZipParts[m.Groups["base"].Value])));
                }
                else if (name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) && name.Length > 3)
                {
                    result.Add(new ArchiveSet(path, ArchiveKind.SevenZip, [path]));
                }
                else if ((m = ZipRegex().Match(name)).Success)
                {
                    var parts = zipVolumes.TryGetValue(m.Groups["base"].Value, out List<string>? split) ? new List<string>(split) : new List<string>();
                    parts.Add(path);
                    result.Add(new ArchiveSet(path, ArchiveKind.Zip, parts, SplitZip: parts.Count > 1));
                }
            }
        }
        return result;

        static void Add<T>(Dictionary<string, List<T>> index, string key, T value)
        {
            if (!index.TryGetValue(key, out List<T>? list)) index[key] = list = new List<T>();
            list.Add(value);
        }

        static List<string> ByNumber(List<(long Number, string Path)> parts) =>
            parts.OrderBy(p => p.Number).Select(p => p.Path).ToList();
    }

    private static long ParseNumber(string digits) =>
        long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : -1;

    private static List<string> ListFiles(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Directory }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    [GeneratedRegex(@"^_gleaner-unpack-[0-9a-f]{8}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StagingNameRegex();

    [GeneratedRegex(@"^(?<base>.+)\.part(?<num>\d{1,6})\.rar$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RarPartRegex();

    [GeneratedRegex(@"^(?<base>.+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RarRegex();

    [GeneratedRegex(@"^(?<base>.+)\.[r-z](?<num>\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OldRarVolumeRegex();

    [GeneratedRegex(@"^(?<base>.+)\.7z\.(?<num>\d{3,6})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SevenZipSplitRegex();

    [GeneratedRegex(@"^(?<base>.+)\.zip$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ZipRegex();

    [GeneratedRegex(@"^(?<base>.+)\.z(?<num>\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ZipSplitVolumeRegex();
}
