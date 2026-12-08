using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Gleaner.Core.Decoding;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Storage;

/// <summary>
/// AppSession on a real data folder: settings and group state that cannot be read are never overwritten with defaults
/// later, and decomposed (NFD) Hangul in headers matches Hangul typed with the IME (NFC).
/// </summary>
/// <remarks>
/// Every test that constructs an AppSession (process-wide fallback encodings) joins the Services AppSession collection
/// (by name, so this folder compiles on its own).
/// </remarks>
[Collection("Services.AppSession (process-wide state)")]
public sealed class AppSessionStorageTests
{
    /// <summary>"드라마" as the Korean IME types it (precomposed syllables, NFC).</summary>
    private const string TypedHangul = "드라마";

    static AppSessionStorageTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    // ---- stored data that cannot be read is not replaced ----------------------------------------------------------------

    [Fact]
    public async Task Settings_that_cannot_be_read_at_startup_are_not_replaced_by_defaults_when_the_session_closes()
    {
        await using var env = new SessionEnv();
        var stored = new AppSettings();
        stored.Servers.Add(new ServerConfig
        {
            Name = "Main account",
            Host = "news.example.invalid",
            Username = "reader",
            SubscribedGroups = { "alt.binaries.test" },
        });
        stored.FilterRules.Add(new FilterRule { Field = FilterField.Subject, Pattern = "*spam*", Action = FilterAction.Hide });
        SettingsStore.Save(env.Paths, stored);

        int serversSeen = -1;
        AppSession? session = null;
        // A backup or sync client (or a virus scanner) holds settings.json while Gleaner starts.
        using (new FileStream(env.Paths.SettingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                session = env.Track(new AppSession(env.Paths));
                serversSeen = session.Settings.Servers.Count;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Refusing to start is a valid answer: the file is then certainly left alone.
            }
        }
        // The lock is gone; the user closes the app (any settings change saves the same way).
        if (session is not null) await session.DisposeAsync();

        var survivors = Directory.GetFiles(env.Paths.DataDir, "settings.json*")
            .Where(f => File.ReadAllText(f).Contains("news.example.invalid", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Assert.True(survivors.Count > 0,
            $"settings.json was unreadable at startup; the session ran with {serversSeen} server(s) and its exit save replaced the "
            + $"stored servers, credentials, subscriptions and filter rules. Now on disk: {File.ReadAllText(env.Paths.SettingsFile).Length} "
            + "characters of defaults, and no copy of the stored settings anywhere.");
    }

    [Fact]
    public async Task Group_state_that_cannot_be_read_when_the_group_opens_is_not_replaced_when_it_closes()
    {
        const string name = "alt.binaries.locked";
        await using var env = new SessionEnv();
        var server = SessionEnv.LoopbackServer(port: 1);
        env.WriteReadGroup(server, name, posts: 10);
        string stateFile = env.Paths.GetGroupStateFile(server.Id, name);

        var session = env.Track(new AppSession(env.Paths));
        int unreadAfterOpen = -1;
        GroupData? group = null;
        // Something holds the state file for a moment while the group is opened.
        using (new FileStream(stateFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                group = await session.OpenGroupAsync(server, name);
                unreadAfterOpen = group.UnreadCount;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Refusing to open the group is a valid answer too.
            }
        }
        // Later (switching groups, LRU eviction or exit) the group is closed and its state saved.
        if (group is not null) session.CloseGroup(group);
        await session.DisposeAsync();

        var after = new GroupStateStore(env.Paths).Load(server.Id, name);
        Assert.True(after.Read.ToString() == "1-10" && after.Fetched.ToString() == "1-10",
            $"The state file was unreadable when the group opened: {unreadAfterOpen} of 10 read posts were shown unread, and closing "
            + $"the group saved that state over the real one. On disk now: Read='{after.Read}' Fetched='{after.Fetched}' "
            + "(was Read='1-10' Fetched='1-10').");
    }

    [Fact]
    public async Task Refreshing_counts_of_a_group_whose_state_cannot_be_read_does_not_replace_the_state()
    {
        const string name = "alt.binaries.denied";
        await using var env = new SessionEnv();
        var content = new DemoGroup(name);
        for (int i = 1; i <= 10; i++)
        {
            content.Articles.Add(new DemoArticle
            {
                Number = i,
                MessageId = string.Create(CultureInfo.InvariantCulture, $"d{i}@store.test"),
                Subject = "Post " + i.ToString(CultureInfo.InvariantCulture),
                From = "Poster <poster@example.com>",
                DateUtc = DateTime.UtcNow.AddHours(-2),
                Body = "Hello.\r\n"u8.ToArray(),
            });
        }
        var demo = env.StartServer(content);
        var server = SessionEnv.LoopbackServer(demo.Port);
        env.WriteReadGroup(server, name, posts: 10);
        string stateFile = env.Paths.GetGroupStateFile(server.Id, name);

        var session = env.Track(new AppSession(env.Paths));
        session.Settings.Servers.Add(server);
        // Reading is denied (e.g. ACLs of a data folder copied from another account); the folder still allows replacing it.
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        SetRule(stateFile, deny, add: true);
        try
        {
            try
            {
                await session.ProbeGroupAsync(server, name); // Refresh counts / "+N new" (Shift+F5)
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Reporting the unreadable state is a valid answer.
            }
        }
        finally
        {
            SetRule(stateFile, deny, add: false);
        }
        await session.DisposeAsync();

        var after = new GroupStateStore(env.Paths).Load(server.Id, name);
        Assert.True(after.Read.ToString() == "1-10" && after.Fetched.ToString() == "1-10",
            $"The probe loaded an empty state in place of the unreadable one and saved it at once. On disk now: Read='{after.Read}' "
            + $"Fetched='{after.Fetched}' ServerHigh={after.ServerHigh} (was Read='1-10' Fetched='1-10').");
    }

    // ---- decomposed Hangul ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Hangul_typed_with_the_IME_finds_posts_whose_headers_carry_decomposed_Hangul()
    {
        const string name = "alt.binaries.korean";
        string fileName = (TypedHangul + " 01화.mkv").Normalize(NormalizationForm.FormD); // "드라마 01화.mkv" as macOS names it
        Assert.False(fileName.IsNormalized(NormalizationForm.FormC));

        await using var env = new SessionEnv();
        var content = new DemoGroup(name);
        content.Articles.Add(new DemoArticle
        {
            Number = 1,
            MessageId = "nfd1@store.test",
            Subject = "\"" + fileName + "\" yEnc (1/1)",
            From = "Mac poster <mac@example.com>",
            DateUtc = DateTime.UtcNow.AddHours(-1),
            Body = "=ybegin line=128 size=4 name=x\r\nabcd\r\n=yend size=4\r\n"u8.ToArray(),
        });
        var demo = env.StartServer(content);
        var server = SessionEnv.LoopbackServer(demo.Port);
        var session = env.Track(new AppSession(env.Paths));
        session.Settings.Servers.Add(server);
        session.Settings.FilterRules.Add(new FilterRule
        {
            Field = FilterField.Subject,
            Pattern = "*" + TypedHangul + "*",
            Action = FilterAction.Highlight,
        });

        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var post = Assert.Single(group.GetPostsSnapshot());

        bool quickFilterFinds = new QuickFilter(TypedHangul).Matches(post, DateTime.UtcNow);
        bool ruleMatches = post.HasFlag(PostFlags.Highlighted);
        Assert.True(quickFilterFinds && ruleMatches,
            $"The list shows the post \"{post.FileName}\" (decomposed jamo, {post.Subject.Length} UTF-16 units). Typing "
            + $"\"{TypedHangul}\" in the filter box finds it: {quickFilterFinds}; the rule \"*{TypedHangul}*\" highlights it: {ruleMatches}.");
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private static void SetRule(string path, FileSystemAccessRule rule, bool add)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return;
        var security = file.GetAccessControl();
        if (add) security.AddAccessRule(rule);
        else security.RemoveAccessRule(rule);
        file.SetAccessControl(security);
    }

    /// <summary>Temporary data folder plus the sessions and demo servers of one test; restores the fallback encodings.</summary>
    private sealed class SessionEnv : IAsyncDisposable
    {
        private readonly Encoding _headerFallback = HeaderDecoder.FallbackEncoding;
        private readonly Encoding _overviewFallback = OverviewParser.FallbackEncoding;
        private readonly List<IAsyncDisposable> _owned = new();

        public SessionEnv()
        {
            Root = Path.Combine(Path.GetTempPath(), "gleaner-session-storage-" + Guid.NewGuid().ToString("N"));
            Paths = new AppPaths(Path.Combine(Root, "data"));
            Paths.EnsureCreated();
        }

        public string Root { get; }
        public AppPaths Paths { get; }

        public static ServerConfig LoopbackServer(int port) => new()
        {
            Name = "Loopback",
            Host = "127.0.0.1",
            Port = port,
            UseSsl = false,
            Connections = 2,
            TimeoutSeconds = 15,
        };

        public AppSession Track(AppSession session)
        {
            _owned.Add(session);
            return session;
        }

        public DemoNntpServer StartServer(params DemoGroup[] groups)
        {
            var server = new DemoNntpServer(groups);
            _owned.Add(server);
            server.Start(0);
            return server;
        }

        /// <summary><paramref name="posts"/> cached text posts (articles 1..posts), all fetched and read, stored like a session does.</summary>
        public void WriteReadGroup(ServerConfig server, string group, int posts)
        {
            var headers = new List<ArticleHeader>(posts);
            for (int i = 1; i <= posts; i++)
            {
                headers.Add(new ArticleHeader
                {
                    Number = i,
                    Subject = "Post " + i.ToString(CultureInfo.InvariantCulture),
                    From = "Poster <poster@example.com>",
                    DateUtc = DateTime.UtcNow.AddHours(-2),
                    MessageId = string.Create(CultureInfo.InvariantCulture, $"d{i}@store.test"),
                    Bytes = 500,
                    Lines = 3,
                });
            }
            new HeaderCache(Paths).Append(server.Id, group, headers);
            var state = new GroupState { ServerId = server.Id, Group = group, TotalPosts = posts, UnreadPosts = 0 };
            state.Fetched.AddRange(1, posts);
            state.Read.AddRange(1, posts);
            new GroupStateStore(Paths).Save(state);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var owned in _owned)
            {
                try
                {
                    await owned.DisposeAsync();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Cleanup only.
                }
            }
            HeaderDecoder.FallbackEncoding = _headerFallback;
            OverviewParser.FallbackEncoding = _overviewFallback;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(100);
                }
            }
        }
    }
}
