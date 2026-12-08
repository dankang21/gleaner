using System.Diagnostics;
using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Download journeys of whole releases: a failed release and its reposts in numbered folders, removed with their files;
/// a set picked again (Space twice, while it runs, after it finished), an NZB imported twice, a release posted without
/// file counters whose PAR2 files are picked later and a PAR2 fill another poster posts for a release that failed; the
/// app closed during a job's first pass (and ended without that close); closed while a PAR2 repair runs and while a UU
/// file is joined; a release downloaded again after the first download was moved away; an obfuscated release with a
/// data file lost; the ordinary job end to end with every clean-up option on; and the cost of a large obfuscated
/// release and of 5,000 jobs of one name. Real AppSession, DownloadManager and PostProcessor against demo NNTP servers
/// on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class ReleaseJourneyTests
{
    private const string RepostGroup = "alt.binaries.journey.repost";
    private const string TwiceGroup = "alt.binaries.journey.twice";
    private const string NzbTwiceGroup = "alt.binaries.journey.nzbtwice";
    private const string CountersGroup = "alt.binaries.journey.counters";
    private const string FillGroup = "alt.binaries.journey.fill";
    private const string PassGroup = "alt.binaries.journey.pass";
    private const string RepairGroup = "alt.binaries.journey.repair";
    private const string JoinGroup = "alt.binaries.journey.join";
    private const string UuOnceGroup = "alt.binaries.journey.uuonce";
    private const string MovedGroup = "alt.binaries.journey.moved";
    private const string ObfuscatedGroup = "alt.binaries.journey.obfuscated";
    private const string OrdinaryGroup = "alt.binaries.journey.ordinary";
    private const string CostGroup = "alt.binaries.journey.cost";

    private static readonly string NL = Environment.NewLine;

    // ---- A failed release and its reposts ---------------------------------------------------------------------------------

    /// <summary>
    /// The first upload of a release lost three of its four data articles: its job cannot repair it and stays in the
    /// queue. The repost by another poster gets 'name (2)', where it is saved under the real file names and
    /// post-processed (the PAR2 set verified, the archive extracted); the first job's files are not touched. After a
    /// restart a third upload gets 'name (3)'. Remove with its files of the repost's job deletes its files and its emptied
    /// folder (the extracted file stays); once the first job is removed with its files too, the repost picked again saves
    /// into 'name'.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reposts_of_a_failed_release_save_into_numbered_folders_and_removing_them_with_their_files_frees_the_name(bool zip)
    {
        const string title = "Repost";
        const string entryName = "repost-movie.bin";
        string name = zip ? "repost.zip" : "repost.mkv";
        byte[] data;
        byte[] entry = [];
        if (zip) (data, entry) = UnsavedProgressKit.ZipOfSize(entryName, 80_000, 701);
        else data = RecoveryKit.RandomBytes(80_000, 701);
        var par2 = RecoveryKit.Par2For([(name, data)], "repost", 4096, 8, 1);
        var posted = DateTime.UtcNow.AddHours(-9);
        var first = ReleaseKit.Release(title, [(name, data)], par2, 20_000, ReleaseKit.Poster, "repA", posted);
        var second = ReleaseKit.Release(title, [(name, data)], par2, 20_000, ReleaseKit.OtherPoster, "repB", posted.AddHours(2));
        var third = ReleaseKit.Release(title, [(name, data)], par2, 20_000, ReleaseKit.ThirdPoster, "repC", posted.AddHours(4));
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (string id in ReleaseKit.IdsOf(first, name).Skip(1)) options.MissingMessageIds.Add(id); // 16 of 20 slices, 8 recovery blocks
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(RepostGroup, [.. first, .. second, .. third])], options);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, RepostGroup);

        void AssertSaved(DownloadJobSnapshot done, string what)
        {
            string context = $"{JobWatcher.Describe(done)}{NL}folder: {JourneyKit.Listing(done.Folder)}";
            Assert.True(done.Status == JobStatus.Completed, $"{what}: the job did not complete: {context}");
            var file = E2e.JobFile(done, name);
            Assert.True(RecoveryKit.SamePath(file.OutputPath, Path.Combine(done.Folder, name)) && JourneyKit.SameBytes(file.OutputPath!, data),
                $"{what}: {name} is not saved under its real name in the job's folder: {context}");
            Assert.True(done.Message?.Contains("PAR2 OK", StringComparison.Ordinal) == true, $"{what}: the PAR2 set was not verified: {context}");
            if (zip) Assert.True(JourneyKit.SameBytes(Path.Combine(done.Folder, entryName), entry), $"{what}: the archive was not extracted there: {context}");
            Assert.True(ReleaseKit.Leftovers(done.Folder).Count == 0 && ReleaseKit.NumberedNames(done.Folder).Count == 0, $"{what}: leftovers: {context}");
        }

        DownloadJobSnapshot failed, repost;
        string folder;
        Dictionary<string, (byte[] Data, (DateTime Created, DateTime Written) Stamps)> keptFirst;
        using (var watcher = new JobWatcher(session.Downloads))
        {
            var firstJob = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@")));
            failed = await watcher.WaitAsync(firstJob.Id, session: session);
            Assert.True(failed.Status != JobStatus.Completed, "The first upload cannot be repaired, yet its job completed: " + JobWatcher.Describe(failed));
            folder = failed.Folder;
            keptFirst = UnsavedProgressKit.Keep(Directory.GetFiles(folder));
            Assert.True(keptFirst.Count > 0, "The failed job saved nothing: " + JobWatcher.Describe(failed));

            var repostJob = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "other.poster@")));
            Assert.NotEqual(firstJob.Id, repostJob.Id);
            repost = await watcher.WaitAsync(repostJob.Id, session: session);
        }
        string Numbered(int n) => string.Create(CultureInfo.InvariantCulture, $"{folder} ({n})");
        Assert.True(RecoveryKit.SamePath(repost.Folder, Numbered(2)), $"The repost's job saves into \"{repost.Folder}\", not \"{Numbered(2)}\".");
        AssertSaved(repost, "the repost");
        Assert.True(UnsavedProgressKit.ChangesOf(keptFirst).Count == 0, "The first job's files were touched: " + string.Join("; ", UnsavedProgressKit.ChangesOf(keptFirst)));

        // A restart: the third upload gets a folder of its own as well.
        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var server = restarted.Settings.Servers.Single();
        var reopened = await restarted.OpenGroupAsync(server, RepostGroup);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        var thirdJob = Assert.Single(restarted.QueueDownload(reopened, ReleaseKit.PostsBy(reopened, "third.poster@")));
        var thirdDone = await watcher2.WaitAsync(thirdJob.Id, session: restarted);
        Assert.True(RecoveryKit.SamePath(thirdDone.Folder, Numbered(3)),
            $"After the restart the third upload's job saves into \"{thirdDone.Folder}\", not \"{Numbered(3)}\".");
        AssertSaved(thirdDone, "the third upload");
        var keptThird = UnsavedProgressKit.Keep(Directory.GetFiles(thirdDone.Folder));

        // Remove with its files: the repost's job takes its files (and its emptied folder) along, nothing else.
        await ReleaseKit.RemoveWithFilesAsync(restarted, repost.Id, kept: 0, "the repost's job");
        List<string> leftInSecond = zip ? [entryName] : [];
        await UnsavedProgressKit.WaitUntilAsync(() => zip ? JourneyKit.Entries(repost.Folder).SequenceEqual(leftInSecond) : !Directory.Exists(repost.Folder),
            "the repost's folder to hold only what its job extracted", E2eWorld.EventTimeout, () => JourneyKit.Listing(repost.Folder));
        Assert.True(UnsavedProgressKit.ChangesOf(keptFirst).Count == 0 && UnsavedProgressKit.ChangesOf(keptThird).Count == 0,
            "Removing the repost's job touched other jobs' files: " + string.Join("; ", UnsavedProgressKit.ChangesOf(keptFirst).Concat(UnsavedProgressKit.ChangesOf(keptThird))));

        await ReleaseKit.RemoveWithFilesAsync(restarted, failed.Id, kept: 0, "the failed job");
        await UnsavedProgressKit.WaitUntilAsync(() => !Directory.Exists(folder), "the failed job's folder to go", E2eWorld.EventTimeout, () => JourneyKit.Listing(folder));

        // Both removed: the release picked again saves into its own name again.
        var again = Assert.Single(restarted.QueueDownload(reopened, ReleaseKit.PostsBy(reopened, "other.poster@")));
        var againDone = await watcher2.WaitAsync(again.Id, session: restarted);
        Assert.True(RecoveryKit.SamePath(againDone.Folder, folder), $"Picked again, the release saves into \"{againDone.Folder}\", not \"{folder}\".");
        AssertSaved(againDone, "the repost picked again");
        Assert.True(UnsavedProgressKit.ChangesOf(keptThird).Count == 0, "The third job's files were touched: " + string.Join("; ", UnsavedProgressKit.ChangesOf(keptThird)));
    }

    // ---- Picked again --------------------------------------------------------------------------------------------------

    /// <summary>
    /// The whole set (archive, PAR2 index and volumes) is selected and Space pressed twice, picked again while its job
    /// downloads and again after it finished: one job, one folder, no article downloaded twice, no numbered names.
    /// </summary>
    [Fact]
    public async Task Set_picked_again_at_once_while_its_job_runs_and_after_it_finished_stays_one_job_in_one_folder_fetching_each_article_once()
    {
        const string title = "Picked Again";
        const string name = "twice.zip";
        const string entryName = "twice-inner.bin";
        var (zip, entry) = UnsavedProgressKit.ZipOfSize(entryName, 160_000, 711);
        var par2 = RecoveryKit.Par2For([(name, zip)], "twice", 8192, 8, 2);
        var articles = ReleaseKit.Release(title, [(name, zip)], par2, 20_000, ReleaseKit.Poster, "twice", DateTime.UtcNow.AddHours(-5));
        var options = new DemoServerOptions { MaxConnections = 20 };
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(TwiceGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, TwiceGroup);
        string downloads = session.Settings.DownloadFolder!;
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);
        var posts = ReleaseKit.PostsBy(group, "journey@");
        Assert.Equal(1 + par2.Count, posts.Count);

        int mark = E2e.LogCount(demo);
        options.ResponseDelayMs = 40; // the job runs long enough to be picked again meanwhile
        var job = Assert.Single(session.QueueDownload(group, posts));
        var twice = session.QueueDownload(group, posts); // Space pressed twice
        await UnsavedProgressKit.WaitUntilAsync(() => E2e.BodyRequests(demo, mark).Count >= 3, "the job to download", E2eWorld.EventTimeout);
        var running = session.QueueDownload(group, posts);
        options.ResponseDelayMs = 0;
        var done = await watcher.WaitAsync(job.Id, session: session);
        var after = session.QueueDownload(group, posts);
        if (after.Count > 0) done = await watcher.WaitAsync(job.Id, 2, session: session);

        var volumes = par2.Skip(1).Select(p => p.Name).ToList();
        var fetched = E2e.BodyRequests(demo, mark).ToHashSet(StringComparer.Ordinal);
        int volumesFetched = volumes.Count(v => ReleaseKit.IdsOf(articles, v).Any(fetched.Contains));
        string observed = $"Space twice: {twice.Count} job(s) {string.Join(",", twice.Select(j => j.Id == job.Id ? "same" : "new"))}; "
                          + $"while running: {running.Count} {string.Join(",", running.Select(j => j.Id == job.Id ? "same" : "new"))}; "
                          + $"after finishing: {after.Count} {string.Join(",", after.Select(j => j.Id == job.Id ? "same" : "new"))}; "
                          + $"{volumesFetched} of {volumes.Count} held-back volumes fetched; finishes: {watcher.CountFor(job.Id)}{NL}"
                          + JourneyKit.Describe(log.Entries.Where(e => e.Source is "Downloads" or "Download").TakeLast(14));
        string context = $"{observed}{NL}{JobWatcher.Describe(done)}{NL}downloads: {JourneyKit.Listing(downloads)}";

        Assert.True(twice.Concat(running).Concat(after).All(j => j.Id == job.Id), "Picking the set again made another job: " + context);
        Assert.True(session.Downloads.GetSnapshot().Count == 1, "The queue holds more than the set's job: " + context);
        Assert.True(ReleaseKit.SubFolders(downloads).Count == 1, "The set was saved into more than one folder: " + context);
        Assert.True(ReleaseKit.FetchedTwice(demo, mark).Count == 0, "Articles were downloaded twice: " + string.Join(", ", ReleaseKit.FetchedTwice(demo, mark)) + NL + context);
        Assert.True(ReleaseKit.NumberedNames(done.Folder).Count == 0, "Files were saved under numbered names: " + context);
        Assert.True(done.Status == JobStatus.Completed && JourneyKit.SameBytes(Path.Combine(done.Folder, name), zip)
                    && JourneyKit.SameBytes(Path.Combine(done.Folder, entryName), entry), "The set's job did not complete: " + context);
    }

    /// <summary>
    /// The same NZB is imported twice by hand while the first job waits. As documented (docs/DESIGN.md, NZB: only the
    /// watch folder skips an NZB whose files all wait in the queue), the second import makes a second job, which downloads
    /// the files again into 'name (2)' under their real names; both jobs complete and neither touches the other's files.
    /// </summary>
    [Fact]
    public async Task Same_nzb_imported_twice_by_hand_while_its_first_job_waits_is_downloaded_again_into_a_numbered_folder()
    {
        const string title = "Nzb Twice";
        var files = new List<(string Name, byte[] Data)> { ("nzb-twice-1.bin", RecoveryKit.RandomBytes(60_000, 721)), ("nzb-twice-2.bin", RecoveryKit.RandomBytes(40_000, 722)) };
        var articles = ReleaseKit.Release(title, files, [], 20_000, ReleaseKit.Poster, "nzb2", DateTime.UtcNow.AddHours(-4));
        var options = new DemoServerOptions { MaxConnections = 20 };
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(NzbTwiceGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, _) = await RecoveryKit.OpenGroupAsync(world, demo, NzbTwiceGroup);
        string downloads = session.Settings.DownloadFolder!;
        string nzbPath = Path.Combine(world.Root, "nzb-twice.nzb");
        File.WriteAllBytes(nzbPath, UnsavedProgressKit.Nzb(title, NzbTwiceGroup, files.Select(f => ((IReadOnlyList<DemoArticle>)ReleaseKit.ArticlesOf(articles, f.Name), ReleaseKit.Poster))));
        using var watcher = new JobWatcher(session.Downloads);

        int mark = E2e.LogCount(demo);
        options.ResponseDelayMs = 40; // the first job still waits when the NZB is imported again
        var first = session.ImportNzb(nzbPath);
        var second = session.ImportNzb(nzbPath);
        options.ResponseDelayMs = 0;
        Assert.NotEqual(first.Id, second.Id);
        var done = await watcher.WaitAsync(first.Id, session: session);
        var secondDone = await watcher.WaitAsync(second.Id, session: session);

        string context = $"first: {JobWatcher.Describe(done)}{NL}second: {JobWatcher.Describe(secondDone)}{NL}downloads: {JourneyKit.Listing(downloads)}";
        Assert.True(done.Status == JobStatus.Completed && secondDone.Status == JobStatus.Completed, "A job of the NZB did not complete: " + context);
        Assert.True(RecoveryKit.SamePath(secondDone.Folder, done.Folder + " (2)"), "The second job does not save into 'name (2)': " + context);
        foreach (var (name, data) in files)
        {
            Assert.True(JourneyKit.SameBytes(Path.Combine(done.Folder, name), data) && JourneyKit.SameBytes(Path.Combine(secondDone.Folder, name), data),
                $"{name} is not saved intact under its name in each job's folder: " + context);
        }
        Assert.True(ReleaseKit.NumberedNames(done.Folder).Count == 0 && ReleaseKit.NumberedNames(secondDone.Folder).Count == 0,
            "Files were saved under numbered names: " + context);
        Assert.True(ReleaseKit.FetchedTwice(demo, mark).Count > 0, "The second job downloaded nothing: " + context);
    }

    /// <summary>
    /// A release posted without file counters (single posts: no "[i/n]"): the user picks the archive first; it comes
    /// damaged. Then the PAR2 files are picked: a job of nothing but PAR2 files saves into the folder the archive was
    /// saved into, repairs the archive there and extracts it (the archive job's download is only read: the repaired
    /// archive is saved next to it, see <see cref="RepairedInFolder"/>).
    /// </summary>
    [Fact]
    public async Task Release_posted_without_file_counters_whose_par2_files_are_picked_after_its_damaged_archive_is_repaired_in_the_archives_folder()
    {
        const string name = "nocount.zip";
        const string entryName = "nocount-inner.bin";
        var (zip, entry) = UnsavedProgressKit.ZipOfSize(entryName, 120_000, 731);
        var par2 = RecoveryKit.Par2For([(name, zip)], "nocount", 8192, 8, 1);
        var posted = DateTime.UtcNow.AddHours(-6);
        var articles = JourneyKit.FileArticles(name, zip, 20_000, ReleaseKit.Poster, "nocount-zip", "No Counters - ", posted);
        for (int i = 0; i < par2.Count; i++)
        {
            articles.AddRange(JourneyKit.FileArticles(par2[i].Name, par2[i].Data, 64 * 1024, ReleaseKit.Poster,
                string.Create(CultureInfo.InvariantCulture, $"nocount-par2-{i}"), "No Counters - ", posted.AddMinutes(i + 1)));
        }
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(ReleaseKit.IdsOf(articles, name)[2]);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(CountersGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, CountersGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var archiveJob = Assert.Single(session.QueueDownload(group, [E2e.File(group, name)]));
        var archiveDone = await watcher.WaitAsync(archiveJob.Id, session: session);
        Assert.Equal(FileStatus.Damaged, E2e.JobFile(archiveDone, name).Status);
        string folder = archiveDone.Folder;

        var par2Job = Assert.Single(session.QueueDownload(group, ReleaseKit.Files(group, par2.Select(p => p.Name))));
        var par2Done = await watcher.WaitAsync(par2Job.Id, session: session);
        string context = $"archive job: {JobWatcher.Describe(archiveDone)}{NL}PAR2 job: {JobWatcher.Describe(par2Done)}{NL}"
                         + $"archive folder: {JourneyKit.Listing(folder)}{NL}PAR2 folder: {JourneyKit.Listing(par2Done.Folder)}{NL}"
                         + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Downloads").TakeLast(12));
        Assert.True(RecoveryKit.SamePath(par2Done.Folder, folder), "The PAR2 files of the release were saved apart from its archive: " + context);
        Assert.True(RepairedInFolder(folder, name, zip), "The archive was not repaired: " + context);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, entryName), entry), "The repaired archive was not extracted: " + context);
    }

    /// <summary>
    /// The archive is whole in the folder: repaired in place when it is the repairing job's own file, else (another job's
    /// download, which a job only reads: PostProcessRequest.Files, DESIGN.md "Queueing") saved whole next to it as
    /// "name (1).ext".
    /// </summary>
    private static bool RepairedInFolder(string folder, string name, byte[] data) =>
        JourneyKit.SameBytes(Path.Combine(folder, name), data)
        || JourneyKit.SameBytes(Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} (1){Path.GetExtension(name)}"), data);

    /// <summary>
    /// A release comes with its archive damaged and too few recovery blocks: its job ends with warnings and its files
    /// stay where they are. A day later another poster posts a PAR2 fill for it (two more volumes, a set of their own
    /// under the release's title). The user fetches the new headers and picks the fill: its volumes are saved where the
    /// release is (or join its job) and repair and extract the archive there (see <see cref="RepairedInFolder"/>).
    /// </summary>
    [Fact]
    public async Task Par2_fill_posted_by_another_poster_after_the_release_failed_repairs_the_release_in_its_folder()
    {
        const string title = "Fill";
        const string zipName = "fill.zip";
        const string entryName = "fill-inner.bin";
        var (zip, entry) = UnsavedProgressKit.ZipOfSize(entryName, 120_000, 741);
        var par2 = RecoveryKit.Par2For([(zipName, zip)], "fill", 8192, 8, 3); // the index, vol00+01, vol01+02, vol03+05
        var posted = DateTime.UtcNow.AddDays(-2);
        var release = ReleaseKit.Release(title, [(zipName, zip)], par2.Take(2).ToList(), 20_000, ReleaseKit.Poster, "fill", posted);
        var fill = ReleaseKit.Release(title, [], par2.Skip(2).ToList(), 20_000, ReleaseKit.OtherPoster, "fillx", posted.AddDays(1));
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(ReleaseKit.IdsOf(release, zipName)[2]);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(FillGroup, release)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, FillGroup);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var releaseJob = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@")));
        var releaseDone = await watcher.WaitAsync(releaseJob.Id, session: session);
        Assert.True(E2e.JobFile(releaseDone, zipName).Status == FileStatus.Damaged && !JourneyKit.SameBytes(Path.Combine(releaseDone.Folder, zipName), zip),
            "The release was expected to stay damaged (too few recovery blocks): " + JobWatcher.Describe(releaseDone));
        string folder = releaseDone.Folder;

        foreach (var article in fill) demo.AddArticle(FillGroup, article);
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var fillPosts = ReleaseKit.PostsBy(group, "other.poster@");
        Assert.True(!fetched.Cancelled && fillPosts.Count == 2, $"The fill's headers were not fetched: {fetched.NewHeaders} new, {fillPosts.Count} post(s) of the fill.");
        var fillJob = Assert.Single(session.QueueDownload(group, fillPosts));
        var fillDone = await watcher.WaitAsync(fillJob.Id, fillJob.Id == releaseJob.Id ? 2 : 1, session: session);
        string context = $"release job: {JobWatcher.Describe(releaseDone)}{NL}fill job: {JobWatcher.Describe(fillDone)}{NL}"
                         + $"release folder: {JourneyKit.Listing(folder)}{NL}fill folder: {JourneyKit.Listing(fillDone.Folder)}{NL}"
                         + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Downloads").TakeLast(12));
        Assert.True(RecoveryKit.SamePath(fillDone.Folder, folder), "The fill's PAR2 volumes were saved apart from the release: " + context);
        Assert.True(RepairedInFolder(folder, zipName, zip), "The release's archive was not repaired: " + context);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, entryName), entry), "The repaired archive was not extracted: " + context);
    }

    // ---- The app closed during a job's first pass -----------------------------------------------------------------------

    /// <summary>
    /// A job of twelve files is in its first pass (the first article of every file, one connection) when the app is
    /// closed: the first file is half-downloaded, the tenth not started, and a file of the user's lies under the tenth
    /// file's name in the job folder; another job was paused before. After the restart the job completes: every article
    /// not yet stored is downloaded once and nothing stored is downloaded again (no compare download), the user's file is
    /// untouched and the tenth file is saved under a name of its own; the paused job stays paused. With a crash instead
    /// (the stored queue as the last save before it left it: the job downloading), the documented first-pass window
    /// applies to the tenth file: its parts are downloaded once to compare them with the user's file.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task App_closed_during_a_jobs_first_pass_resumes_beside_the_users_file_fetching_what_is_missing_and_keeps_a_paused_job_paused(bool crash)
    {
        const string title = "First Pass";
        var files = Enumerable.Range(1, 12)
            .Select(i => (Name: string.Create(CultureInfo.InvariantCulture, $"pass-{i:D2}.bin"), Data: RecoveryKit.RandomBytes(6_000, 740 + i))).ToList();
        var posted = DateTime.UtcNow.AddHours(-3);
        var articles = ReleaseKit.Release(title, files.Select(f => (f.Name, f.Data)).ToList(), [], 3_000, ReleaseKit.Poster, "pass", posted);
        const string pausedName = "pass-paused.bin";
        var pausedArticles = JourneyKit.FileArticles(pausedName, RecoveryKit.RandomBytes(5_000, 759), 2_500, ReleaseKit.Poster, "passpaused",
            "Paused - ", posted.AddHours(1));
        var options = new DemoServerOptions { MaxConnections = 20 };
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(PassGroup, [.. articles, .. pausedArticles])], options);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, PassGroup, s => s.Servers[0].Connections = 1);
        string userName = files[9].Name;
        byte[] userData = RecoveryKit.RandomBytes(4_000, 760);
        int start = E2e.LogCount(demo);

        session.Downloads.Pause();
        var job = Assert.Single(session.QueueDownload(group, ReleaseKit.Files(group, files.Select(f => f.Name))));
        var pausedJob = Assert.Single(session.QueueDownload(group, [E2e.File(group, pausedName)]));
        session.Downloads.PauseJob(pausedJob.Id);
        Directory.CreateDirectory(job.Folder);
        string userPath = Path.Combine(job.Folder, userName);
        File.WriteAllBytes(userPath, userData);
        var userKept = UnsavedProgressKit.Keep([userPath]);

        int mark = E2e.LogCount(demo);
        options.ResponseDelayMs = 150;
        session.Downloads.Resume();
        await UnsavedProgressKit.WaitUntilAsync(() => E2e.BodyRequests(demo, mark).Count >= 3, "the first pass to begin", E2eWorld.EventTimeout);
        string store = Path.Combine(world.Root, "stored-queue");
        if (crash) await ReleaseKit.CopyStoredQueueAsync(session, store);
        await world.CloseSessionAsync(session);
        options.ResponseDelayMs = 0;
        var beforeClose = E2e.BodyRequests(demo, mark);
        if (crash) ReleaseKit.RestoreStoredQueue(store, paths);

        var userIds = ReleaseKit.IdsOf(articles, userName);
        var firstIds = ReleaseKit.IdsOf(articles, files[0].Name);
        var stored = RecoveryKit.StoredJob(paths, job.Id);
        var doneAtClose = ReleaseKit.DoneInStore(paths, job.Id);
        var jobIds = files.SelectMany(f => ReleaseKit.IdsOf(articles, f.Name)).ToList();
        var pending = jobIds.Where(id => !doneAtClose.Contains(id)).ToHashSet(StringComparer.Ordinal);
        string atClose = $"stored: {stored.Status}, {doneAtClose.Count} of {jobIds.Count} articles done; asked for before the close: {string.Join(", ", beforeClose)}";
        Assert.True(beforeClose.Intersect(userIds).Count() == 0, $"The tenth file had been started before the close: {atClose}");
        Assert.True(doneAtClose.Contains(firstIds[0]) && !doneAtClose.Contains(firstIds[1]), $"The first file is not half-downloaded at the close: {atClose}");
        Assert.True(stored.Status == (crash ? JobStatus.Downloading : JobStatus.Queued), $"The job was stored {stored.Status}: {atClose}");

        int restartMark = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        using var log = new LogRecorder(restarted.Log);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);
        var asked = ReleaseKit.BodyCounts(demo, restartMark);
        string context = $"{JobWatcher.Describe(finished)}{NL}folder: {JourneyKit.Listing(job.Folder)}{NL}{atClose}{NL}"
                         + $"asked for after the restart: {string.Join(", ", asked.Select(kv => kv.Value == 1 ? kv.Key : $"{kv.Key} x{kv.Value}"))}{NL}"
                         + JourneyKit.Describe(log.Entries.Where(e => e.Source is "Download" or "Downloads").TakeLast(12));

        Assert.True(finished.Status == JobStatus.Completed, "After the restart the job did not complete: " + context);
        foreach (var (name, data) in files)
        {
            var file = E2e.JobFile(finished, name);
            Assert.True(file.Status == FileStatus.Completed && JourneyKit.SameBytes(file.OutputPath!, data), $"{name} was not saved whole: {context}");
            Assert.True(RecoveryKit.SamePath(Path.GetDirectoryName(file.OutputPath), job.Folder), $"{name} was saved outside the job folder: {context}");
        }
        string tenth = E2e.JobFile(finished, userName).OutputPath!;
        Assert.False(RecoveryKit.SamePath(tenth, userPath), "The job's tenth file took the user's file's place: " + context);
        Assert.True(UnsavedProgressKit.ChangesOf(userKept).Count == 0, "The user's file was touched: " + string.Join("; ", UnsavedProgressKit.ChangesOf(userKept)) + NL + context);
        Assert.True(ReleaseKit.Leftovers(job.Folder).Count == 0, "Leftovers in the job folder: " + string.Join(", ", ReleaseKit.Leftovers(job.Folder)) + NL + context);

        var pausedNow = ReleaseKit.JobOrNull(restarted, pausedJob.Id);
        Assert.True(pausedNow is { Status: JobStatus.Paused, Paused: true }, "The paused job did not stay paused: " + JobWatcher.Describe(pausedNow));
        Assert.True(E2e.BodyRequests(demo, start).Intersect(pausedArticles.Select(a => a.MessageId)).Count() == 0, "The paused job downloaded: " + context);

        Assert.True(asked.Keys.Intersect(doneAtClose).Count() == 0, "Articles stored as done were downloaded again after the restart: " + context);
        if (!crash)
        {
            Assert.True(asked.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(pending) && asked.Values.All(n => n == 1),
                "After a normal close every article still missing is downloaded once, and nothing else: " + context);
        }
        else
        {
            // The documented first-pass window: the tenth file's parts are downloaded once more to compare them with the user's file.
            Assert.True(asked.Where(kv => !userIds.Contains(kv.Key)).All(kv => kv.Value == 1) && asked.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(pending)
                        && userIds.All(id => asked.GetValueOrDefault(id) <= 2), "After the crash: " + context);
        }
    }

    // ---- The app closed while post-processing runs or a UU file is joined --------------------------------------------------

    /// <summary>
    /// The app is closed normally while PAR2 repairs the archive: after the restart the job repairs it again and
    /// completes, the archive whole and extracted, with no numbered copy, no backup, no temporary file and no folder left,
    /// and without downloading anything again.
    /// </summary>
    [Fact]
    public async Task App_closed_normally_while_a_par2_repair_runs_finishes_the_repair_after_a_restart_without_copies_or_leftovers()
    {
        const string title = "Repair Close";
        const string zipName = "repair.zip";
        const string entryName = "repair-inner.bin";
        const string notesName = "repair-notes.bin";
        var (zip, entry) = UnsavedProgressKit.ZipOfSize(entryName, 300_000, 761);
        byte[] notes = RecoveryKit.RandomBytes(90_000, 762);
        var par2 = RecoveryKit.Par2For([(zipName, zip), (notesName, notes)], "repair", 16384, 12, 2);
        var articles = ReleaseKit.Release(title, [(zipName, zip), (notesName, notes)], par2, 32_768, ReleaseKit.Poster, "repair", DateTime.UtcNow.AddHours(-2));
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(ReleaseKit.IdsOf(articles, zipName)[3]);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(RepairGroup, articles)], options);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, RepairGroup);

        DownloadJob job;
        using (var breakpoint = new LogBreakpoint(session.Log, e => e.Source == "PostProcess" && e.Message.Contains(": repairing ", StringComparison.Ordinal)))
        {
            job = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@")));
            await breakpoint.WaitReachedAsync(session, job.Id, "The repair of the archive");
            await breakpoint.CloseWhileHeldAsync(world, session);
        }
        string folder = job.Folder;
        var stored = RecoveryKit.StoredJob(paths, job.Id);
        Assert.True(stored.Status == JobStatus.Queued && !stored.PostProcessed, $"The job was stored {stored.Status} (post-processed: {stored.PostProcessed}).");

        int mark = E2e.LogCount(demo);
        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        restarted.Start();
        var finished = await watcher.WaitAsync(job.Id, session: restarted);
        string context = $"{JobWatcher.Describe(finished)}{NL}folder: {JourneyKit.Listing(folder)}{NL}{E2e.LogTail(restarted, 16)}";
        Assert.True(finished.Status == JobStatus.Completed && finished.Message?.Contains("repaired", StringComparison.OrdinalIgnoreCase) == true,
            "After the restart the repair did not complete: " + context);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, zipName), zip) && JourneyKit.SameBytes(Path.Combine(folder, notesName), notes),
            "The release is not whole under its names: " + context);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, entryName), entry), "The repaired archive was not extracted: " + context);
        Assert.True(ReleaseKit.Leftovers(folder).Count == 0, "Leftovers: " + string.Join(", ", ReleaseKit.Leftovers(folder)) + NL + context);
        Assert.True(ReleaseKit.NumberedNames(folder).Count == 0, "Numbered copies: " + string.Join(", ", ReleaseKit.NumberedNames(folder)) + NL + context);
        RecoveryKit.AssertCompletedOutputsExist(finished, JourneyKit.Listing(folder));
        Assert.True(E2e.BodyRequests(demo, mark).Count == 0, "Articles were downloaded again after the restart: " + string.Join(", ", E2e.BodyRequests(demo, mark)));
    }

    /// <summary>
    /// The app is closed normally as soon as every part of a UU file (300 parts, joined from spool files) is in, while the
    /// file is being joined: after the restart it is joined once, under its own name, verified by its PAR2 set, without
    /// downloading anything again and with no copy, spool, temporary or _incomplete folder left.
    /// </summary>
    [Fact]
    public async Task App_closed_normally_while_a_uu_file_is_joined_joins_it_once_after_a_restart_without_copies_or_leftovers()
    {
        const string title = "Join Close";
        const string name = "join.bin";
        byte[] data = RecoveryKit.RandomBytes(3_000_000, 771);
        var par2 = RecoveryKit.Par2For([(name, data)], "join", 65536, 4, 1);
        var posted = DateTime.UtcNow.AddHours(-2);
        var uu = RemovalKit.UUArticles(name, data, 300, "join", RemovalKit.SetPrefix(title, 1, 1 + par2.Count), posted);
        var par2Articles = RemovalKit.Par2Articles(par2, title, 2, 1 + par2.Count, "join-par2", posted);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(JoinGroup, [.. uu, .. par2Articles])]);
        await using var world = new E2eWorld();
        var paths = world.Paths();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, JoinGroup);

        int mark = E2e.LogCount(demo);
        // One job named by the user: the UU subjects lack the "yEnc" of the PAR2 posts, so they are no set of their own.
        var job = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@"), jobName: title));
        // Every part is in and the file is not finished: it is being joined (or about to be). Looked at without a pause.
        string? seen = await Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < E2eWorld.JobTimeout)
            {
                var file = session.Downloads.GetSnapshot().SelectMany(j => j.Files).FirstOrDefault(f => f.FileName == name);
                if (file is not null && file.Segments > 0 && file.SegmentsDone == file.Segments && file.Status != FileStatus.Completed) return "joining";
                if (file?.Status == FileStatus.Completed) return "joined already";
                Thread.Yield();
            }
            return null;
        });
        Assert.True(seen is not null, "The UU file never got all its parts: " + RecoveryKit.State(session, job.Id));
        await world.CloseSessionAsync(session);
        int closedAt = E2e.LogCount(demo);
        var storedFile = UnsavedProgressKit.FileOf(RecoveryKit.StoredJob(paths, job.Id), name);
        int storedDone = storedFile.Segments.Count(s => s.State == SegmentState.Done);
        string spool = Path.Combine(job.Folder, "_incomplete", storedFile.Id.ToString());
        int spoolFiles = Directory.Exists(spool) ? Directory.GetFiles(spool, "*.seg").Length : -1;
        string atClose = $"closed while {seen}; stored: {storedFile.Status}, {storedDone} of {storedFile.Segments.Count} parts done, output "
                         + $"{storedFile.OutputPath ?? "(none)"}; {spoolFiles} spool files; job folder at close: "
                         + string.Join(", ", ReleaseKit.Leftovers(job.Folder).Prepend(JourneyKit.Listing(job.Folder)))
                         + $"; asked for before the close: {E2e.BodyRequests(demo, mark).Count}, twice then: {ReleaseKit.FetchedTwice(demo, mark).Count}";

        var restarted = world.OpenSession(paths);
        using var watcher = new JobWatcher(restarted.Downloads);
        using var restartLog = new LogRecorder(restarted.Log);
        restarted.Start();
        var finished = ReleaseKit.JobOrNull(restarted, job.Id) is { IsFinished: true } loaded ? loaded : await watcher.WaitAsync(job.Id, session: restarted);
        string folder = job.Folder;
        string context = $"{atClose}{NL}{JobWatcher.Describe(finished)}{NL}folder: {JourneyKit.Listing(folder)}{NL}"
                         + JourneyKit.Describe(restartLog.Entries.Where(e => e.Source is "Download" or "PostProcess").Take(16));
        var file = E2e.JobFile(finished, name);
        Assert.True(finished.Status == JobStatus.Completed && file.Status == FileStatus.Completed, "After the restart the job did not complete: " + context);
        Assert.True(RecoveryKit.SamePath(file.OutputPath, Path.Combine(folder, name)) && JourneyKit.SameBytes(file.OutputPath!, data),
            "The UU file is not whole under its name: " + context);
        Assert.True(finished.Message?.Contains("PAR2 OK", StringComparison.Ordinal) == true, "The joined file was not verified: " + context);
        Assert.True(ReleaseKit.Leftovers(folder).Count == 0, "Leftovers: " + string.Join(", ", ReleaseKit.Leftovers(folder)) + NL + context);
        Assert.True(ReleaseKit.NumberedNames(folder).Count == 0, "Numbered copies: " + string.Join(", ", ReleaseKit.NumberedNames(folder)) + NL + context);
        // Every part was in before the close: the restart joins the spool files and downloads nothing. (Parts downloaded
        // twice before the close are the cost Uu_file_downloaded_over_several_connections_fetches_each_part_once shows.)
        Assert.True(E2e.BodyRequests(demo, closedAt).Count == 0,
            $"{E2e.BodyRequests(demo, closedAt).Count} articles were downloaded again after the restart." + NL + context);
    }

    /// <summary>
    /// The user has been downloading (eight connections to a provider that answers after 30 ms are open) and picks a UU
    /// file of 120 parts (no offsets; its later parts have no header line): the file is saved whole. The parts that come
    /// in before the first one is stored cannot be decoded until it is: the documented limitation (DESIGN.md, "Files on
    /// disk") downloads them again once it is in, so no part is downloaded more than twice.
    /// </summary>
    [Fact]
    public async Task Uu_file_downloaded_over_several_connections_fetches_each_part_once()
    {
        const string name = "uu-once.bin";
        const string warmUpName = "uu-warmup.bin";
        var posted = DateTime.UtcNow.AddHours(-2);
        byte[] data = RecoveryKit.RandomBytes(1_200_000, 776);
        var uu = RemovalKit.UUArticles(name, data, 120, "uuonce", "UU Once - ", posted);
        var warmUp = JourneyKit.FileArticles(warmUpName, RecoveryKit.RandomBytes(16_000, 777), 1_000, ReleaseKit.Poster, "uuwarm", "", posted);
        var options = new DemoServerOptions { MaxConnections = 20 };
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(UuOnceGroup, [.. warmUp, .. uu])], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, UuOnceGroup, s => s.Servers[0].Connections = 8);
        using var watcher = new JobWatcher(session.Downloads);
        options.ResponseDelayMs = 30;
        var warm = Assert.Single(session.QueueDownload(group, [E2e.File(group, warmUpName)]));
        Assert.Equal(JobStatus.Completed, (await watcher.WaitAsync(warm.Id, session: session)).Status);

        int mark = E2e.LogCount(demo);
        var job = Assert.Single(session.QueueDownload(group, [E2e.File(group, name)]));
        var done = await watcher.WaitAsync(job.Id, session: session);
        options.ResponseDelayMs = 0;
        var file = E2e.JobFile(done, name);
        var twice = ReleaseKit.FetchedTwice(demo, mark);
        string context = $"{JobWatcher.Describe(done)}{NL}{E2e.BodyRequests(demo, mark).Count} BODY requests for {uu.Count} parts, "
                         + $"{demo.PeakConnections} connections at most{NL}{E2e.LogTail(session, 6)}";
        Assert.True(done.Status == JobStatus.Completed && file.OutputPath is { } output && JourneyKit.SameBytes(output, data),
            "The UU file was not downloaded whole: " + context);
        var counts = ReleaseKit.BodyCounts(demo, mark);
        Assert.True(counts.Count == uu.Count && counts.Values.All(n => n <= 2),
            $"{counts.Count} of {uu.Count} parts were asked for, {counts.Values.Count(n => n > 2)} of them more than twice "
            + $"({string.Join(", ", twice.Take(8))}, ...)." + NL + context);
    }

    // ---- The release downloaded again after the first download was moved away ------------------------------------------

    /// <summary>
    /// The release is downloaded and repaired; the user moves its folder away and imports its NZB: the new job (both jobs
    /// in the queue) saves into the same folder, damaged at the same article, and is repaired and extracted there. Retry
    /// of either job changes nothing. Remove with its files of the first job keeps the second job's files (and the copy
    /// moved away); Remove with its files of the second job deletes its own files and keeps what it extracted.
    /// </summary>
    [Fact]
    public async Task Release_downloaded_again_after_the_first_download_was_moved_away_is_repaired_there_and_each_job_removes_only_its_own_files()
    {
        const string title = "Moved Away";
        const string zipName = "moved.zip";
        const string entryName = "moved-inner.bin";
        var (zip, entry) = UnsavedProgressKit.ZipOfSize(entryName, 150_000, 781);
        var par2 = RecoveryKit.Par2For([(zipName, zip)], "moved", 16384, 8, 2);
        var articles = ReleaseKit.Release(title, [(zipName, zip)], par2, 30_000, ReleaseKit.Poster, "moved", DateTime.UtcNow.AddHours(-7));
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(ReleaseKit.IdsOf(articles, zipName)[2]);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(MovedGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, MovedGroup);
        using var watcher = new JobWatcher(session.Downloads);

        var firstJob = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@")));
        var first = await watcher.WaitAsync(firstJob.Id, session: session);
        string folder = first.Folder;
        Assert.True(first.Status == JobStatus.Completed && first.Message?.Contains("repaired", StringComparison.OrdinalIgnoreCase) == true
                    && JourneyKit.SameBytes(Path.Combine(folder, entryName), entry), "The first download was not repaired and extracted: " + JobWatcher.Describe(first));
        string moved = Path.Combine(world.Root, "moved-away", Path.GetFileName(folder));
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(folder, moved);
        var movedCopy = InPlaceKit.Snapshot(moved);

        string nzbPath = Path.Combine(world.Root, "moved.nzb");
        File.WriteAllBytes(nzbPath, UnsavedProgressKit.Nzb(first.Name, MovedGroup,
            new[] { zipName }.Concat(par2.Select(p => p.Name)).Select(n => ((IReadOnlyList<DemoArticle>)ReleaseKit.ArticlesOf(articles, n), ReleaseKit.Poster))));
        var secondJob = session.ImportNzb(nzbPath);
        var second = await watcher.WaitAsync(secondJob.Id, session: session);
        string context = $"first: {JobWatcher.Describe(ReleaseKit.JobOrNull(session, firstJob.Id))}{NL}second: {JobWatcher.Describe(second)}{NL}"
                         + $"folder: {JourneyKit.Listing(folder)}";
        Assert.True(RecoveryKit.SamePath(second.Folder, folder), "The release downloaded again went to another folder: " + context);
        Assert.True(second.Status == JobStatus.Completed && second.Message?.Contains("repaired", StringComparison.OrdinalIgnoreCase) == true,
            "The new job was not repaired: " + context);
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, zipName), zip) && JourneyKit.SameBytes(Path.Combine(folder, entryName), entry),
            "The new download is not whole and extracted: " + context);
        Assert.True(ReleaseKit.Leftovers(folder).Count == 0 && ReleaseKit.NumberedNames(folder).Count == 0, "Leftovers or copies: " + context);
        Assert.True(ReleaseKit.JobOrNull(session, firstJob.Id) is { Status: JobStatus.Completed }, "The first job changed: " + context);

        // Retry of either job: nothing to fetch, nothing changes.
        int mark = E2e.LogCount(demo);
        var before = InPlaceKit.Snapshot(folder);
        session.Downloads.RetryJob(firstJob.Id);
        session.Downloads.RetryJob(secondJob.Id);
        Assert.True(session.Downloads.GetSnapshot().All(j => j.Status == JobStatus.Completed), "Retry reopened a finished job: "
            + string.Join(NL, session.Downloads.GetSnapshot().Select(JobWatcher.Describe)));
        Assert.True(await session.Downloads.SaveNowAsync());
        Assert.True(E2e.BodyRequests(demo, mark).Count == 0 && InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder)).Count == 0,
            "Retry downloaded or changed something: " + string.Join("; ", InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder))));

        // Remove with its files: the first job's recorded outputs are the second job's files now; they stay.
        int claimed = first.Files.Select(f => f.OutputPath).OfType<string>().Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var removed = await ReleaseKit.RemoveWithFilesAsync(session, firstJob.Id, claimed, "the first job");
        Assert.True(InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder)).Count == 0,
            "Removing the first job with its files changed the second job's: " + string.Join("; ", InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder)))
            + NL + JourneyKit.Describe(removed));
        Assert.True(InPlaceKit.Changes(movedCopy, InPlaceKit.Snapshot(moved)).Count == 0, "The copy moved away was touched.");

        await ReleaseKit.RemoveWithFilesAsync(session, secondJob.Id, kept: 0, "the second job");
        await UnsavedProgressKit.WaitUntilAsync(() => JourneyKit.Entries(folder).SequenceEqual([entryName]), "the second job's files to go",
            E2eWorld.EventTimeout, () => JourneyKit.Listing(folder));
        Assert.True(JourneyKit.SameBytes(Path.Combine(folder, entryName), entry), "The extracted file changed.");
        Assert.True(InPlaceKit.Changes(movedCopy, InPlaceKit.Snapshot(moved)).Count == 0, "The copy moved away was touched.");
    }

    // ---- An obfuscated release with a data file lost --------------------------------------------------------------------

    /// <summary>
    /// An obfuscated release (random names, the PAR2 set carries the real ones) of three files; the second came with every
    /// slice damaged (half of its articles missing: saved zero-filled) or not at all (every article missing). Enough
    /// recovery blocks: it is rebuilt under its real name, the others renamed, the zero-filled download deleted, and with
    /// DeletePar2AfterSuccess the PAR2 files deleted. The same with an extra damaged .nfo the set does not cover: the set
    /// still counts as verified (its PAR2 files are deleted, no "not identified" note).
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Obfuscated_release_with_a_data_file_lost_is_rebuilt_under_its_real_name_and_its_par2_files_deleted(bool allMissing, bool extraDamaged)
    {
        const string title = "Zk3Pq8Tn1Vy6";
        const string nfoName = "show.nfo";
        var real = new List<(string Name, byte[] Data)>
        {
            ("show.s01e01.mkv", RecoveryKit.RandomBytes(100_000, 791)),
            ("show.s01e02.mkv", RecoveryKit.RandomBytes(98_304, 792)),
            ("show.s01e03.mkv", RecoveryKit.RandomBytes(110_000, 793)),
        };
        string[] obfuscated = ["Hq4Wn7Rc2Lx9Te5Ym.bin", "Vb7Qe2Ns4Hx8Jd1Fp.bin", "Gt3Lm9Rw1Zc6Ka8Ub.bin"];
        var par2 = RecoveryKit.Par2For(real, "show", 32768, 8, 2)
            .Select(p => (Name: p.Name.Replace("show", "Pw5Ys2Kd8Mh3", StringComparison.Ordinal), p.Data)).ToList();
        var posted = new List<(string Name, byte[] Data)>();
        for (int i = 0; i < real.Count; i++) posted.Add((obfuscated[i], real[i].Data));
        byte[] nfo = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("TV show - release notes, nothing to see here.\r\n", 400)));
        if (extraDamaged) posted.Add((nfoName, nfo));
        var articles = ReleaseKit.Release(title, posted, par2, 16_384, ReleaseKit.Poster, "obf", DateTime.UtcNow.AddHours(-8));
        var options = new DemoServerOptions { MaxConnections = 20 };
        var lostIds = ReleaseKit.IdsOf(articles, obfuscated[1]);
        for (int i = 0; i < lostIds.Count; i++)
        {
            if (allMissing || i % 2 == 1) options.MissingMessageIds.Add(lostIds[i]); // every 32 KiB slice loses half its data
        }
        if (extraDamaged) options.MissingMessageIds.Add(ReleaseKit.IdsOf(articles, nfoName)[1]);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(ObfuscatedGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, ObfuscatedGroup, s => s.DeletePar2AfterSuccess = true);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        var job = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@")));
        var done = await watcher.WaitAsync(job.Id, session: session);
        string folder = done.Folder;
        string context = $"{JobWatcher.Describe(done)}{NL}folder: {JourneyKit.Listing(folder)}{NL}"
                         + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Downloads").TakeLast(16));

        foreach (var (name, data) in real)
        {
            Assert.True(JourneyKit.SameBytes(Path.Combine(folder, name), data), $"{name} is not in the folder under its real name: {context}");
        }
        Assert.True(obfuscated.All(n => !File.Exists(Path.Combine(folder, n))), "A download under its random name is left (the zero-filled one not deleted?): " + context);
        Assert.True(done.Message?.Contains("repaired", StringComparison.OrdinalIgnoreCase) == true, "The lost file was not rebuilt: " + context);
        Assert.False(done.Message?.Contains("not identified", StringComparison.Ordinal) == true, "A damaged file was taken for one PAR2 could not identify: " + context);
        Assert.False(done.Message?.Contains("does not match", StringComparison.Ordinal) == true, "A file was reported as not matching its PAR2 set: " + context);
        Assert.True(Directory.GetFiles(folder, "*.par2").Length == 0, "The PAR2 files were kept although their set verified: " + context);
        if (extraDamaged) Assert.True(File.Exists(Path.Combine(folder, nfoName)), "The damaged .nfo is gone: " + context);
        else Assert.True(done.Status == JobStatus.Completed, "The job did not complete: " + context);
        Assert.True(ReleaseKit.Leftovers(folder).Count == 0 && ReleaseKit.NumberedNames(folder).Count == 0, "Leftovers or copies: " + context);
    }

    // ---- The ordinary job end to end --------------------------------------------------------------------------------------

    /// <summary>
    /// One release, one set: two archives with an article missing each (two slices each), recovery volumes of 1, 2, 4 and
    /// 8 blocks held back, DeletePar2AfterSuccess and DeleteArchivesAfterExtract on. The job fetches the one volume of four
    /// blocks, repairs both archives in place, extracts them and deletes the archives and the PAR2 files: only the
    /// extracted files are left. Then (<paramref name="postProcessAgain"/>) Post-process Again downloads nothing and
    /// changes nothing (folder, status; its message says that it verified nothing); or Remove with its files keeps the
    /// extracted files.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_job_is_repaired_with_the_fewest_volumes_extracted_and_cleaned_up_and_neither_post_process_again_nor_remove_with_files_touches_the_result(
        bool postProcessAgain)
    {
        const string title = "Ordinary";
        const string zipA = "ordinary-a.zip";
        const string zipB = "ordinary-b.zip";
        const string entryA = "ordinary-a.bin";
        const string entryB = "ordinary-b.bin";
        var (dataA, innerA) = UnsavedProgressKit.ZipOfSize(entryA, 150_000, 801);
        var (dataB, innerB) = UnsavedProgressKit.ZipOfSize(entryB, 120_000, 802);
        var par2 = RecoveryKit.Par2For([(zipA, dataA), (zipB, dataB)], "ordinary", 16384, 15, 4);
        var articles = ReleaseKit.Release(title, [(zipA, dataA), (zipB, dataB)], par2, 32_768, ReleaseKit.Poster, "ord", DateTime.UtcNow.AddHours(-3));
        var options = new DemoServerOptions { MaxConnections = 20 };
        options.MissingMessageIds.Add(ReleaseKit.IdsOf(articles, zipA)[1]);
        options.MissingMessageIds.Add(ReleaseKit.IdsOf(articles, zipB)[2]);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(OrdinaryGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, OrdinaryGroup, s =>
        {
            s.DeletePar2AfterSuccess = true;
            s.DeleteArchivesAfterExtract = true;
        });
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new LogRecorder(session.Log);

        int mark = E2e.LogCount(demo);
        var job = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@")));
        var done = await watcher.WaitAsync(job.Id, session: session);
        string folder = done.Folder;
        var fetched = E2e.BodyRequests(demo, mark).ToHashSet(StringComparer.Ordinal);
        var volumesFetched = par2.Skip(1).Where(p => ReleaseKit.IdsOf(articles, p.Name).Any(fetched.Contains)).Select(p => p.Name).ToList();
        string context = $"{JobWatcher.Describe(done)}{NL}folder: {JourneyKit.Listing(folder)}{NL}volumes fetched: {string.Join(", ", volumesFetched)}{NL}"
                         + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Extract" or "Downloads").TakeLast(16));
        Assert.True(done.Status == JobStatus.Completed, "The job did not complete: " + context);
        Assert.True(done.Message?.Contains("repaired 4 blocks", StringComparison.OrdinalIgnoreCase) == true, "The archives were not repaired: " + context);
        Assert.True(volumesFetched.SequenceEqual(["ordinary.vol03+04.par2"]), "Not the fewest volumes were fetched: " + context);
        Assert.True(JourneyKit.Entries(folder).SequenceEqual([entryA, entryB], StringComparer.OrdinalIgnoreCase)
                    && JourneyKit.SameBytes(Path.Combine(folder, entryA), innerA) && JourneyKit.SameBytes(Path.Combine(folder, entryB), innerB),
            "The job folder does not hold exactly the extracted files: " + context);
        Assert.True(ReleaseKit.FetchedTwice(demo, mark).Count == 0, "Articles were downloaded twice: " + context);

        if (postProcessAgain)
        {
            // Post-process Again: nothing to fetch, nothing to change.
            int again = E2e.LogCount(demo);
            var before = InPlaceKit.Snapshot(folder);
            session.Downloads.ReprocessJob(job.Id);
            var redone = await watcher.WaitAsync(job.Id, 2, session: session);
            string againContext = $"before: {JobWatcher.Describe(done)}{NL}after: {JobWatcher.Describe(redone)}{NL}folder: {JourneyKit.Listing(folder)}{NL}"
                                  + $"asked for: {string.Join(", ", E2e.BodyRequests(demo, again))}{NL}"
                                  + JourneyKit.Describe(log.Entries.Where(e => e.Source is "PostProcess" or "Extract" or "Downloads").TakeLast(8));
            Assert.True(E2e.BodyRequests(demo, again).Count == 0, "Post-process Again downloaded articles: " + againContext);
            Assert.True(InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder)).Count == 0,
                "Post-process Again changed the folder: " + string.Join("; ", InPlaceKit.Changes(before, InPlaceKit.Snapshot(folder))) + NL + againContext);
            // The message tells what the latest run did (each run replaces it): this one had no PAR2 files to verify with.
            Assert.True(redone.Status == JobStatus.Completed && redone.Message == "PAR2 files gone, not verified again",
                "Post-process Again changed the job's result: " + againContext);
            return;
        }

        // Remove with its files: the extracted files stay.
        session.Downloads.RemoveJob(job.Id, deleteFiles: true);
        await world.CloseSessionAsync(session); // waits for the removal's clean-up
        Assert.True(JourneyKit.Entries(folder).SequenceEqual([entryA, entryB], StringComparer.OrdinalIgnoreCase)
                    && JourneyKit.SameBytes(Path.Combine(folder, entryA), innerA) && JourneyKit.SameBytes(Path.Combine(folder, entryB), innerB),
            "Remove with its files did not keep exactly the extracted files: " + JourneyKit.Listing(folder));
    }

    // ---- Cost ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// An obfuscated release of 200 files of 32 KiB in two PAR2 sets (100 files each); 20 of them (10 per set) came with
    /// their second half missing, so none has a good slice and each is attributed by its first 16 KiB. The job repairs
    /// all of them under their real names; post-processing (with the attribution and the verifications after the
    /// repair) takes well under a minute.
    /// </summary>
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Obfuscated_release_of_200_files_with_20_damaged_in_two_par2_sets_is_post_processed_in_bounded_time()
    {
        const int count = 200;
        const int size = 32 * 1024;
        var rng = new Random(810);
        var real = Enumerable.Range(1, count).Select(i => (Name: string.Create(CultureInfo.InvariantCulture, $"cost-{i:D3}.bin"), Data: RecoveryKit.RandomBytes(size, 810 + i))).ToList();
        var obfuscated = real.Select(_ => new string(Enumerable.Range(0, 16).Select(_ => "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789"[rng.Next(55)]).ToArray()) + ".bin").ToList();
        var setA = RecoveryKit.Par2For(real.Take(100).ToList(), "cost-a", size, 12, 2);
        var setB = RecoveryKit.Par2For(real.Skip(100).ToList(), "cost-b", size, 12, 2);
        var posted = real.Select((f, i) => (obfuscated[i], f.Data)).ToList();
        var articles = ReleaseKit.Release("Cost", posted, [.. setA, .. setB], size / 2, ReleaseKit.Poster, "cost", DateTime.UtcNow.AddHours(-10));
        var options = new DemoServerOptions { MaxConnections = 30 };
        var damaged = Enumerable.Range(0, 20).Select(k => k * 10 + 4).ToList(); // ten in each set
        foreach (int i in damaged) options.MissingMessageIds.Add(ReleaseKit.IdsOf(articles, obfuscated[i])[1]);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(CostGroup, articles)], options);
        await using var world = new E2eWorld();
        var (session, _, group) = await RecoveryKit.OpenGroupAsync(world, demo, CostGroup, s => s.Servers[0].Connections = 20);
        using var watcher = new JobWatcher(session.Downloads);
        using var log = new TimedLog(session.Log);

        var clock = Stopwatch.StartNew();
        var job = Assert.Single(session.QueueDownload(group, ReleaseKit.PostsBy(group, "journey@")));
        var done = await watcher.WaitAsync(job.Id, session: session);
        var total = clock.Elapsed;
        var started = log.FirstAt(QueueSnapshotter.IsRunStart);
        var processing = started is { } at ? log.Now - at : TimeSpan.Zero;
        string folder = done.Folder;
        string context = string.Create(CultureInfo.InvariantCulture, $"job {total.TotalSeconds:F1} s, post-processing {processing.TotalSeconds:F1} s{NL}")
                         + $"{JobWatcher.Describe(done).Split(NL)[0]}{NL}"
                         + JourneyKit.Describe(log.Entries.Select(e => e.Entry).Where(e => e.Source is "PostProcess").TakeLast(12));
        Assert.True(done.Status == JobStatus.Completed, "The job did not complete: " + context);
        foreach (var (name, data) in real) Assert.True(JourneyKit.SameBytes(Path.Combine(folder, name), data), $"{name} is not whole under its real name: {context}");
        Assert.True(ReleaseKit.Leftovers(folder).Count == 0 && ReleaseKit.NumberedNames(folder).Count == 0, "Leftovers or copies: " + context);
        Assert.True(started is not null && processing < TestTiming.Limit(60_000), "Post-processing took too long: " + context);
    }

    /// <summary>
    /// 5,000 jobs of one name (NZB imports of one release, say), each in a folder of its own ('name', 'name (2)', ...):
    /// the last thousand are queued about as fast as the first thousand (no search through the queue or the numbers
    /// handed out before).
    /// </summary>
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Five_thousand_jobs_of_one_name_are_queued_in_linear_time_each_in_a_folder_of_its_own()
    {
        string root = Path.Combine(Path.GetTempPath(), "gleaner-same-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new AppSettings { DownloadFolder = Path.Combine(root, "Downloads") };
            using var log = new AppLog();
            var pools = new ServerPoolRegistry(log);
            var downloads = new DownloadManager(settings, pools, store: null, postProcessor: null, log);
            try
            {
                downloads.Start();
                static DownloadFile[] Files(int i) =>
                [
                    new DownloadFile
                    {
                        Subject = string.Create(CultureInfo.InvariantCulture, $"\"same-{i}.bin\" yEnc (1/1)"),
                        FileName = string.Create(CultureInfo.InvariantCulture, $"same-{i}.bin"),
                        Segments = [new DownloadSegment { Number = 1, Bytes = 1_000, MessageId = string.Create(CultureInfo.InvariantCulture, $"same.{i}@journey.test") }],
                    },
                ];
                for (int i = 0; i < 300; i++) downloads.Enqueue("Warm Up", Files(-1 - i)); // JIT and the first allocations
                var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var chunks = new List<TimeSpan>();
                var clock = Stopwatch.StartNew();
                for (int chunk = 0; chunk < 5; chunk++)
                {
                    var from = clock.Elapsed;
                    for (int k = 0; k < 1_000; k++) folders.Add(downloads.Enqueue("Same Name", Files(chunk * 1_000 + k)).Folder);
                    chunks.Add(clock.Elapsed - from);
                }
                string times = string.Join(", ", chunks.Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.TotalMilliseconds:F0} ms")));
                Assert.True(folders.Count == 5_000, $"{folders.Count} folders for 5,000 jobs.");
                Assert.Contains(Path.Combine(settings.DownloadFolder, "Same Name (5000)"), folders);
                Assert.True(chunks[4] < TestTiming.Limit(1_000) || chunks[4].Ticks < 4 * Math.Max(chunks[0].Ticks, TimeSpan.FromMilliseconds(50).Ticks),
                    "Queueing slows down as jobs of the name accumulate (each thousand): " + times);
                Assert.True(clock.Elapsed < TestTiming.Limit(20_000), "Queueing 5,000 jobs took too long: " + times);
            }
            finally
            {
                await downloads.DisposeAsync();
                await pools.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only a temp folder.
            }
        }
    }
}
