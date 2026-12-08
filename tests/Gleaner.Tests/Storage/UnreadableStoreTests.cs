using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

/// <summary>
/// A stored file that exists but cannot be read (held by another program, read access denied) is never taken for a
/// missing one: the stores report it and leave it alone, so nothing saves defaults over the stored data later.
/// </summary>
public sealed class UnreadableStoreTests
{
    private const string Group = "alt.binaries.held";
    private static readonly Guid ServerId = Guid.Parse("6d3b1f9e-2a4c-4f7e-9b1d-0c5e8a7f3b21");

    [Fact]
    public void Settings_HeldByAnotherProgram_AreReportedAfterRetrying_AndLeftUntouched()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        SettingsStore.Save(paths, StoredSettings());
        string before = File.ReadAllText(paths.SettingsFile);

        using (Hold(paths.SettingsFile))
        {
            var watch = Stopwatch.StartNew();
            var ex = Assert.Throws<StoreUnreadableException>(() => SettingsStore.Load(paths, TimeSpan.FromMilliseconds(500)));
            Assert.True(watch.ElapsedMilliseconds >= 450, $"gave up after {watch.ElapsedMilliseconds} ms instead of retrying");
            Assert.Equal(Path.GetFullPath(paths.SettingsFile), ex.FilePath);
            Assert.IsAssignableFrom<IOException>(ex.InnerException);
            Assert.StartsWith("The settings file", ex.Message, StringComparison.Ordinal);
            Assert.Contains("not replaced by defaults", ex.Message, StringComparison.Ordinal);

            var defaults = SettingsStore.Load(paths, TimeSpan.Zero, out bool unreadable);
            Assert.True(unreadable);
            Assert.Empty(defaults.Servers);
        }

        Assert.Equal(before, File.ReadAllText(paths.SettingsFile));
        Assert.Empty(Directory.GetFiles(paths.DataDir, "*.corrupt-*"));
        Assert.Equal("news.example.invalid", SettingsStore.Load(paths).Servers.Single().Host);
        Assert.Equal("news.example.invalid", SettingsStore.Load(paths, out bool unreadableNow).Servers.Single().Host);
        Assert.False(unreadableNow);
    }

    [Fact]
    public void Settings_HeldByAnotherProgram_WithAPasswordStoredWithoutEncryption_AreNotSaved()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        const string text = """{ "Servers": [ { "Host": "news.example.invalid", "ProtectedPassword": "typed by hand" } ] }""";
        File.WriteAllText(paths.SettingsFile, text);
        using var log = new AppLog();

        using (Hold(paths.SettingsFile))
        {
            Assert.Throws<StoreUnreadableException>(() => SettingsStore.Load(paths, TimeSpan.Zero, log));
            Assert.Empty(SettingsStore.Load(paths, TimeSpan.Zero, out bool unreadable, log).Servers);
            Assert.True(unreadable);
        }

        Assert.Equal(text, File.ReadAllText(paths.SettingsFile));
        Assert.Empty(log.GetRecent());
        Assert.Empty(Directory.GetFiles(paths.DataDir, "*.corrupt-*"));
        Assert.False(File.Exists(paths.SettingsFile + ".tmp"));

        // Readable again: the password is encrypted and the file saved.
        Assert.Equal("typed by hand", SettingsStore.Load(paths, log).Servers.Single().GetPassword());
        Assert.DoesNotContain("typed by hand", File.ReadAllText(paths.SettingsFile), StringComparison.Ordinal);
        Assert.Equal(LogLevel.Info, Assert.Single(log.GetRecent()).Level);
    }

    [Fact]
    public async Task Settings_HeldForAMoment_AreLoadedOnceTheyAreReleased()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        SettingsStore.Save(paths, StoredSettings());

        var held = Hold(paths.SettingsFile);
        var release = Task.Run(async () =>
        {
            await Task.Delay(400);
            held.Dispose();
        });
        try
        {
            var settings = SettingsStore.Load(paths, TimeSpan.FromSeconds(20));
            Assert.Equal("news.example.invalid", settings.Servers.Single().Host);
        }
        finally
        {
            held.Dispose();
            await release;
        }
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void Settings_MissingOrCorrupt_StillGiveTheDefaults_WithoutWaiting()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var watch = Stopwatch.StartNew();
        Assert.Empty(SettingsStore.Load(paths).Servers);
        Assert.Empty(SettingsStore.Load(paths, out bool unreadable).Servers);
        Assert.False(unreadable);

        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.SettingsFile, "{ \"Servers\": [ ");
        Assert.Empty(SettingsStore.Load(paths).Servers);
        Assert.Single(Directory.GetFiles(paths.DataDir, "settings.json.corrupt-*"));
        Assert.True(watch.ElapsedMilliseconds < TestTiming.Ms(1_500), $"took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void GroupState_HeldByAnotherProgram_IsReported_AndTheFlaggedLoadGivesAnEmptyState()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupStateStore(paths);
        store.Save(StoredState());
        string file = paths.GetGroupStateFile(ServerId, Group);
        string before = File.ReadAllText(file);

        using (Hold(file))
        {
            var ex = Assert.Throws<StoreUnreadableException>(() => store.Load(ServerId, Group));
            Assert.Equal(Path.GetFullPath(file), ex.FilePath);
            Assert.Contains(Group, ex.Message, StringComparison.Ordinal);
            Assert.IsAssignableFrom<IOException>(ex.InnerException);

            var empty = store.Load(ServerId, Group, out bool unreadable);
            Assert.True(unreadable);
            Assert.Equal((ServerId, Group), (empty.ServerId, empty.Group));
            Assert.True(empty.Fetched.IsEmpty && empty.Read.IsEmpty && empty.Deleted.IsEmpty);
        }

        Assert.Equal(before, File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.corrupt-*"));
        var loaded = store.Load(ServerId, Group, out bool unreadableNow);
        Assert.False(unreadableNow);
        Assert.Equal(("1-10", "1-10", "4"), (loaded.Fetched.ToString(), loaded.Read.ToString(), loaded.Deleted.ToString()));
        Assert.Equal("1-10", store.Load(ServerId, Group).Read.ToString());
    }

    [Fact]
    public void GroupState_WhoseReadAccessIsDenied_IsReported_AndLeftUntouched()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupStateStore(paths);
        store.Save(StoredState());
        string file = paths.GetGroupStateFile(ServerId, Group);
        string before = File.ReadAllText(file);

        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        SetRule(file, deny, add: true);
        try
        {
            var ex = Assert.Throws<StoreUnreadableException>(() => store.Load(ServerId, Group));
            Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
            store.Load(ServerId, Group, out bool unreadable);
            Assert.True(unreadable);
        }
        finally
        {
            SetRule(file, deny, add: false);
        }

        Assert.Equal(before, File.ReadAllText(file));
        Assert.Equal("1-10", store.Load(ServerId, Group).Read.ToString());
    }

    [Fact]
    public void GroupState_MissingAndCorrupt_AreNotUnreadable()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupStateStore(paths);
        Assert.True(store.Load(ServerId, Group, out bool unreadable).Read.IsEmpty);
        Assert.False(unreadable);

        store.Save(StoredState());
        File.WriteAllText(paths.GetGroupStateFile(ServerId, Group), "{ not json");
        Assert.True(store.Load(ServerId, Group, out unreadable).Read.IsEmpty);
        Assert.False(unreadable);
        Assert.False(File.Exists(paths.GetGroupStateFile(ServerId, Group)));
    }

    [Fact]
    public void Queue_HeldByAnotherProgram_IsReported_AndTheFlaggedLoadGivesAnEmptyList()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new QueueStore(paths);
        var jobId = Guid.NewGuid();
        store.Save(new[] { new DownloadJob { Id = jobId, Name = "kept", Folder = dir.Root, Paused = true, Status = JobStatus.Paused } });
        string before = File.ReadAllText(paths.QueueFile);

        using (Hold(paths.QueueFile))
        {
            var ex = Assert.Throws<StoreUnreadableException>(() => store.Load());
            Assert.Equal(Path.GetFullPath(paths.QueueFile), ex.FilePath);
            Assert.StartsWith("The download queue", ex.Message, StringComparison.Ordinal);

            Assert.Empty(store.Load(out bool unreadable));
            Assert.True(unreadable);
        }

        Assert.Equal(before, File.ReadAllText(paths.QueueFile));
        Assert.Equal(jobId, store.Load(out bool unreadableNow).Single().Id);
        Assert.False(unreadableNow);
    }

    [Fact]
    public void Queue_MissingAndCorrupt_AreNotUnreadable()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new QueueStore(paths);
        Assert.Empty(store.Load(out bool unreadable));
        Assert.False(unreadable);

        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.QueueFile, "{ \"Jobs\": [ {");
        Assert.Empty(store.Load(out unreadable));
        Assert.False(unreadable);
        Assert.Single(Directory.GetFiles(paths.DataDir, "queue.json.corrupt-*"));
    }

    [Fact]
    public void UnreadableException_IsAnIOExceptionWithTheStandardConstructors()
    {
        var inner = new IOException("The disk is busy.");
        var ex = new StoreUnreadableException(@"C:\x\y.json", "message", inner);
        Assert.IsAssignableFrom<IOException>(ex);
        Assert.Equal((@"C:\x\y.json", "message"), (ex.FilePath, ex.Message));
        Assert.Same(inner, ex.InnerException);
        Assert.Equal("", new StoreUnreadableException().FilePath);
        Assert.Equal("m", new StoreUnreadableException("m").Message);
        Assert.Same(inner, new StoreUnreadableException("m", inner).InnerException);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    /// <summary>What a backup or sync program does: opens the file without sharing it.</summary>
    private static FileStream Hold(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static AppSettings StoredSettings()
    {
        var settings = new AppSettings();
        settings.Servers.Add(new ServerConfig { Name = "Main", Host = "news.example.invalid", SubscribedGroups = { "alt.test" } });
        settings.FilterRules.Add(new FilterRule { Field = FilterField.Subject, Pattern = "*spam*", Action = FilterAction.Hide });
        return settings;
    }

    private static GroupState StoredState()
    {
        var state = new GroupState { ServerId = ServerId, Group = Group, TotalPosts = 10 };
        state.Fetched.AddRange(1, 10);
        state.Read.AddRange(1, 10);
        state.Deleted.Add(4);
        return state;
    }

    private static void SetRule(string path, FileSystemAccessRule rule, bool add)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        if (add) security.AddAccessRule(rule);
        else security.RemoveAccessRule(rule);
        file.SetAccessControl(security);
    }
}
