using System.Globalization;
using System.Security;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Watch-folder journeys: the watch folder while the stored queue cannot be read (and so not saved) for a while, across
/// a restart; an NZB without an XML declaration that mixes CP949 and UTF-8 values, dropped into the watch folder under
/// a CP949 fallback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class WatchFolderJourneyTests
{
    // ---- The watch folder while the queue cannot be saved ----------------------------------------------------------------

    [Fact]
    public async Task Watch_folder_import_while_the_stored_queue_cannot_be_read_keeps_its_name_until_a_save_works_and_is_never_imported_twice()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        string watch = Path.Combine(world.Root, "watch");
        Directory.CreateDirectory(watch);

        // A first session leaves a stored queue (a finished download); NZB files of two other posts are made.
        var (first, firstServer) = world.StartDemoSession(demo);
        var binaries = await E2eWorld.OpenAndFetchAsync(first, firstServer, DemoContent.BinariesGroup);
        DownloadJob earlier;
        using (var watcher = new JobWatcher(first.Downloads))
        {
            earlier = Assert.Single(first.QueueDownload(binaries, [E2e.File(binaries, DemoOriginals.SunsetNames[0])]));
            Assert.Equal(JobStatus.Completed, (await watcher.WaitAsync(earlier.Id, session: first)).Status);
        }
        byte[] NzbOf(string fileName)
        {
            string path = Path.Combine(world.Root, fileName + ".nzb");
            first.ExportNzb(binaries, [E2e.File(binaries, fileName)], path);
            return File.ReadAllBytes(path);
        }
        byte[] laterNzb = NzbOf(DemoOriginals.SunsetNames[1]);
        byte[] probeNzb = NzbOf(DemoOriginals.SunsetNames[2]);
        await world.CloseSessionAsync(first);
        Assert.True(File.Exists(paths.QueueFile), "The first session stored no queue.");

        // A backup program holds queue.json while the app starts: the stored queue cannot be read, so nothing is saved.
        string laterPath = Path.Combine(watch, "later.nzb");
        string importedPath = laterPath + ".imported";
        FileStream? blocker = new FileStream(paths.QueueFile, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var session = world.OpenSession(paths);
            session.Settings.NzbWatchFolder = watch;
            session.ApplySettings();
            session.Downloads.Tuning.DiskCheckInterval = TimeSpan.FromMilliseconds(200); // the stored queue is read again that often
            using var recorder = new LogRecorder(session.Log);
            using var watcher = new JobWatcher(session.Downloads);
            session.Start();

            File.WriteAllBytes(laterPath, laterNzb);
            await recorder.WaitForAsync(e => e.Source == "Watch" && e.Message.Contains("\"later.nzb\" stays in the watch folder", StringComparison.Ordinal),
                "the watch folder to wait for a save");
            Assert.True(File.Exists(laterPath) && !File.Exists(importedPath), "The NZB was renamed before its job was stored: " + JourneyKit.Listing(watch));
            Assert.Single(session.Downloads.GetSnapshot(), j => j.Name == "later");

            // A few seconds later the backup is done.
            await blocker.DisposeAsync();
            blocker = null;
            await recorder.WaitForAsync(e => e.Source == "Watch" && e.Message.Contains("\"later.nzb\" is renamed now", StringComparison.Ordinal),
                "the NZB to be renamed once a save worked");
            await TestContent.WaitUntilAsync(() => File.Exists(importedPath), "later.nzb to be renamed: " + JourneyKit.Listing(watch), 30_000);
            Assert.False(File.Exists(laterPath));
            var stored = new QueueStore(paths).Load();
            Assert.Single(stored, j => j.Name == "later");
            Assert.Contains(stored, j => j.Id == earlier.Id);

            var queue = session.Downloads.GetSnapshot();
            var later = Assert.Single(queue, j => j.Name == "later");
            Assert.Contains(queue, j => j.Id == earlier.Id);
            await watcher.WaitAsync(later.Id, session: session);
            var imports = recorder.Entries.Where(e => e.Source == "Watch" && e.Message.Contains("\"later.nzb\"", StringComparison.Ordinal)
                                                       && (e.Message.StartsWith("Imported ", StringComparison.Ordinal)
                                                           || e.Message.Contains("in the queue already", StringComparison.Ordinal))).ToList();
            Assert.True(imports.Count == 1 && imports[0].Message.StartsWith("Imported ", StringComparison.Ordinal),
                "later.nzb was handled more than once:" + Environment.NewLine + JourneyKit.Describe(imports));
            await world.CloseSessionAsync(session);

            // After a restart it is not imported again; the folder is still watched.
            var restarted = world.OpenSession(paths);
            using var recorder2 = new LogRecorder(restarted.Log);
            using var watcher2 = new JobWatcher(restarted.Downloads);
            restarted.Start();
            File.WriteAllBytes(Path.Combine(watch, "probe.nzb"), probeNzb);
            var probe = (await E2e.WaitForQueueAsync(restarted.Downloads, q => q.Any(j => j.Name == "probe"), "the import after the restart"))
                .Single(j => j.Name == "probe");
            await watcher2.WaitAsync(probe.Id, session: restarted);
            await TestContent.WaitUntilAsync(() => File.Exists(Path.Combine(watch, "probe.nzb.imported")), "probe.nzb to be renamed", 30_000);
            var jobs = restarted.Downloads.GetSnapshot();
            Assert.Single(jobs, j => j.Name == "later");
            Assert.Single(jobs, j => j.Name == "probe");
            Assert.Contains(jobs, j => j.Id == earlier.Id);
            Assert.DoesNotContain(recorder2.Entries, e => e.Message.Contains("\"later.nzb", StringComparison.Ordinal));
            Assert.Equal(new[] { "later.nzb.imported", "probe.nzb.imported" }, JourneyKit.Entries(watch));
        }
        finally
        {
            if (blocker is not null) await blocker.DisposeAsync();
        }
    }

    // ---- An NZB mixing CP949 and UTF-8 without an XML declaration -------------------------------------------------

    [Fact]
    public async Task Nzb_without_an_xml_declaration_mixing_cp949_and_utf8_values_imports_from_the_watch_folder_with_the_hangul_names_right_on_disk()
    {
        const string groupName = "alt.binaries.journey.korean";
        string[] names = ["한글 사진 01.bmp", "노을 사진 02.bmp"];
        byte[][] data = [DemoOriginals.Data(DemoOriginals.SunsetNames[0]), DemoOriginals.Data(DemoOriginals.SunsetNames[1])];
        var posted = DateTime.UtcNow.AddHours(-3);
        // The first file as an uploader on Korean Windows posts it (yEnc name in CP949), the second in UTF-8.
        var first = JourneyKit.FileArticles(names[0], data[0], (data[0].Length + 1) / 2, DemoBinariesGroup.KoreanPoster, "korean1",
            "[1/2] - 한글 모음 - ", posted, JourneyKit.Cp949);
        var second = JourneyKit.FileArticles(names[1], data[1], data[1].Length, DemoBinariesGroup.KoreanPoster, "korean2",
            "[2/2] - 한글 모음 - ", posted.AddMinutes(1), Encoding.UTF8);
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(groupName, [.. first, .. second])]);
        await using var world = new E2eWorld(); // disposed first: its sessions close while the server still runs
        string watch = Path.Combine(world.Root, "watch");
        Directory.CreateDirectory(watch);

        // No XML declaration: the title and the first file's values are CP949 bytes, the second file's UTF-8.
        byte[] nzb = MixedNzb(groupName, JourneyKit.Cp949.GetBytes("한글 모음"),
        [
            (JourneyKit.Cp949, first, posted),
            (Encoding.UTF8, second, posted.AddMinutes(1)),
        ]);
        Assert.False(IsValidUtf8(nzb), "The NZB must not be valid UTF-8 as a whole.");

        var session = world.OpenSession(world.Paths());
        session.Settings.FallbackCharset = "euc-kr";
        E2eWorld.AddDemoServer(session, demo.Port, "Demo server", subscribe: false);
        session.Settings.NzbWatchFolder = watch;
        session.ApplySettings();
        using var watcher = new JobWatcher(session.Downloads);
        session.Start();
        File.WriteAllBytes(Path.Combine(watch, "mixed.nzb"), nzb);

        var queue = await E2e.WaitForQueueAsync(session.Downloads, q => q.Count > 0, "the import of mixed.nzb");
        var job = Assert.Single(queue);
        Assert.Equal("한글 모음", job.Name);
        Assert.Equal(names, job.Files.Select(f => f.FileName));
        var finished = await watcher.WaitAsync(job.Id, session: session);

        string listing = JourneyKit.Listing(finished.Folder);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(session));
        Assert.Equal("한글 모음", Path.GetFileName(Path.TrimEndingDirectorySeparator(finished.Folder)));
        Assert.Equal(names.Order(StringComparer.OrdinalIgnoreCase), JourneyKit.Entries(finished.Folder));
        for (int i = 0; i < names.Length; i++)
        {
            Assert.True(JourneyKit.SameBytes(Path.Combine(finished.Folder, names[i]), data[i]), $"{names[i]} differs from the original. Folder: {listing}");
        }
        await TestContent.WaitUntilAsync(() => File.Exists(Path.Combine(watch, "mixed.nzb.imported")), "mixed.nzb to be renamed", 30_000);
    }

    /// <summary>
    /// An NZB without an XML declaration whose text values (title, each file's subject and poster) are written in the
    /// given charsets as raw bytes; the markup is ASCII.
    /// </summary>
    private static byte[] MixedNzb(string groupName, byte[] title, IReadOnlyList<(Encoding Charset, List<DemoArticle> Articles, DateTime Posted)> files)
    {
        var output = new List<byte>();
        void Ascii(string text) => output.AddRange(Encoding.ASCII.GetBytes(text));
        void Text(Encoding charset, string text) => output.AddRange(charset.GetBytes(SecurityElement.Escape(text)));

        Ascii("<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">\r\n <head>\r\n  <meta type=\"title\">");
        output.AddRange(title);
        Ascii("</meta>\r\n </head>\r\n");
        foreach (var (charset, articles, posted) in files)
        {
            string subject = articles[0].Subject[..articles[0].Subject.LastIndexOf(" (", StringComparison.Ordinal)]
                             + string.Create(CultureInfo.InvariantCulture, $" (1/{articles.Count})");
            Ascii(" <file poster=\"");
            Text(charset, articles[0].From);
            Ascii(string.Create(CultureInfo.InvariantCulture, $"\" date=\"{new DateTimeOffset(posted).ToUnixTimeSeconds()}\" subject=\""));
            Text(charset, subject);
            Ascii("\">\r\n  <groups><group>" + groupName + "</group></groups>\r\n  <segments>\r\n");
            for (int p = 0; p < articles.Count; p++)
            {
                Ascii(string.Create(CultureInfo.InvariantCulture,
                    $"   <segment bytes=\"{articles[p].Body.Length}\" number=\"{p + 1}\">{articles[p].MessageId}</segment>\r\n"));
            }
            Ascii("  </segments>\r\n </file>\r\n");
        }
        Ascii("</nzb>\r\n");
        return output.ToArray();
    }

    private static bool IsValidUtf8(byte[] bytes)
    {
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
