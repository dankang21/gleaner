using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// The NZB watch folder on its own: an NZB imported while the queue cannot be saved keeps its name until a later save
/// works, and a ledger that cannot be read for a while after the start is waited for and merged.
/// </summary>
public sealed class NzbWatchFolderTests
{
    [Fact]
    public async Task An_nzb_imported_while_the_queue_cannot_be_saved_keeps_its_name_until_a_later_save_works_and_is_imported_once()
    {
        string root = NewRoot();
        string watch = Path.Combine(root, "watch");
        Directory.CreateDirectory(watch);
        string nzb = Path.Combine(watch, "blocked.nzb");
        File.WriteAllText(nzb, "<nzb/>");
        int imports = 0, saves = 0, canSave = 0;
        var log = new MessageLog();
        var folder = new NzbWatchFolder(watch, _ =>
            {
                Interlocked.Increment(ref imports);
                return "blocked";
            },
            () =>
            {
                Interlocked.Increment(ref saves);
                return Task.FromResult(Volatile.Read(ref canSave) == 1);
            },
            Path.Combine(root, "watch-imported.json"), log);
        try
        {
            folder.Start();
            await WaitUntilAsync(() => log.Count("could not be saved") > 0, "the import whose job cannot be saved");
            int tried = Volatile.Read(ref saves);
            await WaitUntilAsync(() => Volatile.Read(ref saves) >= tried + 2, "the save to be tried again");
            File.SetLastWriteTimeUtc(nzb, DateTime.UtcNow); // a change while it waits: no second import
            await Task.Delay(300);
            Assert.True(File.Exists(nzb), "the NZB was renamed although its job is not stored");
            Assert.False(File.Exists(nzb + ".imported"));

            Volatile.Write(ref canSave, 1);
            await WaitUntilAsync(() => File.Exists(nzb + ".imported"), "the rename after the save worked");

            Assert.False(File.Exists(nzb));
            Assert.Equal(1, Volatile.Read(ref imports));
            Assert.Equal(1, log.Count("is renamed now"));
            Assert.Equal(1, log.Count("could not be saved"));
        }
        finally
        {
            folder.Dispose();
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task A_ledger_held_for_a_while_after_the_start_is_waited_for_merged_and_not_overwritten()
    {
        string root = NewRoot();
        string watch = Path.Combine(root, "watch");
        Directory.CreateDirectory(watch);
        string again = Path.Combine(watch, "again.nzb");
        File.WriteAllText(again, "<nzb>again</nzb>");
        var info = new FileInfo(again);
        string ledger = Path.Combine(root, "data", "watch-imported.json");
        JsonStore.Save(ledger, new List<NzbWatchFolder.ImportedNzb>
        {
            new() { Path = info.FullName, Length = info.Length, LastWriteUtc = info.LastWriteTimeUtc, ImportedUtc = DateTime.UtcNow.AddDays(-1) },
        });
        File.WriteAllText(Path.Combine(watch, "fresh.nzb"), "<nzb>fresh</nzb>");
        var held = new List<FileStream>();
        int imports = 0;
        var log = new MessageLog();
        var folder = new NzbWatchFolder(watch, path =>
        {
            Interlocked.Increment(ref imports);
            // Held open from now on (no delete sharing): it cannot be renamed, so it is remembered in the ledger.
            lock (held) held.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return Path.GetFileNameWithoutExtension(path);
        }, () => Task.FromResult(true), ledger, log);
        var hold = new FileStream(ledger, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            folder.Start();
            await Task.Delay(1_000); // a backup or virus scanner still has the ledger a second after the start
            int whileHeld = Volatile.Read(ref imports);
            hold.Dispose();
            await WaitUntilAsync(() => log.Count("is remembered as imported") + log.Count("Cannot remember") > 0, "fresh.nzb to be remembered");
            await WaitUntilAsync(() => log.Count("was imported before") > 0, "again.nzb to be skipped");

            Assert.Equal(0, whileHeld);
            Assert.Equal(1, Volatile.Read(ref imports));
            var stored = JsonStore.Load(ledger, static () => new List<NzbWatchFolder.ImportedNzb>());
            Assert.Equal(new[] { "again.nzb", "fresh.nzb" }, stored.Select(e => Path.GetFileName(e.Path)).Order(StringComparer.Ordinal).ToList());
        }
        finally
        {
            hold.Dispose();
            folder.Dispose();
            lock (held)
            {
                foreach (var stream in held) stream.Dispose();
            }
            DeleteRoot(root);
        }
    }

    private static string NewRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "gleaner-watch-folder-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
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
}
