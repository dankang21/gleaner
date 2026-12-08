using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>Read marks are kept on every part of a read post, however the post was marked or extended.</summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionReadMarkTests
{
    private const string Poster = "Poster <p@example.com>";
    private const string PosterA = "Poster A <a@example.com>";

    static AppSessionReadMarkTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>
    /// multi.bin (3 parts) at articles 1, 4 and 5, text posts at 2 and 3. Articles below <paramref name="low"/> are
    /// expired; parts 2 and 3 (articles 4, 5) are only there with <paramref name="laterParts"/>.
    /// </summary>
    private static DemoGroup LatePartsContent(string name, long low, bool laterParts)
    {
        var parts = Binary("multi.bin", Bytes(3000, 11), 3, Poster, "late");
        parts[0].Number = 1;
        parts[1].Number = 4;
        parts[2].Number = 5;
        var articles = new List<DemoArticle>
        {
            parts[0],
            Text($"t2.{name}@test", "Subject 2", number: 2),
            Text($"t3.{name}@test", "Subject 3", number: 3),
        };
        if (laterParts) articles.AddRange(parts.Skip(1));
        var group = new DemoGroup(name);
        group.Articles.AddRange(articles.Where(a => a.Number >= low));
        return group;
    }

    [Fact]
    public async Task A_read_post_completed_by_later_parts_stays_read_when_its_first_part_expires()
    {
        const string name = "alt.binaries.late";
        await using var env = new SessionTestEnv();
        var first = env.StartServer(LatePartsContent(name, low: 1, laterParts: false));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, first.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(3, group.Count);
        var multi = FindFile(group, "multi.bin");
        Assert.Single(multi.Segments);
        session.MarkRead(group, [multi], read: true);
        Assert.Equal("1", group.State.Read.ToString());

        // Parts 2 and 3 arrive later (articles 4, 5): the read post gets them, and their read marks.
        var second = env.StartServer(LatePartsContent(name, low: 1, laterParts: true));
        await first.StopAsync();
        server.Port = second.Port;
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        multi = FindFile(group, "multi.bin");
        Assert.Equal(3, multi.Segments.Count);
        Assert.True(multi.IsRead);
        Assert.Equal(3, group.Count);
        Assert.Equal(2, group.UnreadCount);
        Assert.Equal("1,4-5", group.State.Read.ToString());

        // The server expires article 1: the marks of parts 2 and 3 keep the post read, also after reopening.
        var third = env.StartServer(LatePartsContent(name, low: 2, laterParts: true));
        await second.StopAsync();
        server.Port = third.Port;
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(2, result.ServerLow);
        Assert.Equal(2, FindFile(group, "multi.bin").Segments.Count);
        Assert.Equal("4-5", group.State.Read.ToString());
        session.CloseGroup(group);
        Assert.Equal((3, 2), session.GetGroupCounts(server, name));

        var reopened = await session.OpenGroupAsync(server, name);
        Assert.True(FindFile(reopened, "multi.bin").IsRead);
        Assert.Equal(2, reopened.UnreadCount);
        Assert.Equal("4-5", reopened.State.Read.ToString());
    }

    [Fact]
    public async Task Queueing_a_post_marks_every_part_read()
    {
        const string name = "alt.binaries.queue";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("multi.bin", Bytes(3000, 12), 3, Poster, "q"));
        for (int i = 4; i <= 6; i++)
        {
            content.Articles.Add(Text($"t{i}.{name}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture)));
        }
        var demo = env.StartServer(content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var multi = FindFile(group, "multi.bin");

        Assert.Single(session.QueueDownload(group, [multi]));

        Assert.True(multi.IsRead);
        Assert.True(multi.HasFlag(PostFlags.Queued));
        Assert.Equal(3, group.UnreadCount);
        Assert.Equal("1-3", group.State.Read.ToString());
        session.CloseGroup(group);
        var reopened = await session.OpenGroupAsync(server, name);
        Assert.True(FindFile(reopened, "multi.bin").IsRead);
        Assert.Equal("1-3", reopened.State.Read.ToString());
    }

    [Fact]
    public async Task Mark_all_read_marks_every_cached_part_also_when_no_range_is_recorded_as_fetched()
    {
        const string name = "alt.binaries.cached";
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteCachedPosts(env, server, name, posts: 50, parts: 2);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(50, group.Count);
        Assert.True(group.State.Fetched.IsEmpty);

        session.MarkAllRead(group);

        Assert.Equal(0, group.UnreadCount);
        Assert.Equal("1-100", group.State.Read.ToString());
        session.CloseGroup(group);
        Assert.Equal((50, 0), session.GetGroupCounts(server, name));
        var reopened = await session.OpenGroupAsync(server, name);
        Assert.All(reopened.GetPostsSnapshot(), p => Assert.True(p.IsRead));
        Assert.Equal(0, reopened.UnreadCount);
    }

    [Fact]
    public async Task Selections_in_any_order_mark_exactly_the_parts_of_their_posts()
    {
        const string name = "alt.binaries.selection";
        const int Posts = 3_000;
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteCachedPosts(env, server, name, Posts, parts: 2);
        var group = await session.OpenGroupAsync(server, name);
        var posts = group.GetPostsSnapshot().ToArray();
        Assert.Equal(Posts, posts.Length);

        var random = new Random(20_261_204);
        var read = new HashSet<PostItem>(ReferenceEqualityComparer.Instance);
        void Mark(PostItem[] selection, bool value)
        {
            random.Shuffle(selection);
            session.MarkRead(group, selection, value);
            foreach (var post in selection)
            {
                if (value) read.Add(post);
                else read.Remove(post);
            }
            AssertMarks(group, posts, read);
        }
        PostItem[] Share(double share) => posts.Where(_ => random.NextDouble() < share).ToArray();

        Mark(Share(0.5), true);
        Mark(Share(0.4), false);
        Mark(Share(0.3), true);
        Mark(posts.Take(5).ToArray(), true); // a few posts: number by number
        Mark(posts.Skip(1).Take(3).ToArray(), false);
        Mark(Share(0.05), false);

        string marks = group.State.Read.ToString();
        var readFiles = read.Select(p => p.FileName).ToHashSet(StringComparer.Ordinal);
        session.CloseGroup(group);
        var reopened = await session.OpenGroupAsync(server, name);
        Assert.Equal(marks, reopened.State.Read.ToString());
        Assert.All(reopened.GetPostsSnapshot(), p => Assert.Equal(readFiles.Contains(p.FileName!), p.IsRead));
        Assert.Equal(Posts - readFiles.Count, reopened.UnreadCount);
    }

    /// <summary>A 3-part binary at articles 1..3 (when not below <paramref name="low"/>) and text posts at 4..6.</summary>
    private static DemoGroup StraddlingContent(string name, long low)
    {
        var group = new DemoGroup(name);
        var parts = Binary("multi.bin", Bytes(3000, 3), 3, PosterA, "m");
        for (int i = 0; i < parts.Count; i++) parts[i].Number = i + 1;
        group.Articles.AddRange(parts.Where(a => a.Number >= low));
        for (int i = 4; i <= 6; i++)
        {
            group.Articles.Add(Text($"t{i}.{name}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture), number: i));
        }
        return group;
    }

    [Fact]
    public async Task Read_mark_of_a_post_survives_when_only_its_first_part_expires()
    {
        const string name = "alt.binaries.straddle";
        await using var env = new SessionTestEnv();
        var original = env.StartServer(StraddlingContent(name, low: 1));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, original.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(4, group.Count);
        var multi = FindFile(group, "multi.bin");
        Assert.Equal(3, multi.Segments.Count);
        session.MarkRead(group, [multi], read: true);
        Assert.Equal(3, group.UnreadCount);

        // The server expires article 1 (part 1 of multi.bin); parts 2 and 3 are still there, so the post stays listed.
        var moved = env.StartServer(StraddlingContent(name, low: 2));
        await original.StopAsync();
        server.Port = moved.Port;
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(2, result.ServerLow);
        var surviving = FindFile(group, "multi.bin");
        Assert.Equal(2, surviving.Segments.Count);
        Assert.True(surviving.IsRead); // in memory the post is still read ...
        Assert.Equal(3, group.UnreadCount);

        // ... and the stored read marks still cover it: it is read after reopening too.
        session.CloseGroup(group);
        Assert.Equal((4, 3), session.GetGroupCounts(server, name));
        var reopened = await session.OpenGroupAsync(server, name);
        Assert.Equal(4, reopened.Count);
        Assert.True(FindFile(reopened, "multi.bin").IsRead,
            "the read post became unread after reopening: its only read mark (article 1) was trimmed although parts 2-3 survive");
        Assert.Equal(3, reopened.UnreadCount);
    }

    [Fact]
    public async Task Read_mark_of_a_post_survives_a_probe_that_reports_its_first_part_expired()
    {
        const string name = "alt.binaries.straddle";
        await using var env = new SessionTestEnv();
        var original = env.StartServer(StraddlingContent(name, low: 1));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, original.Port);
        session.Subscribe(server, name);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.MarkRead(group, [FindFile(group, "multi.bin")], read: true);
        session.CloseGroup(group);
        Assert.Equal((4, 3), session.GetGroupCounts(server, name));

        // The group tree probes the subscribed group: the server has expired article 1 (part 1 of multi.bin) only.
        var moved = env.StartServer(StraddlingContent(name, low: 2));
        await original.StopAsync();
        server.Port = moved.Port;
        var probe = await session.ProbeGroupAsync(server, name);
        Assert.Equal(2, probe.ServerLow);

        var reopened = await session.OpenGroupAsync(server, name);
        Assert.Equal(4, reopened.Count);
        Assert.True(FindFile(reopened, "multi.bin").IsRead,
            "the read post became unread after a probe raised the low watermark above its first part");
        Assert.Equal(3, reopened.UnreadCount);
    }

    [Fact]
    public async Task Probing_a_group_while_it_is_being_closed_keeps_its_read_marks()
    {
        const string name = "alt.test.probe";
        const int Attempts = 20; // the mark is at risk only when CloseGroup wins the store's path lock after the probe's load
        await using var env = new SessionTestEnv();
        // GROUP is answered after a millisecond (any real server is slower): CloseGroup has begun by then.
        var demo = env.StartServer(new DemoServerOptions { ResponseDelayMs = 1 }, TextGroup(name, Attempts));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        // The state file of a big group: read marks on 600,000 separate multi-part posts (saving it takes a few ms).
        lock (group.SyncRoot)
        {
            for (long n = 1_001; n < 1_201_001; n += 2) group.State.Read.Add(n);
        }
        session.CloseGroup(group);
        await session.ProbeGroupAsync(server, name); // the probe connection is pooled from now on

        var closeErrors = new List<string>();
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            group = await session.OpenGroupAsync(server, name);
            session.MarkRead(group, [FindSubject(group, "Subject " + attempt.ToString(CultureInfo.InvariantCulture))], read: true);
            // The UI probes the shown group (or every group: Shift+F5) while groups are closed (LRU eviction, exit).
            var probe = session.ProbeGroupAsync(server, name);
            try
            {
                session.CloseGroup(group);
            }
            catch (IOException ex)
            {
                closeErrors.Add($"attempt {attempt}: {ex.GetType().Name}: {ex.Message}");
            }
            await probe;
        }

        var reopened = await session.OpenGroupAsync(server, name);
        var unread = reopened.GetPostsSnapshot().Where(p => !p.IsRead).Select(p => p.Subject).ToList();
        Assert.True(unread.Count == 0 && closeErrors.Count == 0,
            $"read marks lost: [{string.Join(", ", unread)}]; CloseGroup errors: [{string.Join("; ", closeErrors)}]");
    }

    private static void AssertMarks(GroupData group, PostItem[] posts, HashSet<PostItem> read)
    {
        var expected = new ArticleRangeSet();
        foreach (long n in posts.Where(read.Contains).SelectMany(p => p.Segments).Select(s => s.ArticleNumber).Order())
        {
            expected.Add(n);
        }
        string actual;
        lock (group.SyncRoot) actual = group.State.Read.ToString();
        Assert.Equal(expected.ToString(), actual);
        Assert.Equal(posts.Length - read.Count, group.UnreadCount);
        Assert.All(posts, p => Assert.Equal(read.Contains(p), p.IsRead));
    }
}
