using System.Globalization;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// NZB import journeys: a watch-folder NZB that another program holds open while its job runs (so it cannot be
/// renamed), across a restart and dropped again on purpose; and an NZB from an indexer without an XML declaration whose
/// values mix raw CP949 bytes, UTF-8 and character references, imported and downloaded under the names it means.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class NzbImportJourneyTests
{
    // ---- The watch folder, an NZB that cannot be renamed, a restart, the NZB dropped again ----------------------------

    [Fact]
    public async Task Watch_folder_nzb_held_open_while_its_job_ran_is_not_imported_again_after_a_restart_but_is_when_dropped_again()
    {
        const string groupName = "alt.binaries.journey.watch";
        const string nzbName = "redrop.nzb";
        const string jobName = "redrop";
        const string fileName = "redrop.bin";
        byte[] data = RecoveryKit.RandomBytes(40_000, 211);
        var articles = RemovalKit.YEncArticles(fileName, data, 20_000, "redrop", "", DateTime.UtcNow.AddHours(-2));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(groupName, articles)]);
        await using var world = new E2eWorld(); // disposed first: its sessions close while the server still runs
        var paths = world.Paths();
        string watch = Path.Combine(world.Root, "watch");
        Directory.CreateDirectory(watch);
        string nzbPath = Path.Combine(watch, nzbName);
        byte[] nzb = NzbOf(groupName, $"\"{fileName}\" yEnc (1/{articles.Count})", articles);

        // First session: a viewer (or a scanner) opens the NZB right after the import, sharing read and write but not
        // delete, and keeps it open until the app has closed: the rename fails, the file is remembered.
        var (session, _) = world.StartDemoSession(demo, configure: s => s.NzbWatchFolder = watch);
        using var watcher = new JobWatcher(session.Downloads);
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

        DownloadJobSnapshot first;
        DateTime firstWrite;
        try
        {
            using var recorder = new LogRecorder(session.Log);
            session.Log.EntryAdded += Hold;
            try
            {
                firstWrite = DropInto(world, nzb, nzbPath);
                await recorder.WaitForAsync(e => e.Source == "Watch" && e.Message.Contains($"\"{nzbName}\" is remembered as imported", StringComparison.Ordinal),
                    "the NZB that could not be renamed to be remembered");
            }
            finally
            {
                session.Log.EntryAdded -= Hold;
            }
            Assert.True(holder is not null, "The NZB could not be held open after its import: " + holdFailure?.Message);
            Assert.True(recorder.Entries.Any(e => e.Source == "Watch" && e.Message.StartsWith($"Cannot rename \"{nzbName}\"", StringComparison.Ordinal)),
                "The rename did not fail while the NZB was held open:" + Environment.NewLine + JourneyKit.Describe(recorder.Entries));

            var queued = (await E2e.WaitForQueueAsync(session.Downloads, q => q.Any(j => j.Name == jobName), "the imported job")).Single(j => j.Name == jobName);
            first = await watcher.WaitAsync(queued.Id, session: session);
            Assert.True(first.Status == JobStatus.Completed && JourneyKit.SameBytes(Path.Combine(first.Folder, fileName), data),
                JobWatcher.Describe(first) + Environment.NewLine + JourneyKit.Listing(first.Folder) + Environment.NewLine + E2e.LogTail(session));
            Assert.True(File.Exists(nzbPath), "The NZB held open was renamed after all: " + JourneyKit.Listing(watch));
            await world.CloseSessionAsync(session);
        }
        finally
        {
            holder?.Dispose(); // the other program lets go once the app has closed
        }

        // Second session: the unchanged NZB is skipped (it was imported before); no second job.
        var restarted = world.OpenSession(paths);
        using var watcher2 = new JobWatcher(restarted.Downloads);
        using var recorder2 = new LogRecorder(restarted.Log);
        restarted.Start();
        await recorder2.WaitForAsync(e => e.Source == "Watch" && e.Message.Contains($"\"{nzbName}\" was imported before and could not be renamed", StringComparison.Ordinal),
            "the restarted watch folder to skip the remembered NZB");
        var afterRestart = restarted.Downloads.GetSnapshot();
        Assert.True(afterRestart.Count(j => j.Name == jobName) == 1,
            $"The remembered NZB was queued again at the restart: {string.Join(", ", afterRestart.Select(JobWatcher.Describe))}");
        Assert.Equal(first.Id, afterRestart.Single(j => j.Name == jobName).Id);

        // The user wants the file once more: deletes it and the NZB left behind, and drops the NZB again (a new copy, so a
        // new last-write time). Documented: an NZB whose downloads have all finished is imported again when dropped again.
        string output = Path.Combine(first.Folder, fileName);
        File.Delete(output);
        File.Delete(nzbPath);
        DateTime secondWrite = DropInto(world, nzb, nzbPath);
        Assert.NotEqual(firstWrite, secondWrite);
        try
        {
            await E2e.WaitForQueueAsync(restarted.Downloads, q => q.Count(j => j.Name == jobName) == 2, "the NZB dropped again to be imported",
                TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
        }
        var jobs = restarted.Downloads.GetSnapshot();
        var watchLog = recorder2.Entries.Where(e => e.Source == "Watch").ToList();
        Assert.True(jobs.Count(j => j.Name == jobName) == 2,
            $"The NZB dropped again into the watch folder was not imported within 15 s (the folder holds {JourneyKit.Listing(watch)}; "
            + $"the queue: {string.Join(", ", jobs.Select(j => j.Name + " " + j.Status))}). Watch log since the restart:"
            + Environment.NewLine + JourneyKit.Describe(watchLog));
        var again = jobs.Single(j => j.Name == jobName && j.Id != first.Id);
        var second = await watcher2.WaitAsync(again.Id, session: restarted);
        Assert.True(second.Status == JobStatus.Completed && JourneyKit.SameBytes(output, data),
            JobWatcher.Describe(second) + Environment.NewLine + JourneyKit.Listing(second.Folder) + Environment.NewLine + E2e.LogTail(restarted));
        await TestContent.WaitUntilAsync(() => File.Exists(nzbPath + ".imported") && !File.Exists(nzbPath),
            "the NZB dropped again to be renamed: " + JourneyKit.Listing(watch), 30_000);
    }

    // ---- NZB reference markers: raw CP949, UTF-8 and character references in one undeclared NZB ------------------------

    [Fact]
    public async Task Nzb_without_declaration_mixing_cp949_bytes_utf8_and_character_references_downloads_under_the_names_it_means()
    {
        const string groupName = "alt.binaries.journey.nzbrefs";
        const string title = "한국 영화 모음 ★";
        string[] names = ["한글 영화.mkv", "음악 모음.mp3", "갂é똠.txt", "café ★ 노트.txt"];
        byte[][] data = [RecoveryKit.RandomBytes(30_000, 221), RecoveryKit.RandomBytes(14_000, 222), RecoveryKit.RandomBytes(9_000, 223),
            RecoveryKit.RandomBytes(11_000, 224)];
        var cp949 = JourneyKit.Cp949;
        byte[] trail = cp949.GetBytes("갂");
        Assert.True(trail.Length == 2 && trail[1] is >= (byte)'A' and <= (byte)'Z', "The premise needs a CP949 character whose trail byte is an ASCII letter.");

        var posted = DateTime.UtcNow.AddHours(-2);
        var perFile = new List<List<DemoArticle>>();
        for (int i = 0; i < names.Length; i++)
        {
            // yEnc names as a Korean uploader's tool writes them: CP949 where the name fits, else UTF-8.
            perFile.Add(JourneyKit.FileArticles(names[i], data[i], i == 0 ? 16_000 : 64 * 1024, RemovalKit.Poster,
                string.Create(CultureInfo.InvariantCulture, $"ref{i}"), "", posted.AddMinutes(i), i < 2 ? cp949 : null));
        }
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(groupName, perFile.SelectMany(a => a))]);
        await using var world = new E2eWorld();

        static byte[] A(string text) => Encoding.ASCII.GetBytes(text);
        byte[] K(string text) => cp949.GetBytes(text);
        static byte[] U(string text) => Encoding.UTF8.GetBytes(text);
        byte[][] subjects =
        [
            Join(A("&quot;"), K("한글 영화"), A(".mkv&quot; yEnc (1/2)")),
            Join(A("&quot;&#xC74C;&#xC545;"), K(" 모음"), A(".mp3&quot; yEnc (1/1)")),
            Join(A("&quot;"), K("갂"), A("&#233;"), K("똠"), A(".txt&quot; yEnc (1/1)")),
            Join(A("&quot;"), U("café "), A("&#x2605;"), U(" 노트"), A(".txt&quot; yEnc (1/1)")),
        ];
        byte[] nzbTitle = Join(K("한국 "), A("&#xC601;&#xD654;"), K(" 모음 "), A("&#x2605;"));
        string nzbPath = Path.Combine(world.Root, "indexer.nzb");
        File.WriteAllBytes(nzbPath, RawNzb(groupName, nzbTitle, subjects.Zip(perFile).ToList()));

        var session = world.OpenSession(world.Paths("importer"));
        session.Settings.FallbackCharset = "euc-kr";
        E2eWorld.AddDemoServer(session, demo.Port, "Demo server", subscribe: false);
        session.ApplySettings();
        using var watcher = new JobWatcher(session.Downloads);
        session.Start();
        var job = session.ImportNzb(nzbPath);
        Assert.Equal(title, job.Name);
        Assert.Equal(names, job.Files.Select(f => f.FileName));

        var finished = await watcher.WaitAsync(job.Id, session: session);
        string listing = JourneyKit.Listing(finished.Folder);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.Equal(title, Path.GetFileName(Path.TrimEndingDirectorySeparator(finished.Folder)));
        Assert.Equal(names.Order(StringComparer.OrdinalIgnoreCase), JourneyKit.Entries(finished.Folder));
        for (int i = 0; i < names.Length; i++)
        {
            Assert.True(JourneyKit.SameBytes(Path.Combine(finished.Folder, names[i]), data[i]), $"{names[i]} differs from the original. Folder: {listing}");
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>A UTF-8 NZB (as Gleaner writes one) of a single file posted as <paramref name="articles"/>.</summary>
    private static byte[] NzbOf(string group, string subject, IReadOnlyList<DemoArticle> articles)
    {
        var document = new NzbDocument();
        var file = new NzbFile { Poster = RemovalKit.Poster, Subject = subject, Date = 1_780_000_000 };
        file.Groups.Add(group);
        for (int i = 0; i < articles.Count; i++) file.Segments.Add(new NzbSegment(i + 1, articles[i].Body.Length, articles[i].MessageId));
        document.Files.Add(file);
        using var stream = new MemoryStream();
        NzbSerializer.Write(document, stream);
        return stream.ToArray();
    }

    /// <summary>
    /// An NZB as some indexers write one: no XML declaration, values copied as raw bytes (subjects and the title given as
    /// bytes, entity and character references included).
    /// </summary>
    private static byte[] RawNzb(string group, byte[] title, IReadOnlyList<(byte[] Subject, List<DemoArticle> Articles)> files)
    {
        using var output = new MemoryStream();
        void Ascii(string text) => output.Write(Encoding.ASCII.GetBytes(text));
        Ascii("<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">\n<head><meta type=\"title\">");
        output.Write(title);
        Ascii("</meta></head>\n");
        foreach (var (subject, articles) in files)
        {
            Ascii("<file poster=\"journey@example.com (Journey)\" date=\"1780000000\" subject=\"");
            output.Write(subject);
            Ascii("\">\n<groups><group>" + group + "</group></groups>\n<segments>\n");
            for (int p = 0; p < articles.Count; p++)
            {
                Ascii(string.Create(CultureInfo.InvariantCulture, $"<segment bytes=\"{articles[p].Body.Length}\" number=\"{p + 1}\">{articles[p].MessageId}</segment>\n"));
            }
            Ascii("</segments>\n</file>\n");
        }
        Ascii("</nzb>\n");
        return output.ToArray();
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>Writes the NZB elsewhere and moves it into place in one step (as a browser finishing a download does); returns its last-write time.</summary>
    private static DateTime DropInto(E2eWorld world, byte[] nzb, string path)
    {
        string staging = Path.Combine(world.Root, "staging-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllBytes(staging, nzb);
        DateTime written = File.GetLastWriteTimeUtc(staging);
        File.Move(staging, path);
        return written;
    }
}
