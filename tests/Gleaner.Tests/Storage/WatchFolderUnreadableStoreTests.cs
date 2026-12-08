using System.Runtime.CompilerServices;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.Tests.Nntp;

namespace Gleaner.Tests.Storage;

/// <summary>
/// The NZB watch folder while a store it depends on cannot be read for a moment: an NZB that was already imported is
/// never imported a second time.
/// </summary>
public sealed class WatchFolderUnreadableStoreTests
{
    /// <summary>
    /// Watch-folder NZBs that were imported but could not be renamed are remembered in DataDir\watch-imported.json, so
    /// that the next start does not import them again. JsonStore.Load throws <see cref="StoreUnreadableException"/> for a
    /// file that exists but cannot be read. A ledger held by another program for a moment at start is not taken for an
    /// empty one, which would make every remembered NZB count as new and import (queue for download) it a second time.
    /// </summary>
    [Fact]
    public async Task A_remembered_watch_folder_nzb_is_not_imported_again_when_the_ledger_is_held_at_start()
    {
        using var dir = new TestDirectory();
        string watch = Path.Combine(dir.Root, "watch");
        Directory.CreateDirectory(watch);
        string nzb = Path.Combine(watch, "again.nzb");
        File.WriteAllText(nzb, "<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"></nzb>");
        var info = new FileInfo(nzb);

        // What an earlier start wrote after importing again.nzb without being able to rename it.
        string ledger = Path.Combine(dir.Root, "data", "watch-imported.json");
        JsonStore.Save(ledger, new List<NzbWatchFolder.ImportedNzb>
        {
            new()
            {
                Path = info.FullName,
                Length = info.Length,
                LastWriteUtc = info.LastWriteTimeUtc,
                ImportedUtc = DateTime.UtcNow.AddDays(-1),
            },
        });

        // Control: with the ledger readable the remembered file is skipped, as designed.
        var control = await RunWatchFolderOnceAsync(watch, ledger, holdLedger: false);
        Assert.True(control.Imports == 0 && control.Log.Contains("is not imported again", StringComparison.Ordinal),
            $"control run: {control.Imports} import(s); log:\n{control.Log}");

        // The next start, while a backup, sync or virus-scanner program has the ledger open for a moment.
        var held = await RunWatchFolderOnceAsync(watch, ledger, holdLedger: true);
        Assert.True(held.Imports == 0,
            $"\"again.nzb\" was remembered as imported, but was imported again ({held.Imports} import(s)) because the "
            + $"ledger could not be read at start; log:\n{held.Log}");
    }

    /// <summary>
    /// A watch-folder NZB is renamed to ".imported" only once the queue holding its job is saved. Queue saves are blocked
    /// while queue.json could not be read at Start, and the block is lifted (saving every job, the imported one included)
    /// as soon as it can be read. The NZB is then renamed as well, so the next start does not import it a second time
    /// while the saved queue already holds its job.
    /// </summary>
    [Fact]
    public async Task A_watch_folder_nzb_imported_while_the_queue_was_blocked_is_not_imported_again_after_the_queue_was_saved()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        string watch = Path.Combine(dir.Root, "watch");
        Directory.CreateDirectory(watch);
        string ledger = Path.Combine(paths.DataDir, "watch-imported.json");
        var store = new QueueStore(paths);
        store.Save(new[]
        {
            new DownloadJob { Id = Guid.NewGuid(), Name = "stored", Folder = Path.Combine(dir.Root, "jobs", "stored"), Paused = true, Status = JobStatus.Paused },
        });
        string nzb = Path.Combine(watch, "late.nzb");
        File.WriteAllText(nzb, "<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\"></nzb>");
        var log = new CapturingLog();

        // First run: a backup or sync program holds queue.json while the app starts.
        bool savedWithJob;
        await using (var first = new QueueRun(dir, paths, store, log))
        {
            using (new FileStream(paths.QueueFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                first.Manager.Start(); // the stored queue cannot be read: saving is blocked until it can
                first.StartWatchFolder(watch, ledger);
                await WaitForAsync(() => log.AllText.Contains("could not be saved", StringComparison.Ordinal), 20_000);
            }
            // queue.json is free again: the manager reads it, adopts its jobs and saves the queue with "late" in it.
            savedWithJob = await WaitForAsync(() => store.Load(out bool unreadable) is var jobs && !unreadable
                                                    && jobs.Exists(j => j.Name == "late"), 20_000);
            await WaitForAsync(() => !File.Exists(nzb), 20_000); // renamed once the queue holding its job is saved
        }
        bool leftInPlace = File.Exists(nzb);

        // The next start of the app.
        int lateJobs;
        await using (var second = new QueueRun(dir, paths, store, log))
        {
            second.Manager.Start();
            second.StartWatchFolder(watch, ledger);
            await WaitForAsync(() => second.Imports > 0 || log.AllText.Contains("is not imported again", StringComparison.Ordinal), 5_000);
            await Task.Delay(500);
            lateJobs = second.Manager.GetSnapshot().Count(j => j.Name == "late");
        }

        Assert.True(lateJobs == 1,
            $"after the restart the queue holds {lateJobs} jobs \"late\": the first run saved the queue with its job "
            + $"({savedWithJob}), yet late.nzb was left in the watch folder under its name ({leftInPlace}) and imported again; log:\n{log.AllText}");
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) return false;
            await Task.Delay(50);
        }
        return true;
    }

    /// <summary>One run of the app's download side: a manager on the shared queue store plus the NZB watch folder.</summary>
    private sealed class QueueRun : IAsyncDisposable
    {
        private readonly TestDirectory _dir;
        private readonly ServerPoolRegistry _pools;
        private readonly CapturingLog _log;
        private NzbWatchFolder? _folder;
        private int _imports;

        public QueueRun(TestDirectory dir, AppPaths paths, QueueStore store, CapturingLog log)
        {
            _dir = dir;
            _log = log;
            _pools = new ServerPoolRegistry(log);
            var settings = new AppSettings { DownloadFolder = Path.Combine(dir.Root, "downloads") };
            Manager = new DownloadManager(settings, _pools, store, null, log);
            Manager.Tuning.DiskCheckInterval = TimeSpan.FromMilliseconds(100);
            Manager.Tuning.DiskCheckMaxAge = TimeSpan.FromMilliseconds(100);
            Manager.Tuning.SaveDelay = TimeSpan.FromMilliseconds(100);
            Manager.Tuning.FreeSpace = static _ => 1L << 40;
        }

        public DownloadManager Manager { get; }

        public int Imports => Volatile.Read(ref _imports);

        /// <summary>What AppSession.UpdateWatchFolder does: ImportNzb queues the job, the queue is saved with SaveNowAsync.</summary>
        public void StartWatchFolder(string watch, string ledger)
        {
            _folder = new NzbWatchFolder(watch, path =>
            {
                Interlocked.Increment(ref _imports);
                var file = new DownloadFile { FileName = "late.bin", Subject = "late.bin" };
                file.Segments.Add(new DownloadSegment { Number = 1, Bytes = 100, MessageId = "late-1@example.invalid" });
                return Manager.Enqueue(Path.GetFileNameWithoutExtension(path), new List<DownloadFile> { file },
                    Path.Combine(_dir.Root, "jobs", "late"), paused: true).Name;
            }, Manager.SaveNowAsync, ledger, _log);
            _folder.Start();
        }

        public async ValueTask DisposeAsync()
        {
            _folder?.Dispose();
            await Manager.DisposeAsync();
            await _pools.DisposeAsync();
        }
    }

    /// <summary>Starts a watch folder (holding the ledger during Start when asked) and waits until again.nzb is handled.</summary>
    private static async Task<(int Imports, string Log)> RunWatchFolderOnceAsync(string watch, string ledger, bool holdLedger)
    {
        var imports = new StrongBox<int>();
        var log = new CapturingLog();
        var folder = new NzbWatchFolder(watch,
            _ =>
            {
                Interlocked.Increment(ref imports.Value);
                return "again";
            },
            () => Task.FromResult(true), ledger, log);
        try
        {
            var hold = holdLedger ? new FileStream(ledger, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            try
            {
                folder.Start(); // reads the ledger synchronously
            }
            finally
            {
                hold?.Dispose();
            }

            long deadline = Environment.TickCount64 + 15_000;
            while (Environment.TickCount64 < deadline
                   && Volatile.Read(ref imports.Value) == 0
                   && !log.AllText.Contains("is not imported again", StringComparison.Ordinal))
            {
                await Task.Delay(50);
            }
            await Task.Delay(200); // let a started import finish its persist/rename before the folder is disposed
        }
        finally
        {
            folder.Dispose();
        }
        return (Volatile.Read(ref imports.Value), log.AllText);
    }
}
