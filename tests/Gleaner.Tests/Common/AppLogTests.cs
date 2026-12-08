using Gleaner.Core.Common;

namespace Gleaner.Tests.Common;

public sealed class AppLogTests
{
    [Fact]
    public void Write_KeepsRecentEntriesAboveTheMinimumLevel_AndRaisesEvents()
    {
        using var log = new AppLog();
        var raised = new List<LogEntry>();
        log.EntryAdded += raised.Add;

        log.Debug("Test", "dropped");
        log.Info("Nntp", "connected");
        log.Warn("Nntp", "slow");
        log.Error("Download", "failed", new InvalidOperationException("boom"));
        log.MinimumLevel = LogLevel.Debug;
        log.Debug("Test", "kept");

        var recent = log.GetRecent();
        Assert.Equal(new[] { "connected", "slow", "failed: InvalidOperationException: boom", "kept" }, recent.Select(e => e.Message));
        Assert.Equal(new[] { LogLevel.Info, LogLevel.Warning, LogLevel.Error, LogLevel.Debug }, recent.Select(e => e.Level));
        Assert.Equal(recent, raised);
    }

    [Fact]
    public void RecentEntries_AreCapped()
    {
        using var log = new AppLog();
        for (int i = 0; i < 6000; i++) log.Info("Test", i.ToString());
        var recent = log.GetRecent();
        Assert.Equal(5000, recent.Count);
        Assert.Equal("1000", recent[0].Message);
        Assert.Equal("5999", recent[^1].Message);
    }

    [Fact]
    public void LogEntry_ToStringFormat()
    {
        var entry = new LogEntry(new DateTime(2026, 12, 4, 13, 5, 9), LogLevel.Warning, "Nntp", "timeout");
        Assert.Equal("2026-12-04 13:05:09 WRN [Nntp] timeout", entry.ToString());
        Assert.Contains(" DBG ", (entry with { Level = LogLevel.Debug }).ToString());
        Assert.Contains(" INF ", (entry with { Level = LogLevel.Info }).ToString());
        Assert.Contains(" ERR ", (entry with { Level = LogLevel.Error }).ToString());
    }

    [Fact]
    public void FileLog_AppendsLines_AndRotatesLargeFiles()
    {
        using var dir = new CommonTestDirectory();
        string file = Path.Combine(dir.Root, "logs", "gleaner.log");
        using (var log = new AppLog(file))
        {
            log.Info("Test", "first line");
            string big = new('x', 64 * 1024);
            for (int i = 0; i < 90; i++) log.Info("Test", big);
            log.Info("Test", "after rotation");
        }

        Assert.True(File.Exists(file + ".1"));
        Assert.Contains("first line", File.ReadAllText(file + ".1"));
        Assert.Contains("after rotation", File.ReadAllText(file));
        Assert.True(new FileInfo(file).Length < 5 * 1024 * 1024);
    }

    [Fact]
    public void FileLog_UnusablePath_FallsBackToMemory()
    {
        using var dir = new CommonTestDirectory();
        string blocker = Path.Combine(dir.Root, "not-a-folder");
        File.WriteAllText(blocker, "");
        using var log = new AppLog(Path.Combine(blocker, "gleaner.log"));
        log.Info("Test", "still works");
        Assert.Equal("still works", Assert.Single(log.GetRecent()).Message);
    }

    [Fact]
    public void NullLog_IgnoresEverything()
    {
        NullLog.Instance.Error("x", "y", new Exception("z"));
        NullLog.Instance.Write(LogLevel.Info, "x", "y");
    }
}
