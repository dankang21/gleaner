using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using Gleaner.Core.Binaries;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;

namespace Gleaner.Core.Services;

public sealed partial class AppSession
{
    private const string DownloadsSource = "Downloads";
    private const int MaxJobNameLength = 200;
    private const int KnownJobsPruneThreshold = 256;

    /// <summary>A QueueDownload that creates or extends more jobs than this logs one summary line instead of a line per job.</summary>
    private const int MaxJobLogLines = 10;

    private static readonly TimeSpan QueueRefreshDelay = TimeSpan.FromSeconds(1);

    /// <summary>Serializes queueing with the refresh of the Queued marks, so neither sees half of the other.</summary>
    private readonly object _queueLock = new();

    private readonly object _knownJobsLock = new();

    /// <summary>Job objects returned by Enqueue in this session, so a later AddFiles can return the same instance.</summary>
    private readonly Dictionary<Guid, WeakReference<DownloadJob>> _knownJobs = new();

    /// <summary>
    /// First message-ids of the files this session put into each job, with the sequence number of the entry (under
    /// _knownJobsLock).
    /// </summary>
    private readonly Dictionary<Guid, TrackedJob> _jobFiles = new();

    // Pruning of _knownJobs / _jobFiles happens when they reach these sizes; afterwards the next limit is twice what
    // was left, so queueing thousands of jobs prunes (and asks the manager for its jobs) only a few times.
    private int _knownJobsPruneAt = KnownJobsPruneThreshold;
    private int _jobFilesPruneAt = KnownJobsPruneThreshold;
    private long _jobFilesSequence;

    private int _queueRefreshScheduled;

    /// <summary>
    /// Queues posts for download and marks them Read + Queued. Without <paramref name="jobName"/>/<paramref name="folder"/>
    /// the posts are split into jobs: every multi-file post set (same poster + SetKey, FileCount &gt; 1) becomes one job
    /// whose SourceKey is "&lt;group&gt;\n&lt;poster&gt;\n&lt;SetKey&gt;" — when the queue already has a job with that
    /// key the files are added to it (DownloadManager.AddOrRequeueFiles) instead of creating a second folder; files that
    /// job already has are queued again when they are held back (PAR2 volumes) or failed. With AutoAddPar2ForSets the
    /// set's PAR2 files found in the group are added too (volumes are held back by the manager); to a job of the set that
    /// exists already only those the queue does not have, so a held-back volume stays held back. Remaining posts are
    /// single files: with SaveSingleFilesFlat the plain data files form one job saved directly in DownloadFolder (no
    /// subfolder) and PAR2 files and archives one job in a folder of its own (their post-processing never runs in the
    /// download folder itself; the plain files of a poster whose PAR2 file is picked join them), else all of them one job
    /// named after the first file. With a jobName or folder, all posts form one job. Text posts are skipped (only
    /// binaries are downloaded), so are posts already waiting in the queue. <paramref name="top"/> puts the affected jobs
    /// first in the queue (new ones and extended ones). Returns the affected jobs: a job only when something of it will
    /// be downloaded.
    /// </summary>
    public IReadOnlyList<DownloadJob> QueueDownload(GroupData group, IReadOnlyList<PostItem> posts, string? jobName = null,
        string? folder = null, bool top = false)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(posts);
        ThrowIfDisposed();

        var settings = Settings;
        string? name = CleanJobName(jobName);
        string? target = string.IsNullOrWhiteSpace(folder) ? null : ResolveFolder(folder);
        bool oneJob = name is not null || target is not null;
        string flatFolder = ResolveDownloadFolder();

        List<JobPlan> plans;
        DownloadJob?[] jobs;
        ExceptionDispatchInfo? failure = null;
        bool changed;
        int text;
        lock (_queueLock)
        {
            // The manager's queue decides what is already queued: a Queued mark can be stale (its job was removed).
            var queue = QueueStates();
            lock (group.SyncRoot)
            {
                plans = PlanJobs(group, posts, queue, oneJob, name, target, settings.AutoAddPar2ForSets, settings.SaveSingleFilesFlat,
                    flatFolder, out int marked, out text);
                foreach (var plan in plans)
                {
                    foreach (var post in plan.Posts) post.SetFlag(PostFlags.Queued, true);
                }
                changed = marked > 0 || plans.Count > 0;
            }

            jobs = new DownloadJob?[plans.Count];
            var extended = new Guid?[plans.Count];
            // Many jobs: one summary line here instead of a line per job from the manager.
            bool quiet = plans.Count > MaxJobLogLines;
            try
            {
                // Jobs go to the top one by one, so the last one queued ends up first: queue them in reverse.
                for (int k = 0; k < plans.Count; k++)
                {
                    int i = top ? plans.Count - 1 - k : k;
                    jobs[i] = Submit(plans[i], queue, top, quiet, out extended[i]);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
                Log.Error(DownloadsSource, $"Queueing posts of {group.Name} failed: {Describe(ex)}");
            }
            CompleteJobViews(plans, jobs, extended);
            LogQueued(group, plans, jobs, quiet, text);

            if (changed)
            {
                lock (group.SyncRoot)
                {
                    var numbers = new List<long>();
                    int delta = 0;
                    for (int i = 0; i < plans.Count; i++)
                    {
                        bool queued = jobs[i] is not null;
                        foreach (var post in plans[i].Posts)
                        {
                            if (!queued)
                            {
                                post.SetFlag(PostFlags.Queued, false);
                                continue;
                            }
                            if (!IsMemberLocked(group, post)) continue;
                            foreach (var segment in post.Segments) numbers.Add(segment.ArticleNumber);
                            if (post.IsRead) continue;
                            if (GroupData.CountsAsUnread(post)) delta--; // a deleted post never counted
                            post.IsRead = true;
                        }
                    }
                    ArticleRangeBulk.AddAll(group.State.Read, numbers);
                    if (delta != 0) group.AdjustUnreadLocked(delta);
                    group.BumpVersion();
                }
            }
        }
        if (changed) group.NotifyChanged();
        if (plans.Count > 0) group.ScheduleSave();
        failure?.Throw();

        var result = new List<DownloadJob>(jobs.Length);
        var seen = new HashSet<Guid>();
        foreach (var job in jobs)
        {
            if (job is not null && seen.Add(job.Id)) result.Add(job);
        }
        return result;
    }

    /// <summary>
    /// Imports an .nzb file as a job (job name from NZB meta title or the file name). Posts of open groups that are files
    /// of the NZB are marked Queued, and Downloaded / Failed when the job finishes, like posts queued from the list.
    /// </summary>
    public DownloadJob ImportNzb(string nzbPath, string? folder = null, bool paused = false) =>
        ImportNzbCore(nzbPath, folder, paused, skipQueued: false)!;

    /// <summary>
    /// The import of the NZB watch folder: <see cref="ImportNzb"/>, except that an NZB whose files are all in the
    /// download queue already (by the message-id of their first segment), some of them still waiting to be downloaded, is
    /// not queued again: null then. That is the same NZB dropped twice, or one imported before whose job was stored while
    /// the file kept its name (the app ended between the save and the rename). An NZB whose files are all done is
    /// imported again: dropped again on purpose, to download them once more.
    /// </summary>
    private string? ImportWatchedNzb(string nzbPath) => ImportNzbCore(nzbPath, null, paused: false, skipQueued: true)?.Name;

    private DownloadJob? ImportNzbCore(string nzbPath, string? folder, bool paused, bool skipQueued)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nzbPath);
        ThrowIfDisposed();
        var document = NzbSerializer.Load(nzbPath);
        var files = NzbMapper.ToDownloadFiles(document);
        if (files.Count == 0) throw new InvalidDataException($"\"{Path.GetFileName(nzbPath)}\" contains no downloadable files.");
        string name = NzbMapper.SuggestJobName(document, nzbPath);
        string? target = string.IsNullOrWhiteSpace(folder) ? null : ResolveFolder(folder);
        var firstIds = new HashSet<string>(StringComparer.Ordinal);
        bool everyId = true;
        foreach (var file in files)
        {
            if (FirstMessageIdOf(file) is { } id) firstIds.Add(id);
            else everyId = false;
        }
        DownloadJob job;
        if (skipQueued)
        {
            // Checked and queued under the queue lock: two copies of one NZB dropped together are queued once.
            lock (_queueLock)
            {
                if (everyId && firstIds.Count > 0)
                {
                    var queue = QueueStates();
                    if (firstIds.All(queue.ContainsKey) && firstIds.Any(id => IsWaiting(queue, id))) return null;
                }
                job = Downloads.Enqueue(name, files, target, paused);
            }
        }
        else
        {
            job = Downloads.Enqueue(name, files, target, paused);
        }
        RememberJob(job);
        TrackJobFiles(job.Id, firstIds);
        Log.Info(DownloadsSource, $"Imported \"{Path.GetFileName(nzbPath)}\": {Count(files.Count, "file")} as \"{job.Name}\".");
        MarkQueuedInOpenGroups(firstIds);
        return job;
    }

    public void ExportNzb(GroupData group, IReadOnlyList<PostItem> posts, string path)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(posts);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        NzbDocument document;
        lock (group.SyncRoot) document = NzbMapper.FromPosts(posts, group.Name);
        NzbSerializer.Save(document, path);
        Log.Info(DownloadsSource, $"Exported {Count(document.Files.Count, "file")} of {group.Name} to \"{path}\".");
    }

    // ---- Helpers -------------------------------------------------------------------------

    /// <summary>One job to create or extend.</summary>
    private sealed class JobPlan
    {
        public JobPlan(string name, string? folder, string? sourceKey, List<PostItem> posts)
        {
            Name = name;
            Folder = folder;
            SourceKey = sourceKey;
            Posts = posts;
        }

        public string Name { get; }
        public string? Folder { get; }
        public string? SourceKey { get; }
        public List<PostItem> Posts { get; }
        public List<DownloadFile> Files { get; set; } = new();

        /// <summary>FirstMessageId of every post, in order (the keys of the queue states and the history).</summary>
        public List<string> FirstIds { get; set; } = new();

        /// <summary>FirstMessageIds of the set's PAR2 files that AutoAddPar2ForSets added (not picked).</summary>
        public HashSet<string> AddedPar2 { get; } = new(StringComparer.Ordinal);

        /// <summary>Every file is in the set's job already and needs nothing (waiting, done, being post-processed).</summary>
        public bool NothingToDo { get; set; }
    }

    private readonly record struct SetId(string From, string Key);

    /// <summary>
    /// Splits the selection into jobs and builds their files. Posts the manager already has waiting are skipped (and
    /// marked Queued if they were not: <paramref name="marked"/>), so are text posts (<paramref name="text"/>: they have
    /// no file to download). Under SyncRoot.
    /// </summary>
    private static List<JobPlan> PlanJobs(GroupData group, IReadOnlyList<PostItem> posts, IReadOnlyDictionary<string, FileStatus> queue,
        bool oneJob, string? jobName, string? folder, bool autoPar2, bool flat, string flatFolder, out int marked, out int text)
    {
        marked = 0;
        text = 0;
        var plans = new List<JobPlan>();
        var ids = new Dictionary<PostItem, string>(ReferenceEqualityComparer.Instance);
        var selected = new List<PostItem>();
        foreach (var post in posts)
        {
            if (post is null || ids.ContainsKey(post)) continue;
            if (!post.IsBinary)
            {
                text++;
                continue;
            }
            if (FirstMessageId(post) is not { } id) continue;
            if (IsWaiting(queue, id))
            {
                if (!post.HasFlag(PostFlags.Queued))
                {
                    post.SetFlag(PostFlags.Queued, true);
                    marked++;
                }
                continue;
            }
            ids.Add(post, id);
            selected.Add(post);
        }
        if (selected.Count == 0) return plans;

        var sets = new Dictionary<SetId, List<PostItem>>();
        var setOrder = new List<SetId>();
        var singles = new List<PostItem>();
        foreach (var post in selected)
        {
            if (post.SetKey is { } key && post.FileCount > 1)
            {
                var id = new SetId(post.From ?? "", key);
                if (!sets.TryGetValue(id, out var list))
                {
                    sets.Add(id, list = new List<PostItem>());
                    setOrder.Add(id);
                }
                list.Add(post);
            }
            else
            {
                singles.Add(post);
            }
        }
        var par2 = autoPar2 && sets.Count > 0 ? AddSetPar2(group, sets, queue, ids) : new List<PostItem>();

        if (oneJob)
        {
            var all = new List<PostItem>(selected.Count + par2.Count);
            all.AddRange(selected);
            all.AddRange(par2);
            plans.Add(new JobPlan(jobName ?? SuggestName(all, group.Name), folder, null, all));
        }
        else
        {
            foreach (var id in setOrder)
            {
                var list = sets[id];
                plans.Add(new JobPlan(SuggestName(list, group.Name), null, group.Name + "\n" + id.From + "\n" + id.Key, list));
            }
            if (singles.Count > 0 && !flat)
            {
                plans.Add(new JobPlan(NameAfterFile(singles[0], group.Name), null, null, singles));
            }
            else if (singles.Count > 0)
            {
                // Only plain data files are saved flat: PAR2 files and archives (a release posted without file counters)
                // get a folder of their own, so PAR2 renaming/repair and extraction never run in the download folder. The
                // plain files of a poster whose PAR2 file is picked with them go there too (after them: the job keeps the
                // name of its PAR2 files and archives), so the PAR2 files check and repair them.
                var par2Posters = new HashSet<string>(StringComparer.Ordinal);
                foreach (var post in singles)
                {
                    if (post.FileName?.Trim().EndsWith(".par2", StringComparison.OrdinalIgnoreCase) == true) par2Posters.Add(post.From ?? "");
                }
                var plain = new List<PostItem>(singles.Count);
                var packed = new List<PostItem>();
                var joined = new List<PostItem>();
                foreach (var post in singles)
                {
                    if (IsPar2OrArchive(post.FileName)) packed.Add(post);
                    else if (par2Posters.Contains(post.From ?? "")) joined.Add(post);
                    else plain.Add(post);
                }
                packed.AddRange(joined);
                if (plain.Count > 0) plans.Add(new JobPlan(NameAfterFile(plain[0], group.Name), flatFolder, null, plain));
                if (packed.Count > 0) plans.Add(new JobPlan(NameAfterFile(packed[0], group.Name), null, null, packed));
            }
        }

        var added = new HashSet<PostItem>(par2, ReferenceEqualityComparer.Instance);
        foreach (var plan in plans)
        {
            plan.Files = NzbMapper.FromPostsToDownloadFiles(plan.Posts, group.Name);
            plan.FirstIds = plan.Posts.ConvertAll(p => ids[p]);
            foreach (var post in plan.Posts)
            {
                if (added.Contains(post)) plan.AddedPar2.Add(ids[post]);
            }
        }
        plans.RemoveAll(p => p.Files.Count == 0);
        return plans;
    }

    private static bool IsWaiting(IReadOnlyDictionary<string, FileStatus> queue, string firstMessageId) =>
        queue.TryGetValue(firstMessageId, out var status) && status is FileStatus.Queued or FileStatus.Downloading;

    /// <summary>
    /// A PAR2 file or an archive (volume) that post-processing works on: .par2, .rar, .partN.rar, .r00/.s00..., .7z,
    /// .7z.001..., .zip, .z01...
    /// </summary>
    internal static bool IsPar2OrArchive(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        string name = fileName.Trim();
        return name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase) || ArchiveNameRegex().IsMatch(name);
    }

    [GeneratedRegex(@"\.(?:rar|[r-z]\d{2,3}|7z|7z\.\d{3,6}|zip)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveNameRegex();

    /// <summary>Adds the unselected PAR2 posts of the selected sets that are not waiting in the queue (one pass). Under SyncRoot.</summary>
    private static List<PostItem> AddSetPar2(GroupData group, Dictionary<SetId, List<PostItem>> sets, IReadOnlyDictionary<string, FileStatus> queue,
        Dictionary<PostItem, string> ids)
    {
        var added = new List<PostItem>();
        var items = group.Collector.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.SetKey is not { } key || item.FileCount <= 1) continue;
            if (item.FileName is not { } file || !file.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)) continue;
            if (!sets.TryGetValue(new SetId(item.From ?? "", key), out var list) || ids.ContainsKey(item)) continue;
            if (FirstMessageId(item) is not { } id || IsWaiting(queue, id)) continue;
            ids.Add(item, id);
            list.Add(item);
            added.Add(item);
        }
        return added;
    }

    /// <summary>
    /// Adds the plan's files to the job with its SourceKey (files it has already are queued again when they are held back
    /// or failed, except the PAR2 files added for the pick: they join it only when the <paramref name="queue"/> does not
    /// have them; with <paramref name="top"/> the job moves to the top), or creates a job. Returns the job object, or
    /// null with <paramref name="extended"/> set when the files went into a job this session holds no object of (see
    /// <see cref="CompleteJobViews"/>), or null with <see cref="JobPlan.NothingToDo"/> when the job has every file and
    /// none needs downloading. <paramref name="quiet"/>: the manager logs no line for a created job.
    /// </summary>
    private DownloadJob? Submit(JobPlan plan, IReadOnlyDictionary<string, FileStatus> queue, bool top, bool quiet, out Guid? extended)
    {
        extended = null;
        if (plan.SourceKey is not null && Downloads.FindJobBySourceKey(plan.SourceKey) is Guid existing)
        {
            var files = plan.AddedPar2.Count == 0 ? plan.Files : plan.Files.FindAll(f => JoinsExistingJob(plan, queue, FirstMessageIdOf(f)));
            if (Downloads.AddOrRequeueFiles(existing, files, out int added, out int requeued))
            {
                if (added + requeued == 0)
                {
                    plan.NothingToDo = true;
                    return null;
                }
                TrackJobFiles(existing, plan.FirstIds.Where(id => JoinsExistingJob(plan, queue, id)));
                if (top) Downloads.MoveJob(existing, 0);
                extended = existing;
                return KnownJob(existing);
            }
        }
        var created = Downloads.Enqueue(plan.Name, plan.Files, plan.Folder, paused: false, plan.SourceKey, top, logQueued: !quiet);
        RememberJob(created);
        TrackJobFiles(created.Id, plan.FirstIds);
        return created;
    }

    /// <summary>
    /// Whether a file of the plan goes to the job of its set that exists already: a PAR2 file added for the pick only when
    /// the queue does not have it (in any state). AddOrRequeueFiles queues the files a job has again when they are held
    /// back or failed, which is meant for files the user picked: an added PAR2 volume would be downloaded although no
    /// repair asked for it.
    /// </summary>
    private static bool JoinsExistingJob(JobPlan plan, IReadOnlyDictionary<string, FileStatus> queue, string? firstMessageId) =>
        firstMessageId is null || !plan.AddedPar2.Contains(firstMessageId) || !queue.ContainsKey(firstMessageId);

    /// <summary>
    /// Read-only views of the jobs that were extended but not created in this session (the manager returns snapshots
    /// only): one snapshot of the queue serves them all.
    /// </summary>
    private void CompleteJobViews(List<JobPlan> plans, DownloadJob?[] jobs, Guid?[] extended)
    {
        Dictionary<Guid, DownloadJobSnapshot>? snapshot = null;
        for (int i = 0; i < plans.Count; i++)
        {
            if (jobs[i] is not null || extended[i] is not Guid id) continue;
            if (snapshot is null)
            {
                snapshot = new Dictionary<Guid, DownloadJobSnapshot>();
                try
                {
                    foreach (var s in Downloads.GetSnapshot()) snapshot.TryAdd(s.Id, s);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                    // Shutting down: the views below get the plan's name.
                }
            }
            var plan = plans[i];
            jobs[i] = snapshot.TryGetValue(id, out var s2)
                ? new DownloadJob
                {
                    Id = s2.Id,
                    Name = s2.Name,
                    Folder = s2.Folder,
                    Status = s2.Status,
                    Paused = s2.Paused,
                    Message = s2.Message,
                    AddedUtc = s2.AddedUtc,
                    CompletedUtc = s2.CompletedUtc,
                    SourceKey = plan.SourceKey,
                    Files = plan.Files,
                }
                : new DownloadJob { Id = id, Name = plan.Name, SourceKey = plan.SourceKey, Files = plan.Files };
        }
    }

    /// <summary>
    /// The manager logs each job it creates or extends; for many jobs (<paramref name="quiet"/>) it logs none and this
    /// writes one summary line. Plans whose files needed nothing and skipped text posts are logged here.
    /// </summary>
    private void LogQueued(GroupData group, List<JobPlan> plans, DownloadJob?[] jobs, bool quiet, int text)
    {
        var inv = CultureInfo.InvariantCulture;
        int count = 0, files = 0, idle = 0;
        for (int i = 0; i < plans.Count; i++)
        {
            if (plans[i].NothingToDo) idle++;
            if (jobs[i] is null) continue;
            count++;
            files += plans[i].Files.Count;
        }
        if (quiet && count > 0)
        {
            Log.Info(DownloadsSource, $"Queued {Count(files, "file")} of {group.Name} in {Count(count, "job")}.");
        }
        if (idle > MaxJobLogLines)
        {
            Log.Info(DownloadsSource, string.Create(inv, $"{idle:N0} selected sets are in the queue already with nothing to download again."));
        }
        else
        {
            foreach (var plan in plans)
            {
                if (!plan.NothingToDo) continue;
                bool one = plan.Posts.Count - plan.AddedPar2.Count == 1; // the PAR2 files added for the pick were not selected
                Log.Info(DownloadsSource,
                    $"\"{plan.Name}\": the selected {(one ? "file is" : "files are")} in the queue already (waiting, downloaded or being post-processed).");
            }
        }
        if (text > 0)
        {
            Log.Info(DownloadsSource, $"{Count(text, "text post")} of {group.Name} skipped: only binary posts are downloaded.");
        }
    }

    private void RememberJob(DownloadJob job)
    {
        lock (_knownJobsLock)
        {
            if (_knownJobs.Count >= _knownJobsPruneAt)
            {
                foreach (var (id, weak) in _knownJobs.ToArray())
                {
                    if (!weak.TryGetTarget(out _)) _knownJobs.Remove(id);
                }
                _knownJobsPruneAt = Math.Max(KnownJobsPruneThreshold, _knownJobs.Count * 2);
            }
            _knownJobs[job.Id] = new WeakReference<DownloadJob>(job);
        }
    }

    private DownloadJob? KnownJob(Guid id)
    {
        lock (_knownJobsLock)
        {
            return _knownJobs.TryGetValue(id, out var weak) && weak.TryGetTarget(out var job) && job.Id == id ? job : null;
        }
    }

    private sealed class TrackedJob
    {
        public TrackedJob(long sequence) => Sequence = sequence;

        /// <summary>When the entry was made: entries newer than a queue snapshot are never pruned because of it.</summary>
        public long Sequence { get; }

        public HashSet<string> FirstIds { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Remembers which files (by first message-id) went into a job, for the marks when it finishes.</summary>
    private void TrackJobFiles(Guid jobId, IEnumerable<string?> firstIds)
    {
        HashSet<Guid>? live = null;
        long horizon;
        lock (_knownJobsLock)
        {
            horizon = _jobFilesSequence;
            if (_jobFiles.Count >= _jobFilesPruneAt && !_jobFiles.ContainsKey(jobId)) live = new HashSet<Guid>();
        }
        if (live is not null)
        {
            // Outside the lock: the manager takes its own. Jobs tracked up to `horizon` were queued before this snapshot.
            foreach (var job in Downloads.GetSnapshot()) live.Add(job.Id);
        }
        lock (_knownJobsLock)
        {
            if (live is not null)
            {
                foreach (var (id, tracked) in _jobFiles.ToArray())
                {
                    if (tracked.Sequence <= horizon && !live.Contains(id)) _jobFiles.Remove(id);
                }
                _jobFilesPruneAt = Math.Max(KnownJobsPruneThreshold, _jobFiles.Count * 2);
            }
            if (!_jobFiles.TryGetValue(jobId, out var entry)) _jobFiles.Add(jobId, entry = new TrackedJob(++_jobFilesSequence));
            foreach (var id in firstIds)
            {
                if (id is not null) entry.FirstIds.Add(id);
            }
        }
    }

    /// <summary>
    /// A copy of the files this session put into the job. Kept after the job finished: a retry finishes it again (and
    /// files picked again rejoin it); entries of jobs gone from the queue are pruned by <see cref="TrackJobFiles"/>.
    /// </summary>
    private HashSet<string>? PeekJobFiles(Guid jobId)
    {
        lock (_knownJobsLock)
        {
            return _jobFiles.TryGetValue(jobId, out var entry) ? new HashSet<string>(entry.FirstIds, StringComparer.Ordinal) : null;
        }
    }

    /// <summary>Posts of open groups that are files of a job that was just imported become Queued.</summary>
    private void MarkQueuedInOpenGroups(HashSet<string> firstIds)
    {
        if (firstIds.Count == 0) return;
        try
        {
            lock (_queueLock)
            {
                foreach (var group in OpenGroups())
                {
                    bool changed = false;
                    lock (group.SyncRoot)
                    {
                        if (group.IsClosed) continue;
                        var items = group.Collector.Items;
                        for (int i = 0; i < items.Count; i++)
                        {
                            var item = items[i];
                            if (!item.IsBinary || item.HasFlag(PostFlags.Queued)) continue;
                            if (FirstMessageId(item) is not { } id || !firstIds.Contains(id)) continue;
                            item.Flags = (item.Flags | PostFlags.Queued) & ~PostFlags.Failed;
                            changed = true;
                        }
                        if (changed) group.BumpVersion();
                    }
                    if (changed) group.NotifyChanged();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn(DownloadsSource, $"Updating the download marks failed: {ex.Message}");
        }
    }

    /// <summary>The first message-id of a download file as the queue and the history key it (lowest segment number).</summary>
    private static string? FirstMessageIdOf(DownloadFile file)
    {
        if (file.Segments is null) return null;
        string? first = null;
        int number = int.MaxValue;
        foreach (var segment in file.Segments)
        {
            if (segment is null || (first is not null && segment.Number >= number)) continue;
            if (NzbSerializer.NormalizeMessageId(segment.MessageId) is not { } id) continue;
            first = id;
            number = segment.Number;
        }
        return first;
    }

    private static string SuggestName(List<PostItem> posts, string group) =>
        NzbMapper.SuggestJobName(NzbMapper.FromPosts(posts, group));

    /// <summary>
    /// Job name for single files: the first file's name without its extensions. A PAR2 file or archive named after the
    /// whole name of a file ("holiday.mkv.par2") loses that file's extension too ("holiday"): its job's folder must not be
    /// the path of that file, which may lie flat in the download folder.
    /// </summary>
    private static string NameAfterFile(PostItem post, string group)
    {
        string stem = SubjectParser.StripExtensions(post.FileName);
        if (IsPar2OrArchive(post.FileName) && SubjectParser.HasKnownExtension(stem)) stem = SubjectParser.StripExtensions(stem);
        if (string.IsNullOrWhiteSpace(stem)) return SuggestName([post], group);
        return FileNames.SanitizeFolderName(stem.Replace('/', '_').Replace('\\', '_'));
    }

    /// <summary>A display name for a job: slashes replaced (they would become folders), controls removed, length bounded.</summary>
    private static string? CleanJobName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var sb = new StringBuilder(Math.Min(name.Length, MaxJobNameLength));
        foreach (char c in name.Trim())
        {
            if (sb.Length >= MaxJobNameLength) break;
            sb.Append(c is '/' or '\\' ? '_' : char.IsControl(c) ? ' ' : c);
        }
        string result = sb.ToString().Trim();
        return result.Length > 0 ? result : null;
    }

    /// <summary>Absolute folder; relative ones are taken relative to the download folder.</summary>
    private string ResolveFolder(string folder) => Path.GetFullPath(Path.Combine(ResolveDownloadFolder(), folder.Trim()));

    /// <summary>The full path of the download folder; the default one when none is set or it is not a valid path (<paramref name="warn"/>: logged).</summary>
    private string ResolveDownloadFolder(bool warn = true)
    {
        string? configured = Settings.DownloadFolder;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                return Path.GetFullPath(configured.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                if (warn) Log.Warn(DownloadsSource, $"The download folder \"{configured}\" is not a valid path: {ex.Message}");
            }
        }
        return AppSettings.DefaultDownloadFolder();
    }

    /// <summary>
    /// Message-id of the post's first usable segment (lowest part, as in its NZB / download file): the key of the
    /// download history and of the queue states.
    /// </summary>
    internal static string? FirstMessageId(PostItem post)
    {
        var segments = post.Segments;
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (segment.Part < 0) continue;
            if (NzbSerializer.NormalizeMessageId(segment.MessageId) is { } id) return id;
        }
        return null;
    }

    private sealed record FinishedJob(string Name, JobStatus Status, HashSet<string>? Files);

    /// <summary>A job finished: its posts in open groups become Downloaded / Failed (off the manager's thread).</summary>
    private void OnJobFinished(object? sender, DownloadJobSnapshot job)
    {
        if (_disposed || job is null) return;
        var finished = new FinishedJob(job.Name ?? "", job.Status, PeekJobFiles(job.Id));
        // The manager may hold its own locks while raising the event; the refresh asks it for the queue states.
        _ = Task.Run(() => RefreshQueueMarks(finished));
    }

    /// <summary>The queue changed (job removed, file done, ...): refresh the Queued marks soon, at most once a second.</summary>
    private void OnQueueChanged(object? sender, EventArgs e)
    {
        if (_disposed || Interlocked.Exchange(ref _queueRefreshScheduled, 1) != 0) return;
        _ = RefreshQueueMarksLaterAsync();
    }

    private async Task RefreshQueueMarksLaterAsync()
    {
        try
        {
            await Task.Delay(QueueRefreshDelay, _shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            Volatile.Write(ref _queueRefreshScheduled, 0);
        }
        RefreshQueueMarks(null);
    }

    /// <summary>
    /// Brings the download marks of open groups up to date with the queue and the history. Looked at: posts marked
    /// Queued or Failed, and the files of the job that just finished (also when they are not marked: a retry of a job
    /// that finished before, files of an imported NZB). A file waiting in the queue (queued again, retried) is Queued;
    /// any other loses the Queued mark and takes the result from the history or the queue: Completed/Damaged
    /// (downloaded, or rebuilt by PAR2) → Downloaded, Failed → Failed.
    /// </summary>
    private void RefreshQueueMarks(FinishedJob? finished)
    {
        try
        {
            lock (_queueLock)
            {
                if (_disposed) return;
                var groups = OpenGroups();
                if (groups.Length == 0) return;
                var history = Downloads.History;
                var members = finished?.Files is { Count: > 0 } files ? files : null;
                IReadOnlyDictionary<string, FileStatus>? queue = null;
                foreach (var group in groups)
                {
                    // Collected under the lock, looked up outside it, applied under it again (only queueing changes the
                    // Queued marks of loaded posts, and it holds _queueLock).
                    var pending = new List<(PostItem Post, string Id)>();
                    lock (group.SyncRoot)
                    {
                        if (group.IsClosed) continue;
                        var items = group.Collector.Items;
                        for (int i = 0; i < items.Count; i++)
                        {
                            var item = items[i];
                            if (!item.IsBinary) continue;
                            bool marked = (item.Flags & (PostFlags.Queued | PostFlags.Failed)) != 0;
                            if (!marked && members is null) continue;
                            if (FirstMessageId(item) is not { } id) continue;
                            if (marked || members!.Contains(id)) pending.Add((item, id));
                        }
                    }
                    if (pending.Count == 0) continue;
                    queue ??= QueueStates();

                    var results = new List<(PostItem Post, bool Waiting, FileStatus? Result)>();
                    foreach (var (post, id) in pending)
                    {
                        bool member = members?.Contains(id) == true;
                        bool listed = queue.TryGetValue(id, out var state);
                        if (!member && listed && state is FileStatus.Queued or FileStatus.Downloading)
                        {
                            results.Add((post, true, null));
                            continue;
                        }
                        FileStatus? result = history.GetStatus(id) is { } done && IsResult(done) ? done : listed && IsResult(state) ? state : null;
                        if (result is null && member && finished!.Status == JobStatus.Failed) result = FileStatus.Failed;
                        results.Add((post, false, result));
                    }

                    bool changed = false;
                    lock (group.SyncRoot)
                    {
                        if (group.IsClosed) continue;
                        foreach (var (post, waiting, result) in results)
                        {
                            var before = post.Flags;
                            var flags = before;
                            if (waiting)
                            {
                                flags = (flags | PostFlags.Queued) & ~PostFlags.Failed;
                            }
                            else
                            {
                                flags &= ~PostFlags.Queued;
                                switch (result)
                                {
                                    case FileStatus.Completed or FileStatus.Damaged:
                                        flags = (flags | PostFlags.Downloaded) & ~PostFlags.Failed;
                                        break;
                                    case FileStatus.Failed:
                                        flags = (flags | PostFlags.Failed) & ~PostFlags.Downloaded;
                                        break;
                                }
                            }
                            if (flags == before) continue;
                            post.Flags = flags; // one write: readers without the lock never see half of it
                            changed = true;
                        }
                        if (changed) group.BumpVersion();
                    }
                    if (changed) group.NotifyChanged();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_disposed) return;
            Log.Warn(DownloadsSource, finished is null
                ? $"Updating the download marks failed: {ex.Message}"
                : $"Updating the download marks after \"{finished.Name}\" failed: {ex.Message}");
        }
    }

    private static bool IsResult(FileStatus status) => status is FileStatus.Completed or FileStatus.Damaged or FileStatus.Failed;
}
