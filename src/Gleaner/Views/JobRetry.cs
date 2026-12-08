using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Util;

namespace Gleaner.Views;

/// <summary>What a Retry did: jobs downloading again, jobs post-processed again, jobs still being post-processed.</summary>
internal readonly record struct RetryOutcome(int Retried, int Reprocessed, int Busy);

/// <summary>
/// Retry of download jobs (queue context menu, Downloads > Retry Failed). DownloadManager.RetryJob fetches again what is
/// missing or damaged; a job with nothing to fetch again (every file complete: only the post-processing failed, or a file
/// failed its CRC with all segments present) is left as it is, silently. Such a job is post-processed again instead (PAR2
/// verify and repair, extraction): that is what Retry can still do for it. A job that completed is never retried: its
/// missing articles (if any) were repaired, and post-processing it again could undo the cleanup after success (deleted
/// archives and PAR2 files) and fetch recovery volumes for nothing. Post-process Again is there for that on purpose.
/// </summary>
internal static class JobRetry
{
    /// <summary>
    /// Whether Retry applies to the job: it failed or finished with warnings, or it is still open and some of its segments
    /// were given up (e.g. before a server was added). Never for a completed job, also when PAR2 repaired missing articles,
    /// nor for one whose folder holds Gleaner's program files (nothing reopens it; its message says what to do instead).
    /// </summary>
    public static bool CanRetry(DownloadJobSnapshot job) =>
        !job.InProgramFolder
        && (job.Status is JobStatus.Failed or JobStatus.CompletedWithWarnings || (!job.IsFinished && job.SegmentsMissing > 0));

    /// <summary>Retries the jobs (completed ones are left alone, see <see cref="CanRetry"/>); any thread.</summary>
    public static RetryOutcome Retry(DownloadManager downloads, IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(downloads);
        ArgumentNullException.ThrowIfNull(ids);
        var before = ById(downloads.GetSnapshot());
        var retry = new List<Guid>(ids.Count);
        foreach (var id in ids)
        {
            // A completed job has nothing to retry (RetryJob leaves it as it is, and post-processing it again is wrong).
            if (before.TryGetValue(id, out var job) && CanRetry(job)) retry.Add(id);
        }
        foreach (var id in retry) downloads.RetryJob(id);
        var after = ById(downloads.GetSnapshot());

        int retried = 0, reprocessed = 0, busy = 0;
        foreach (var id in retry)
        {
            if (!before.TryGetValue(id, out var was) || !after.TryGetValue(id, out var now)) continue; // removed meanwhile
            if (was.Status is JobStatus.Verifying or JobStatus.Repairing or JobStatus.Extracting)
            {
                busy++; // RetryJob leaves a job alone while it is post-processed
                continue;
            }
            // RetryJob reopens a job it has something to fetch for (status Queued/Paused, completion time cleared).
            bool untouched = was.IsFinished && now.Status == was.Status && now.CompletedUtc == was.CompletedUtc;
            if (!untouched)
            {
                retried++;
                continue;
            }
            // Only failed jobs and jobs with warnings get here (see CanRetry): post-processing is what is left to retry.
            downloads.ReprocessJob(id);
            reprocessed++;
        }
        return new RetryOutcome(retried, reprocessed, busy);
    }

    /// <summary>A status line / log line for the outcome.</summary>
    public static string Describe(RetryOutcome outcome)
    {
        var parts = new List<string>(3);
        if (outcome.Retried > 0) parts.Add($"retrying {Jobs(outcome.Retried)}");
        if (outcome.Reprocessed > 0) parts.Add($"post-processing {Jobs(outcome.Reprocessed)} again (nothing to download again)");
        if (outcome.Busy > 0) parts.Add($"{Jobs(outcome.Busy)} still being post-processed (retry afterwards)");
        if (parts.Count == 0) return "Nothing to retry.";
        string text = string.Join("; ", parts) + ".";
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string Jobs(int count) => UiUtil.Count(count, "job");

    private static Dictionary<Guid, DownloadJobSnapshot> ById(IReadOnlyList<DownloadJobSnapshot> jobs)
    {
        var map = new Dictionary<Guid, DownloadJobSnapshot>(jobs.Count);
        foreach (var job in jobs) map[job.Id] = job;
        return map;
    }
}
