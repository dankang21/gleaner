using System.Text;
using Gleaner.Core.Download;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Download;

public sealed class DownloadHistoryTests
{
    [Fact]
    public void InMemoryHistoryRecordsAndOverwritesEntries()
    {
        var history = new DownloadHistory(null);
        Assert.Equal(0, history.Count);
        Assert.False(history.Contains("a@b"));
        Assert.Null(history.GetStatus("a@b"));

        history.Add("a@b", "file.bin", FileStatus.Damaged);
        history.Add("c@d", "other.bin", FileStatus.Completed);
        history.Add("a@b", "file.bin", FileStatus.Completed);

        Assert.Equal(2, history.Count);
        Assert.True(history.Contains("a@b"));
        Assert.Equal(FileStatus.Completed, history.GetStatus("a@b"));
        Assert.Equal(FileStatus.Completed, history.GetStatus("c@d"));
        Assert.False(history.Contains(""));
        Assert.Null(history.GetStatus(""));
    }

    [Fact]
    public void AddValidatesArguments()
    {
        var history = new DownloadHistory(null);
        Assert.Throws<ArgumentNullException>(() => history.Add(null!, "x", FileStatus.Completed));
        Assert.Throws<ArgumentOutOfRangeException>(() => history.Add("id@x", "x", (FileStatus)42));
        history.Add("", "x", FileStatus.Completed);
        history.Add("   ", "x", FileStatus.Completed);
        Assert.Equal(0, history.Count);
    }

    [Fact]
    public void EntriesPersistAcrossInstances()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("sub", "history.txt");
        var first = new DownloadHistory(path);
        first.Add("one@test", "one.bin", FileStatus.Completed);
        first.Add("two@test", "two\twith\ttabs\r\nand lines.bin", FileStatus.Damaged);
        first.Add("three@test", "three.bin", FileStatus.Failed);
        first.Add("one@test", "one.bin", FileStatus.Damaged);

        var second = new DownloadHistory(path);
        Assert.Equal(3, second.Count);
        Assert.Equal(FileStatus.Damaged, second.GetStatus("one@test"));
        Assert.Equal(FileStatus.Damaged, second.GetStatus("two@test"));
        Assert.Equal(FileStatus.Failed, second.GetStatus("three@test"));
        Assert.Equal(4, second.LineCount);
        // Tabs and line breaks in names never split an entry.
        Assert.Equal(4, File.ReadAllLines(path).Length);
    }

    [Fact]
    public void CorruptLinesAreSkipped()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("history.txt");
        long ticks = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var sb = new StringBuilder();
        sb.Append($"{ticks}\tCompleted\tgood1@test\tgood1.bin\n");
        sb.Append("garbage without tabs\n");
        sb.Append($"{ticks}\tCompleted\tmissing-name-field@test\n");
        sb.Append($"notanumber\tCompleted\tbad-ticks@test\tx\n");
        sb.Append($"-5\tCompleted\tnegative@test\tx\n");
        sb.Append($"{ticks}\tNoSuchStatus\tbad-status@test\tx\n");
        sb.Append($"{ticks}\t3\tnumeric-status@test\tx\n");
        sb.Append($"{ticks}\tCompleted\t   \tempty-id.bin\n");
        sb.Append($"{ticks}\tCompleted\tlong@test\t{new string('x', 10_000)}\n");
        sb.Append("\0\u0001\u0002\t\t\t\n");
        sb.Append($"{ticks}\tdamaged\tgood2@test\tgood2.bin\r\n");
        sb.Append($"{ticks}\tFailed\tgood3@test\tlast line without newline");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

        var history = new DownloadHistory(path);
        Assert.Equal(3, history.Count);
        Assert.Equal(FileStatus.Completed, history.GetStatus("good1@test"));
        Assert.Equal(FileStatus.Damaged, history.GetStatus("good2@test"));
        Assert.Equal(FileStatus.Failed, history.GetStatus("good3@test"));
        Assert.False(history.Contains("long@test"));
        Assert.False(history.Contains("numeric-status@test"));
        Assert.False(history.Contains("bad-status@test"));

        // New entries are appended to the same file and survive a reload.
        history.Add("good4@test", "good4.bin", FileStatus.Completed);
        var reloaded = new DownloadHistory(path);
        Assert.Equal(4, reloaded.Count);
        Assert.True(reloaded.Contains("good4@test"));
    }

    [Fact]
    public void CompactionKeepsTheNewestEntries()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("history.txt");
        var history = new DownloadHistory(path, compactThreshold: 10, compactKeep: 5);
        for (int i = 1; i <= 10; i++) history.Add($"id{i}@test", $"file{i}.bin", FileStatus.Completed);
        Assert.Equal(10, history.LineCount);
        Assert.Equal(10, history.Count);

        history.Add("id11@test", "file11.bin", FileStatus.Damaged); // 11 lines > 10: compacted to the newest 5
        Assert.Equal(5, history.LineCount);
        Assert.Equal(5, history.Count);
        for (int i = 1; i <= 6; i++) Assert.False(history.Contains($"id{i}@test"), $"id{i} should be gone");
        for (int i = 7; i <= 11; i++) Assert.True(history.Contains($"id{i}@test"), $"id{i} should be kept");
        Assert.Equal(5, File.ReadAllLines(path).Length);
        Assert.False(File.Exists(path + ".tmp"));

        var reloaded = new DownloadHistory(path, compactThreshold: 10, compactKeep: 5);
        Assert.Equal(5, reloaded.Count);
        Assert.Equal(FileStatus.Damaged, reloaded.GetStatus("id11@test"));
    }

    [Fact]
    public void InMemoryHistoryIsCappedLikeTheFile()
    {
        var history = new DownloadHistory(null, compactThreshold: 10, compactKeep: 5);
        for (int i = 1; i <= 10; i++) history.Add($"id{i}@test", $"file{i}.bin", FileStatus.Completed);
        Assert.Equal(10, history.Count);

        history.Add("id11@test", "file11.bin", FileStatus.Completed);
        Assert.Equal(5, history.Count);
        Assert.Equal(5, history.LineCount);
        for (int i = 1; i <= 6; i++) Assert.False(history.Contains($"id{i}@test"), $"id{i} should be gone");
        for (int i = 7; i <= 11; i++) Assert.True(history.Contains($"id{i}@test"), $"id{i} should be kept");
    }

    [Fact]
    public void OversizedFileIsCompactedWhenLoaded()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("history.txt");
        var sb = new StringBuilder();
        long ticks = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        for (int i = 0; i < 30; i++) sb.Append($"{ticks + i}\tCompleted\tm{i}@test\tf{i}.bin\n");
        File.WriteAllText(path, sb.ToString());

        var history = new DownloadHistory(path, compactThreshold: 20, compactKeep: 8);
        Assert.Equal(8, history.Count);
        Assert.Equal(8, history.LineCount);
        Assert.True(history.Contains("m29@test"));
        Assert.True(history.Contains("m22@test"));
        Assert.False(history.Contains("m21@test"));
        Assert.Equal(8, File.ReadAllLines(path).Length);
    }

    [Fact]
    public async Task ConcurrentAddsAreAllRecorded()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("history.txt");
        var history = new DownloadHistory(path);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 200; i++) history.Add($"t{t}-{i}@test", $"f{i}.bin", FileStatus.Completed);
        })));
        Assert.Equal(1600, history.Count);
        Assert.Equal(1600, File.ReadAllLines(path).Length);
        Assert.Equal(1600, new DownloadHistory(path).Count);
    }

    [Fact]
    public async Task FinishedFilesAreRecordedAndPersisted()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var good = Posts.YEncFile("hist-good", "subject name.bin", "real-name.bin", Posts.RandomData(1, 30_000), 3);
        var damaged = Posts.YEncFile("hist-bad", "other subject.bin", "damaged.bin", Posts.RandomData(2, 30_000), 3);
        server.Add(good);
        server.Add(damaged, p => p != damaged.Parts[1]); // one part missing on the only server
        string historyFile = temp.Combine("data", "history.txt");

        await using (var h = new Harness(temp, new[] { server.Config("main") }, historyFile: historyFile))
        {
            h.Manager.Start();
            var job = h.Enqueue("history", good, damaged);
            await h.WaitFinishedAsync(job.Id);
            Assert.Equal(FileStatus.Completed, h.Manager.History.GetStatus(good.Parts[0].MessageId));
            Assert.Equal(FileStatus.Damaged, h.Manager.History.GetStatus(damaged.Parts[0].MessageId));
            Assert.False(h.Manager.History.Contains(good.Parts[1].MessageId));
        }

        var reloaded = new DownloadHistory(historyFile);
        Assert.Equal(2, reloaded.Count);
        Assert.Equal(FileStatus.Completed, reloaded.GetStatus(good.Parts[0].MessageId));
        Assert.Equal(FileStatus.Damaged, reloaded.GetStatus(damaged.Parts[0].MessageId));
        string text = File.ReadAllText(historyFile);
        Assert.Contains("real-name.bin", text);
        Assert.Contains("damaged.bin", text);
    }
}
