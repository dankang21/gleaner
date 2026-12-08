using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// End-to-end NZB journeys: the watch folder (slow writers, .nzb.gz, a restart, files that cannot be renamed) and an
/// exported NZB of a set with Korean file names imported into a fresh data folder under a CP949 fallback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class JourneyImportTests
{
    // ---- The watch folder ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Watch_folder_imports_slowly_written_nzb_files_once_across_a_restart_and_remembers_the_one_it_cannot_rename()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        string watch = Path.Combine(world.Root, "watch");
        Directory.CreateDirectory(watch);

        // NZB files of small posts, exported by a session that read the group.
        var (exporter, exportServer) = world.StartDemoSession(demo, "exporter");
        var binaries = await E2eWorld.OpenAndFetchAsync(exporter, exportServer, DemoContent.BinariesGroup);
        byte[] NzbOf(string fileName)
        {
            string path = Path.Combine(world.Root, fileName + ".nzb");
            exporter.ExportNzb(binaries, [E2e.File(binaries, fileName)], path);
            return File.ReadAllBytes(path);
        }
        var sunsets = DemoOriginals.SunsetNames;
        byte[] plain = NzbOf(sunsets[0]);
        byte[] gzipped = Gzip(NzbOf(sunsets[1]));
        byte[] unrenamable = NzbOf(sunsets[2]);
        byte[] readOnly = NzbOf(sunsets[3]);
        byte[] later = NzbOf(DemoAssets.OldSchoolName);
        await world.CloseSessionAsync(exporter);

        // An NZB the watcher may read but not rename (no delete right on it or in the folder), like one on a share.
        string lockedPath = Path.Combine(watch, "watch-c.nzb");
        File.WriteAllBytes(lockedPath, unrenamable);
        var user = WindowsIdentity.GetCurrent().User!;
        var fileRule = new FileSystemAccessRule(user, FileSystemRights.Delete, AccessControlType.Deny);
        var folderRule = new FileSystemAccessRule(user, FileSystemRights.DeleteSubdirectoriesAndFiles, InheritanceFlags.None,
            PropagationFlags.None, AccessControlType.Deny);
        AddRule(new FileInfo(lockedPath), fileRule);
        AddRule(new DirectoryInfo(watch), folderRule);
        try
        {
            var (session, _) = world.StartDemoSession(demo, configure: s => s.NzbWatchFolder = watch);
            using var watcher = new JobWatcher(session.Downloads);

            // A downloader writes one NZB slowly, another a gzip-compressed one; a third arrives read-only.
            await Task.WhenAll(WriteSlowlyAsync(Path.Combine(watch, "watch-a.nzb"), plain),
                WriteSlowlyAsync(Path.Combine(watch, "watch-b.nzb.gz"), gzipped));
            string readOnlyPath = Path.Combine(watch, "watch-d.nzb");
            File.WriteAllBytes(readOnlyPath, readOnly);
            File.SetAttributes(readOnlyPath, FileAttributes.ReadOnly);

            string[] names = ["watch-a", "watch-b", "watch-c", "watch-d"];
            var queue = await E2e.WaitForQueueAsync(session.Downloads, q => names.All(n => q.Any(j => j.Name == n)), "the four imports");
            string ledger = Path.Combine(paths.DataDir, "watch-imported.json");
            await TestContent.WaitUntilAsync(() => File.Exists(Path.Combine(watch, "watch-a.nzb.imported"))
                                                   && File.Exists(Path.Combine(watch, "watch-b.nzb.gz.imported"))
                                                   && File.Exists(Path.Combine(watch, "watch-d.nzb.imported"))
                                                   && File.Exists(ledger),
                "the imported files to be renamed or remembered: " + JourneyKit.Listing(watch), 30_000);
            foreach (var job in queue.Where(j => names.Contains(j.Name))) await watcher.WaitAsync(job.Id, session: session);
            AssertImportedOnce(session, names);
            Assert.Equal(new[] { "watch-a.nzb.imported", "watch-b.nzb.gz.imported", "watch-c.nzb", "watch-d.nzb.imported" }, JourneyKit.Entries(watch));
            Assert.Contains("watch-c.nzb", File.ReadAllText(ledger), StringComparison.OrdinalIgnoreCase);

            // A restart: nothing is imported again, the file that kept its name included; the folder is still watched.
            await world.CloseSessionAsync(session);
            var restarted = world.OpenSession(paths);
            using var watcher2 = new JobWatcher(restarted.Downloads);
            restarted.Start();
            await WriteSlowlyAsync(Path.Combine(watch, "watch-e.nzb"), later);
            var e = (await E2e.WaitForQueueAsync(restarted.Downloads, q => q.Any(j => j.Name == "watch-e"), "the import after the restart"))
                .Single(j => j.Name == "watch-e");
            await watcher2.WaitAsync(e.Id, session: restarted);
            await TestContent.WaitUntilAsync(() => File.Exists(Path.Combine(watch, "watch-e.nzb.imported")), "watch-e.nzb to be renamed", 30_000);
            await TestContent.WaitUntilAsync(() => restarted.Log.GetRecent().Any(l => l.Message.Contains("\"watch-c.nzb\" was imported before", StringComparison.Ordinal)),
                "the watch folder to skip watch-c.nzb", 30_000);
            AssertImportedOnce(restarted, [.. names, "watch-e"]);
        }
        finally
        {
            RemoveRule(new DirectoryInfo(watch), folderRule);
            RemoveRule(new FileInfo(lockedPath), fileRule);
            foreach (string file in Directory.GetFiles(watch)) File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    /// <summary>One job per name in the queue, and one import line per file in the log.</summary>
    private static void AssertImportedOnce(AppSession session, IReadOnlyList<string> names)
    {
        var jobs = session.Downloads.GetSnapshot();
        var imports = session.Log.GetRecent().Where(l => l.Message.StartsWith("Imported \"watch-", StringComparison.Ordinal)
                                                          && l.Message.Contains("from the watch folder", StringComparison.Ordinal)).ToList();
        foreach (string name in names)
        {
            int count = jobs.Count(j => j.Name == name);
            Assert.True(count == 1, $"{name} is in the queue {count} times: {string.Join(", ", jobs.Select(j => j.Name))}");
        }
        var perFile = imports.GroupBy(l => l.Message.Split('"')[1]).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.True(perFile.Count == 0, "Imported more than once: " + string.Join(", ", perFile) + Environment.NewLine + JourneyKit.Describe(imports));
    }

    /// <summary>Writes the first half, pauses (the handle stays open, like a browser still downloading), writes the rest.</summary>
    private static async Task WriteSlowlyAsync(string path, byte[] data)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        int half = data.Length / 2;
        await stream.WriteAsync(data.AsMemory(0, half));
        await stream.FlushAsync();
        await Task.Delay(700); // the writer is slow: the watcher sees a half-written file meanwhile
        await stream.WriteAsync(data.AsMemory(half));
    }

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(data);
        return output.ToArray();
    }

    private static void AddRule(FileInfo file, FileSystemAccessRule rule)
    {
        var acl = file.GetAccessControl();
        acl.AddAccessRule(rule);
        file.SetAccessControl(acl);
    }

    private static void AddRule(DirectoryInfo folder, FileSystemAccessRule rule)
    {
        var acl = folder.GetAccessControl();
        acl.AddAccessRule(rule);
        folder.SetAccessControl(acl);
    }

    private static void RemoveRule(FileInfo file, FileSystemAccessRule rule)
    {
        if (!file.Exists) return;
        var acl = file.GetAccessControl();
        acl.RemoveAccessRule(rule);
        file.SetAccessControl(acl);
    }

    private static void RemoveRule(DirectoryInfo folder, FileSystemAccessRule rule)
    {
        if (!folder.Exists) return;
        var acl = folder.GetAccessControl();
        acl.RemoveAccessRule(rule);
        folder.SetAccessControl(acl);
    }

    // ---- A Korean set through an exported NZB under a CP949 fallback ------------------------------------------------

    [Fact]
    public async Task Exported_nzb_of_a_korean_set_imports_into_a_fresh_data_folder_under_a_cp949_fallback_with_the_names_right_on_disk()
    {
        const string groupName = "alt.binaries.journey.korean";
        string[] names = ["한글 사진 01.bmp", "한글 사진 02.bmp"];
        byte[][] data = [DemoOriginals.Data(DemoOriginals.SunsetNames[0]), DemoOriginals.Data(DemoOriginals.SunsetNames[1])];
        var posted = DateTime.UtcNow.AddHours(-3);
        // Subjects in UTF-8 (the overview), yEnc names as CP949 bytes, as an uploader on Korean Windows posts them.
        var articles = JourneyKit.FileArticles(names[0], data[0], (data[0].Length + 1) / 2, DemoBinariesGroup.KoreanPoster, "kr1",
            "[1/2] - 한글 사진 모음 - ", posted, JourneyKit.Cp949);
        articles.AddRange(JourneyKit.FileArticles(names[1], data[1], data[1].Length, DemoBinariesGroup.KoreanPoster, "kr2",
            "[2/2] - 한글 사진 모음 - ", posted.AddMinutes(1), JourneyKit.Cp949));
        await using var demo = JourneyKit.StartServer([JourneyKit.Group(groupName, articles)]);
        await using var world = new E2eWorld(); // disposed first: its sessions close while the server still runs

        var exporter = world.OpenSession(world.Paths("exporter"));
        exporter.Settings.FallbackCharset = "euc-kr";
        var server = E2eWorld.AddDemoServer(exporter, demo.Port, "Demo server", subscribe: false);
        exporter.Subscribe(server, groupName);
        exporter.ApplySettings();
        exporter.Start();
        var group = await E2eWorld.OpenAndFetchAsync(exporter, server, groupName);
        var posts = group.GetPostsSnapshot().OrderBy(p => p.FileIndex).ToList();
        Assert.Equal(names, posts.Select(p => p.FileName));
        string nzbPath = Path.Combine(world.Root, "한글 사진 모음.nzb");
        exporter.ExportNzb(group, posts, nzbPath);
        await world.CloseSessionAsync(exporter);
        Assert.Equal(posts.Select(p => p.Subject), NzbSerializer.Load(nzbPath).Files.Select(f => f.Subject));

        // A data folder that never saw the group, with the same fallback.
        var importer = world.OpenSession(world.Paths("importer"));
        importer.Settings.FallbackCharset = "euc-kr";
        E2eWorld.AddDemoServer(importer, demo.Port, "Demo server", subscribe: false);
        importer.ApplySettings();
        using var watcher = new JobWatcher(importer.Downloads);
        importer.Start();
        var job = importer.ImportNzb(nzbPath);
        Assert.Equal("한글 사진 모음", job.Name);
        Assert.Equal(names, job.Files.Select(f => f.FileName));
        var finished = await watcher.WaitAsync(job.Id, session: importer);

        string listing = JourneyKit.Listing(finished.Folder);
        Assert.True(finished.Status == JobStatus.Completed, JobWatcher.Describe(finished) + Environment.NewLine + listing + Environment.NewLine + E2e.LogTail(importer));
        Assert.Equal("한글 사진 모음", Path.GetFileName(Path.TrimEndingDirectorySeparator(finished.Folder)));
        Assert.Equal(names.Order(StringComparer.OrdinalIgnoreCase), JourneyKit.Entries(finished.Folder));
        for (int i = 0; i < names.Length; i++)
        {
            Assert.True(JourneyKit.SameBytes(Path.Combine(finished.Folder, names[i]), data[i]), $"{names[i]} differs from the original. Folder: {listing}");
        }
    }
}
