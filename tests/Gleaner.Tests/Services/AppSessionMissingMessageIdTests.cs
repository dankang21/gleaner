using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Overview lines without a message-id: they are no evidence for or against a renumbering, and a header read again from
/// such a line after a fallback charset change is kept.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionMissingMessageIdTests
{
    /// <summary>
    /// The server entry is pointed at another name of the same server, which starts the numbering check of every cached
    /// article. The server's lines at the compared numbers carry no message-id: no evidence, so the check stays pending
    /// (the cache and marks stay, the new article is fetched). Once the lines carry their message-ids again, the next
    /// fetch settles the check and nothing is dropped.
    /// </summary>
    [Fact]
    public async Task Pending_numbering_check_answered_by_lines_without_message_ids_stays_pending_until_the_server_shows_them()
    {
        const string name = "alt.binaries.pending";
        await using var env = new SessionTestEnv();
        var nntp = new MutableOverviewServer(name);
        env.Track(nntp);
        for (int i = 1; i <= 5; i++) nntp.Set(i, Line(i, Id(i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, nntp.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [Post(group, 2)], read: true);
        session.DeletePosts(group, [Post(group, 4)], deleted: true);

        for (int i = 1; i <= 5; i++) nntp.Set(i, Line(i, ""));
        nntp.Set(6, Line(6, Id(6)));
        PointAt(session, server, "127.1");
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 1 && group.Count == 6 && group.State.NumberingCheckFrom == 1,
            $"{fetched.NewHeaders} new headers, {group.Count} posts, check from {group.State.NumberingCheckFrom}. {LogText(session)}");

        for (int i = 1; i <= 5; i++) nntp.Set(i, Line(i, Id(i)));
        fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 0 && group.Count == 6 && group.State.NumberingCheckFrom is null,
            $"{fetched.NewHeaders} new headers, {group.Count} posts, check from {group.State.NumberingCheckFrom}. {LogText(session)}");
        Assert.DoesNotContain(session.Log.GetRecent(), e => e.Message.Contains("renumbered", StringComparison.Ordinal));
        Assert.Equal("2,4", group.State.Read.ToString());
        Assert.Equal("4", group.State.Deleted.ToString());
    }

    /// <summary>
    /// The group was renumbered: other articles at the cached numbers, some of their overview lines without a
    /// message-id. Those lines are left out of the comparison; the others still show the renumbering.
    /// </summary>
    [Fact]
    public async Task Renumbering_is_found_when_some_compared_lines_carry_no_message_id()
    {
        const string name = "alt.binaries.renumbered";
        await using var env = new SessionTestEnv();
        var nntp = new MutableOverviewServer(name);
        env.Track(nntp);
        for (int i = 1; i <= 5; i++) nntp.Set(i, Line(i, Id(i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, nntp.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);

        nntp.Clear();
        nntp.Set(2, Line(2, "other2@ids.test"));
        nntp.Set(3, Line(3, ""));
        nntp.Set(4, Line(4, "other4@ids.test"));
        nntp.Set(5, Line(5, ""));
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.Contains(session.Log.GetRecent(), e => e.Message.Contains("the server renumbered the group", StringComparison.Ordinal));
        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 4 && group.Count == 4,
            $"{fetched.NewHeaders} new headers, {group.Count} posts. {LogText(session)}");
    }

    /// <summary>
    /// The oldest cached article expired, so "New" compares the newest cached articles with the server's overview at
    /// their numbers. The server's line for one of them carries no message-id (an empty field, or one too long to keep):
    /// that tells nothing about the numbering. The cache and the read and delete marks stay; only the expired post goes.
    /// </summary>
    [Fact]
    public async Task Overview_line_without_a_message_id_is_no_proof_that_the_group_was_renumbered()
    {
        const string name = "alt.binaries.noid";
        await using var env = new SessionTestEnv();
        var nntp = new MutableOverviewServer(name);
        env.Track(nntp);
        for (int i = 1; i <= 5; i++) nntp.Set(i, Line(i, Id(i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, nntp.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [Post(group, 2)], read: true);
        session.DeletePosts(group, [Post(group, 4)], deleted: true);

        nntp.Remove(1); // expired
        nntp.Set(5, Line(5, "")); // "<>"
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        string log = "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));
        Assert.False(session.Log.GetRecent().Any(e => e.Message.Contains("renumbered", StringComparison.Ordinal)), log);
        Assert.True(!fetched.Cancelled && fetched.NewHeaders == 0 && group.Count == 4, $"{fetched.NewHeaders} new headers, {group.Count} posts. {log}");
        Assert.Equal("2,4", group.State.Read.ToString());
        Assert.Equal("4", group.State.Deleted.ToString());
    }

    /// <summary>
    /// After the fallback charset changed, the cached header of a post with an 8-bit subject is read again; the server's
    /// line for it carries no message-id this time. That tells nothing about the article: the post stays (decoded with the
    /// new charset, its message-id and read mark kept) instead of being dropped as gone from the server for good.
    /// </summary>
    [Fact]
    public async Task Header_read_again_from_a_line_without_a_message_id_after_a_charset_change_is_kept()
    {
        const string name = "alt.binaries.recode";
        const string korean = "\"한글영화.rar\" yEnc (1/1)";
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp949 = Encoding.GetEncoding(949);
        await using var env = new SessionTestEnv();
        var nntp = new MutableOverviewServer(name);
        env.Track(nntp);
        nntp.Set(1, RawLine(1, Encoding.ASCII.GetBytes("\"plain1.bin\" yEnc (1/1)"), "plain1@ids.test"));
        nntp.Set(2, RawLine(2, cp949.GetBytes(korean), "korean2@ids.test"));
        nntp.Set(3, RawLine(3, Encoding.ASCII.GetBytes("\"plain3.bin\" yEnc (1/1)"), "plain3@ids.test"));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, nntp.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(3, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [Find(group, p => p.Segments[0].MessageId == "korean2@ids.test")], read: true);

        nntp.Set(2, RawLine(2, cp949.GetBytes(korean), ""));
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        string text = $"{group.Count} posts: " + string.Join(", ", group.GetPostsSnapshot().Select(p => $"{p.Subject} [{p.Segments[0].MessageId}]"))
                      + $"; read {group.State.Read}. {LogText(session)}";
        Assert.True(!fetched.Cancelled && group.Count == 3, text);
        var post = Find(group, p => p.Subject == korean);
        Assert.True(post.Segments[0].MessageId == "korean2@ids.test" && post.IsRead, text);
        Assert.DoesNotContain(session.Log.GetRecent(), e => e.Message.Contains("no longer has", StringComparison.Ordinal));

        // Saved that way: the group opened again shows the same.
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        post = Find(group, p => p.Subject == korean);
        Assert.True(group.Count == 3 && post.Segments[0].MessageId == "korean2@ids.test" && post.IsRead, $"{group.Count} posts after opening again.");
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    private static byte[] RawLine(long n, byte[] subject, string messageId) =>
        OverviewLine(n, subject, "poster@example.com", BaseDate, messageId);

    private static string Id(long n) => string.Create(CultureInfo.InvariantCulture, $"post{n}@ids.test");

    private static byte[] Line(long n, string messageId) =>
        OverviewLine(n, Encoding.ASCII.GetBytes("post " + n.ToString(CultureInfo.InvariantCulture)), "poster@example.com",
            BaseDate, messageId);

    private static PostItem Post(GroupData group, long n) => Find(group, p => p.Segments[0].MessageId == Id(n));

    private static string LogText(AppSession session) => "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));

    /// <summary>What the Servers dialog does when the user edits the entry's host: the live entry changes and the settings are applied.</summary>
    private static void PointAt(AppSession session, ServerConfig server, string host)
    {
        var live = session.Settings.FindServer(server.Id) ?? throw new InvalidOperationException("The server entry is gone.");
        live.Host = host;
        session.ApplySettings();
    }
}
