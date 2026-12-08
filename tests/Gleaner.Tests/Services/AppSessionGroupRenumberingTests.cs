using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Renumbered groups and servers lagging behind the cache: a numbering below every cached article is checked once it
/// reaches the cache, a lagging backend keeps the cache and its marks, a numbering above the cache is fetched afresh,
/// and a low watermark that a probe stored is applied by the next fetch.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionGroupRenumberingTests
{
    static AppSessionGroupRenumberingTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static Encoding Cp949 => Encoding.GetEncoding(949);

    // ---- Articles below every cached one -------------------------------------------------------------------------------

    [Fact]
    public async Task Cached_articles_found_under_lower_numbers_drop_the_old_numbering_and_the_posts_fetched_again_keep_their_marks()
    {
        const string name = "alt.binaries.lower";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 1; i <= 5; i++) raw.Set(5_000 + i, Line(5_000 + i, Numbered("Kept", i), Id("kept", i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        session.MarkRead(group, [Post(group, "kept", 1), Post(group, "kept", 2), Post(group, "kept", 3)], read: true);
        session.DeletePosts(group, [Post(group, "kept", 4)], deleted: true);

        // The provider renumbered the group lower: the same five articles as 1-5, and three posted since.
        raw.Clear();
        for (int i = 1; i <= 5; i++) raw.Set(i, Line(i, Numbered("Kept", i), Id("kept", i)));
        for (int i = 6; i <= 8; i++) raw.Set(i, Line(i, Numbered("Posted since", i), Id("since", i)));
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.True(Logged(session, "renumbered the group (it has articles up to 8 only, below every cached one (5001-5005), and cached article"),
            LogText(session));
        Assert.True(Logged(session, "The read and delete marks of 4 posts go to their articles fetched again"), LogText(session));
        AssertMarks(group, "after the renumbering");
        Assert.Null(group.CarriedMarks);

        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        AssertMarks(group, "after opening the group again");

        static void AssertMarks(GroupData group, string when)
        {
            Assert.True(Post(group, "kept", 1).IsRead && Post(group, "kept", 2).IsRead && Post(group, "kept", 3).IsRead
                        && Post(group, "kept", 4).HasFlag(PostFlags.Deleted) && !Post(group, "kept", 5).IsRead,
                $"{when}: read marks {group.State.Read}, delete marks {group.State.Deleted}.");
            Assert.Equal(8, group.Count);
            Assert.Equal(4, group.UnreadCount); // the fifth one and the three posted since
            Assert.Equal("1-8", group.State.Fetched.ToString());
            Assert.Equal("1-4", group.State.Read.ToString());
            Assert.Equal("4", group.State.Deleted.ToString());
        }
    }

    [Fact]
    public async Task A_backend_lagging_behind_every_cached_article_keeps_the_cache_and_its_marks_and_the_check_ends_once_it_caught_up()
    {
        const string name = "alt.binaries.lagging";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 1; i <= 20; i++) raw.Set(i, Line(i, Numbered("Post", i), Id("post", i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 5);
        session.MarkRead(group, [Post(group, "post", 16), Post(group, "post", 17)], read: true);
        session.DeletePosts(group, [Post(group, "post", 18)], deleted: true);

        // A backend that has the articles up to 13 only.
        for (int i = 14; i <= 20; i++) raw.Remove(i);
        var lagging = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var probe = await session.ProbeGroupAsync(server, name);

        Assert.False(lagging.Cancelled);
        Assert.Equal(0, lagging.NewHeaders);
        Assert.Equal(0, probe.NewSinceCached);
        Assert.Equal(16L, group.State.NumberingCheckFrom);
        Assert.Equal(1, LogCount(session, "below every cached one (16-20)"));
        AssertKept(group, posts: 5);

        // Back on a backend that is up to date, with two articles posted since.
        for (int i = 14; i <= 22; i++) raw.Set(i, Line(i, Numbered("Post", i), Id("post", i)));
        var caughtUp = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.Equal(2, caughtUp.NewHeaders);
        Assert.Null(group.State.NumberingCheckFrom);
        Assert.False(Logged(session, "renumbered the group ("), LogText(session));
        AssertKept(group, posts: 7);

        static void AssertKept(GroupData group, int posts)
        {
            Assert.Equal(posts, group.Count);
            Assert.True(Post(group, "post", 16).IsRead && Post(group, "post", 17).IsRead && Post(group, "post", 18).HasFlag(PostFlags.Deleted));
            Assert.Equal("16-18", group.State.Read.ToString());
            Assert.Equal("18", group.State.Deleted.ToString());
        }
    }

    [Fact]
    public async Task A_server_lagging_behind_the_newest_cached_articles_or_reporting_the_group_empty_keeps_the_cache()
    {
        const string name = "alt.binaries.kept";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (long n = 1; n <= 10; n++) raw.Set(n, Line(n, Numbered("Kept", n), Id("kept", n)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        raw.Remove(9);
        raw.Remove(10); // a backend two articles behind: it still has the cached ones below
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);
        Assert.Equal(10, group.Count);

        raw.Clear(); // "211 0 1 0": nothing to compare the cache with
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        Assert.False(Logged(session, "renumbered"), LogText(session));
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(10, group.Count);
    }

    [Fact]
    public async Task A_probe_of_the_closed_group_notes_the_check_and_after_a_restart_a_fetch_finds_the_renumbering_once_the_numbering_reaches_the_cache()
    {
        const string name = "alt.binaries.restart";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 51; i <= 55; i++) raw.Set(i, Line(i, Numbered("Old", i), Id("old", i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        session.MarkRead(group, group.GetPostsSnapshot(), read: true);
        session.CloseGroup(group);

        // Another provider with articles 1-10, none of them cached; the group tree probes the closed group.
        raw.Clear();
        for (int i = 1; i <= 10; i++) raw.Set(i, Line(i, Numbered("New", i), Id("new", i)));
        var probe = await session.ProbeGroupAsync(server, name);

        Assert.Equal(0, probe.NewSinceCached);
        Assert.Equal(51L, new GroupStateStore(env.Paths).Load(server.Id, name).NumberingCheckFrom);
        Assert.Equal(1, LogCount(session, "below every cached one (51-55)"));

        // After a restart the cache and its marks are still there, and "New" asks for nothing.
        var id = server.Id;
        await env.CloseSessionAsync(session);
        session = env.CreateSession();
        server = session.Settings.FindServer(id)!;
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.Equal(5, group.Count);
        Assert.Equal(0, group.UnreadCount);

        // The new numbering reaches the cached numbers: other articles there.
        for (int i = 11; i <= 60; i++) raw.Set(i, Line(i, Numbered("New", i), Id("new", i)));
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.True(Logged(session, "renumbered the group (article 51 is another article now)"), LogText(session));
        Assert.Equal(60, group.Count);
        Assert.Equal(60, group.UnreadCount);
        Assert.Null(group.State.NumberingCheckFrom);
    }

    /// <summary>
    /// With nothing to tell a renumbering from a backend lagging behind (no cached article among the server's ones),
    /// the cache and its marks stay and "New" asks for nothing. Once the new numbering reaches the cached numbers, the
    /// other articles there show the renumbering and the group is fetched afresh, so the old numbers never hide the new
    /// numbering's articles.
    /// </summary>
    [Fact]
    public async Task A_group_numbered_below_every_cached_article_is_fetched_afresh_once_its_numbering_reaches_the_cache()
    {
        const string name = "alt.binaries.below";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (long n = 51; n <= 55; n++) raw.Set(n, Line(n, Numbered("Old provider", n), Id("old", n)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        session.MarkRead(group, group.GetPostsSnapshot(), read: true);
        Assert.Equal(0, group.UnreadCount);

        // Another provider numbers the group 1..10.
        raw.Clear();
        for (long n = 1; n <= 10; n++) raw.Set(n, Line(n, Numbered("New provider", n), Id("new", n)));
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.Equal(0, result.NewHeaders);
        Assert.True(Logged(session, "the server has articles up to 10 only, below every cached one (51-55)"), LogText(session));
        Assert.False(Logged(session, "renumbered the group"), LogText(session));
        Assert.Equal(5, group.Count);
        Assert.Equal(0, group.UnreadCount);
        Assert.Equal(51L, group.State.NumberingCheckFrom);

        // Its numbering reaches the cached numbers.
        for (long n = 11; n <= 60; n++) raw.Set(n, Line(n, Numbered("New provider", n), Id("new", n)));
        result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.True(Logged(session, "renumbered the group (article 51 is another article now)"), LogText(session));
        Assert.Equal(Enumerable.Range(1, 60).Select(n => Numbered("New provider", n)).Order(StringComparer.Ordinal),
            group.GetPostsSnapshot().Select(p => p.Subject).Order(StringComparer.Ordinal));
        Assert.Equal(60, group.UnreadCount);
        Assert.Equal("1-60", group.State.Fetched.ToString());
        Assert.Null(group.State.NumberingCheckFrom);
    }

    /// <summary>
    /// The server entry is pointed at another provider whose numbering of the group is lower than the cached numbers
    /// and does not reach them, so nothing can be compared yet. Once the new numbering grows past the cached numbers,
    /// the provider's articles at those numbers are fetched and the old provider's posts are not shown in their place.
    /// </summary>
    [Fact]
    public async Task Articles_of_a_lower_numbering_are_fetched_once_it_grows_past_the_numbers_cached_from_the_old_one()
    {
        const string name = "alt.binaries.switch";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (long n = 5001; n <= 5005; n++) raw.Set(n, RawLine(n, Ascii(Subject("Old provider", n)), Id("old", n)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(5, group.Count);

        // The server entry now points at another provider: its numbering of the group is lower (articles 1..10).
        raw.Clear();
        raw.Generate(10, n => RawLine(n, Ascii(Subject("New provider", n)), Id("new", n)));
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        // Days later its numbering has passed the numbers cached from the old provider.
        raw.Generate(5_010, n => RawLine(n, Ascii(Subject("New provider", n)), Id("new", n)));
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        var subjects = group.GetPostsSnapshot().Select(p => p.Subject).ToHashSet(StringComparer.Ordinal);
        var missing = Enumerable.Range(1, 5_010).Where(i => !subjects.Contains(Subject("New provider", i))).ToList();
        int old = subjects.Count(s => s.StartsWith("Old provider", StringComparison.Ordinal));
        Assert.True(missing.Count == 0,
            $"{missing.Count} articles of the current server were never fetched ({string.Join(", ", missing.Take(10))}), and the list "
            + $"shows {old} posts of the old provider at those numbers; fetched ranges: {group.State.Fetched}");

        static string Subject(string prefix, long n) => prefix + " " + n.ToString(CultureInfo.InvariantCulture);
        static string Id(string prefix, long n) => string.Create(CultureInfo.InvariantCulture, $"{prefix}{n}@renumber.test");
    }

    /// <summary>
    /// The cache holds articles 51-55 of an old numbering; the server renumbered the group lower (1-10, none of them a
    /// cached one), so the cache is kept and the check waits for the numbering to reach 51. The first GROUP that reaches
    /// it says "1-53", but the server's overview does not show 51-53 yet (an overview database a moment behind, or articles
    /// taken down): nothing could be compared. That must not settle the check: once the server shows its articles 51-55
    /// (other articles than the cached ones), the group is renumbered and fetched afresh, instead of the old 51-55 standing
    /// for the server's 51-55 for good (a "New" fetch only asks for the articles above 55).
    /// </summary>
    [Fact]
    public async Task A_pending_numbering_check_that_could_compare_nothing_still_finds_the_renumbering_later()
    {
        const string name = "alt.binaries.evidence";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Generate(55, n => NumberedLine(n, "Old numbering", "old"));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 5)).NewHeaders); // 51-55
        session.MarkRead(group, [Find(group, p => p.FirstArticleNumber == 52)], read: true);

        // Renumbered lower: articles 1-10, none of them cached. The cache stays; the check waits for article 51.
        raw.Generate(10, n => NumberedLine(n, "New numbering", "new"));
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.Equal(51L, group.State.NumberingCheckFrom);

        // The numbering reaches the cache, but the overview does not show 51-53 yet: nothing to compare.
        raw.Generate(50, n => NumberedLine(n, "New numbering", "new"));
        raw.GroupReply = "211 53 1 53 " + name;
        await session.ProbeGroupAsync(server, name); // as the UI does before "New"
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        // Now the server shows its articles up to 60.
        raw.GroupReply = null;
        raw.Generate(60, n => NumberedLine(n, "New numbering", "new"));
        await session.ProbeGroupAsync(server, name);
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        var listed = new List<string>();
        lock (group.SyncRoot)
        {
            foreach (var post in group.GetPostsSnapshot())
            {
                foreach (var segment in post.Segments) listed.Add($"{segment.ArticleNumber}={segment.MessageId}");
            }
        }
        var expected = Enumerable.Range(51, 10).Select(n => $"{n}=new{n}@renumber.test");
        Assert.True(expected.All(listed.Contains) && !listed.Exists(s => s.Contains("old", StringComparison.Ordinal)),
            $"The server has its articles 51-60 (new51-new60) at those numbers; the group lists {string.Join(", ", listed.Where(s => s.StartsWith('5') || s.StartsWith('6')))}. "
            + $"Pending check: {group.State.NumberingCheckFrom?.ToString(CultureInfo.InvariantCulture) ?? "none"}. {LogText(session)}");
    }

    // ---- Articles above the cached ones --------------------------------------------------------------------------------

    /// <summary>
    /// The provider renumbered the group higher (every article three up): the low watermark is above cached articles.
    /// That is checked before they are dropped as expired: the group is fetched afresh, each article once at its new number.
    /// </summary>
    [Fact]
    public async Task A_group_renumbered_higher_is_fetched_afresh_instead_of_dropping_posts_the_server_still_has()
    {
        const string name = "alt.test.upward";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 1; i <= 10; i++) raw.Set(i, UpwardLine(i, i));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(10, group.Count);

        raw.Clear();
        for (int i = 1; i <= 10; i++) raw.Set(i + 3, UpwardLine(i + 3, i));
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.Contains(session.Log.GetRecent(), e => e.Message.Contains("renumbered the group", StringComparison.Ordinal));
        var posts = group.GetPostsSnapshot();
        Assert.Equal(10, posts.Length);
        for (int i = 1; i <= 10; i++)
        {
            var post = FindSubject(group, "Upward " + i.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(i + 3, post.FirstArticleNumber);
        }
        Assert.Equal("4-13", group.State.Fetched.ToString());
    }

    // ---- A low watermark that a probe stored ---------------------------------------------------------------------------

    [Fact]
    public async Task Cached_headers_below_a_low_watermark_that_a_probe_stored_are_loaded_and_dropped_by_a_fetch_whose_group_says_so()
    {
        const string name = "alt.binaries.probelow";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Generate(10, n => Line(n, Numbered("Post", n), Id("post", n)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.CloseGroup(group);

        raw.GroupReply = "211 5 6 10 " + name; // articles 1-5 expired
        await session.ProbeGroupAsync(server, name);
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(10, group.Count); // a probe does not decide what expired

        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);
        Assert.Equal(5, group.Count);
        Assert.Equal("6-10", group.State.Fetched.ToString());
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, group.Count);
    }

    /// <summary>
    /// A group of 6,000 cached headers is closed. A probe (the group tree's "+N new" check) gets a GROUP reply that
    /// says the group is empty in the form RFC 3977 prefers ("0 6001 6000"; a backend being rebuilt, or one that lost
    /// the group for a moment) and stores it, so every cached header lies below the stored low watermark when the group
    /// is opened. The next "All" fetch gets the real watermarks ("6000 1 6000") and lists the 6,000 posts the server
    /// still has.
    /// </summary>
    [Fact]
    public async Task Cached_headers_skipped_below_a_low_watermark_stored_by_a_probe_are_fetched_again_when_the_server_has_them()
    {
        const string name = "alt.binaries.probeempty";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Generate(6_000, n => Line(n, string.Create(CultureInfo.InvariantCulture, $"Post {n}"), string.Create(CultureInfo.InvariantCulture, $"p{n}@renumber.test")));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(6_000, group.Count);
        session.CloseGroup(group);

        // A probe of the closed group gets "the group is empty" for a moment.
        raw.GroupReply = "211 0 6001 6000 " + name;
        await session.ProbeGroupAsync(server, name);
        raw.GroupReply = null; // the server is back: "211 6000 1 6000"

        group = await session.OpenGroupAsync(server, name);
        int afterOpen = group.Count;
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0)).Cancelled);
        int afterFetch = group.Count;
        string fetched = group.State.Fetched.ToString();
        session.CloseGroup(group);
        var cached = new List<ArticleHeader>();
        new HeaderCache(env.Paths).Load(server.Id, name, cached.Add);

        Assert.True(afterFetch == 6_000,
            $"After a probe stored \"211 0 6001 6000\" and the server reported \"211 6000 1 6000\" again, the open group shows {afterOpen:N0} "
            + $"posts, and {afterFetch:N0} after an \"All\" fetch (the server has 6,000); fetched ranges: {fetched}; the header cache holds "
            + $"{cached.Count:N0} headers. Log: {string.Join(" | ", session.Log.GetRecent().Select(e => e.Message).Where(m => m.Contains(name, StringComparison.Ordinal)))}");
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>An overview line whose subject is CP949 bytes (plain ASCII stays ASCII).</summary>
    private static byte[] Line(long number, string subject, string messageId) =>
        OverviewLine(number, Cp949.GetBytes(subject), "poster@example.com", BaseDate, messageId);

    /// <summary>"n\tsubject\tfrom\tdate\t&lt;id&gt;\t\tbytes\tlines" with the subject as raw bytes.</summary>
    private static byte[] RawLine(long number, byte[] subject, string messageId) =>
        OverviewLine(number, subject, "poster@example.com", BaseDate, messageId);

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>An overview line "prefix n" with the message-id "&lt;idPrefix&gt;n@renumber.test".</summary>
    private static byte[] NumberedLine(long number, string subject, string idPrefix) =>
        OverviewLine(number, Encoding.ASCII.GetBytes(subject + " " + number.ToString(CultureInfo.InvariantCulture)),
            "poster@example.com", BaseDate, string.Create(CultureInfo.InvariantCulture, $"{idPrefix}{number}@renumber.test"));

    private static byte[] UpwardLine(long number, int i) => RawLine(number,
        Ascii("Upward " + i.ToString(CultureInfo.InvariantCulture)), string.Create(CultureInfo.InvariantCulture, $"up{i}@test"));

    private static string Numbered(string prefix, long n) => prefix + " " + n.ToString(CultureInfo.InvariantCulture);

    private static string Id(string prefix, long n) => string.Create(CultureInfo.InvariantCulture, $"{prefix}{n}@renumber.test");

    private static PostItem Post(GroupData group, string prefix, long n) => Find(group, p => p.Segments[0].MessageId == Id(prefix, n));

    private static bool Logged(AppSession session, string text) => LogCount(session, text) > 0;

    private static int LogCount(AppSession session, string text) =>
        session.Log.GetRecent().Count(e => e.Message.Contains(text, StringComparison.Ordinal));

    private static string LogText(AppSession session) => "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));
}
