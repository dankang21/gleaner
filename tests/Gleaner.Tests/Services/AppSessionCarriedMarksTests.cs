using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Read and delete marks carried by message-id to the posts fetched again when the cache was dropped (a renumbering, or
/// articles below a low watermark that the server did not show to mean expiry), and only then: a cache that expired
/// whole or routine expiry carries nothing, and a carried mark does not undo a later change.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionCarriedMarksTests
{
    static AppSessionCarriedMarksTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static Encoding Cp949 => Encoding.GetEncoding(949);

    /// <summary>
    /// The server entry is pointed at another provider whose numbering of the group lies above every cached article
    /// (its low watermark is above the newest cached number); the five cached articles are there under higher numbers.
    /// The probe and "New" cannot compare anything and the cache is dropped as expired, yet the read and delete marks
    /// go with their message-ids to the posts fetched again, as they do for a lower numbering.
    /// </summary>
    [Fact]
    public async Task Marks_survive_a_server_whose_numbering_lies_above_every_cached_article()
    {
        const string name = "alt.binaries.above";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 1; i <= 5; i++) raw.Set(i, Line(i, Numbered("Kept", i), Id("kept", i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(5, group.Count);
        session.MarkRead(group, [Post(group, "kept", 1), Post(group, "kept", 2), Post(group, "kept", 3)], read: true);
        session.DeletePosts(group, [Post(group, "kept", 4)], deleted: true);
        Assert.Equal(1, group.UnreadCount);

        // Another provider: the same five articles as 9001-9005, and three posted since.
        raw.Clear();
        for (int i = 1; i <= 5; i++) raw.Set(9_000 + i, Line(9_000 + i, Numbered("Kept", i), Id("kept", i)));
        for (int i = 6; i <= 8; i++) raw.Set(9_000 + i, Line(9_000 + i, Numbered("Posted since", i), Id("since", i)));

        // What F5 does: the probe of the open group, then "New".
        var probe = await session.ProbeGroupAsync(server, name);
        Assert.True(probe.NewSinceCached > 0);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        Assert.Equal(8, group.Count);

        var read = Enumerable.Range(1, 3).Select(i => Post(group, "kept", i)).ToList();
        var deleted = Post(group, "kept", 4);
        Assert.True(read.All(p => p.IsRead) && deleted.HasFlag(PostFlags.Deleted) && group.UnreadCount == 4,
            $"After the server entry pointed at a provider whose numbering lies above the cache, the three posts marked read are "
            + $"{string.Join(", ", read.Select(p => p.IsRead ? "read" : "unread"))}, the deleted post is "
            + $"{(deleted.HasFlag(PostFlags.Deleted) ? "deleted" : "NOT deleted")}; unread posts: {group.UnreadCount} (expected 4: the fifth "
            + $"and the three posted since). Read marks: {group.State.Read}, delete marks: {group.State.Deleted}. {LogText(session)}");
    }

    /// <summary>
    /// The numbering moved up past the cache: the marks the posts fetched again got are stored under their new numbers,
    /// so they stay when the group is closed and opened again.
    /// </summary>
    [Fact]
    public async Task Marks_that_followed_their_articles_to_higher_numbers_stay_after_opening_the_group_again()
    {
        const string name = "alt.binaries.higher";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 1; i <= 5; i++) raw.Set(i, Line(i, Numbered("Kept", i), Id("kept", i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        session.MarkRead(group, [Post(group, "kept", 2)], read: true);
        session.DeletePosts(group, [Post(group, "kept", 5)], deleted: true);

        raw.Clear();
        for (int i = 1; i <= 5; i++) raw.Set(70_000 + i, Line(70_000 + i, Numbered("Kept", i), Id("kept", i)));
        await session.ProbeGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);

        Assert.True(Post(group, "kept", 2).IsRead && Post(group, "kept", 5).HasFlag(PostFlags.Deleted) && group.UnreadCount == 3,
            $"Read marks {group.State.Read}, delete marks {group.State.Deleted}, {group.UnreadCount} unread. {LogText(session)}");
        Assert.Equal("70002,70005", group.State.Read.ToString());
        Assert.Equal("70005", group.State.Deleted.ToString());
    }

    /// <summary>
    /// The user comes back to a group long after every cached article expired: the server has only newer posts. They are
    /// fetched as new and unread, and no mark of the posts that expired reaches them, also after the group is opened again.
    /// </summary>
    [Fact]
    public async Task A_cache_that_expired_whole_gives_none_of_its_marks_to_the_newer_posts()
    {
        const string name = "alt.binaries.expired";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 1; i <= 5; i++) raw.Set(i, Line(i, Numbered("Old", i), Id("old", i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        session.MarkRead(group, [Post(group, "old", 1), Post(group, "old", 2), Post(group, "old", 3)], read: true);
        session.DeletePosts(group, [Post(group, "old", 4)], deleted: true);

        raw.Clear();
        for (int i = 1; i <= 8; i++) raw.Set(9_000 + i, Line(9_000 + i, Numbered("Newer", i), Id("newer", i)));
        Assert.Equal(8, (await session.ProbeGroupAsync(server, name)).NewSinceCached);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.Equal(8, result.NewHeaders);
        Assert.True(Logged(session, "articles below 9001 expired on the server and were dropped; the read and delete marks of 4 posts go to "
                                    + "their articles if the server has them under other numbers"), LogText(session));
        AssertAllNewAndUnread(group, "after the fetch");

        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        AssertAllNewAndUnread(group, "after opening the group again");

        static void AssertAllNewAndUnread(GroupData group, string when)
        {
            var posts = group.GetPostsSnapshot();
            Assert.True(posts.Length == 8 && group.UnreadCount == 8 && posts.All(p => !p.IsRead && !p.HasFlag(PostFlags.Deleted))
                        && group.State.Read.IsEmpty && group.State.Deleted.IsEmpty,
                $"{when}: {posts.Length} posts, {group.UnreadCount} unread, read marks {group.State.Read}, delete marks {group.State.Deleted}.");
        }
    }

    /// <summary>
    /// Routine expiry: the server's low watermark moves above the oldest cached articles and it shows the newest cached
    /// ones under their numbers. The expired posts are dropped with their marks, nothing is carried, and the marks of the
    /// posts still there stay.
    /// </summary>
    [Fact]
    public async Task Articles_that_expired_below_cached_ones_the_server_shows_under_their_numbers_carry_no_marks()
    {
        const string name = "alt.binaries.routine";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Generate(10, n => Line(n, Numbered("Post", n), Id("post", n)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.MarkRead(group, [Post(group, "post", 1), Post(group, "post", 2), Post(group, "post", 7)], read: true);
        session.DeletePosts(group, [Post(group, "post", 3)], deleted: true);

        raw.GroupReply = "211 5 6 10 " + name; // articles 1-5 expired
        await session.ProbeGroupAsync(server, name);
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        Assert.Equal(5, group.Count);
        Assert.Null(group.CarriedMarks);
        Assert.True(Post(group, "post", 7).IsRead, $"Read marks {group.State.Read}.");
        Assert.Equal("7", group.State.Read.ToString());
        Assert.True(group.State.Deleted.IsEmpty);
        Assert.True(Logged(session, "articles below 6 expired on the server and were dropped."), LogText(session));
        Assert.False(Logged(session, "go to their articles"), LogText(session));
    }

    /// <summary>
    /// A backend reports the group empty ("211 0 11 10") for one "All" fetch: the cache is dropped as the server says.
    /// When the server has the articles again, the posts fetched again while the group is open get their read and delete
    /// marks back, and they are stored under their numbers.
    /// </summary>
    [Fact]
    public async Task Posts_fetched_again_after_a_server_reported_the_group_empty_get_their_marks_back()
    {
        const string name = "alt.binaries.empty";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Generate(10, n => Line(n, Numbered("Post", n), Id("post", n)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.MarkRead(group, [Post(group, "post", 1), Post(group, "post", 2)], read: true);
        session.DeletePosts(group, [Post(group, "post", 3)], deleted: true);

        raw.GroupReply = "211 0 11 10 " + name;
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0)).Cancelled);
        Assert.Equal(0, group.Count);

        raw.GroupReply = null;
        Assert.Equal(10, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.True(Post(group, "post", 1).IsRead && Post(group, "post", 2).IsRead && Post(group, "post", 3).HasFlag(PostFlags.Deleted)
                    && !Post(group, "post", 4).IsRead && group.UnreadCount == 7,
            $"Read marks {group.State.Read}, delete marks {group.State.Deleted}, {group.UnreadCount} unread. {LogText(session)}");
        Assert.Equal("1-3", group.State.Read.ToString());
        Assert.Equal("3", group.State.Deleted.ToString());
        Assert.Null(group.CarriedMarks);
    }

    /// <summary>
    /// The server's low watermark rises over the oldest cached articles, and its overview shows none of the newest cached
    /// ones (taken down): nothing proves that the numbering stayed. A post wholly below the low watermark carries its mark
    /// (the read text post, the deleted binary); a post with a part above it is not dropped and keeps its mark through
    /// that part, also after the group is opened again.
    /// </summary>
    [Fact]
    public async Task Without_proof_only_posts_wholly_below_the_low_watermark_carry_their_marks_and_a_post_across_it_keeps_its_own()
    {
        const string name = "alt.binaries.straddle";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, "\"below.bin\" yEnc (1/2)", "below1@marks.test"));
        raw.Set(2, Line(2, "\"below.bin\" yEnc (2/2)", "below2@marks.test"));
        raw.Set(3, Line(3, "Old text", "old3@marks.test"));
        raw.Set(4, Line(4, "\"across.bin\" yEnc (1/2)", "across1@marks.test"));
        raw.Set(7, Line(7, "\"across.bin\" yEnc (2/2)", "across2@marks.test"));
        foreach (long n in new long[] { 5, 6, 8, 9, 10 }) raw.Set(n, Line(n, Numbered("Text", n), Id("text", n)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(8, group.Count);
        session.DeletePosts(group, [FindFile(group, "below.bin")], deleted: true);
        session.MarkRead(group, [FindSubject(group, "Old text"), FindFile(group, "across.bin")], read: true);

        // 1-4 expired; 6-10 were taken down (the overview no longer shows them); 11 was posted since.
        for (long n = 1; n <= 4; n++) raw.Remove(n);
        for (long n = 6; n <= 10; n++) raw.Remove(n);
        raw.Set(11, Line(11, Numbered("Text", 11), Id("text", 11)));
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.Equal(1, result.NewHeaders);
        Assert.True(Logged(session, "articles below 5 expired on the server and were dropped; the read and delete marks of 2 posts go to"),
            LogText(session));
        Assert.NotNull(group.CarriedMarks);
        AssertMarks(group, "after the fetch");

        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        AssertMarks(group, "after opening the group again");

        static void AssertMarks(GroupData group, string when)
        {
            var posts = group.GetPostsSnapshot();
            var across = FindFile(group, "across.bin");
            Assert.True(posts.Length == 7 && across.IsRead && across.Segments.Count == 1 && group.UnreadCount == 6
                        && posts.All(p => p == across || (!p.IsRead && !p.HasFlag(PostFlags.Deleted))),
                $"{when}: {posts.Length} posts, {group.UnreadCount} unread; across.bin is {(across.IsRead ? "read" : "unread")} with "
                + $"{across.Segments.Count} part(s); read marks {group.State.Read}, delete marks {group.State.Deleted}.");
            Assert.Equal("7", group.State.Read.ToString());
            Assert.True(group.State.Deleted.IsEmpty, $"{when}: delete marks {group.State.Deleted}.");
        }
    }

    /// <summary>
    /// The numbering moved up past the cache: the posts fetched again get the marks of the posts dropped, once. The user
    /// marks the post fetched again unread; a later fetch that brings another part of it must not make it read again.
    /// </summary>
    [Fact]
    public async Task A_mark_carried_past_a_low_watermark_goes_to_its_post_once_and_a_part_fetched_later_does_not_undo_the_users_change()
    {
        const string name = "alt.binaries.once";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int part = 1; part <= 3; part++)
        {
            raw.Set(part, Line(part, string.Create(CultureInfo.InvariantCulture, $"\"movie.bin\" yEnc ({part}/3)"), Id("movie", part)));
        }
        var session = env.CreateSession(s => s.DefaultHeaderCount = 4);
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.MarkRead(group, [FindFile(group, "movie.bin")], read: true);

        // Another provider: the same three parts as 9001-9003, then five text posts; "New" gets the newest four only.
        raw.Clear();
        for (int part = 1; part <= 3; part++)
        {
            raw.Set(9_000 + part, Line(9_000 + part, string.Create(CultureInfo.InvariantCulture, $"\"movie.bin\" yEnc ({part}/3)"),
                Id("movie", part)));
        }
        for (int i = 4; i <= 8; i++) raw.Set(9_000 + i, Line(9_000 + i, Numbered("Text", i), Id("text", i)));
        // 9005-9008 are fetched: none of the movie's parts.
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.NotNull(group.CarriedMarks);
        // "Last 7" (9002-9008) brings parts 2 and 3: the post gets its mark back.
        await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 7);
        var movie = FindFile(group, "movie.bin");
        Assert.True(movie.IsRead && movie.Segments.Count == 2, $"The movie is {(movie.IsRead ? "read" : "unread")} with {movie.Segments.Count} parts.");

        session.MarkRead(group, [movie], read: false);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        movie = FindFile(group, "movie.bin");
        Assert.True(!movie.IsRead && movie.Segments.Count == 3,
            $"After the user marked it unread and its first part came: {(movie.IsRead ? "read again" : "unread")}, {movie.Segments.Count} parts; "
            + $"read marks {group.State.Read}.");
        Assert.True(group.State.Read.IsEmpty, $"Read marks {group.State.Read}.");
    }

    /// <summary>
    /// A renumbering carries the read and delete marks by message-id to the posts fetched again. A post that comes back
    /// with only some of its parts (a "Last" fetch) takes its mark then. When the user then marks it unread or undeletes
    /// it, its other parts fetched later (an "All" fetch) must not bring the old mark back: the mark was the whole post's,
    /// and the user changed it (a post the user undeleted must not vanish from the list again).
    /// </summary>
    [Fact]
    public async Task A_mark_carried_over_a_renumbering_does_not_come_back_with_a_later_part_after_the_user_changed_it()
    {
        const string name = "alt.binaries.carried";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(5001, Part(5001, "movie", 1));
        raw.Set(5002, Part(5002, "movie", 2));
        raw.Set(5003, Part(5003, "show", 1));
        raw.Set(5004, Part(5004, "show", 2));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(4, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.Equal(2, group.Count);
        session.MarkRead(group, [MkvPost(group, "movie")], read: true);
        session.DeletePosts(group, [MkvPost(group, "show")], deleted: true);

        // Renumbered lower, the second parts under the lower numbers: "Last 2" fetches the first parts only.
        raw.Clear();
        raw.Set(1, Part(1, "movie", 2));
        raw.Set(2, Part(2, "show", 2));
        raw.Set(3, Part(3, "movie", 1));
        raw.Set(4, Part(4, "show", 1));
        Assert.Equal(2, (await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 2)).NewHeaders);
        Assert.True(MkvPost(group, "movie").IsRead && MkvPost(group, "show").HasFlag(PostFlags.Deleted),
            $"The marks did not follow the first parts. {LogText(session)}");

        // The user marks the one unread and undeletes the other; then "All" brings their second parts.
        session.MarkRead(group, [MkvPost(group, "movie")], read: false);
        session.DeletePosts(group, [MkvPost(group, "show")], deleted: false);
        Assert.Equal(2, (await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0)).NewHeaders);

        var movie = MkvPost(group, "movie");
        var show = MkvPost(group, "show");
        Assert.Equal(2, movie.Segments.Count);
        Assert.Equal(2, show.Segments.Count);
        Assert.False(movie.IsRead, $"The post the user marked unread is read again: read marks {group.State.Read}.");
        Assert.False(show.HasFlag(PostFlags.Deleted), $"The post the user undeleted is deleted again: delete marks {group.State.Deleted}.");
        Assert.Equal("", group.State.Deleted.ToString());
        Assert.Equal(1, group.UnreadCount);
    }

    /// <summary>A renumbering that carries the marks of one post says "1 post", not "1 posts".</summary>
    [Fact]
    public async Task The_log_of_a_renumbering_that_carries_the_marks_of_one_post_says_one_post()
    {
        const string name = "alt.binaries.one";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        for (int i = 1; i <= 3; i++) raw.Set(5_000 + i, Line(5_000 + i, Numbered("Kept", i), Id("kept", i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        session.MarkRead(group, [FindSubject(group, "Kept 2")], read: true);

        // Renumbered lower: the same articles as 1-3.
        raw.Clear();
        for (int i = 1; i <= 3; i++) raw.Set(i, Line(i, Numbered("Kept", i), Id("kept", i)));
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.True(FindSubject(group, "Kept 2").IsRead, LogText(session));
        Assert.True(Logged(session, "The read and delete marks of 1 post go to their articles fetched again while the group is open."),
            LogText(session));
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>An overview line whose subject is CP949 bytes (plain ASCII stays ASCII).</summary>
    private static byte[] Line(long number, string subject, string messageId) =>
        OverviewLine(number, Cp949.GetBytes(subject), "poster@example.com", BaseDate, messageId);

    private static string Numbered(string prefix, long n) => prefix + " " + n.ToString(CultureInfo.InvariantCulture);

    private static string Id(string prefix, long n) => string.Create(CultureInfo.InvariantCulture, $"{prefix}{n}@marks.test");

    private static PostItem Post(GroupData group, string prefix, long n) => Find(group, p => p.Segments[0].MessageId == Id(prefix, n));

    /// <summary>Part <paramref name="part"/> of 2 of "<paramref name="file"/>.mkv", message-id "&lt;file&gt;.part&lt;part&gt;@marks.test".</summary>
    private static byte[] Part(long number, string file, int part) =>
        OverviewLine(number, Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\"{file}.mkv\" yEnc ({part}/2)")),
            "poster@example.com", BaseDate, string.Create(CultureInfo.InvariantCulture, $"{file}.part{part}@marks.test"));

    private static PostItem MkvPost(GroupData group, string file) =>
        Find(group, p => p.Subject.Contains(file + ".mkv", StringComparison.Ordinal));

    private static bool Logged(AppSession session, string text) =>
        session.Log.GetRecent().Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    private static string LogText(AppSession session) => "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));
}
