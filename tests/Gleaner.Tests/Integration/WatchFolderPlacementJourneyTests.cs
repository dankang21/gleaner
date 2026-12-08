using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Watch-folder placement journeys: the NZB watch folder set to the download folder (refused with one warning, nothing
/// imported, watching starts once another folder is set) and to the parent of the download folder (an .nzb a job saves
/// into its folder or directly into the download folder is not imported).
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class WatchFolderPlacementJourneyTests
{
    private const string SameGroup = "alt.binaries.journey.watchsame";
    private const string ParentGroup = "alt.binaries.journey.watchparent";

    private static readonly string NL = Environment.NewLine;

    private static bool IsRefusal(LogEntry e) =>
        e.Source == "Watch" && e.Level == LogLevel.Warning && e.Message.Contains("is the download folder", StringComparison.Ordinal);

    private static bool IsWatching(LogEntry e) => e.Source == "Watch" && e.Message.StartsWith("Watching ", StringComparison.Ordinal);

    /// <summary>
    /// The watch folder is the download folder: one warning at the start and the folder is not watched; an .nzb post
    /// saved straight into the download folder is not imported. Set to another folder, watching starts there (an NZB
    /// dropped there is imported), and no further warning is logged.
    /// </summary>
    [Fact]
    public async Task Watch_folder_that_is_the_download_folder_warns_once_imports_nothing_and_watches_once_set_elsewhere()
    {
        const string listName = "watch-list.nzb";
        const string targetName = "watch-target.bin";
        const string droppedName = "watch-dropped.bin";
        var posted = DateTime.UtcNow.AddHours(-2);
        var target = JourneyKit.FileArticles(targetName, RecoveryKit.RandomBytes(6_000, 821), 3_000, ReleaseKit.Poster, "watch-target", "", posted);
        var dropped = JourneyKit.FileArticles(droppedName, RecoveryKit.RandomBytes(4_000, 822), 2_000, ReleaseKit.Poster, "watch-dropped", "", posted);
        byte[] list = InPlaceKit.NzbOf(SameGroup, target[0].Subject, target);
        var listArticles = JourneyKit.FileArticles(listName, list, 64 * 1024, ReleaseKit.Poster, "watch-list", "", posted.AddMinutes(5));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(SameGroup, [.. target, .. dropped, .. listArticles])]);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, SameGroup, s =>
        {
            Directory.CreateDirectory(s.DownloadFolder!);
            s.NzbWatchFolder = s.DownloadFolder;
        });
        string downloads = session.Settings.DownloadFolder!;
        var atStart = session.Log.GetRecent();
        Assert.True(atStart.Count(IsRefusal) == 1 && !atStart.Any(IsWatching),
            "At the start: " + JourneyKit.Describe(atStart.Where(e => e.Source == "Watch")));
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = Assert.Single(session.QueueDownload(group, [E2e.File(group, listName)]));
        var finished = await watcher.WaitAsync(job.Id, session: session);
        string saved = E2e.JobFile(finished, listName).OutputPath!;
        Assert.True(RecoveryKit.SamePath(Path.GetDirectoryName(saved), downloads) && JourneyKit.SameBytes(saved, list),
            "The .nzb post was not saved into the download folder: " + JobWatcher.Describe(finished));

        string elsewhere = Path.Combine(world.Root, "nzb-drop");
        Directory.CreateDirectory(elsewhere);
        session.Settings.NzbWatchFolder = elsewhere;
        session.ApplySettings();
        await log.WaitForAsync(IsWatching, "watching to start in the other folder", E2eWorld.EventTimeout);
        InPlaceKit.DropInto(world, InPlaceKit.NzbOf(SameGroup, dropped[0].Subject, dropped), Path.Combine(elsewhere, "watch-dropped.nzb"));
        await E2e.WaitForQueueAsync(session.Downloads, q => q.Any(j => j.Files.Any(f => f.FileName == droppedName)), "the dropped NZB to be imported",
            E2eWorld.EventTimeout);

        string context = $"download folder: {JourneyKit.Listing(downloads)}{NL}" + JourneyKit.Describe(log.Entries.Where(e => e.Source is "Watch" or "Downloads"));
        Assert.True(JourneyKit.SameBytes(saved, list) && !File.Exists(saved + ".imported") && !File.Exists(saved + ".failed"),
            "The downloaded .nzb was renamed: " + context);
        Assert.False(session.Downloads.GetSnapshot().Any(j => j.Files.Any(f => f.FileName == targetName)), "A job downloads what the downloaded .nzb lists: " + context);
        Assert.True(session.Log.GetRecent().Count(IsRefusal) == 1, "The refusal was logged more than once: " + context);
    }

    /// <summary>
    /// The watch folder is the parent of the download folder (Downloads, and Downloads\Gleaner for the downloads): it is
    /// watched. An .nzb that a job saves into its job folder (part of a set) or directly into the download folder (a
    /// single post) is not imported and keeps its name; an NZB the user drops into the watch folder is imported.
    /// </summary>
    [Fact]
    public async Task Watch_folder_that_is_the_parent_of_the_download_folder_imports_no_nzb_a_job_saves_there_in_its_folder_or_flat()
    {
        const string setListName = "set-list.nzb";
        const string setDataName = "set-data.bin";
        const string flatListName = "flat-list.nzb";
        const string setTargetName = "set-target.bin";
        const string flatTargetName = "flat-target.bin";
        const string droppedName = "parent-dropped.bin";
        var posted = DateTime.UtcNow.AddHours(-2);
        var setTarget = JourneyKit.FileArticles(setTargetName, RecoveryKit.RandomBytes(5_000, 831), 2_500, ReleaseKit.Poster, "parent-set-target", "", posted);
        var flatTarget = JourneyKit.FileArticles(flatTargetName, RecoveryKit.RandomBytes(5_000, 832), 2_500, ReleaseKit.Poster, "parent-flat-target", "", posted);
        var dropped = JourneyKit.FileArticles(droppedName, RecoveryKit.RandomBytes(4_000, 833), 2_000, ReleaseKit.Poster, "parent-dropped", "", posted);
        byte[] setList = InPlaceKit.NzbOf(ParentGroup, setTarget[0].Subject, setTarget);
        byte[] flatList = InPlaceKit.NzbOf(ParentGroup, flatTarget[0].Subject, flatTarget);
        var set = ReleaseKit.Release("Watch Set", [(setListName, setList), (setDataName, RecoveryKit.RandomBytes(9_000, 834))], [], 64 * 1024,
            ReleaseKit.Poster, "parent-set", posted.AddMinutes(5));
        var flat = JourneyKit.FileArticles(flatListName, flatList, 64 * 1024, ReleaseKit.Poster, "parent-flat", "", posted.AddMinutes(9));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(ParentGroup, [.. setTarget, .. flatTarget, .. dropped, .. set, .. flat])]);
        await using var world = new E2eWorld();
        string parent = Path.Combine(world.Root, "Downloads");
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ParentGroup, s =>
        {
            s.DownloadFolder = Path.Combine(parent, "Gleaner");
            Directory.CreateDirectory(s.DownloadFolder);
            s.NzbWatchFolder = parent;
        });
        string downloads = session.Settings.DownloadFolder!;
        Assert.True(session.Log.GetRecent().Any(IsWatching), "The parent of the download folder is not watched: "
            + JourneyKit.Describe(session.Log.GetRecent().Where(e => e.Source == "Watch")));
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var setJob = Assert.Single(session.QueueDownload(group, ReleaseKit.Files(group, [setListName, setDataName])));
        var flatJob = Assert.Single(session.QueueDownload(group, [E2e.File(group, flatListName)]));
        var setDone = await watcher.WaitAsync(setJob.Id, session: session);
        var flatDone = await watcher.WaitAsync(flatJob.Id, session: session);
        string inFolder = E2e.JobFile(setDone, setListName).OutputPath!;
        string direct = E2e.JobFile(flatDone, flatListName).OutputPath!;
        Assert.True(RecoveryKit.SamePath(Path.GetDirectoryName(Path.GetDirectoryName(inFolder)), downloads),
            "The set's .nzb is not in a job folder of the download folder: " + inFolder);
        Assert.True(RecoveryKit.SamePath(Path.GetDirectoryName(direct), downloads), "The single .nzb is not directly in the download folder: " + direct);

        // An NZB the user drops into the watch folder: once it is imported, the watch folder has seen the jobs' files.
        InPlaceKit.DropInto(world, InPlaceKit.NzbOf(ParentGroup, dropped[0].Subject, dropped), Path.Combine(parent, "parent-dropped.nzb"));
        await E2e.WaitForQueueAsync(session.Downloads, q => q.Any(j => j.Files.Any(f => f.FileName == droppedName)), "the dropped NZB to be imported",
            E2eWorld.EventTimeout);

        string context = $"watch folder: {JourneyKit.Listing(parent)}{NL}download folder: {JourneyKit.Listing(downloads)}{NL}"
                         + JourneyKit.Describe(log.Entries.Where(e => e.Source is "Watch" or "Downloads"));
        Assert.True(JourneyKit.SameBytes(inFolder, setList) && JourneyKit.SameBytes(direct, flatList), "A downloaded .nzb was renamed or changed: " + context);
        Assert.False(session.Downloads.GetSnapshot().Any(j => j.Files.Any(f => f.FileName is setTargetName or flatTargetName)),
            "A job downloads what a downloaded .nzb lists: " + context);
    }
}
