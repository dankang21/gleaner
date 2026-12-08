using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Services;

[Collection(AppSessionCollection.Name)]
public sealed class AppSessionSettingsTests
{
    static AppSessionSettingsTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Fact]
    public async Task Settings_are_loaded_applied_and_saved()
    {
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        Assert.True(Directory.Exists(env.Paths.CacheDir));
        var server = SessionTestEnv.AddServer(session, 119);
        session.Settings.DefaultHeaderCount = 4321;
        session.Settings.FallbackCharset = "euc-kr";

        int changed = 0;
        session.SettingsChanged += (_, _) => changed++;
        session.ApplySettings();

        Assert.Equal(1, changed);
        Assert.Equal(949, HeaderDecoder.FallbackEncoding.CodePage);
        Assert.Equal(949, OverviewParser.FallbackEncoding.CodePage);
        Assert.True(File.Exists(env.Paths.SettingsFile));
        await env.CloseSessionAsync(session);

        // A new session reads the saved settings and applies the charset at construction.
        HeaderDecoder.FallbackEncoding = Encoding.UTF8;
        OverviewParser.FallbackEncoding = Encoding.UTF8;
        var reloaded = env.CreateSession();
        Assert.Equal(4321, reloaded.Settings.DefaultHeaderCount);
        Assert.Equal("euc-kr", reloaded.Settings.FallbackCharset);
        Assert.NotNull(reloaded.Settings.FindServer(server.Id));
        Assert.Equal(949, HeaderDecoder.FallbackEncoding.CodePage);
        Assert.Equal(949, OverviewParser.FallbackEncoding.CodePage);

        // Unknown charset: system ANSI code page and a warning.
        reloaded.Settings.FallbackCharset = "no-such-charset";
        reloaded.ApplySettings();
        var ansi = CharsetFallback.SystemAnsi();
        Assert.Equal(ansi.CodePage, HeaderDecoder.FallbackEncoding.CodePage);
        Assert.Equal(ansi.CodePage, OverviewParser.FallbackEncoding.CodePage);
        Assert.Contains(reloaded.Log.GetRecent(), e => e.Level == LogLevel.Warning && e.Message.Contains("no-such-charset", StringComparison.Ordinal));

        // Empty: system ANSI code page.
        reloaded.Settings.FallbackCharset = "windows-1250";
        reloaded.ApplySettings();
        Assert.Equal(1250, HeaderDecoder.FallbackEncoding.CodePage);
        reloaded.Settings.FallbackCharset = "";
        reloaded.ApplySettings();
        Assert.Equal(ansi.CodePage, HeaderDecoder.FallbackEncoding.CodePage);
        Assert.Equal(ansi.CodePage, OverviewParser.FallbackEncoding.CodePage);
    }

    [Fact]
    public async Task A_tool_path_that_is_not_a_full_path_is_reported_at_start_and_whenever_settings_are_applied()
    {
        await using var env = new SessionTestEnv();
        var session = env.CreateSession(s =>
        {
            s.SevenZipPath = @"tools\7z.exe";
            s.UnrarPath = @"C:\No such folder\UnRAR.exe"; // a full path: not reported, even though it does not exist
        });
        int Warnings(string path) => session.Log.GetRecent().Count(e => e.Level == LogLevel.Warning
            && e.Message.Contains($"\"{path}\"", StringComparison.Ordinal) && e.Message.Contains("not a full path", StringComparison.Ordinal));

        session.ApplySettings();
        Assert.Equal(0, Warnings(@"tools\7z.exe")); // not started yet

        session.Start();
        Assert.Equal(1, Warnings(@"tools\7z.exe"));
        Assert.Contains(session.Log.GetRecent(), e => e.Source == "Extract" && e.Message ==
            "The 7-Zip path \"tools\\7z.exe\" in the settings is ignored because it is not a full path. Enter the full path of the "
            + "program or its folder in Tools > Options, or leave it empty to find 7-Zip automatically.");

        session.ApplySettings();
        Assert.Equal(2, Warnings(@"tools\7z.exe"));

        session.Settings.SevenZipPath = null;
        session.Settings.UnrarPath = "UnRAR.exe";
        session.ApplySettings();
        Assert.Equal(2, Warnings(@"tools\7z.exe"));
        Assert.Equal(1, Warnings("UnRAR.exe"));
        Assert.Equal(0, Warnings(@"C:\No such folder\UnRAR.exe"));
    }

    [Fact]
    public async Task A_password_typed_into_settings_json_is_encrypted_when_the_session_loads_it_and_logged_without_it()
    {
        await using var env = new SessionTestEnv();
        Directory.CreateDirectory(env.Paths.DataDir);
        File.WriteAllText(env.Paths.SettingsFile,
            """{ "Servers": [ { "Name": "Typed", "Host": "127.0.0.1", "Username": "me", "ProtectedPassword": "typed by hand" } ] }""");

        var session = env.CreateSession();

        var server = Assert.Single(session.Settings.Servers);
        Assert.True(SecretProtector.IsProtected(server.ProtectedPassword));
        Assert.Equal("typed by hand", server.GetPassword());
        Assert.DoesNotContain("typed by hand", File.ReadAllText(env.Paths.SettingsFile), StringComparison.Ordinal);
        var entry = Assert.Single(session.Log.GetRecent(), e => e.Source == "Settings");
        Assert.Equal(LogLevel.Info, entry.Level);
        Assert.StartsWith("The password of server \"Typed\" was stored without encryption", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(session.Log.GetRecent(), e => e.Message.Contains("typed by hand", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Start_twice_and_dispose_twice_are_harmless()
    {
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        session.Start();
        session.Start();
        session.Downloads.Pause();
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => session.Start());
        Assert.True(File.Exists(env.Paths.SettingsFile));
    }

    [Fact]
    public async Task Subscriptions_are_unique_sorted_and_saved()
    {
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, 119);
        int changed = 0;
        session.SettingsChanged += (_, _) => changed++;

        session.Subscribe(server, "b.group");
        session.Subscribe(server, " a.group ");
        session.Subscribe(server, "A.Group");
        session.Subscribe(server, "c.group");
        Assert.Equal(new[] { "a.group", "b.group", "c.group" }, server.SubscribedGroups);
        Assert.Equal(4, changed);
        Assert.Throws<ArgumentException>(() => session.Subscribe(server, "bad group"));
        Assert.Throws<ArgumentException>(() => session.Subscribe(server, "  "));

        session.Unsubscribe(server, "B.GROUP", deleteCache: false);
        Assert.Equal(new[] { "a.group", "c.group" }, server.SubscribedGroups);
        Assert.Equal(5, changed);

        // A copy of the server (as dialogs pass around) updates the live instance.
        var copy = server.Clone();
        session.Subscribe(copy, "d.group");
        Assert.Equal(new[] { "a.group", "c.group", "d.group" }, server.SubscribedGroups);

        await env.CloseSessionAsync(session);
        var reloaded = env.CreateSession();
        Assert.Equal(new[] { "a.group", "c.group", "d.group" }, reloaded.Settings.FindServer(server.Id)!.SubscribedGroups);
    }

    [Fact]
    public async Task Unsubscribe_with_deleteCache_removes_cache_state_and_closes_the_group()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TestContent.TextGroup("alt.test", 30));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.Subscribe(server, "alt.test");
        var group = await session.OpenGroupAsync(server, "alt.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(30, group.Count);
        string cacheFile = env.Paths.GetHeaderFile(server.Id, "alt.test");
        string stateFile = env.Paths.GetGroupStateFile(server.Id, "alt.test");
        Assert.True(File.Exists(cacheFile));
        Assert.True(File.Exists(stateFile));

        session.Unsubscribe(server, "alt.test", deleteCache: true);

        Assert.Empty(server.SubscribedGroups);
        Assert.False(File.Exists(cacheFile));
        Assert.False(File.Exists(stateFile));
        Assert.True(group.IsClosed);
        var reopened = await session.OpenGroupAsync(server, "alt.test");
        Assert.NotSame(group, reopened);
        Assert.Equal(0, reopened.Count);
        Assert.Equal((0, 0), session.GetGroupCounts(server, "alt.test"));
    }

    [Fact]
    public async Task Unsubscribe_with_deleteCache_during_a_load_deletes_the_files_once_the_load_has_stopped()
    {
        const string name = "alt.binaries.loading";
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, TestContent.ClosedPort());
        session.Subscribe(server, name);
        TestContent.WriteCachedPosts(env, server, name, posts: 2_000, parts: 2);
        var group = await session.OpenGroupAsync(server, name);
        session.MarkRead(group, group.GetPostsSnapshot().Take(10).ToArray(), read: true);
        session.CloseGroup(group);
        string cacheFile = env.Paths.GetHeaderFile(server.Id, name);
        string stateFile = env.Paths.GetGroupStateFile(server.Id, name);
        Assert.True(File.Exists(cacheFile));
        Assert.True(File.Exists(stateFile));

        // The next load is held in its first progress report while the group is unsubscribed.
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var opening = session.OpenGroupAsync(server, name, new SyncProgress<HeaderProgress>(_ =>
        {
            entered.Set();
            proceed.Wait(TimeSpan.FromSeconds(10));
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the load did not start");
        var release = Task.Run(async () =>
        {
            await Task.Delay(200);
            proceed.Set();
        });

        // Cancels the load and waits for it to stop (a load may be rewriting the cache file) before deleting.
        session.Unsubscribe(server, name, deleteCache: true);
        await release;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Empty(server.SubscribedGroups);
        Assert.False(File.Exists(cacheFile));
        Assert.False(File.Exists(stateFile));
        Assert.Equal((0, 0), session.GetGroupCounts(server, name));
        var reopened = await session.OpenGroupAsync(server, name);
        Assert.Equal(0, reopened.Count);
        Assert.True(reopened.State.Read.IsEmpty);
    }

    [Fact]
    public async Task A_subscribed_group_is_the_same_whatever_case_it_is_opened_with()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TestContent.TextGroup("Alt.Mixed.Case", 12));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.Subscribe(server, "Alt.Mixed.Case");

        var group = await session.OpenGroupAsync(server, "alt.mixed.case");
        Assert.Equal("Alt.Mixed.Case", group.Name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.MarkRead(group, group.GetPostsSnapshot().Take(2), read: true);
        session.CloseGroup(group);
        Assert.Equal((12, 10), session.GetGroupCounts(server, "ALT.MIXED.CASE"));

        var reopened = await session.OpenGroupAsync(server, "ALT.mixed.CASE");
        Assert.Equal("Alt.Mixed.Case", reopened.Name);
        Assert.Equal(12, reopened.Count);
        Assert.Equal(10, reopened.UnreadCount);
        var probe = await session.ProbeGroupAsync(server, "alt.MIXED.case");
        Assert.Equal(0, probe.Uncached);

        string cacheFile = env.Paths.GetHeaderFile(server.Id, "Alt.Mixed.Case");
        Assert.True(File.Exists(cacheFile));
        session.Unsubscribe(server, "alt.mixed.case", deleteCache: true);
        Assert.Empty(server.SubscribedGroups);
        Assert.False(File.Exists(cacheFile));
        Assert.False(File.Exists(env.Paths.GetGroupStateFile(server.Id, "Alt.Mixed.Case")));
        Assert.True(reopened.IsClosed);
    }

    [Fact]
    public async Task Group_list_is_downloaded_with_descriptions_sorted_and_stored()
    {
        await using var env = new SessionTestEnv();
        var b = new DemoGroup("alt.test.b", "The B group");
        b.Articles.Add(TestContent.Text("b1@test", "b"));
        var a = new DemoGroup("Alt.Test.A", "The A group");
        a.Articles.Add(TestContent.Text("a1@test", "a"));
        var c = new DemoGroup("alt.test.c");
        var demo = env.StartServer(b, a, c);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        Assert.Empty(session.GetGroupList(server));
        Assert.Null(session.GetGroupListTimestamp(server));

        int lastProgress = -1;
        var groups = await session.DownloadGroupListAsync(server, new SyncProgress<int>(n => lastProgress = n));

        Assert.Equal(new[] { "Alt.Test.A", "alt.test.b", "alt.test.c" }, groups.Select(g => g.Name));
        Assert.Equal("The A group", groups[0].Description);
        Assert.Equal("The B group", groups[1].Description);
        Assert.True(string.IsNullOrEmpty(groups[2].Description));
        Assert.Equal(1, groups[0].High);
        Assert.Equal(3, lastProgress);
        Assert.Contains(demo.GetCommandLog(), l => l.StartsWith("LIST NEWSGROUPS", StringComparison.OrdinalIgnoreCase));

        var stored = session.GetGroupList(server);
        Assert.Equal(groups.Select(g => (g.Name, g.Description ?? "")), stored.Select(g => (g.Name, g.Description ?? "")));
        Assert.NotNull(session.GetGroupListTimestamp(server));
    }

    [Fact]
    public async Task TestServer_reports_the_connection_and_failures()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TestContent.TextGroup("alt.test", 1));
        var session = env.CreateSession();
        var server = new ServerConfig { Host = "127.0.0.1", Port = demo.Port, UseSsl = false, TimeoutSeconds = 10 };

        string report = await session.TestServerAsync(server);
        Assert.Contains("Greeting: 200 Gleaner demo server ready", report, StringComparison.Ordinal);
        Assert.Contains("TLS: no", report, StringComparison.Ordinal);
        Assert.Contains("Authenticated: no", report, StringComparison.Ordinal);
        Assert.Contains("Capabilities: ", report, StringComparison.Ordinal);
        Assert.Contains("READER", report, StringComparison.Ordinal);
        Assert.Contains("Round trip: ", report, StringComparison.Ordinal);
        Assert.Contains("DATE", demo.GetCommandLog());

        var closed = new ServerConfig { Host = "127.0.0.1", Port = TestContent.ClosedPort(), UseSsl = false, TimeoutSeconds = 5 };
        string failure = await session.TestServerAsync(closed);
        Assert.StartsWith("Failed: ", failure, StringComparison.Ordinal);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.TestServerAsync(server, cts.Token));
    }
}
