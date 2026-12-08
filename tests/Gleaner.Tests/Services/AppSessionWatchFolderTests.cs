using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// The NZB watch folder of the session: an NZB dropped again or replaced under the same name, NZBs that cannot be
/// renamed, jobs that only the last save stores, NZBs whose files are queued already, and a watch folder that is the
/// download folder.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionWatchFolderTests
{
    private const string PosterA = "Poster A <a@example.com>";

    static AppSessionWatchFolderTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>
    /// An NZB dropped into the watch folder is imported, downloaded and renamed ".imported". When the downloaded file
    /// is deleted and the same NZB is dropped again to get it again, it is queued again, although the finished job is
    /// still listed in the queue (until Clear Finished).
    /// </summary>
    [Fact]
    public async Task An_nzb_dropped_again_after_its_job_finished_is_queued_again()
    {
        const string name = "alt.binaries.redrop";
        await using var env = new SessionTestEnv();
        byte[] data = Bytes(3_000, 77);
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("redrop.bin", data, 1, PosterA, "redrop"));
        var demo = env.StartServer(content);
        string watch = env.NewFolder("watch-redrop");
        string nzb = Path.Combine(env.Root, "redrop.nzb");
        WriteNzbOfFiles(nzb, name, ("redrop.bin", "redrop.part1@test"));

        var session = env.CreateSession(s => s.NzbWatchFolder = watch);
        SessionTestEnv.AddServer(session, demo.Port);
        session.Start();
        session.Downloads.Resume();

        // First drop: imported, downloaded, renamed.
        DropInto(env, nzb, watch, "redrop.nzb");
        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "redrop.nzb.imported")), "the first drop to be renamed");
        await WaitUntilAsync(() => session.Downloads.GetSnapshot() is [{ IsFinished: true }], "the first job to finish", 60_000);
        var first = Assert.Single(session.Downloads.GetSnapshot());
        Assert.Equal(JobStatus.Completed, first.Status);
        string output = Assert.Single(first.Files).OutputPath!;
        Assert.True(File.Exists(output), output);

        // The user deletes the file and drops the same NZB again to download it again.
        File.Delete(output);
        DropInto(env, nzb, watch, "redrop.nzb");
        await WaitUntilAsync(() => !File.Exists(Path.Combine(watch, "redrop.nzb")), "the second drop to be processed");

        var jobs = session.Downloads.GetSnapshot();
        string[] renamed = Directory.GetFiles(watch).Select(f => Path.GetFileName(f)).ToArray();
        string[] watchLog = session.Log.GetRecent().Where(e => e.Message.Contains("redrop.nzb", StringComparison.Ordinal))
            .Select(e => e.Message).ToArray();
        Assert.True(jobs.Count == 2,
            $"The NZB dropped again after its job had finished (and its file was deleted) was not queued: the queue holds {jobs.Count} "
            + $"job(s) ({string.Join(", ", jobs.Select(j => j.Name + " " + j.Status))}), the watch folder holds [{string.Join(", ", renamed)}], "
            + $"the log says: {string.Join(" | ", watchLog)}");
    }

    [Fact]
    public async Task A_watch_folder_nzb_whose_job_only_the_last_save_stores_is_renamed_when_the_app_closes()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch-close");
        await StoreQueueAsync(env);
        string nzb = Path.Combine(env.Root, "late.nzb");
        WriteNzb(nzb, "late.bin", "late.part1@watch.test");

        // A backup program holds the stored queue while the app starts: nothing can be saved.
        FileStream? blocker = new FileStream(env.Paths.QueueFile, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var session = StartWatching(env, watch);
            File.Move(nzb, Path.Combine(watch, "late.nzb"));
            await WaitUntilAsync(() => Logged(session, "\"late.nzb\" stays in the watch folder"), "the NZB to wait for a save");

            // The backup is done, and the app closes before the stored queue is read again: its last save stores the job.
            await blocker.DisposeAsync();
            blocker = null;
            await env.CloseSessionAsync(session);
        }
        finally
        {
            blocker?.Dispose();
        }

        Assert.True(File.Exists(Path.Combine(watch, "late.nzb.imported")), Listing(watch));
        Assert.False(File.Exists(Path.Combine(watch, "late.nzb")), Listing(watch));
        var stored = new QueueStore(env.Paths).Load();
        Assert.Single(stored, j => j.Name == "late");
        Assert.Single(stored, j => j.Name == "earlier");
    }

    [Fact]
    public async Task A_watch_folder_nzb_keeps_its_name_when_the_last_save_cannot_store_its_job_either()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch-unsaved");
        await StoreQueueAsync(env);
        string nzb = Path.Combine(env.Root, "late.nzb");
        WriteNzb(nzb, "late.bin", "late.part1@watch.test");

        using (new FileStream(env.Paths.QueueFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var session = StartWatching(env, watch);
            File.Move(nzb, Path.Combine(watch, "late.nzb"));
            await WaitUntilAsync(() => Logged(session, "\"late.nzb\" stays in the watch folder"), "the NZB to wait for a save");
            await env.CloseSessionAsync(session); // the stored queue is still held
        }

        Assert.True(File.Exists(Path.Combine(watch, "late.nzb")), Listing(watch));
        Assert.DoesNotContain(new QueueStore(env.Paths).Load(), j => j.Name == "late");

        // Its job was not stored: the next start imports it again.
        var restarted = StartWatching(env, watch);
        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "late.nzb.imported")), "the NZB to be imported again: " + Listing(watch));
        Assert.Single(restarted.Downloads.GetSnapshot(), j => j.Name == "late");
        Assert.Single(restarted.Downloads.GetSnapshot(), j => j.Name == "earlier");
    }

    /// <summary>
    /// An NZB in the watch folder whose files are all in the queue already (imported before, its job stored, but the file
    /// kept its name) is renamed without being queued a second time; one with another file is imported as usual.
    /// </summary>
    [Fact]
    public async Task A_watch_folder_nzb_whose_files_are_all_queued_already_is_renamed_without_queueing_them_again()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch-queued");
        string original = Path.Combine(env.Root, "release.nzb");
        WriteNzbOfIds(original, "dup1", "dup2");
        var session = env.CreateSession(s => s.NzbWatchFolder = watch);
        session.Start();
        session.Downloads.Pause();
        session.ImportNzb(original);

        File.Copy(original, Path.Combine(env.Root, "release.copy"));
        File.Move(Path.Combine(env.Root, "release.copy"), Path.Combine(watch, "release.nzb"));
        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "release.nzb.imported")), "the NZB to be renamed");

        Assert.Single(session.Downloads.GetSnapshot());
        Assert.Contains(session.Log.GetRecent(),
            e => e.Message.Contains("The downloads of \"release.nzb\" are in the queue already", StringComparison.Ordinal));

        string more = Path.Combine(env.Root, "more.nzb");
        WriteNzbOfIds(more, "dup1", "dup2", "extra3");
        File.Move(more, Path.Combine(watch, "more.nzb"));
        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "more.nzb.imported")), "the second NZB to be renamed");
        Assert.Equal(2, session.Downloads.GetSnapshot().Count);
    }

    /// <summary>
    /// The watch folder setting names the download folder (in other letter case, with a trailing separator): it is not
    /// watched, a warning says why, and an NZB lying there keeps its name. Once the downloads go to another folder, the
    /// folder is watched and the NZB is imported.
    /// </summary>
    [Fact]
    public async Task A_watch_folder_that_is_the_download_folder_is_not_watched_until_the_downloads_go_elsewhere()
    {
        await using var env = new SessionTestEnv();
        Directory.CreateDirectory(env.DownloadFolder);
        string nzb = Path.Combine(env.DownloadFolder, "saved.nzb");
        WriteNzb(nzb, "saved.bin", "saved.part1@watch.test", "Poster <poster@example.com>");
        var session = env.CreateSession(s => s.NzbWatchFolder = env.DownloadFolder.ToUpperInvariant() + Path.DirectorySeparatorChar);
        session.Start();

        Assert.True(Logged(session, "is the download folder, so it is not watched"), LogText(session));
        Assert.False(Logged(session, "Watching \""), LogText(session));
        Assert.True(File.Exists(nzb), LogText(session));
        Assert.Empty(session.Downloads.GetSnapshot());

        session.Settings.DownloadFolder = env.NewFolder("elsewhere");
        session.ApplySettings();
        Assert.True(Logged(session, "Watching \""), LogText(session));
        await WaitUntilAsync(() => File.Exists(nzb + ".imported"), "the NZB to be imported once the folder is watched: " + LogText(session));
        Assert.Single(session.Downloads.GetSnapshot());
    }

    /// <summary>
    /// An NZB in the watch folder is imported but cannot be renamed (here every ".imported" name is taken; on a share
    /// without rename rights, or held by a scanner, it is the same): it is remembered by path, size and time, so that
    /// it is not imported again while it is unchanged. Another NZB that replaces it under the same name (indexers and
    /// scripts often use one name such as "download.nzb") is imported in the same session.
    /// </summary>
    [Fact]
    public async Task A_new_nzb_under_the_name_of_an_imported_one_that_could_not_be_renamed_is_imported()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch-claimed");
        string target = Path.Combine(watch, "download.nzb");
        File.WriteAllText(target + ".imported", "taken");
        for (int i = 1; i < 1000; i++) File.WriteAllText(string.Create(CultureInfo.InvariantCulture, $"{target}.{i}.imported"), "taken");

        var session = env.CreateSession(s => s.NzbWatchFolder = watch);
        session.Downloads.Tuning.DiskCheckInterval = TimeSpan.FromHours(1);
        session.Start();

        DropNzb(env, target, "first.bin", "first.part1@watch.test");
        await WaitUntilAsync(() => Logged(session, "\"download.nzb\" is remembered as imported"), "the first NZB to be remembered: " + LogText(session));
        Assert.Single(session.Downloads.GetSnapshot());

        // Another NZB of the same name takes its place.
        File.Delete(target);
        DropNzb(env, target, "second.bin", "second.part1@watch.test");
        try
        {
            await WaitUntilAsync(() => session.Downloads.GetSnapshot().Count == 2, "the second NZB to be imported", 15_000);
        }
        catch (TimeoutException)
        {
        }

        var jobs = session.Downloads.GetSnapshot();
        Assert.True(jobs.Count == 2,
            $"The NZB that replaced the remembered one was not imported within 15 s: the queue holds {jobs.Count} job(s) "
            + $"({string.Join(", ", jobs.Select(j => j.Name + ": " + string.Join("/", j.Files.Select(f => f.FileName))))}). {LogText(session)}");
    }

    [Fact]
    public async Task A_remembered_nzb_that_shows_up_again_unchanged_is_skipped_and_another_nzb_under_its_name_is_imported()
    {
        string root = Path.Combine(Path.GetTempPath(), "gleaner-watch-folder-tests-" + Guid.NewGuid().ToString("N"));
        string watch = Path.Combine(root, "watch");
        Directory.CreateDirectory(watch);
        string nzb = Path.Combine(watch, "download.nzb");
        // Every name the imported file could be renamed to is taken.
        File.WriteAllText(nzb + ".imported", "taken");
        for (int i = 1; i < 1000; i++) File.WriteAllText(string.Create(CultureInfo.InvariantCulture, $"{nzb}.{i}.imported"), "taken");
        var imported = new List<string>();
        var log = new MessageLog();
        var folder = new NzbWatchFolder(watch, path =>
        {
            lock (imported) imported.Add(File.ReadAllText(path));
            return "download";
        }, () => Task.FromResult(true), Path.Combine(root, "watch-imported.json"), log);
        try
        {
            folder.Start();
            Drop(root, nzb, "<nzb>first</nzb>");
            // Its claim goes right after the log line; an event for the path that comes while it is held is ignored.
            await WaitUntilAsync(() => log.Count("is remembered as imported") == 1 && !folder.IsClaimed(nzb),
                "the first NZB to be remembered and its claim to go");

            // The same file moved out of the folder and back, unchanged.
            string aside = Path.Combine(root, "aside.nzb");
            File.Move(nzb, aside);
            File.Move(aside, nzb);
            await WaitUntilAsync(() => log.Count("was imported before") >= 1 && !folder.IsClaimed(nzb),
                "the unchanged NZB to be skipped and its claim to go");

            // Another NZB under the same name.
            File.Delete(nzb);
            Drop(root, nzb, "<nzb>second, longer</nzb>");
            await WaitUntilAsync(() => log.Count("is remembered as imported") == 2, "the other NZB to be imported and remembered");

            lock (imported) Assert.Equal(["<nzb>first</nzb>", "<nzb>second, longer</nzb>"], imported);
        }
        finally
        {
            folder.Dispose();
            DeleteRoot(root);
        }
    }

    /// <summary>
    /// A watch folder whose files cannot be renamed (no rename rights on a share): every imported NZB is remembered in
    /// watch-imported.json, so that the next start does not import it again, also when there are more than 500 of them.
    /// </summary>
    [Fact]
    public async Task Nzb_files_that_could_not_be_renamed_are_not_imported_again_at_the_next_start_when_there_are_more_than_500()
    {
        const int files = 510;
        string root = Path.Combine(Path.GetTempPath(), "gleaner-watch-folder-tests-" + Guid.NewGuid().ToString("N"));
        string watch = Path.Combine(root, "watch");
        string ledger = Path.Combine(root, "watch-imported.json");
        Directory.CreateDirectory(watch);
        var held = new List<FileStream>();
        try
        {
            for (int i = 0; i < files; i++)
            {
                File.WriteAllText(Path.Combine(watch, string.Create(CultureInfo.InvariantCulture, $"release{i:D3}.nzb")), "<nzb/>");
            }

            // First start: each file is imported and then held open without delete sharing, so it cannot be renamed.
            var firstLog = new MessageLog();
            int firstImports = 0;
            var first = new NzbWatchFolder(watch, path =>
            {
                lock (held) held.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                Interlocked.Increment(ref firstImports);
                return Path.GetFileNameWithoutExtension(path);
            }, () => Task.FromResult(true), ledger, firstLog);
            first.Start();
            await WaitUntilAsync(() => firstLog.Count("is remembered as imported") + firstLog.Count("Cannot remember") >= files,
                "the first start to remember every file", 60_000);
            first.Dispose();
            lock (held)
            {
                foreach (var stream in held) stream.Dispose();
                held.Clear();
            }
            Assert.Equal(files, firstImports);

            // Second start with the same files, unchanged.
            var secondLog = new MessageLog();
            int secondImports = 0;
            var second = new NzbWatchFolder(watch, path =>
            {
                Interlocked.Increment(ref secondImports);
                return Path.GetFileNameWithoutExtension(path);
            }, () => Task.FromResult(true), ledger, secondLog);
            second.Start();
            await WaitUntilAsync(() => secondLog.Count("was imported before") + Volatile.Read(ref secondImports) >= files,
                "the second start to handle every file", 60_000);
            second.Dispose();

            Assert.True(secondImports == 0,
                $"{secondImports} of the {files} NZB files imported at the first start (none could be renamed, each was logged "
                + $"as remembered) were imported again at the second start");
        }
        finally
        {
            lock (held)
            {
                foreach (var stream in held) stream.Dispose();
            }
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>Copies <paramref name="source"/> into the watch folder as <paramref name="fileName"/> in one step (a rename).</summary>
    private static void DropInto(SessionTestEnv env, string source, string watch, string fileName)
    {
        string staging = Path.Combine(env.Root, "staging-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.Copy(source, staging);
        File.Move(staging, Path.Combine(watch, fileName));
    }

    /// <summary>An NZB of one single-segment file posted by <paramref name="poster"/>.</summary>
    private static void WriteNzb(string path, string fileName, string messageId, string poster = PosterA)
    {
        var file = new NzbFile
        {
            Poster = poster,
            Subject = string.Create(CultureInfo.InvariantCulture, $"\"{fileName}\" yEnc (1/1)"),
            Date = 1_700_000_000,
        };
        file.Groups.Add("alt.binaries.test");
        file.Segments.Add(new NzbSegment(1, 4_000, messageId));
        var document = new NzbDocument();
        document.Files.Add(file);
        NzbSerializer.Save(document, path);
    }

    /// <summary>An NZB of single-segment files (name, message-id of the segment).</summary>
    private static void WriteNzbOfFiles(string path, string group, params (string FileName, string MessageId)[] files)
    {
        var document = new NzbDocument();
        foreach (var (fileName, messageId) in files)
        {
            var file = new NzbFile
            {
                Poster = PosterA,
                Subject = string.Create(CultureInfo.InvariantCulture, $"\"{fileName}\" yEnc (1/1)"),
                Date = 1_700_000_000,
            };
            file.Groups.Add(group);
            file.Segments.Add(new NzbSegment(1, 4_000, messageId));
            document.Files.Add(file);
        }
        NzbSerializer.Save(document, path);
    }

    /// <summary>An NZB of single-segment files "{id}.bin" with the message-ids "{id}@watch.test".</summary>
    private static void WriteNzbOfIds(string path, params string[] ids)
    {
        var document = new NzbDocument();
        foreach (string id in ids)
        {
            var file = new NzbFile { Poster = "Poster <p@example.com>", Subject = $"\"{id}.bin\" yEnc (1/1)", Date = 1_700_000_000 };
            file.Groups.Add("alt.binaries.test");
            file.Segments.Add(new NzbSegment(1, 1000, id + "@watch.test"));
            document.Files.Add(file);
        }
        NzbSerializer.Save(document, path);
    }

    /// <summary>Writes an NZB of one single-segment file elsewhere and moves it to <paramref name="path"/> in one step.</summary>
    private static void DropNzb(SessionTestEnv env, string path, string fileName, string messageId)
    {
        var file = new Gleaner.Core.Nzb.NzbFile
        {
            Poster = "Poster A <a@example.com>",
            Subject = string.Create(CultureInfo.InvariantCulture, $"\"{fileName}\" yEnc (1/1)"),
            Date = 1_700_000_000,
        };
        file.Groups.Add("alt.binaries.test");
        file.Segments.Add(new Gleaner.Core.Nzb.NzbSegment(1, 4_000, messageId));
        var document = new Gleaner.Core.Nzb.NzbDocument();
        document.Files.Add(file);
        string staging = Path.Combine(env.Root, "staging-" + Guid.NewGuid().ToString("N") + ".nzb");
        Gleaner.Core.Nzb.NzbSerializer.Save(document, staging);
        File.Move(staging, path);
    }

    /// <summary>Writes <paramref name="text"/> outside the watch folder and moves it to <paramref name="path"/> in one step.</summary>
    private static void Drop(string root, string path, string text)
    {
        string staging = Path.Combine(root, "staging-" + Guid.NewGuid().ToString("N") + ".nzb");
        File.WriteAllText(staging, text);
        File.Move(staging, path);
    }

    private static void DeleteRoot(string root)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>A first session that leaves a stored queue with one paused job, "earlier".</summary>
    private static async Task StoreQueueAsync(SessionTestEnv env)
    {
        string nzb = Path.Combine(env.Root, "earlier.nzb");
        WriteNzb(nzb, "earlier.bin", "earlier.part1@watch.test");
        var first = env.CreateSession();
        first.Start();
        first.ImportNzb(nzb, paused: true);
        await env.CloseSessionAsync(first);
        Assert.True(File.Exists(env.Paths.QueueFile), "The first session stored no queue.");
    }

    /// <summary>A started session watching <paramref name="watch"/> that does not read a blocked stored queue again.</summary>
    private static AppSession StartWatching(SessionTestEnv env, string watch)
    {
        var session = env.CreateSession(s => s.NzbWatchFolder = watch);
        session.Downloads.Tuning.DiskCheckInterval = TimeSpan.FromHours(1);
        session.Start();
        return session;
    }

    private static bool Logged(AppSession session, string text) =>
        session.Log.GetRecent().Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    private static string LogText(AppSession session) => "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));

    private static string Listing(string folder) => "Folder: " + string.Join(", ", Directory.GetFiles(folder).Select(Path.GetFileName));
}
