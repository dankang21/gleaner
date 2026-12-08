using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.PostProcess;

public enum PostProcessOutcome
{
    /// <summary>Everything verified (or nothing to verify) and extracted.</summary>
    Success,
    /// <summary>Data is damaged and more PAR2 recovery blocks are needed (download held-back volumes, then retry).</summary>
    NeedRecoveryBlocks,
    /// <summary>Finished with problems (unrepairable, extract failed, password required...).</summary>
    Failed,
}

public sealed class PostProcessRequest
{
    public required string Folder { get; init; }
    /// <summary>
    /// Final paths of the files the job produced. Only these, and the files post-processing creates, are ever moved,
    /// replaced or deleted: the folder may be shared with other downloads and the user's own files.
    /// </summary>
    public required IReadOnlyList<string> Files { get; init; }
    public bool Verify { get; init; } = true;
    public bool Repair { get; init; } = true;
    public bool Extract { get; init; } = true;
    public bool DeleteArchivesAfterExtract { get; init; }
    public bool DeletePar2AfterSuccess { get; init; }
    /// <summary>Recovery blocks still available for download (held-back PAR2 volumes), to decide NeedRecoveryBlocks vs Failed.</summary>
    public int RecoveryBlocksOnServer { get; init; }

    /// <summary>
    /// Names of the files the job was to produce but could not download, as the queue names them ("movie.part07.rar"; no
    /// PAR2 files): PAR2 rebuilds them. A file a PAR2 set describes that is neither among <see cref="Files"/> nor here was
    /// not picked (one file of a set can be downloaded alone): it is neither rebuilt nor waited for, unless the job holds
    /// nothing of the set and no other file either but PAR2 files (then the whole set is repaired). A name no set knows
    /// may be an obfuscated name of any missing file of a set: one without an extension, with a generic one (".bin",
    /// ".dat", a number) or with the extension of a file of the set; another (the post's "release.nfo") is not.
    /// </summary>
    public IReadOnlyList<string> FailedFiles { get; init; } = Array.Empty<string>();

    /// <summary>
    /// File names of the held-back PAR2 volumes ("x.vol07+08.par2") whose recovery blocks make up
    /// <see cref="RecoveryBlocksOnServer"/>. With them each PAR2 set is given blocks from its own volumes, and a
    /// NeedRecoveryBlocks result names the volumes to download (<see cref="PostProcessResult.VolumesToFetch"/>).
    /// </summary>
    public IReadOnlyList<string> HeldBackVolumes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Archive files (full paths) an earlier run for the same job extracted (<see cref="PostProcessResult.ExtractedArchives"/>):
    /// they are not extracted again when the job runs once more (files were added to the finished job, a stopped run is
    /// resumed). One that is gone (deleted after the extraction) is done with: PAR2 neither rebuilds it nor counts it as
    /// missing. A file this run puts under such a name (PAR2 gives a file that name, an archive extracted now holds one)
    /// is new data and is extracted. <see cref="DeleteArchivesAfterExtract"/> deletes only the archives this run extracts:
    /// the file under a listed name may not be the archive extracted then (a new download that got the name).
    /// </summary>
    public IReadOnlyCollection<string> AlreadyExtracted { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The files among <see cref="Files"/> that the job saved with data missing or damaged (articles not found, parts kept
    /// with errors). Such a file under the name of a file of a PAR2 set is that file's download even when the set finds none
    /// of its data where it looks for it (parts joined without a missing one: the data after the gap is shifted): the
    /// rebuilt file takes its place, unless two sets give that name different files (two uploads of one name, each with
    /// its own set): then the name does not tell whose download it is, nor does the length of both files, and the rebuilt
    /// files are put next to it (only a set that finds its data in it, or that alone takes it, repairs it). Any other
    /// file under that name that holds none of the set's data is not taken for the set's file (it is left as it is, and the
    /// set does not count as verified). Such a file under a name no set knows (an
    /// obfuscated post) that no set finds any of its data in is taken for the missing file of a set that its length tells
    /// alone; it is deleted after the repair only when the rebuilt file holds every byte of it that is not zero. One that
    /// may still be a file of a set keeps the PAR2 files (<see cref="DeletePar2AfterSuccess"/>).
    /// </summary>
    public IReadOnlyCollection<string> DamagedFiles { get; init; } = Array.Empty<string>();
}

public sealed class PostProcessResult
{
    public PostProcessOutcome Outcome { get; set; }
    /// <summary>When Outcome is NeedRecoveryBlocks: how many more recovery blocks are required.</summary>
    public int AdditionalBlocksNeeded { get; set; }
    /// <summary>One-line summary for the queue ("PAR2 OK, extracted 1 archive", "Repaired 12 blocks", ...).</summary>
    public string Summary { get; set; } = "";

    /// <summary>
    /// When Outcome is NeedRecoveryBlocks and the request named its held-back volumes: the ones to download (names from
    /// <see cref="PostProcessRequest.HeldBackVolumes"/>; for each set short of blocks, the fewest blocks of its own volumes
    /// that cover the shortfall). Empty: any held-back volumes with <see cref="AdditionalBlocksNeeded"/> blocks.
    /// </summary>
    public IReadOnlyList<string> VolumesToFetch { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Files of the request (full paths, compared case-insensitively) whose data is now under another path: PAR2 gave them
    /// their real names, or a repaired file under the PAR2 name took the place of a damaged copy. Set whatever the outcome.
    /// </summary>
    public IReadOnlyDictionary<string, string> MovedFiles { get; set; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// The archive files (every volume, full paths) this run extracted, nested archives included. An archive among whose
    /// files a nested archive could not be extracted (or was not got to: a cancelled run) is left out, so that a later run
    /// extracts it again. Set whatever the outcome.
    /// </summary>
    public IReadOnlyList<string> ExtractedArchives { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Files (full paths) PAR2 verified intact or rebuilt in this run: a damaged or missing download among them is whole
    /// now. Only the job's files (those of the request and those this run created): another file of the folder that PAR2
    /// found intact is not listed. Null when no PAR2 verification ran: Verify off, or the job's PAR2 files are gone
    /// (deleted after an earlier run verified the data) while none of its files is damaged or missing.
    /// </summary>
    public IReadOnlyList<string>? VerifiedFiles { get; set; }
}

/// <summary>Post-processing hook used by the download manager after a job's files are assembled.</summary>
public interface IPostProcessor
{
    Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct);
}

/// <summary>
/// Post-processing was cancelled (stop, exit, job removed). <see cref="Partial"/> tells what the run did before that,
/// which stays done: the files it moved (<see cref="PostProcessResult.MovedFiles"/>), the archives it extracted
/// completely (<see cref="PostProcessResult.ExtractedArchives"/>) and the files PAR2 verified or rebuilt
/// (<see cref="PostProcessResult.VerifiedFiles"/>); its Outcome and Summary mean nothing.
/// </summary>
public sealed class PostProcessCanceledException : OperationCanceledException
{
    public PostProcessCanceledException()
        : this("Post-processing was cancelled.")
    {
    }

    public PostProcessCanceledException(string? message)
        : base(message) => Partial = new PostProcessResult();

    public PostProcessCanceledException(string? message, Exception? innerException)
        : base(message, innerException) => Partial = new PostProcessResult();

    public PostProcessCanceledException(PostProcessResult partial, Exception? innerException, CancellationToken token)
        : base("Post-processing was cancelled.", innerException, token)
    {
        ArgumentNullException.ThrowIfNull(partial);
        Partial = partial;
    }

    /// <summary>What the run did before it was cancelled.</summary>
    public PostProcessResult Partial { get; }
}

/// <summary>
/// Default pipeline: PAR2 verify → rename renamed files → native repair (no external PAR2 program is ever run) →
/// extract → optional cleanup. Logs every step.
/// Only the job's own files are considered (the folder may be shared with other downloads): its PAR2 files (by extension
/// or packet signature) and the archives having a volume among the job's files or the files PAR2 identified. Only the
/// job's files (and the files this run creates) are moved, replaced or deleted; any other file is at most read, e.g. as a
/// damaged copy whose good slices help the repair. PAR2 data that comes only disguised (no ".par2" name) and describes no
/// file of the job is ignored. Of a PAR2 set only the files the job has (its copies, the names it failed to download) are
/// rebuilt: a file of the set that was not picked is neither rebuilt nor a reason to fetch more blocks; a job of nothing
/// but PAR2 files repairs the whole set (a job that also holds other files, such as the .nfo of a post, does not), and an
/// archive the job extracted before and deleted afterwards (<see cref="PostProcessRequest.AlreadyExtracted"/>) is done with.
/// Every set is verified before any file is changed. When two sets name the same file, it is the set's that vouches for
/// it most (intact under its name, then an intact copy under another name, then a damaged copy with a good slice, then a
/// damaged download without one): the other set does not repair, replace, move or delete it, nor count it as damaged
/// (Par2Claims), and looks for its own copy elsewhere. A file under the name of a set's file that holds none of its data
/// (no matching slice, whatever its length) is not that file's download, unless the job saved it there damaged
/// (<see cref="PostProcessRequest.DamagedFiles"/>: the rebuilt file replaces it, rebuilt from a damaged copy with a good
/// slice elsewhere when there is one; under a name two sets give different files only a set that took it for its file
/// replaces it, and one of the length of both that both would take by its length alone is taken by neither); one the job
/// downloaded cleanly is left as it is, named in the summary, and the set
/// is not verified (its PAR2 files are kept). The job's damaged download under a name no set knows, with no good slice,
/// is taken for a set's file by its first 16 KiB or by its length alone (see DamagedFiles). A set is verified again only
/// when a file it found, or one under the name of one of its files, changed since its last verification; a set short of
/// recovery blocks is looked at again after the other sets (one of them may have repaired a file both name).
/// Only the archives a run extracts are deleted after the extraction (DeleteArchivesAfterExtract).
/// Names in PAR2 files and zip archives that are not valid UTF-8 are decoded with AppSettings.FallbackCharset (empty =
/// the system ANSI code page), as the downloader decodes yEnc names, so they match the files on disk. A damaged copy that
/// the repair rebuilt under its PAR2 name is deleted afterwards when it is one of the job's files (an obfuscated download).
/// Recovery blocks are counted per set: when a set's damage exceeds the blocks at hand but not those still on the server
/// (the held-back volumes of that set, when the request names them), the result is NeedRecoveryBlocks and nothing is
/// extracted or deleted. A set that cannot be repaired even then makes the result Failed, but the archives of the other
/// sets are still extracted. A job whose PAR2 data is missing or unusable while volumes are held back asks for one block
/// (any volume carries the complete file descriptions), unless its PAR2 files are gone (deleted after an earlier run
/// verified the data) and none of its files is damaged or missing: then nothing is verified (VerifiedFiles null) and
/// nothing is fetched. Files moved on the way are reported (MovedFiles).
/// I/O problems are reported as Failed, never thrown; cancellation throws <see cref="PostProcessCanceledException"/>,
/// which tells what the run did until then.
/// </summary>
public sealed partial class PostProcessor : IPostProcessor
{
    private const string Source = "PostProcess";

    /// <summary>Held-back volumes searched exhaustively for the cheapest cover of a shortfall (greedy beyond).</summary>
    private const int ExhaustiveVolumes = 16;

    private readonly ILog _log;
    private readonly Func<ExtractorTools> _tools;
    private readonly RsOptions _rsOptions;
    private readonly Func<Encoding> _nameEncoding;

    public PostProcessor(AppSettings settings, ILog log)
        : this(log, ToolsFrom(settings), null, () => Charsets.Resolve(settings.FallbackCharset))
    {
    }

    /// <summary>
    /// Tool lookups and the name charset are resolved per job, so settings changed later (7-Zip path, fallback charset...)
    /// take effect without a restart. <paramref name="nameEncoding"/> defaults to the system ANSI code page.
    /// </summary>
    internal PostProcessor(ILog log, Func<ExtractorTools> tools, RsOptions? rsOptions = null, Func<Encoding>? nameEncoding = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(tools);
        _log = log;
        _tools = tools;
        _rsOptions = rsOptions ?? RsOptions.Default;
        _nameEncoding = nameEncoding ?? (() => Charsets.SystemDefault);
    }

    private static Func<ExtractorTools> ToolsFrom(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return () => ExtractorTools.From(settings);
    }

    public async Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = new Run();
        try
        {
            return await ProcessCoreAsync(request, run, status, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // What was done stays done: the queue follows the files PAR2 moved and keeps the archives extracted completely.
            PostProcessResult partial = run.Fill(new PostProcessResult { Outcome = PostProcessOutcome.Failed, Summary = "Cancelled" });
            _log.Info(Source, $"Post-processing of {request.Folder} cancelled");
            throw new PostProcessCanceledException(partial, ex, ct);
        }
        catch (Exception ex)
        {
            _log.Error(Source, $"Post-processing of {request.Folder} failed", ex);
            return run.Fill(Failed($"Post-processing error: {ex.Message}"));
        }
    }

    /// <summary>What a run did so far: the job's files, the PAR2 phase, the extraction.</summary>
    private sealed class Run
    {
        public JobFiles Files { get; } = new();
        public Par2Phase? Par2 { get; set; }
        public ExtractResult? Extract { get; set; }

        /// <summary>Sets what the run did (moved files, archives extracted completely, verified files) on <paramref name="result"/>.</summary>
        public PostProcessResult Fill(PostProcessResult result)
        {
            result.MovedFiles = Files.Moves();
            if (Extract is not null) result.ExtractedArchives = Extract.CompleteArchiveFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (Par2 is { Par2FilesGone: false }) result.VerifiedFiles = Par2.Intact.ToList();
            return result;
        }
    }

    /// <summary>
    /// Counts recovery blocks in a PAR2 volume name like "x.vol07+08.par2" (→ 8); 0 for the index file. "+" (as written
    /// by par2cmdline, QuickPar and MultiPar; also "_" or " " where a "+" was replaced) separates the first exponent from
    /// the count; "-" is the PAR 2.0 specification's range of exponents ("x.vol20-29.par2" → 10). At most 65535.
    /// </summary>
    public static int RecoveryBlocksFromName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return 0;
        Match m = VolumeNameRegex().Match(fileName);
        if (!m.Success
            || !long.TryParse(m.Groups["start"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long start)
            || !long.TryParse(m.Groups["second"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long second))
        {
            return 0;
        }
        long count = m.Groups["separator"].Value == "-" ? (second >= start ? second - start + 1 : 0) : second;
        return (int)Math.Min(count, Gf16.Order);
    }

    /// <summary>
    /// The name the PAR2 files of one set share: "x.vol07+08.par2", "x.par2" and "x (1).par2" (a name that was taken)
    /// all give "x". Held-back volumes are matched with the sets by it.
    /// </summary>
    internal static string Par2BaseName(string fileName)
    {
        string name = Path.GetFileName(fileName ?? "");
        Match m = VolumeNameRegex().Match(name);
        if (m.Success) name = name[..m.Index];
        else if (Par2Format.IsPar2FileName(name)) name = name[..^".par2".Length];
        return DuplicateSuffixRegex().Replace(name, "");
    }

    private async Task<PostProcessResult> ProcessCoreAsync(PostProcessRequest request, Run run, IProgress<string>? status, CancellationToken ct)
    {
        string? folder = Par2Format.TryGetFullPath(request.Folder);
        if (folder is null || !Directory.Exists(folder))
        {
            _log.Warn(Source, $"Folder not found: {request.Folder}");
            return Failed("Download folder not found");
        }

        JobFiles files = run.Files;
        foreach (string? file in request.Files ?? Array.Empty<string>())
        {
            string? full = Par2Format.TryGetFullPath(file);
            if (full is not null) files.AddRequested(full);
        }
        _log.Info(Source, $"Post-processing {folder} ({files.Requested.Count} file(s))");
        var extractedBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? path in request.AlreadyExtracted ?? Array.Empty<string>())
        {
            string? full = Par2Format.TryGetFullPath(path);
            if (full is not null) extractedBefore.Add(full);
        }

        Encoding names = _nameEncoding();
        var notes = new List<string>();
        Par2Phase? par2 = null;
        if (request.Verify)
        {
            par2 = run.Par2 = new Par2Phase();
            await VerifyAndRepairAsync(request, folder, files, extractedBefore, names, par2, status, ct).ConfigureAwait(false);
            if (par2.Stop is not null) return Report(par2.Stop);
            notes.AddRange(par2.Notes);
        }

        ExtractResult? extract = null;
        if (request.Extract)
        {
            ct.ThrowIfCancellationRequested();
            List<string> jobFiles = files.Current;
            if (par2 is not null) jobFiles.AddRange(par2.DataFiles);
            // A file PAR2 gave the name of an archive extracted before (or rebuilt under it) in this run is new data.
            extractedBefore.RemoveWhere(files.Arrived);
            jobFiles.RemoveAll(extractedBefore.Contains);
            extract = run.Extract = new ExtractResult();
            try
            {
                await ArchiveExtractor.ExtractAsync(extract, folder, jobFiles, par2?.Damaged, extractedBefore, _tools(), names, ExtractLimits.Default, _log,
                    status, ct).ConfigureAwait(false);
            }
            finally
            {
                // The files the extraction created are the job's: a nested archive among them is deleted with the others.
                foreach (string created in extract.CreatedFiles) files.Created(created);
            }
            if (!extract.Success)
            {
                notes.Add(extract.PasswordRequired && !extract.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                    ? "password required: " + extract.Message
                    : extract.Message);
                return Report(Failed(par2, notes));
            }
            if (!extract.NothingToExtract) notes.Add(Plural(extract.ExtractedArchives.Count, "extracted {0} archive", "extracted {0} archives"));
        }

        // A set that could not be repaired: the other sets' archives were extracted, but the job is not done.
        if (par2 is { Problems.Count: > 0 }) return Report(Failed(par2, notes));

        if (par2 is { Unusable: true } && (extract is null || extract.ExtractedArchives.Count == 0))
        {
            // Nothing else vouched for the data either.
            return Report(Failed(Join(notes)));
        }

        int deleted = 0;
        if (request.DeleteArchivesAfterExtract && extract is not null)
        {
            // Only the job's volumes this run extracted (also the nested archives): a volume another download left in the
            // shared folder served the extraction read-only, and the file under the name of an archive an earlier run
            // extracted may be a new download that got the name.
            foreach (string path in extract.ArchiveFiles.Distinct(StringComparer.OrdinalIgnoreCase).Where(files.IsOwn)) deleted += Delete(path);
        }
        if (request.DeletePar2AfterSuccess && par2 is { Verified: true })
        {
            foreach (string path in par2.Par2Files.Where(p => !par2.IgnoredPar2Files.Contains(p))) deleted += Delete(path);
        }
        if (deleted > 0)
        {
            _log.Info(Source, $"Deleted {deleted} file(s) after success");
            notes.Add(Plural(deleted, "deleted {0} file", "deleted {0} files"));
        }

        return Report(new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = notes.Count == 0 ? "Done" : Join(notes) });

        PostProcessResult Report(PostProcessResult result)
        {
            run.Fill(result);
            if (result.Outcome == PostProcessOutcome.Success) _log.Info(Source, $"{folder}: {result.Summary}");
            // Asking for held-back recovery volumes is the normal on-demand PAR2 flow (the manager fetches them and runs
            // again), so it is not a warning; a set that cannot be repaired even with them ends Failed.
            else if (result.Outcome == PostProcessOutcome.NeedRecoveryBlocks) _log.Info(Source, $"{folder}: {result.Summary}");
            else _log.Warn(Source, $"{folder}: {result.Outcome}: {result.Summary}");
            status?.Report(result.Summary);
            return result;
        }
    }

    private sealed class Par2Phase
    {
        /// <summary>Set when the pipeline must stop here (NeedRecoveryBlocks or Failed).</summary>
        public PostProcessResult? Stop { get; set; }
        public List<string> Notes { get; } = new();
        /// <summary>The job's PAR2 files (by extension or packet signature).</summary>
        public List<string> Par2Files { get; } = new();
        /// <summary>The PAR2 files of ignored sets (they describe no file of the job): never deleted.</summary>
        public HashSet<string> IgnoredPar2Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Files PAR2 vouched for that are not the job's own (a job of PAR2 files only): their archives are extracted too.</summary>
        public List<string> DataFiles { get; } = new();
        /// <summary>
        /// The job's files of the sets that are intact now (verified or rebuilt): <see cref="PostProcessResult.VerifiedFiles"/>.
        /// A file that is not the job's (read only, e.g. an intact copy another download left under the name) is not listed:
        /// the queue must not take it for one of its own files (and delete it with the job).
        /// </summary>
        public HashSet<string> Intact { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The damaged or missing files (and their copies) of sets that could not be repaired: their archives are not extracted.</summary>
        public HashSet<string> Damaged { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The job's files the queue saved damaged (<see cref="PostProcessRequest.DamagedFiles"/>), full paths.</summary>
        public HashSet<string> DamagedDownloads { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// The names (full paths) that two sets of the job give to different files (two uploads of one name, each with its
        /// own set): the job's damaged download there may be either set's file (see <see cref="IsDamagedDownloadOfItsName"/>).
        /// </summary>
        public HashSet<string> ContestedNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Of the <see cref="ContestedNames"/>, those whose damaged download (of the length of both files, none of the data
        /// of either in it) two of those sets took for their file by its length alone: it is taken by neither (see
        /// DropAmbiguousTakes and <see cref="MayBeTakenByItsLength"/>).
        /// </summary>
        public HashSet<string> Ambiguous { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The sets that could not be repaired (their number, verification and target paths): <see cref="AddDamaged"/> once all are done.</summary>
        public List<(int Set, Par2VerifyResult Verify, string[] Targets)> Unrepaired { get; } = new();
        /// <summary>Sets that could not be repaired; the job fails, but the other sets' archives are extracted.</summary>
        public List<string> Problems { get; } = new();
        public string ProblemSuffix { get; set; } = "";
        /// <summary>The sets that are the job's business (by number).</summary>
        public HashSet<int> Sets { get; } = new();
        public int Ignored { get; set; }
        public int RepairedBlocks { get; set; }
        public int Renamed { get; set; }
        public int KeptNames { get; set; }
        /// <summary>The files of the sets that are not in this job (set number, file index).</summary>
        public HashSet<(int Set, int File)> NotInJob { get; } = new();
        /// <summary>
        /// The job's files under the name of a file of a set that hold none of its data (set number, file index → path): left
        /// as they are, and the set does not count as verified.
        /// </summary>
        public Dictionary<(int Set, int File), string> Mismatched { get; } = new();
        /// <summary>
        /// The job's damaged downloads that no set found, taken for the missing file of a set by their length (see
        /// AttributeDamagedDownloads): set → file index → path. Taken again when the set is verified again.
        /// </summary>
        public Dictionary<Par2Set, Dictionary<int, string>> Attributed { get; } = new();
        /// <summary>At least one set was verified and every set is intact now.</summary>
        public bool Verified { get; set; }
        /// <summary>PAR2 files exist but contain no usable recovery set.</summary>
        public bool Unusable { get; set; }
        /// <summary>The job's PAR2 files are gone and none of its files is damaged or missing: nothing was verified.</summary>
        public bool Par2FilesGone { get; set; }

        /// <summary>
        /// Adds the missing and damaged files of an unrepaired set: each under its name, unless another file is there (one
        /// with none of the set's data, which the set does not take for its own, unless the job saved it there damaged), and
        /// its damaged copy. A file that another set vouches for (<paramref name="takenByAnother"/>) is not damaged.
        /// </summary>
        public void AddDamaged(Par2VerifyResult verify, string[] targets, Func<string, bool> takenByAnother)
        {
            for (int i = 0; i < verify.Files.Count; i++)
            {
                Par2FileResult r = verify.Files[i];
                if (r.State is not (Par2FileState.Missing or Par2FileState.Damaged)) continue;
                if ((Par2Format.PathEquals(r.FoundPath, targets[i]) || IsFree(targets[i]) || IsDamagedDownload(targets[i])) && !takenByAnother(targets[i]))
                    Damaged.Add(targets[i]);
                if (r.FoundPath is not null && !takenByAnother(r.FoundPath)) Damaged.Add(r.FoundPath);
            }
        }

        /// <summary>Whether the file at <paramref name="path"/> is one the job saved damaged (<see cref="DamagedDownloads"/>).</summary>
        public bool IsDamagedDownload(string path) =>
            DamagedDownloads.Count > 0 && Par2Format.TryGetFullPath(path) is { } full && DamagedDownloads.Contains(full);

        /// <summary>
        /// Whether the file at <paramref name="path"/> is one the job saved damaged under a name no two sets give different
        /// files (<see cref="ContestedNames"/>): then it is the download of the file of that name whatever its length, and the
        /// rebuilt file (or an intact copy) takes its place. Under a contested name only what a set finds in it tells whose it
        /// is (see Par2Claims): by its name alone neither set's file replaces it, it is put next to it.
        /// </summary>
        public bool IsDamagedDownloadOfItsName(string path) =>
            IsDamagedDownload(path) && !(ContestedNames.Count > 0 && Par2Format.TryGetFullPath(path) is { } full && ContestedNames.Contains(full));

        /// <summary>
        /// Whether the verification may take the job's damaged download at <paramref name="path"/>, of the length of the file
        /// of that name but without a good slice of it, for that file's damaged copy (its last resort): one the job saved
        /// damaged, but not one two sets that give its name different files both took (<see cref="Ambiguous"/>).
        /// </summary>
        public bool MayBeTakenByItsLength(string path) =>
            IsDamagedDownload(path) && !(Ambiguous.Count > 0 && Par2Format.TryGetFullPath(path) is { } full && Ambiguous.Contains(full));

        /// <summary>Whether the file at <paramref name="path"/> was taken for a file of a set by its length alone (<see cref="Attributed"/>).</summary>
        public bool IsAttributed(string path) => Attributed.Values.Any(files => files.Values.Any(p => Par2Format.PathEquals(p, path)));

        /// <summary>Drops what set <paramref name="set"/> recorded about its files: it is processed again.</summary>
        public void Forget(int set)
        {
            Sets.Remove(set);
            NotInJob.RemoveWhere(x => x.Set == set);
            foreach ((int, int) key in Mismatched.Keys.Where(k => k.Set == set).ToList()) Mismatched.Remove(key);
        }
    }

    /// <summary>A set (number <paramref name="index"/> of the job's sets) whose damage exceeds the recovery blocks at hand.</summary>
    private sealed class ShortSet(string name, int index, Par2Set set, Par2VerifyResult verify, string[] targets)
    {
        public string Name { get; } = name;
        public int Index { get; } = index;
        public Par2Set Set { get; } = set;
        public Par2VerifyResult Verify { get; } = verify;
        public string[] Targets { get; } = targets;
        public int Missing { get; } = verify.MissingBlocks;
        public int Available { get; } = verify.RecoveryBlocksAvailable;
        public int Shortfall => Missing - Available;
    }

    /// <summary>Verifies the job's PAR2 sets and repairs them with the recovery blocks at hand; records it all in <paramref name="phase"/>.</summary>
    private async Task VerifyAndRepairAsync(PostProcessRequest request, string folder, JobFiles files, HashSet<string> extractedBefore, Encoding names,
        Par2Phase phase, IProgress<string>? status, CancellationToken ct)
    {
        foreach (string path in files.Requested)
        {
            if (File.Exists(path) && (Par2Format.IsPar2FileName(path) || FileHashing.HasPar2Magic(path))) phase.Par2Files.Add(path);
        }
        int onServer = Math.Max(0, request.RecoveryBlocksOnServer);
        bool canFetch = request.Repair && onServer > 0;
        if (phase.Par2Files.Count == 0)
        {
            if (files.Requested.Any(Par2Format.IsPar2FileName) && request.FailedFiles is not { Count: > 0 } && request.DamagedFiles is not { Count: > 0 })
            {
                // The job's PAR2 files are gone (deleted after an earlier run verified its data: Post-process Again, a file
                // added to the finished job) and none of its files is damaged or missing: nothing needs a repair, and no
                // recovery volume is fetched only to verify the data again.
                phase.Par2FilesGone = true;
                phase.Notes.Add("PAR2 files gone, not verified again");
            }
            else if (canFetch) phase.Stop = NeedBlocks(1, "No PAR2 index; fetching a recovery volume");
            else phase.Notes.Add("no PAR2 files");
            return;
        }

        status?.Report("Reading PAR2 files");
        IReadOnlyList<Par2Set> sets = await Task.Run(() => Par2Set.LoadAll(phase.Par2Files, names), ct).ConfigureAwait(false);
        if (sets.Count == 0)
        {
            _log.Warn(Source, $"No usable PAR2 recovery set in {phase.Par2Files.Count} PAR2 file(s)");
            if (canFetch)
            {
                phase.Stop = NeedBlocks(1, "PAR2 data unusable; fetching a recovery volume");
            }
            else
            {
                phase.Unusable = true;
                phase.Notes.Add("PAR2 data unusable");
            }
            return;
        }

        // The files the job could not download, by name; a name no set knows (an obfuscated post) may be a missing file.
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? name in request.FailedFiles ?? Array.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(name)) failed.Add(FileNames.Sanitize(name));
        }
        var described = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Par2Set set in sets) described.UnionWith(Par2Format.TargetNames(set.Files));
        List<string> unknownFailures = failed.Where(n => !described.Contains(n)).ToList();
        // Whether the job holds other files than PAR2 files: the .nfo of a post whose PAR2 files were added with it,
        // another set's data. Then a set none of whose files the job has was not picked; only a job of nothing but PAR2
        // files repairs the whole set. (A file of the job that is not there may be its data under another name.)
        var par2Files = new HashSet<string>(phase.Par2Files, StringComparer.OrdinalIgnoreCase);
        bool otherFiles = files.Requested.Any(p => !par2Files.Contains(p) && !Par2Format.IsPar2FileName(p) && File.Exists(p));
        foreach (string? path in request.DamagedFiles ?? Array.Empty<string>())
        {
            if (Par2Format.TryGetFullPath(path) is { } full && files.IsOwn(full)) phase.DamagedDownloads.Add(full);
        }
        // A name that two sets give different files (by MD5; the same file in two sets is one file).
        var named = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (Par2Set set in sets)
        {
            string[] paths = Par2Format.TargetPaths(set.Files, folder);
            for (int i = 0; i < paths.Length; i++)
            {
                if (Par2Format.TryGetFullPath(paths[i]) is not { } full) continue;
                if (!named.TryAdd(full, set.Files[i].Md5) && !named[full].AsSpan().SequenceEqual(set.Files[i].Md5)) phase.ContestedNames.Add(full);
            }
        }

        // Every set is verified before any of them changes a file: two downloads of the job can have the same name, each
        // with a PAR2 set of its own, and the file one set vouches for is not the other's (Par2Claims).
        var verified = new Par2VerifyResult[sets.Count];
        for (int s = 0; s < sets.Count; s++)
        {
            ct.ThrowIfCancellationRequested();
            verified[s] = await VerifyAsync(sets[s], folder, files.IsOwn, phase, status, ct).ConfigureAwait(false);
        }
        DropAmbiguousTakes(sets, verified, folder, phase);
        AttributeDamagedDownloads(sets, verified, folder, extractedBefore, phase);
        var claims = new Par2Claims(sets.Count, files);
        for (int s = 0; s < sets.Count; s++) claims.Verified(s, verified[s]);

        var shortSets = new List<ShortSet>();
        for (int s = 0; s < sets.Count; s++)
        {
            ct.ThrowIfCancellationRequested();
            if (await ProcessAsync(s).ConfigureAwait(false) is { } lacking) shortSets.Add(lacking);
        }
        // A set short of blocks whose files a later set changed (it repaired a file both name) is looked at again: it may be
        // intact now or lack fewer blocks. Again while a round settles a set (a set that is still short changed no file).
        for (bool again = true; again && shortSets.Count > 0;)
        {
            again = false;
            for (int n = 0; n < shortSets.Count; n++)
            {
                if (claims.Current(shortSets[n].Index, shortSets[n].Targets) is not null) continue;
                ct.ThrowIfCancellationRequested();
                if (await ProcessAsync(shortSets[n].Index).ConfigureAwait(false) is { } lacking)
                {
                    shortSets[n] = lacking;
                    continue;
                }
                shortSets.RemoveAt(n--);
                again = true;
            }
        }

        if (shortSets.Count > 0)
        {
            (List<ShortSet> fetch, List<string> volumes) = PlanRecovery(shortSets, sets, request.HeldBackVolumes, onServer);
            if (fetch.Count > 0)
            {
                int needed = fetch.Sum(s => s.Shortfall);
                foreach (ShortSet s in fetch)
                {
                    _log.Info(Source, $"{s.Name}: {Plural(s.Missing, "{0} block", "{0} blocks")} damaged, " +
                        $"{Plural(s.Available, "{0} recovery block", "{0} recovery blocks")} at hand: {s.Shortfall} more to fetch");
                }
                if (volumes.Count > 0) _log.Info(Source, $"Volumes to fetch: {string.Join(", ", volumes.Select(v => Path.GetFileName(v)))}");
                PostProcessResult need = NeedBlocks(needed, $"Need {Plural(needed, "{0} more recovery block", "{0} more recovery blocks")}");
                need.VolumesToFetch = volumes;
                phase.Stop = need;
                return;
            }
            foreach (ShortSet s in shortSets)
            {
                phase.Problems.Add($"{s.Name}: {Plural(s.Missing, "{0} block damaged", "{0} blocks damaged")}, " +
                    $"{Plural(s.Available, "{0} recovery block", "{0} recovery blocks")} available");
                phase.Unrepaired.Add((s.Index, s.Verify, s.Targets));
            }
            if (onServer > 0) phase.ProblemSuffix = $" (only {onServer} more on the server)";
        }

        // Once every set is done: a file of the same name that another set vouches for (it may have repaired it after this
        // set gave up) is not damaged.
        foreach ((int index, Par2VerifyResult verify, string[] targets) in phase.Unrepaired)
            phase.AddDamaged(verify, targets, path => claims.TakenFrom(index, path));

        // A damaged download that no set took for its file while a set left out a file it may be (its length did not tell
        // which): the PAR2 files that could rebuild it are not done with.
        List<string> unidentified = phase.DamagedDownloads.Where(p => !phase.Intact.Contains(p) && File.Exists(p) && !Par2Format.IsPar2FileName(p)
                && !FileHashing.HasPar2Magic(p) && phase.NotInJob.Concat(phase.Mismatched.Keys).Any(x => MayBeFileOf(sets[x.Set], Path.GetFileName(p))))
            .ToList();
        foreach (string path in unidentified)
        {
            _log.Warn(Source, $"{Path.GetFileName(path)}: saved damaged, may be a file of a PAR2 set that could not identify it; not repaired, " +
                "the PAR2 files are kept");
        }
        List<string> mismatched = phase.Mismatched.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        phase.Verified = phase.Sets.Count > 0 && phase.Problems.Count == 0 && mismatched.Count == 0 && unidentified.Count == 0;
        if (phase.RepairedBlocks > 0) phase.Notes.Add(Plural(phase.RepairedBlocks, "repaired {0} block", "repaired {0} blocks"));
        if (phase.Renamed > 0) phase.Notes.Add(Plural(phase.Renamed, "renamed {0} file", "renamed {0} files"));
        if (phase.Verified && phase.RepairedBlocks == 0 && phase.Renamed == 0) phase.Notes.Add("PAR2 OK");
        if (mismatched.Count == 1) phase.Notes.Add($"{Path.GetFileName(mismatched[0])} does not match its PAR2 set (left as is)");
        else if (mismatched.Count > 1) phase.Notes.Add($"{mismatched.Count} files do not match their PAR2 sets (left as they are)");
        if (unidentified.Count > 0)
            phase.Notes.Add(Plural(unidentified.Count, "{0} damaged file not identified by PAR2", "{0} damaged files not identified by PAR2"));
        if (phase.KeptNames > 0)
            phase.Notes.Add(Plural(phase.KeptNames, "{0} file kept another name (name taken)", "{0} files kept other names (names taken)"));
        if (phase.NotInJob.Count > 0)
            phase.Notes.Add(Plural(phase.NotInJob.Count, "{0} file of the set not in this job", "{0} files of the sets not in this job"));
        if (phase.Ignored > 0)
        {
            phase.Notes.Add(Plural(phase.Ignored, "ignored PAR2 data that describes no file of this job",
                "ignored {0} PAR2 sets that describe no file of this job"));
        }

        async Task<ShortSet?> ProcessAsync(int s)
        {
            try
            {
                return await ProcessSetAsync(request, folder, sets[s], s, claims, files, failed, unknownFailures, otherFiles, extractedBefore,
                    phase, status, ct).ConfigureAwait(false);
            }
            finally
            {
                // The set renamed and rebuilt files as it went: what it vouches for is read from its result again.
                claims.Touched(s);
            }
        }
    }

    /// <summary>
    /// Verifies a set, taking only the files <paramref name="own"/> accepts for the job's (see <see cref="Par2Verifier"/>),
    /// and the damaged downloads taken for its files by their length (<see cref="Par2Phase.Attributed"/>) that are still there.
    /// </summary>
    private async Task<Par2VerifyResult> VerifyAsync(Par2Set set, string folder, Func<string, bool> own, Par2Phase phase, IProgress<string>? status,
        CancellationToken ct)
    {
        string name = SetName(set);
        Par2VerifyResult verify = await Task.Run(() => Par2Verifier.Verify(set, folder, Percent(status, $"Verifying {name}"),
            Par2Verifier.DefaultPaddingBudget, own, phase.MayBeTakenByItsLength, ct), ct).ConfigureAwait(false);
        if (phase.Attributed.TryGetValue(set, out Dictionary<int, string>? attributed))
        {
            foreach ((int i, string path) in attributed)
            {
                if (verify.Files[i].State == Par2FileState.Missing && own(path) && File.Exists(path)
                    && !verify.Files.Any(f => Par2Format.PathEquals(f.FoundPath, path)))
                    TakeAsDamaged(verify.Files[i], path);
            }
        }
        LogVerify(name, set, verify);
        return verify;
    }

    /// <summary>Takes <paramref name="path"/> for the damaged copy of a file, none of whose slices is good.</summary>
    private static void TakeAsDamaged(Par2FileResult result, string path)
    {
        result.State = Par2FileState.Damaged;
        result.FoundPath = path;
        result.BadBlocks.Clear();
        result.BadBlocks.AddRange(Enumerable.Range(0, result.File.BlockCount));
    }

    /// <summary>
    /// The job's damaged download under a name two sets give different files (<see cref="Par2Phase.ContestedNames"/>), of
    /// the length of both and with no good slice of either, is taken by both for their file by its length alone (the
    /// verifier's last resort): that tells nothing about whose it is. Neither takes it (<see cref="Par2Phase.Ambiguous"/>, also
    /// when a set is verified again): it is left as it is, and each set rebuilds its file next to it. One that only one of
    /// them takes (the other found its file elsewhere, or its file has another length) stays taken.
    /// </summary>
    private void DropAmbiguousTakes(IReadOnlyList<Par2Set> sets, Par2VerifyResult[] results, string folder, Par2Phase phase)
    {
        if (phase.ContestedNames.Count == 0 || phase.DamagedDownloads.Count == 0) return;
        var takers = new Dictionary<string, List<Par2FileResult>>(StringComparer.OrdinalIgnoreCase);
        for (int s = 0; s < sets.Count; s++)
        {
            string[] targets = Par2Format.TargetPaths(sets[s].Files, folder);
            for (int i = 0; i < targets.Length; i++)
            {
                Par2FileResult r = results[s].Files[i];
                if (r.State != Par2FileState.Damaged || r.BadBlocks.Count < r.File.BlockCount || !Par2Format.PathEquals(r.FoundPath, targets[i])
                    || Par2Format.TryGetFullPath(targets[i]) is not { } full || !phase.ContestedNames.Contains(full))
                {
                    continue;
                }
                if (!takers.TryGetValue(full, out List<Par2FileResult>? list)) takers[full] = list = new List<Par2FileResult>();
                list.Add(r);
            }
        }
        foreach ((string path, List<Par2FileResult> list) in takers)
        {
            // The same file in two sets (a set made again for it) is one file.
            if (list.All(r => r.File.Md5.AsSpan().SequenceEqual(list[0].File.Md5))) continue;
            phase.Ambiguous.Add(path);
            foreach (Par2FileResult r in list)
            {
                r.State = Par2FileState.Missing;
                r.FoundPath = null;
                r.BadBlocks.Clear();
            }
            _log.Warn(Source, $"{Path.GetFileName(path)}: saved damaged, with no good slice of either of the two PAR2 sets that give that name " +
                "different files of its length: taken for neither (left as is; their files are rebuilt next to it)");
        }
    }

    /// <summary>
    /// Takes each of the job's damaged downloads that no set found (a small file, one slice, with an article missing: no
    /// slice of it matches, and its first 16 KiB did not come through) under a name no set knows (an obfuscated post,
    /// "name (1).ext") for the missing file of a set that its length tells: the only missing file of that length (of one
    /// content) in all sets, the only such download of that length, and a name that may be that file's (see
    /// <see cref="MayBeFileOf"/>), in a set that came with ".par2" names. Its set then rebuilds the file (every slice of it),
    /// and the download is deleted only when the rebuilt file holds all the data it holds (see <see cref="HoldsNothingElse"/>).
    /// </summary>
    private void AttributeDamagedDownloads(IReadOnlyList<Par2Set> sets, Par2VerifyResult[] results, string folder, HashSet<string> extractedBefore,
        Par2Phase phase)
    {
        if (phase.DamagedDownloads.Count == 0) return;
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new string[sets.Count][];
        for (int s = 0; s < sets.Count; s++)
        {
            targets[s] = Par2Format.TargetPaths(sets[s].Files, folder);
            known.UnionWith(targets[s]);
            known.UnionWith(sets[s].Par2Files.Select(Par2Format.TryGetFullPath).OfType<string>());
            foreach (Par2FileResult r in results[s].Files)
            {
                if (Par2Format.TryGetFullPath(r.FoundPath) is { } at) known.Add(at);
            }
        }
        var downloads = new List<(string Path, long Length)>();
        foreach (string path in phase.DamagedDownloads)
        {
            if (known.Contains(path) || Par2Format.IsPar2FileName(path) || !File.Exists(path) || FileHashing.HasPar2Magic(path)) continue;
            long length = FileHashing.TryGetLength(path);
            if (length > 0) downloads.Add((path, length));
        }
        foreach ((string path, long length) in downloads)
        {
            if (downloads.Count(d => d.Length == length) != 1) continue;
            var fits = new List<(int Set, int File)>();
            for (int s = 0; s < sets.Count; s++)
            {
                for (int i = 0; i < results[s].Files.Count; i++)
                {
                    if (results[s].Files[i].State == Par2FileState.Missing && results[s].Files[i].File.Length == length) fits.Add((s, i));
                }
            }
            if (fits.Count == 0) continue;
            // The same file in two sets (a set made again for one file) is one file.
            byte[] md5 = results[fits[0].Set].Files[fits[0].File].File.Md5;
            if (fits.Any(x => !results[x.Set].Files[x.File].File.Md5.AsSpan().SequenceEqual(md5))) continue;
            string name = Path.GetFileName(path);
            foreach ((int s, int i) in fits)
            {
                // Not for an archive extracted and deleted before, nor for a set that came only disguised.
                if (extractedBefore.Contains(targets[s][i]) || !sets[s].Par2Files.Any(Par2Format.IsPar2FileName) || !MayBeFileOf(sets[s], name)) continue;
                TakeAsDamaged(results[s].Files[i], path);
                if (!phase.Attributed.TryGetValue(sets[s], out Dictionary<int, string>? map))
                    phase.Attributed[sets[s]] = map = new Dictionary<int, string>();
                map[i] = path;
                _log.Info(Source, $"{SetName(sets[s])}: {name} (saved damaged, none of its slices intact) taken for " +
                    $"{results[s].Files[i].File.Name} by its length");
            }
        }
    }

    /// <summary>
    /// Gives the job's files of one set (number <paramref name="index"/>) their names and data back with the recovery blocks
    /// at hand. Returns the set when it lacks blocks (the caller decides what to fetch); records everything else in
    /// <paramref name="phase"/>.
    /// </summary>
    private async Task<ShortSet?> ProcessSetAsync(PostProcessRequest request, string folder, Par2Set set, int index, Par2Claims claims, JobFiles files,
        HashSet<string> failed, List<string> unknownFailures, bool otherFiles, HashSet<string> extractedBefore, Par2Phase phase,
        IProgress<string>? status, CancellationToken ct)
    {
        string name = SetName(set);
        string[] targets = Par2Format.TargetPaths(set.Files, folder);
        phase.Forget(index);

        // A file another set of the job vouches for more is not this set's to repair, replace, move or delete.
        bool Own(string? path) => files.IsOwn(path) && !claims.TakenFrom(index, path);

        // Verified again when a set before it changed one of its files (one it found, or one under the name of one of them),
        // and when it took for the damaged copy of one of its files a file that another set vouches for more (that set's file
        // under the same name): then its own copy is looked for among the files that are its to change.
        Par2VerifyResult verify = claims.Current(index, targets) ?? await VerifyAsync(set, folder, files.IsOwn, phase, status, ct).ConfigureAwait(false);
        claims.Verified(index, verify);
        if (verify.Files.Any(f => f.State == Par2FileState.Damaged && claims.TakenFrom(index, f.FoundPath)))
        {
            verify = await VerifyAsync(set, folder, Own, phase, status, ct).ConfigureAwait(false);
            claims.Verified(index, verify);
        }

        bool unmatchedFailures = unknownFailures.Any(n => MayBeFileOf(set, n));

        // The job's file under the name of a file of the set is that file's download when it holds the set's data, when the
        // name is free (the download is gone), or when the job saved it there damaged (parts joined without a missing one hold
        // the set's data shifted, where no slice is looked for): another file there (none of the set's data in it, or another
        // set's) is not.
        bool OwnName(int i) => Own(targets[i])
            && (Par2Format.PathEquals(verify.Files[i].FoundPath, targets[i]) || IsFree(targets[i]) || phase.IsDamagedDownload(targets[i]));

        int count = verify.Files.Count;
        var failedHere = new bool[count];
        var gone = new bool[count];
        bool anyFailed = false;
        bool anyGone = false;
        bool ownCopy = false;
        for (int i = 0; i < count; i++)
        {
            failedHere[i] = failed.Contains(Path.GetFileName(targets[i]));
            anyFailed |= failedHere[i];
            ownCopy |= Own(verify.Files[i].FoundPath) || OwnName(i);
            // An archive the job extracted before that is gone (deleted after the extraction) is done with, not missing.
            gone[i] = verify.Files[i].State == Par2FileState.Missing && extractedBefore.Contains(targets[i]);
            anyGone |= gone[i];
        }

        // PAR2 data that came only disguised (no ".par2" name) and describes nothing of the job is not the job's business:
        // following it would write its data into the folder (a single post saved in the shared download folder).
        if (!ownCopy && !anyFailed && !anyGone && !unmatchedFailures && !set.Par2Files.Any(Par2Format.IsPar2FileName))
        {
            _log.Warn(Source, $"{name}: the PAR2 data in {string.Join(", ", set.Par2Files.Select(p => Path.GetFileName(p)))} " +
                "describes no file of this job; ignored");
            phase.Ignored++;
            phase.IgnoredPar2Files.UnionWith(set.Par2Files);
            claims.Forget(index);
            return null;
        }
        phase.Sets.Add(index);

        // The files of the set the job has: its copies and the names it could not download; every file when the job
        // holds nothing but PAR2 files. The others were not picked: they are neither rebuilt nor waited for. An archive
        // extracted and deleted before is neither.
        bool jobHasData = ownCopy || anyFailed || anyGone || otherFiles;
        var inJob = new bool[count];
        var rebuild = new List<int>();
        for (int i = 0; i < count; i++)
        {
            Par2FileResult r = verify.Files[i];
            if (gone[i])
            {
                _log.Info(Source, $"{name}: {Path.GetFileName(targets[i])} was extracted and deleted before; not rebuilt");
                continue;
            }
            inJob[i] = !jobHasData || failedHere[i] || Own(r.FoundPath) || OwnName(i) || (unmatchedFailures && r.State == Par2FileState.Missing);
            if (r.State is not (Par2FileState.Missing or Par2FileState.Damaged)) continue;
            if (inJob[i])
            {
                rebuild.Add(i);
            }
            else if (File.Exists(targets[i]) && Own(targets[i]))
            {
                // The job's file under the name holds none of the set's data (another upload of that name and size, or a
                // file of another size): left as it is, but the set does not vouch for the job.
                phase.Mismatched[(index, i)] = targets[i];
                _log.Warn(Source, $"{name}: {Path.GetFileName(targets[i])} does not match the file of that name of the set (left as is)");
            }
            else
            {
                phase.NotInJob.Add((index, i));
            }
        }

        if (rebuild.Count == 0)
        {
            (Par2FileState, string?)[] before = Snapshot(verify);
            if (verify.Files.Any(f => f.State == Par2FileState.Renamed))
                Par2Verifier.RestoreRenamedFiles(verify, folder, replaceDamagedOccupants: true, set.SliceSize, Own, phase.IsDamagedDownloadOfItsName);
            phase.Renamed += Track(files, before, verify);
            Finish(phase, verify, targets, inJob, jobHasData, files);
            return null;
        }

        if (!request.Repair)
        {
            phase.Problems.Add($"{name}: {Plural(verify.MissingBlocks, "{0} block damaged", "{0} blocks damaged")} (repair is off)");
            phase.Unrepaired.Add((index, verify, targets));
            return null;
        }
        // Every unknown slice counts, also those of files the job does not have: they are unknowns of the same equations.
        if (verify.MissingBlocks > verify.RecoveryBlocksAvailable) return new ShortSet(name, index, set, verify, targets);

        int blocks = rebuild.Sum(i => verify.Files[i].State == Par2FileState.Missing ? verify.Files[i].File.BlockCount : verify.Files[i].BadBlocks.Count);
        var damagedCopies = rebuild.Where(i => verify.Files[i].State == Par2FileState.Damaged && verify.Files[i].FoundPath is not null)
            .Select(i => (Index: i, Path: verify.Files[i].FoundPath!)).ToList();
        (Par2FileState, string?)[] snapshot = Snapshot(verify);
        _log.Info(Source, $"{name}: repairing {Plural(blocks, "{0} block", "{0} blocks")}");
        bool repaired;
        try
        {
            repaired = await Par2Repairer.RepairAsync(set, verify, folder, Percent(status, $"Repairing {name}"), _rsOptions, Own,
                phase.IsDamagedDownloadOfItsName, rebuild, ct).ConfigureAwait(false);
        }
        catch
        {
            // A repair that failed while putting the files into place (one is open in another program) may have given
            // copies their names and placed rebuilt files already: that stays done, and the run's report says so.
            Track(files, snapshot, verify);
            AddIntact(phase, verify, files);
            throw;
        }
        if (!repaired)
        {
            _log.Warn(Source, $"{name}: native repair failed");
            phase.Problems.Add($"{name}: repair failed");
            phase.Unrepaired.Add((index, verify, targets));
            return null;
        }
        phase.Renamed += Track(files, snapshot, verify);
        phase.RepairedBlocks += blocks;
        if (DeleteSupersededCopies(damagedCopies, verify, files, Own, phase, name, ct) > 0 && verify.Files.Any(f => f.State == Par2FileState.Renamed))
        {
            // A deleted copy may have held the name of a file that had to be placed under another name.
            (Par2FileState, string?)[] again = Snapshot(verify);
            Par2Verifier.RestoreRenamedFiles(verify, folder, replaceDamagedOccupants: true, set.SliceSize, Own, phase.IsDamagedDownloadOfItsName);
            phase.Renamed += Track(files, again, verify);
        }
        Finish(phase, verify, targets, inJob, jobHasData, files);
        return null;
    }

    private static bool IsFree(string path) => !File.Exists(path) && !Directory.Exists(path);

    /// <summary>
    /// Decides which sets short of recovery blocks get them from the server, smallest shortfall first: each from the
    /// held-back volumes of its own set (matched by name; volumes named after none of the job's sets, <paramref name="all"/>,
    /// serve any), the fewest blocks that cover the shortfall, then the fewest volumes. Without volume names the shortfalls
    /// are fitted into <paramref name="onServer"/> in the same order. A set that cannot be covered is left out: it does not
    /// keep the others from being repaired.
    /// </summary>
    private static (List<ShortSet> Fetch, List<string> Volumes) PlanRecovery(List<ShortSet> sets, IReadOnlyList<Par2Set> all,
        IReadOnlyList<string>? heldBack, int onServer)
    {
        var fetch = new List<ShortSet>();
        var volumes = new List<string>();
        List<ShortSet> ordered = sets.OrderBy(s => s.Shortfall).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var pool = new List<(string Name, string Base, int Blocks)>();
        foreach (string? volume in heldBack ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(volume)) continue;
            int count = RecoveryBlocksFromName(Path.GetFileName(volume));
            if (count > 0) pool.Add((volume, Par2BaseName(volume), count));
        }

        if (pool.Count == 0)
        {
            int left = onServer;
            foreach (ShortSet s in ordered)
            {
                if (s.Shortfall > left) continue;
                fetch.Add(s);
                left -= s.Shortfall;
            }
            return (fetch, volumes);
        }

        HashSet<string>[] bases = ordered.Select(s => s.Set.Par2Files.Select(Par2BaseName).ToHashSet(StringComparer.OrdinalIgnoreCase)).ToArray();
        // A volume named after another set of the job (one that is intact) cannot help: only unknown names serve any set.
        var known = new HashSet<string>(all.SelectMany(s => s.Par2Files).Select(Par2BaseName), StringComparer.OrdinalIgnoreCase);
        var taken = new bool[pool.Count];
        for (int n = 0; n < ordered.Count; n++)
        {
            var usable = new List<int>();
            for (int i = 0; i < pool.Count; i++)
            {
                if (!taken[i] && (bases[n].Contains(pool[i].Base) || !known.Contains(pool[i].Base))) usable.Add(i);
            }
            List<int>? choice = ChooseVolumes(usable.Select(i => pool[i].Blocks).ToArray(), ordered[n].Shortfall);
            if (choice is null) continue;
            foreach (int k in choice)
            {
                taken[usable[k]] = true;
                volumes.Add(pool[usable[k]].Name);
            }
            fetch.Add(ordered[n]);
        }
        return (fetch, volumes);
    }

    /// <summary>
    /// The volumes (indices into <paramref name="blocks"/>) that cover <paramref name="need"/> blocks with the fewest
    /// blocks, then the fewest volumes; null when all of them together do not. Exhaustive for up to 16 volumes, greedy
    /// beyond (largest first, then what is not needed dropped, or one volume that covers it with fewer blocks).
    /// </summary>
    internal static List<int>? ChooseVolumes(IReadOnlyList<int> blocks, int need)
    {
        if (need <= 0) return new List<int>();
        if (blocks.Sum(b => (long)Math.Max(0, b)) < need) return null;
        int n = blocks.Count;
        if (n <= ExhaustiveVolumes)
        {
            int best = 0;
            long bestBlocks = long.MaxValue;
            int bestCount = int.MaxValue;
            for (int mask = 1; mask < (1 << n); mask++)
            {
                long sum = 0;
                int count = 0;
                for (int k = 0; k < n; k++)
                {
                    if ((mask & (1 << k)) == 0) continue;
                    sum += Math.Max(0, blocks[k]);
                    count++;
                }
                if (sum < need || sum > bestBlocks || (sum == bestBlocks && count >= bestCount)) continue;
                best = mask;
                bestBlocks = sum;
                bestCount = count;
            }
            return Enumerable.Range(0, n).Where(k => (best & (1 << k)) != 0).ToList();
        }

        var picked = new List<int>();
        long total = 0;
        foreach (int k in Enumerable.Range(0, n).OrderByDescending(k => blocks[k]).ThenBy(k => k))
        {
            if (total >= need) break;
            picked.Add(k);
            total += Math.Max(0, blocks[k]);
        }
        foreach (int k in picked.OrderBy(k => blocks[k]).ThenByDescending(k => k).ToList())
        {
            if (total - blocks[k] < need) continue;
            picked.Remove(k);
            total -= blocks[k];
        }
        int single = Enumerable.Range(0, n).Where(k => blocks[k] >= need).OrderBy(k => blocks[k]).ThenBy(k => k).DefaultIfEmpty(-1).First();
        return single >= 0 && blocks[single] <= total ? new List<int> { single } : picked.Order().ToList();
    }

    private static (Par2FileState State, string? Path)[] Snapshot(Par2VerifyResult verify) =>
        verify.Files.Select(f => (f.State, f.FoundPath)).ToArray();

    /// <summary>
    /// Records what a rename or repair step did to the job's files (renamed copies moved, rebuilt files created) and
    /// returns how many renamed copies got their PAR2 names.
    /// </summary>
    private static int Track(JobFiles files, (Par2FileState State, string? Path)[] before, Par2VerifyResult after)
    {
        var moves = new List<(string From, string To)>();
        var created = new List<string>();
        int renamed = 0;
        for (int i = 0; i < before.Length && i < after.Files.Count; i++)
        {
            (Par2FileState state, string? path) = before[i];
            Par2FileResult now = after.Files[i];
            if (now.FoundPath is null) continue;
            if (state == Par2FileState.Renamed && path is not null)
            {
                if (!files.IsOwn(path)) continue;
                if (!Par2Format.PathEquals(path, now.FoundPath)) moves.Add((path, now.FoundPath));
                if (now.State == Par2FileState.Ok) renamed++;
            }
            else if ((state is Par2FileState.Missing or Par2FileState.Damaged) && (now.State is Par2FileState.Ok or Par2FileState.Renamed))
            {
                created.Add(now.FoundPath);
            }
        }
        files.Moved(moves);
        foreach (string path in created) files.Created(path);
        return renamed;
    }

    /// <summary>
    /// Deletes the damaged copies (under other names, e.g. obfuscated) whose files the repair rebuilt elsewhere, when they
    /// are the set's to change (<paramref name="own"/>: files of this job no other set vouches for): they would otherwise be
    /// extracted again or left behind as junk. Other files are never touched; nor is a download taken for its file by its
    /// length alone (<see cref="Par2Phase.IsAttributed"/>) unless the rebuilt file holds all its data. Returns how many were
    /// deleted.
    /// </summary>
    private int DeleteSupersededCopies(List<(int Index, string Path)> damagedCopies, Par2VerifyResult final, JobFiles files, Func<string, bool> own,
        Par2Phase phase, string name, CancellationToken ct)
    {
        if (damagedCopies.Count == 0) return 0;
        var current = new HashSet<string>(final.Files.Where(f => f.FoundPath is not null).Select(f => f.FoundPath!), StringComparer.OrdinalIgnoreCase);
        var par2 = new HashSet<string>(phase.Par2Files, StringComparer.OrdinalIgnoreCase);
        int deleted = 0;
        foreach ((int index, string copy) in damagedCopies.DistinctBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (current.Contains(copy) || !own(copy) || par2.Contains(copy) || Par2Format.IsPar2FileName(copy)) continue;
            string? by = final.Files[index].FoundPath;
            if (phase.IsAttributed(copy) && (by is null || !HoldsNothingElse(copy, by, ct)))
            {
                _log.Warn(Source, $"{name}: kept {Path.GetFileName(copy)}: it holds data that the rebuilt {final.Files[index].File.Name} does not");
                continue;
            }
            if (Delete(copy) == 0) continue;
            if (by is not null) files.Moved([(copy, by)]);
            else files.Changed(copy);
            deleted++;
            _log.Info(Source, $"{name}: deleted the damaged copy {Path.GetFileName(copy)} (repaired under its PAR2 name)");
        }
        return deleted;
    }

    /// <summary>
    /// Whether every byte of <paramref name="damaged"/> that is not zero is the byte of <paramref name="rebuilt"/> at its place
    /// (the queue zero-fills what it could not download), the files being of one length: then the rebuilt file holds all the
    /// data the damaged one holds. False when either cannot be read.
    /// </summary>
    private static bool HoldsNothingElse(string damaged, string rebuilt, CancellationToken ct)
    {
        const int BufferSize = 1 << 20;
        try
        {
            using var x = new FileStream(damaged, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            using var y = new FileStream(rebuilt, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            if (x.Length != y.Length) return false;
            var a = new byte[(int)Math.Min(BufferSize, Math.Max(1, x.Length))];
            var b = new byte[a.Length];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = x.ReadAtLeast(a, a.Length, throwOnEndOfStream: false);
                if (n == 0) return true;
                if (y.ReadAtLeast(b.AsSpan(0, n), n, throwOnEndOfStream: false) != n) return false;
                ReadOnlySpan<byte> d = a.AsSpan(0, n);
                ReadOnlySpan<byte> r = b.AsSpan(0, n);
                while (!d.IsEmpty)
                {
                    int same = d.CommonPrefixLength(r);
                    d = d[same..];
                    r = r[same..];
                    if (d.IsEmpty) break;
                    if (d[0] != 0) return false;
                    // A zero-filled stretch: what the rebuilt file holds there was not downloaded.
                    int zeros = d.IndexOfAnyExcept((byte)0);
                    if (zeros < 0) break;
                    d = d[zeros..];
                    r = r[zeros..];
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// For a set that is intact as far as the job is concerned: records the files PAR2 vouched for that the job does not
    /// own (a job of PAR2 files only: the files under their PAR2 names), and counts the job's files that could not get
    /// their PAR2 names.
    /// </summary>
    private static void Finish(Par2Phase phase, Par2VerifyResult verify, string[] targets, bool[] inJob, bool jobHasData, JobFiles files)
    {
        AddIntact(phase, verify, files);
        for (int i = 0; i < verify.Files.Count; i++)
        {
            Par2FileResult r = verify.Files[i];
            if (r.FoundPath is null || r.State is not (Par2FileState.Ok or Par2FileState.Renamed)) continue;
            if (!jobHasData && !files.IsOwn(r.FoundPath) && Par2Format.PathEquals(r.FoundPath, targets[i])) phase.DataFiles.Add(r.FoundPath);
            if (r.State == Par2FileState.Renamed && inJob[i]) phase.KeptNames++;
        }
    }

    /// <summary>Records the job's files of the set that are intact (verified, renamed or rebuilt) in <see cref="Par2Phase.Intact"/>.</summary>
    private static void AddIntact(Par2Phase phase, Par2VerifyResult verify, JobFiles files)
    {
        foreach (Par2FileResult r in verify.Files)
        {
            if (r.FoundPath is not null && r.State is (Par2FileState.Ok or Par2FileState.Renamed) && files.IsOwn(r.FoundPath)) phase.Intact.Add(r.FoundPath);
        }
    }

    /// <summary>
    /// Whether a file the job could not download, whose name no set knows, may be a file of <paramref name="set"/> under
    /// an obfuscated name: a name without an extension, with a generic one (".bin", ".dat", a number such as ".001") or
    /// with the extension of a file of the set. A plain name of another kind (the post's .nfo or .sfv) is not.
    /// </summary>
    private static bool MayBeFileOf(Par2Set set, string failedName)
    {
        string extension = Path.GetExtension(failedName);
        if (extension.Length <= 1) return true;
        ReadOnlySpan<char> kind = extension.AsSpan(1);
        if (kind.Equals("bin", StringComparison.OrdinalIgnoreCase) || kind.Equals("dat", StringComparison.OrdinalIgnoreCase) || !kind.ContainsAnyExceptInRange('0', '9'))
            return true;
        return set.Files.Any(f => string.Equals(Path.GetExtension(f.Name), extension, StringComparison.OrdinalIgnoreCase));
    }

    private void LogVerify(string name, Par2Set set, Par2VerifyResult verify)
    {
        int ok = verify.Files.Count(f => f.State == Par2FileState.Ok);
        int damaged = verify.Files.Count(f => f.State == Par2FileState.Damaged);
        int missing = verify.Files.Count(f => f.State == Par2FileState.Missing);
        int renamed = verify.Files.Count(f => f.State == Par2FileState.Renamed);
        string incomplete = set.IsComplete ? "" : " (incomplete file list)";
        // The block counts agree with their number; " file(s): " marks the line (tests look for it).
        _log.Info(Source, string.Create(CultureInfo.InvariantCulture,
            $"{name}: {verify.Files.Count} file(s): {ok} ok, {renamed} renamed, {damaged} damaged, {missing} missing; {verify.MissingBlocks} of " +
            $"{Plural(verify.TotalBlocks, "{0} block", "{0} blocks")} bad, {Plural(verify.RecoveryBlocksAvailable, "{0} recovery block", "{0} recovery blocks")}{incomplete}"));
        foreach (Par2FileResult r in verify.Files)
        {
            if (r.State != Par2FileState.Ok) _log.Debug(Source, $"{name}: {r.File.Name}: {r.State}" + (r.BadBlocks.Count > 0 ? $" ({r.BadBlocks.Count} bad blocks)" : ""));
        }
    }

    /// <summary>The index file (the one without recovery blocks, else the smallest volume) names the set in messages.</summary>
    private static string IndexFile(Par2Set set) =>
        set.Par2Files.OrderBy(p => RecoveryBlocksFromName(Path.GetFileName(p))).ThenBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault() ?? "";

    private static string SetName(Par2Set set)
    {
        string index = IndexFile(set);
        return index.Length > 0 ? Path.GetFileName(index) : "PAR2";
    }

    private static int Delete(string path)
    {
        try
        {
            if (!File.Exists(path)) return 0;
            File.Delete(path);
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static IProgress<double>? Percent(IProgress<string>? status, string prefix) => status is null ? null : new PercentStatus(status, prefix);

    /// <summary>Turns 0..1 progress into "Verifying x.par2 45%" lines, one per whole percent, reported synchronously.</summary>
    private sealed class PercentStatus(IProgress<string> status, string prefix) : IProgress<double>
    {
        private int _last = -1;

        public void Report(double value)
        {
            int percent = (int)Math.Clamp(value * 100, 0, 100);
            int last = Volatile.Read(ref _last);
            if (percent > last && Interlocked.CompareExchange(ref _last, percent, last) == last)
            {
                status.Report(string.Create(CultureInfo.InvariantCulture, $"{prefix} {percent}%"));
            }
        }
    }

    /// <summary>
    /// The latest verification of each PAR2 set of the job. Two downloads of one job can have the same file name, each with a
    /// PAR2 set of its own (a set posted again under the same subject): what the sets found in a file tells whose it is. A
    /// set vouches for a file it found intact under its own name most, then for an intact copy under another name, then
    /// for a damaged copy with at least one good slice, least for a damaged copy without one (the job's download saved
    /// damaged that it took for its file); for a file that only has the name of one of its files (none of its data in it)
    /// it does not vouch. A file another set vouches for more than this one is not this set's: it is not repaired in place,
    /// replaced, moved or deleted for it, not taken for its download, and not marked damaged by it.
    /// </summary>
    private sealed class Par2Claims(int sets, JobFiles files)
    {
        private readonly object _lock = new();
        private readonly Par2VerifyResult?[] _results = new Par2VerifyResult?[sets];
        private readonly int[] _versions = new int[sets];

        /// <summary>
        /// What each set vouches for (full path → strength above 0), made from its result when first asked, so that a lookup
        /// does not go through every file of every set (a set can have thousands). Dropped when the set is verified again,
        /// ignored or done with (<see cref="Touched"/>); while the set itself is processed (it renames and rebuilds files as
        /// it goes), also when a file changed (<see cref="JobFiles.Version"/>). No other set changes a set's result.
        /// </summary>
        private readonly (Dictionary<string, int> Map, int Version)?[] _maps = new (Dictionary<string, int>, int)?[sets];

        /// <summary>
        /// The verification of set <paramref name="set"/> while it holds: no file changed since; the set found all its files
        /// intact under their names (no other set changes a file this one vouches for most); or none of the files that
        /// changed since is one the set found or one under the name of one of its files (<paramref name="targets"/>). Else
        /// null: verify again.
        /// </summary>
        public Par2VerifyResult? Current(int set, string[] targets)
        {
            if (_results[set] is not { } result) return null;
            if (_versions[set] == files.Version || result.Files.All(f => f.State == Par2FileState.Ok)) return result;
            var concerned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string target in targets)
            {
                if (Par2Format.TryGetFullPath(target) is { } full) concerned.Add(full);
            }
            foreach (Par2FileResult r in result.Files)
            {
                if (Par2Format.TryGetFullPath(r.FoundPath) is { } at) concerned.Add(at);
            }
            return files.ChangedSince(_versions[set], concerned) ? null : result;
        }

        /// <summary>Records the verification of a set (as of now); the result is followed as the set renames and repairs files.</summary>
        public void Verified(int set, Par2VerifyResult result)
        {
            lock (_lock)
            {
                _results[set] = result;
                _versions[set] = files.Version;
                _maps[set] = null;
            }
        }

        /// <summary>A set ignored as none of the job's business vouches for nothing.</summary>
        public void Forget(int set)
        {
            lock (_lock)
            {
                _results[set] = null;
                _maps[set] = null;
            }
        }

        /// <summary>Set <paramref name="set"/> may have changed its result (it renamed or rebuilt files).</summary>
        public void Touched(int set)
        {
            lock (_lock) _maps[set] = null;
        }

        /// <summary>Whether another set vouches for the file at <paramref name="path"/> more than set <paramref name="set"/> does.</summary>
        public bool TakenFrom(int set, string? path)
        {
            string? full = Par2Format.TryGetFullPath(path);
            if (full is null) return false;
            lock (_lock)
            {
                int mine = -1;
                for (int other = 0; other < _results.Length; other++)
                {
                    if (other == set) continue;
                    int theirs = StrengthLocked(other, full, processed: false);
                    if (theirs == 0) continue;
                    if (mine < 0) mine = StrengthLocked(set, full, processed: true);
                    if (theirs > mine) return true;
                }
                return false;
            }
        }

        /// <summary>How much set <paramref name="set"/> vouches for <paramref name="full"/>; <paramref name="processed"/>: it is the set being processed.</summary>
        private int StrengthLocked(int set, string full, bool processed)
        {
            if (_results[set] is not { } result) return 0;
            int version = files.Version;
            if (_maps[set] is not { } cached || (processed && cached.Version != version))
            {
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (Par2FileResult r in result.Files)
                {
                    int strength = r.State switch
                    {
                        Par2FileState.Ok => 4,
                        Par2FileState.Renamed => 3,
                        Par2FileState.Damaged when r.BadBlocks.Count < r.File.BlockCount => 2,
                        Par2FileState.Damaged => 1,
                        _ => 0,
                    };
                    if (strength > 0 && Par2Format.TryGetFullPath(r.FoundPath) is { } at && map.GetValueOrDefault(at) < strength) map[at] = strength;
                }
                _maps[set] = cached = (map, version);
            }
            return cached.Map.GetValueOrDefault(full);
        }
    }

    /// <summary>
    /// The job's files while post-processing moves, replaces and creates them: the request's files and the files this run
    /// created. Only these are moved, replaced or deleted; any other file of the folder (another download's, the user's)
    /// is only read. Remembers where the data of each requested file went (<see cref="PostProcessResult.MovedFiles"/>).
    /// Paths are full paths, compared case-insensitively.
    /// </summary>
    private sealed class JobFiles
    {
        private readonly object _lock = new();
        private readonly HashSet<string> _own = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The paths this run created a file at or moved one to.</summary>
        private readonly HashSet<string> _arrived = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _requested = new();
        /// <summary>Requested path → the path that holds its data now.</summary>
        private readonly Dictionary<string, string> _now = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Path → the requested paths whose data it holds.</summary>
        private readonly Dictionary<string, List<string>> _origins = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The paths each change concerned, in order (null: a path that could not be resolved, which may concern any).</summary>
        private readonly List<(int Version, string? Path)> _changes = new();
        private int _version;

        public IReadOnlyList<string> Requested => _requested;

        /// <summary>Changes whenever this run creates, replaces, moves or deletes a file: a verification made before may be out of date.</summary>
        public int Version
        {
            get
            {
                lock (_lock) return _version;
            }
        }

        /// <summary>
        /// Records a change of the folder's files that <see cref="Created"/> and <see cref="Moved"/> do not: of the file at
        /// <paramref name="path"/> (deleted).
        /// </summary>
        public void Changed(string path)
        {
            string? full = Par2Format.TryGetFullPath(path);
            lock (_lock)
            {
                _version++;
                _changes.Add((_version, full));
            }
        }

        /// <summary>
        /// Whether a change after <paramref name="version"/> may concern any of <paramref name="paths"/> (full paths): one of
        /// them was created, replaced, moved or deleted, or the path of a change could not be resolved.
        /// </summary>
        public bool ChangedSince(int version, HashSet<string> paths)
        {
            lock (_lock)
            {
                for (int i = _changes.Count - 1; i >= 0 && _changes[i].Version > version; i--)
                {
                    if (_changes[i].Path is not { } path || paths.Contains(path)) return true;
                }
                return false;
            }
        }

        /// <summary>The job's files now (some may not exist: failed downloads, deleted copies are left out).</summary>
        public List<string> Current
        {
            get
            {
                lock (_lock) return _own.ToList();
            }
        }

        public void AddRequested(string path)
        {
            lock (_lock)
            {
                if (_now.ContainsKey(path)) return;
                _requested.Add(path);
                _own.Add(path);
                _now[path] = path;
                OriginsOf(path).Add(path);
            }
        }

        public bool IsOwn(string? path)
        {
            string? full = Par2Format.TryGetFullPath(path);
            if (full is null) return false;
            lock (_lock) return _own.Contains(full);
        }

        /// <summary>Whether this run created the file at <paramref name="path"/> or moved it there.</summary>
        public bool Arrived(string path)
        {
            string? full = Par2Format.TryGetFullPath(path);
            if (full is null) return false;
            lock (_lock) return _arrived.Contains(full);
        }

        public void Created(string path)
        {
            string? full = Par2Format.TryGetFullPath(path);
            if (full is null) return;
            lock (_lock)
            {
                _own.Add(full);
                _arrived.Add(full);
                _version++;
                _changes.Add((_version, full));
            }
        }

        /// <summary>
        /// Files that moved together (names may have been swapped): every move applies to the state before all of them. A
        /// move onto a file of the job (a copy deleted because the target holds its data now) merges the two.
        /// </summary>
        public void Moved(IReadOnlyList<(string From, string To)> moves)
        {
            lock (_lock)
            {
                var lifted = new List<(string To, List<string>? Origins, bool Own)>();
                foreach ((string from, string to) in moves)
                {
                    string? source = Par2Format.TryGetFullPath(from);
                    string? target = Par2Format.TryGetFullPath(to);
                    if (source is null || target is null || string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) continue;
                    _origins.Remove(source, out List<string>? origins);
                    lifted.Add((target, origins, _own.Remove(source)));
                    _changes.Add((_version + 1, source));
                    _changes.Add((_version + 1, target));
                }
                if (lifted.Count > 0) _version++;
                foreach ((string to, List<string>? origins, bool own) in lifted)
                {
                    _arrived.Add(to);
                    if (own) _own.Add(to);
                    if (origins is null) continue;
                    List<string> here = OriginsOf(to);
                    foreach (string origin in origins)
                    {
                        here.Add(origin);
                        _now[origin] = to;
                    }
                }
            }
        }

        public IReadOnlyDictionary<string, string> Moves()
        {
            lock (_lock)
            {
                var moves = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach ((string from, string to) in _now)
                {
                    if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) moves[from] = to;
                }
                return moves;
            }
        }

        private List<string> OriginsOf(string path)
        {
            if (!_origins.TryGetValue(path, out List<string>? list)) _origins[path] = list = new List<string>();
            return list;
        }
    }

    private static PostProcessResult Failed(string summary) =>
        new() { Outcome = PostProcessOutcome.Failed, Summary = Capitalize(summary) };

    /// <summary>Failed: the sets that could not be repaired first, then what else happened.</summary>
    private static PostProcessResult Failed(Par2Phase? par2, List<string> notes)
    {
        var parts = new List<string>();
        if (par2 is { Problems.Count: > 0 }) parts.Add(string.Join(", ", par2.Problems) + par2.ProblemSuffix);
        parts.AddRange(notes);
        return Failed(Join(parts));
    }

    private static PostProcessResult NeedBlocks(int blocks, string summary) =>
        new() { Outcome = PostProcessOutcome.NeedRecoveryBlocks, AdditionalBlocksNeeded = blocks, Summary = Capitalize(summary) };

    private static string Join(List<string> parts) => Capitalize(string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p))));

    /// <summary>Upper-cases the first letter of a phrase ("repaired 3 blocks"), never of a leading file name ("movie.zip: ...").</summary>
    private static string Capitalize(string text)
    {
        if (string.IsNullOrEmpty(text) || !char.IsLower(text[0])) return text;
        int space = text.IndexOf(' ');
        foreach (char c in space < 0 ? text.AsSpan() : text.AsSpan(0, space))
        {
            if (!char.IsLetter(c)) return text;
        }
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string Plural(int n, string one, string many) =>
        string.Format(CultureInfo.InvariantCulture, n == 1 ? one : many, n);

    [GeneratedRegex(@"\.vol(?<start>\d{1,9})(?<separator>[+_ -])(?<second>\d{1,9})\.par2$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeNameRegex();

    [GeneratedRegex(@" \(\d{1,6}\)$", RegexOptions.CultureInvariant)]
    private static partial Regex DuplicateSuffixRegex();
}
