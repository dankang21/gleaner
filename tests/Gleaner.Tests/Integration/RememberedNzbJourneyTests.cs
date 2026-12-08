using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// NZB journey: the watch folder remembers an NZB it imported but could not rename; the same file showing up again
/// unchanged is skipped, and a changed NZB saved under the same name is imported. Real AppSession against a demo NNTP
/// server on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class RememberedNzbJourneyTests
{
    /// <summary>
    /// A viewer opens the NZB right after its import (sharing read and write, not delete): it cannot be renamed and is
    /// remembered. The viewer is closed; the user moves the NZB out of the folder and back (a sync tool restoring it does
    /// the same): unchanged, it is skipped, no second job. Then the indexer's updated NZB is saved under the same name:
    /// it is imported, downloaded, and renamed.
    /// </summary>
    [Fact]
    public async Task Watch_folder_skips_a_remembered_nzb_showing_up_again_unchanged_and_imports_a_changed_one_under_the_same_name()
    {
        const string groupName = "alt.binaries.journey.watch";
        const string nzbName = "series.nzb";
        byte[] first = RecoveryKit.RandomBytes(40_000, 611);
        byte[] second = RecoveryKit.RandomBytes(45_000, 612);
        var posted = DateTime.UtcNow.AddHours(-2);
        var firstArticles = RemovalKit.YEncArticles("episode1.bin", first, 20_000, "episode1", "", posted);
        var secondArticles = RemovalKit.YEncArticles("episode2.bin", second, 20_000, "episode2", "", posted.AddMinutes(10));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(groupName, [.. firstArticles, .. secondArticles])]);
        await using var world = new E2eWorld(); // disposed first: its sessions close while the server still runs
        string watch = Path.Combine(world.Root, "watch");
        Directory.CreateDirectory(watch);
        string nzbPath = Path.Combine(watch, nzbName);
        byte[] nzb1 = InPlaceKit.NzbOf(groupName, $"\"episode1.bin\" yEnc (1/{firstArticles.Count})", firstArticles);
        byte[] nzb2 = InPlaceKit.NzbOf(groupName, $"\"episode2.bin\" yEnc (1/{secondArticles.Count})", secondArticles);

        var (session, _) = world.StartDemoSession(demo, configure: s => s.NzbWatchFolder = watch);
        using var watcher = new JobWatcher(session.Downloads);
        using var recorder = new LogRecorder(session.Log);
        FileStream? holder = null;
        Exception? holdFailure = null;
        void Hold(LogEntry e)
        {
            if (holder is not null || holdFailure is not null || e.Source != "Watch"
                || !e.Message.StartsWith($"Imported \"{nzbName}\"", StringComparison.Ordinal)) return;
            try
            {
                holder = new FileStream(nzbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                holdFailure = ex;
            }
        }

        try
        {
            session.Log.EntryAdded += Hold;
            try
            {
                InPlaceKit.DropInto(world, nzb1, nzbPath);
                await recorder.WaitForAsync(e => e.Source == "Watch" && e.Message.Contains($"\"{nzbName}\" is remembered as imported", StringComparison.Ordinal),
                    "the NZB that could not be renamed to be remembered");
            }
            finally
            {
                session.Log.EntryAdded -= Hold;
            }
            Assert.True(holder is not null, "The NZB could not be held open after its import: " + holdFailure?.Message);
            var queued = (await E2e.WaitForQueueAsync(session.Downloads, q => q.Any(j => j.Files.Any(f => f.FileName == "episode1.bin")),
                "the imported job")).Single(j => j.Files.Any(f => f.FileName == "episode1.bin"));
            var done = await watcher.WaitAsync(queued.Id, session: session);
            Assert.True(done.Status == JobStatus.Completed && JourneyKit.SameBytes(Path.Combine(done.Folder, "episode1.bin"), first),
                JobWatcher.Describe(done) + Environment.NewLine + E2e.LogTail(session));
        }
        finally
        {
            holder?.Dispose(); // the viewer is closed
        }
        Assert.True(File.Exists(nzbPath), "The NZB held open was renamed after all: " + JourneyKit.Listing(watch));

        // The user moves the NZB out of the folder and back: the same file (size and last-write time) shows up again.
        int jobs = session.Downloads.GetSnapshot().Count;
        int mark = recorder.Entries.Count;
        string aside = Path.Combine(world.Root, "aside");
        Directory.CreateDirectory(aside);
        File.Move(nzbPath, Path.Combine(aside, nzbName));
        File.Move(Path.Combine(aside, nzbName), nzbPath);
        await recorder.WaitForAsync(e => e.Source == "Watch" && e.Message.Contains($"\"{nzbName}\" was imported before and could not be renamed", StringComparison.Ordinal),
            "the remembered NZB showing up again to be skipped", TimeSpan.FromSeconds(30));
        Assert.True(session.Downloads.GetSnapshot().Count == jobs && File.Exists(nzbPath),
            $"The remembered NZB was imported again: {string.Join(", ", session.Downloads.GetSnapshot().Select(j => j.Name + " " + j.Status))}; "
            + $"watch folder {JourneyKit.Listing(watch)}");

        // The indexer's updated NZB is saved under the same name: it is imported, downloaded and renamed.
        mark = recorder.Entries.Count;
        InPlaceKit.DropInto(world, nzb2, nzbPath);
        IReadOnlyList<DownloadJobSnapshot> queue;
        try
        {
            queue = await E2e.WaitForQueueAsync(session.Downloads, q => q.Any(j => j.Files.Any(f => f.FileName == "episode2.bin")),
                "the changed NZB to be imported", TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            queue = session.Downloads.GetSnapshot();
        }
        var changed = queue.SingleOrDefault(j => j.Files.Any(f => f.FileName == "episode2.bin"));
        Assert.True(changed is not null,
            $"The changed NZB saved under the name of a remembered one was not imported within 30 s (watch folder {JourneyKit.Listing(watch)}). "
            + "Watch log since:" + Environment.NewLine + JourneyKit.Describe(recorder.Entries.Skip(mark).Where(e => e.Source == "Watch")));
        var secondDone = await watcher.WaitAsync(changed!.Id, session: session);
        Assert.True(secondDone.Status == JobStatus.Completed && JourneyKit.SameBytes(Path.Combine(secondDone.Folder, "episode2.bin"), second),
            JobWatcher.Describe(secondDone) + Environment.NewLine + E2e.LogTail(session));
        Assert.Equal(jobs + 1, session.Downloads.GetSnapshot().Count);
        await TestContent.WaitUntilAsync(() => File.Exists(nzbPath + ".imported") && !File.Exists(nzbPath),
            "the changed NZB to be renamed: " + JourneyKit.Listing(watch), 30_000);
    }
}
