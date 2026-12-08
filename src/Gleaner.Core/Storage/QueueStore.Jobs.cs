using Gleaner.Core.Model;

namespace Gleaner.Core.Storage;

// Format 2 of the download queue: queue.json lists the job ids in queue order ({"Version":2,"Order":[...]}) and every
// job is stored in its own file, queue\<id>.json next to it. A save writes only the jobs that changed, so the progress
// saves of one small download do not rewrite a big job that waits (100,000 segments are megabytes of JSON).
public sealed partial class QueueStore
{
    private readonly object _jobsLock = new();

    /// <summary>The folder of the job files (format 2): "queue" next to queue.json.</summary>
    internal string JobFolder => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_paths.QueueFile))!, "queue");

    internal string JobFile(Guid id) => Path.Combine(JobFolder, id.ToString("N") + ".json");

    /// <summary>
    /// Saves the queue with one file per job (format 2): first the jobs whose ids are in <paramref name="changed"/> (and
    /// any whose file is missing), then the list of jobs (queue.json), then the files of jobs no longer in the queue are
    /// deleted. Every file is written atomically, so a crash in between leaves a queue that loads (with each job as last
    /// saved). The jobs must not be mutated while this runs (pass copies or hold the queue lock). Throws
    /// IOException/UnauthorizedAccessException when a file cannot be written; the files written before stay valid.
    /// </summary>
    public void SaveChanged(IReadOnlyList<DownloadJob> jobs, IReadOnlySet<Guid> changed)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(changed);
        lock (_jobsLock)
        {
            string folder = JobFolder;
            Directory.CreateDirectory(folder);
            var order = new List<Guid>(jobs.Count);
            var ids = new HashSet<Guid>();
            foreach (var job in jobs)
            {
                if (job is null || !ids.Add(job.Id)) continue; // ids are unique in the download manager's queue
                order.Add(job.Id);
                string file = JobFile(job.Id);
                if (changed.Contains(job.Id) || !File.Exists(file)) JsonStore.Save(file, job, JsonStore.CompactOptions);
            }
            JsonStore.Save(_paths.QueueFile, new QueueDocument { Version = 2, Order = order }, JsonStore.CompactOptions);

            foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out Guid id) || ids.Contains(id)) continue;
                try
                {
                    JsonStore.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Left over: deleted by a later save; never loaded (it is not in the list).
                }
            }
        }
    }

    /// <summary>
    /// The stored jobs: listed in queue.json (format 1) or one file per job (format 2). A job file that is missing or
    /// corrupt (quarantined) is skipped; one that exists but cannot be read makes the whole queue unreadable
    /// (<paramref name="unreadable"/> with its path), because a save would replace it.
    /// </summary>
    private IReadOnlyList<DownloadJob?>? JobsOf(QueueDocument? document, out string? unreadablePath, out Exception? unreadable)
    {
        unreadablePath = null;
        unreadable = null;
        if (document?.Order is not { } order) return document?.Jobs;
        var jobs = new List<DownloadJob?>(order.Count);
        lock (_jobsLock)
        {
            foreach (Guid id in order)
            {
                string file = JobFile(id);
                if (JsonStore.TryRead(file, JsonStore.Options, out DownloadJob? job, out var error))
                {
                    jobs.Add(job);
                }
                else if (error is not null)
                {
                    unreadablePath = file;
                    unreadable = error;
                    return null;
                }
            }
        }
        return jobs;
    }
}
