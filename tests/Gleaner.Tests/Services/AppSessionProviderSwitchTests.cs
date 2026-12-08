using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// A server entry pointed at another provider, or at another name or port of the same one: the cached articles are
/// compared with the server's numbers, the group is fetched afresh with its marks when they differ and the cache is
/// kept when they match, also across a restart and for a closed group.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionProviderSwitchTests
{
    /// <summary>
    /// The user points the server entry at another provider (another host and port, as the Servers dialog does). Its
    /// numbers for the group run from below to above the cached ones, with other people's posts at the cached numbers:
    /// the probe and "New" compare the cached articles, the cache is fetched afresh, and the read and delete marks follow
    /// their posts to their new numbers, also after the group is opened again.
    /// </summary>
    [Fact]
    public async Task A_server_entry_pointed_at_a_provider_whose_numbers_contain_the_cached_ones_fetches_the_group_afresh_with_the_marks()
    {
        const string name = "alt.binaries.contains";
        await using var env = new SessionTestEnv();
        var (session, server, group, _) = await FetchAndMarkAsync(env, name);

        var other = new MutableOverviewServer(name);
        env.Track(other);
        Serve(other, 1, "chatter", 15);
        Serve(other, 16, "seen", 5);
        PointAt(session, server, "127.1", other.Port);

        Assert.Equal(20, (await session.ProbeGroupAsync(server, name)).NewSinceCached);
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 20 && group.Count == 20,
            $"{fetched.NewHeaders} new headers, {group.Count} posts. {LogText(session)}");
        Assert.True(Logged(session, "the server renumbered the group (article "), LogText(session));
        AssertMarksFollowed(group, "after the fetch");
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        AssertMarksFollowed(group, "after opening the group again");
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
    }

    /// <summary>
    /// The server entry is pointed at another provider while the group is closed, and the app is closed before anything
    /// is fetched from it. After the restart the probe (the group still closed: it compares nothing) notes the other host
    /// in the stored state and leaves the comparison pending, so the first fetch checks the cached articles although the
    /// state names the new host by then: the cache is fetched afresh and the marks follow their posts.
    /// </summary>
    [Fact]
    public async Task A_group_closed_while_its_server_entry_was_pointed_at_another_provider_is_checked_after_a_restart()
    {
        const string name = "alt.binaries.restart";
        await using var env = new SessionTestEnv();
        var (session, server, group, _) = await FetchAndMarkAsync(env, name);
        session.CloseGroup(group);

        var other = new MutableOverviewServer(name);
        env.Track(other);
        Serve(other, 1, "chatter", 15);
        Serve(other, 16, "seen", 5);
        PointAt(session, server, "127.1", other.Port);
        await env.CloseSessionAsync(session);

        var restarted = env.CreateSession();
        server = restarted.Settings.Servers.Single();
        await restarted.ProbeGroupAsync(server, name);
        group = await restarted.OpenGroupAsync(server, name);
        Assert.True(group.State.NumberingCheckFrom == 1 && group.State.ServerHost == "127.1",
            $"after the probe: check from {group.State.NumberingCheckFrom}, host {group.State.ServerHost}");
        var fetched = await restarted.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 20 && group.Count == 20,
            $"{fetched.NewHeaders} new headers, {group.Count} posts. {LogText(restarted)}");
        AssertMarksFollowed(group, "after the restart");
    }

    /// <summary>
    /// The user enters another name of the same provider: one overview of the newest cached articles shows them under
    /// their numbers, so the cache and its marks stay and nothing is fetched again.
    /// </summary>
    [Fact]
    public async Task A_server_entry_pointed_at_another_name_of_the_same_provider_keeps_the_cache_after_one_compare()
    {
        const string name = "alt.binaries.samehost";
        await using var env = new SessionTestEnv();
        var (session, server, group, nntp) = await FetchAndMarkAsync(env, name);

        PointAt(session, server, "127.1", server.Port);
        int before = Overviews(nntp);
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 0 && group.Count == 5 && Post(group, "seen", 2).IsRead,
            $"{fetched.NewHeaders} new headers, {group.Count} posts, read marks {group.State.Read}. {LogText(session)}");
        Assert.Equal(1, Overviews(nntp) - before);
        Assert.Null(group.State.NumberingCheckFrom);
        Assert.Equal("127.1", group.State.ServerHost);
        Assert.False(Logged(session, "renumbered"), LogText(session));
    }

    /// <summary>
    /// The user enters another name of the same provider, and the oldest cached articles have expired there meanwhile.
    /// One overview of the newest cached articles shows them under their numbers: the cache stays, the expired posts go
    /// with their marks (nothing is carried for them: the server proved the numbering), the marks of the posts kept stay,
    /// and the check is settled.
    /// </summary>
    [Fact]
    public async Task Another_name_of_the_same_provider_with_old_articles_expired_keeps_the_rest_and_carries_no_marks()
    {
        const string name = "alt.binaries.expired";
        await using var env = new SessionTestEnv();
        var nntp = new MutableOverviewServer(name);
        env.Track(nntp);
        Serve(nntp, 1, "seen", 10);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, nntp.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(10, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [Post(group, "seen", 2), Post(group, "seen", 8)], read: true);
        session.DeletePosts(group, [Post(group, "seen", 3)], deleted: true);

        // Articles 1-4 expired on the provider, two new ones came; the entry now names it differently.
        for (long n = 1; n <= 4; n++) nntp.Remove(n);
        Serve(nntp, 11, "new", 2);
        PointAt(session, server, "127.1", server.Port);
        int before = Overviews(nntp);
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 2 && group.Count == 8,
            $"{fetched.NewHeaders} new headers, {group.Count} posts. {LogText(session)}");
        Assert.Equal(2, Overviews(nntp) - before); // the compare and the new articles
        Assert.True(Post(group, "seen", 8).IsRead, $"read marks {group.State.Read}. {LogText(session)}");
        Assert.Equal("8", group.State.Read.ToString());
        Assert.True(group.State.Deleted.IsEmpty, $"delete marks {group.State.Deleted}");
        lock (group.SyncRoot) Assert.Null(group.CarriedMarks);
        Assert.Null(group.State.NumberingCheckFrom);
        Assert.Equal("127.1", group.State.ServerHost);
        Assert.False(Logged(session, "renumbered") || Logged(session, "go to their articles"), LogText(session));
    }

    /// <summary>
    /// Another port of the same host (e.g. TLS) is the same provider: nothing is compared. A cache whose state did not
    /// note a host yet (written before the host was noted) is taken as it is when the host changes, and the host is noted.
    /// </summary>
    [Fact]
    public async Task Another_port_alone_or_a_state_without_a_noted_host_starts_no_check()
    {
        const string name = "alt.binaries.port";
        await using var env = new SessionTestEnv();
        var (session, server, group, _) = await FetchAndMarkAsync(env, name);

        var moved = new MutableOverviewServer(name);
        env.Track(moved);
        Serve(moved, 1, "seen", 5);
        PointAt(session, server, server.Host, moved.Port);
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.Equal(0, Overviews(moved));

        lock (group.SyncRoot) group.State.ServerHost = null;
        PointAt(session, server, "127.1", moved.Port);
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);

        Assert.Equal(0, Overviews(moved));
        Assert.True(group.Count == 5 && Post(group, "seen", 2).IsRead, $"{group.Count} posts, read marks {group.State.Read}.");
        Assert.Null(group.State.NumberingCheckFrom);
        Assert.Equal("127.1", group.State.ServerHost);
    }

    /// <summary>
    /// The entry is pointed at a provider that numbers the group below every cached article while the group is closed.
    /// The probe of the closed group is the first to see the other host: it warns once that the cache lies above the
    /// server's numbers; opening the group and fetching "New" twice warns no more, finds nothing and keeps the cache and
    /// its marks.
    /// </summary>
    [Fact]
    public async Task Host_change_first_seen_by_the_probe_of_a_closed_group_whose_cache_lies_above_the_server_warns_once()
    {
        const string name = "alt.binaries.above";
        await using var env = new SessionTestEnv();
        var nntp = new MutableOverviewServer(name);
        env.Track(nntp);
        Serve(nntp, 5_001, "seen", 5);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, nntp.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [Post(group, "seen", 2)], read: true);
        session.CloseGroup(group);

        var other = new MutableOverviewServer(name);
        env.Track(other);
        Serve(other, 1, "chatter", 20);
        PointAt(session, server, "127.1", other.Port);

        var probe = await session.ProbeGroupAsync(server, name);
        group = await session.OpenGroupAsync(server, name);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
            Assert.True(!fetched.Cancelled && fetched.NewHeaders == 0, $"attempt {attempt}: {fetched.NewHeaders} new. {LogText(session)}");
        }

        Assert.Equal(0, probe.NewSinceCached);
        Assert.True(group.Count == 5 && Post(group, "seen", 2).IsRead, $"{group.Count} posts, read marks {group.State.Read}.");
        int warnings = session.Log.GetRecent().Count(e => e.Message.Contains("below every cached one", StringComparison.Ordinal));
        Assert.True(warnings == 1, $"{warnings} warnings. {LogText(session)}");
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A session whose server (<c>Nntp</c>) serves "seen 1".."seen 5" at articles 1-5; the group is opened and fetched,
    /// "seen 2" is read and "seen 4" deleted (which marks it read as well).
    /// </summary>
    private static async Task<(AppSession Session, ServerConfig Server, GroupData Group, MutableOverviewServer Nntp)> FetchAndMarkAsync(
        SessionTestEnv env, string name)
    {
        var nntp = new MutableOverviewServer(name);
        env.Track(nntp);
        Serve(nntp, 1, "seen", 5);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, nntp.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [Post(group, "seen", 2)], read: true);
        session.DeletePosts(group, [Post(group, "seen", 4)], deleted: true);
        return (session, server, group, nntp);
    }

    /// <summary>"seen 2" (read) and "seen 4" (deleted) are at 17 and 19 on the other provider.</summary>
    private static void AssertMarksFollowed(GroupData group, string when)
    {
        Assert.True(Post(group, "seen", 2).IsRead && Post(group, "seen", 4).HasFlag(PostFlags.Deleted) && group.UnreadCount == 18,
            $"{when}: read marks {group.State.Read}, delete marks {group.State.Deleted}, {group.UnreadCount} unread.");
        Assert.Equal("17,19", group.State.Read.ToString());
        Assert.Equal("19", group.State.Deleted.ToString());
    }

    /// <summary>
    /// What the Servers dialog does when the user edits the entry: the live entry gets the new host and port (open groups
    /// and pools keep references to it), and the settings are applied.
    /// </summary>
    private static void PointAt(AppSession session, ServerConfig server, string host, int port)
    {
        var live = session.Settings.FindServer(server.Id) ?? throw new InvalidOperationException("The server entry is gone.");
        live.Host = host;
        live.Port = port;
        session.ApplySettings();
    }

    /// <summary>Text posts "{prefix} 1".. at articles <paramref name="first"/>.. (ids "{prefix}1@switch.test"..).</summary>
    private static void Serve(MutableOverviewServer server, long first, string prefix, int count)
    {
        for (int i = 1; i <= count; i++)
        {
            long number = first + i - 1;
            server.Set(number, OverviewLine(number, Encoding.ASCII.GetBytes(prefix + " " + i.ToString(CultureInfo.InvariantCulture)),
                "poster@example.com", BaseDate, Id(prefix, i)));
        }
    }

    private static int Overviews(MutableOverviewServer server) =>
        server.Commands.Count(c => c.StartsWith("XOVER", StringComparison.OrdinalIgnoreCase) || c.StartsWith("OVER", StringComparison.OrdinalIgnoreCase));

    private static string Id(string prefix, long n) => string.Create(CultureInfo.InvariantCulture, $"{prefix}{n}@switch.test");

    private static PostItem Post(GroupData group, string prefix, long n) => Find(group, p => p.Segments[0].MessageId == Id(prefix, n));

    private static bool Logged(AppSession session, string text) =>
        session.Log.GetRecent().Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    private static string LogText(AppSession session) => "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));
}
