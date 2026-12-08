using System.Diagnostics;
using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Xunit.Abstractions;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Delete (hide) in the article list: stored on every part like read marks, independent of filter rules, kept across
/// reloads and restarts until undeleted, never counted as unread.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionDeleteTests
{
    private const string Poster = "Poster <p@example.com>";

    private readonly ITestOutputHelper _output;

    static AppSessionDeleteTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public AppSessionDeleteTests(ITestOutputHelper output) => _output = output;

    /// <summary>multi.bin (3 parts) at articles 1..3, text posts "Subject 4".."Subject 6" at 4..6.</summary>
    private static DemoGroup MixedContent(string name)
    {
        var group = new DemoGroup(name);
        group.Articles.AddRange(Binary("multi.bin", Bytes(3000, 21), 3, Poster, "del"));
        for (int i = 4; i <= 6; i++)
        {
            group.Articles.Add(Text($"t{i}.{name}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture)));
        }
        return group;
    }

    /// <summary>
    /// multi.bin (3 parts) at articles 1, 4 and 5, text posts at 2 and 3. Articles below <paramref name="low"/> are
    /// expired; parts 2 and 3 (articles 4, 5) are only there with <paramref name="laterParts"/>.
    /// </summary>
    private static DemoGroup LatePartsContent(string name, long low, bool laterParts)
    {
        var parts = Binary("multi.bin", Bytes(3000, 22), 3, Poster, "late");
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

    /// <summary>File names (subjects of text posts) of the deleted posts, sorted.</summary>
    private static string[] DeletedNames(GroupData group) =>
        group.GetPostsSnapshot().Where(p => p.HasFlag(PostFlags.Deleted)).Select(p => p.FileName ?? p.Subject)
            .Order(StringComparer.Ordinal).ToArray();

    /// <summary>The marks expected on exactly the parts of <paramref name="posts"/>.</summary>
    private static string Marks(IEnumerable<PostItem> posts)
    {
        var set = new ArticleRangeSet();
        foreach (long n in posts.SelectMany(p => p.Segments).Select(s => s.ArticleNumber).Order()) set.Add(n);
        return set.ToString();
    }

    [Fact]
    public async Task Deleted_posts_are_read_never_count_as_unread_and_stay_deleted_in_a_new_session()
    {
        const string name = "alt.binaries.delete";
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(MixedContent(name));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal((4, 4), (group.Count, group.UnreadCount));
        var multi = FindFile(group, "multi.bin");
        Assert.Equal(3, multi.Segments.Count);
        var five = FindSubject(group, "Subject 5");
        session.MarkRead(group, [five], read: true);
        Assert.Equal(3, group.UnreadCount);
        int version = group.Version;

        // One unread and one read post; nulls and posts of no group are ignored.
        session.DeletePosts(group, [multi, null!, five, new PostItem()], deleted: true);

        Assert.True(group.Version > version);
        Assert.All(new[] { multi, five }, p => Assert.Equal(PostFlags.Deleted | PostFlags.Read, p.Flags));
        Assert.Equal("1-3,5", group.State.Deleted.ToString());
        Assert.Equal("1-3,5", group.State.Read.ToString());
        Assert.Equal((4, 2), (group.Count, group.UnreadCount));
        Assert.Contains("deleted", session.GetPostDetails(group, multi), StringComparison.Ordinal);

        // Deleting again changes nothing; marking read or queueing a deleted post does not count it twice.
        session.DeletePosts(group, [multi], deleted: true);
        session.MarkRead(group, [multi, five], read: true);
        Assert.Equal("1-3,5", group.State.Deleted.ToString());
        Assert.Equal(2, group.UnreadCount);

        await env.CloseSessionAsync(session);
        var next = env.CreateSession();
        var nextServer = next.Settings.FindServer(server.Id)!;
        Assert.Equal((4, 2), next.GetGroupCounts(nextServer, name));
        var reopened = await next.OpenGroupAsync(nextServer, name);
        Assert.Equal(["Subject 5", "multi.bin"], DeletedNames(reopened));
        Assert.All(reopened.GetPostsSnapshot().Where(p => p.HasFlag(PostFlags.Deleted)), p => Assert.True(p.IsRead));
        Assert.Equal("1-3,5", reopened.State.Deleted.ToString());
        Assert.Equal((4, 2), (reopened.Count, reopened.UnreadCount));
    }

    [Fact]
    public async Task Filter_rule_changes_and_reloads_never_bring_a_deleted_post_back()
    {
        const string name = "alt.test.rules";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.Add(Text("s1@test", "Buy cheap SPAM now", "Spammer <s@example.com>"));
        content.Articles.Add(Text("f1@test", "Weekly news", "Good Friend <friend@example.com>"));
        content.Articles.Add(Text("o1@test", "Other topic", "Someone <someone@example.com>"));
        var demo = env.StartServer(content);
        var hide = new FilterRule { Field = FilterField.Subject, Pattern = "*spam*", Action = FilterAction.Hide };
        var session = env.CreateSession(s => s.FilterRules.Add(hide));
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var spam = FindSubject(group, "Buy cheap SPAM now");
        var other = FindSubject(group, "Other topic");
        Assert.True(spam.HasFlag(PostFlags.Hidden));

        session.DeletePosts(group, [spam, other], deleted: true);
        Assert.True(spam.HasFlag(PostFlags.Hidden) && spam.HasFlag(PostFlags.Deleted));
        Assert.False(other.HasFlag(PostFlags.Hidden));

        // A rule that also hides a deleted post, then no rules at all: only the rule flags change.
        session.Settings.FilterRules.Add(new FilterRule { Field = FilterField.Subject, Pattern = "Other*", Action = FilterAction.Hide });
        session.ReapplyFilterRules(group);
        Assert.True(other.HasFlag(PostFlags.Hidden) && other.HasFlag(PostFlags.Deleted));
        session.Settings.FilterRules.Clear();
        session.ReapplyFilterRules(group);
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p.HasFlag(PostFlags.Hidden));
        Assert.Equal(["Buy cheap SPAM now", "Other topic"], DeletedNames(group));
        Assert.Equal(1, group.UnreadCount);

        // Loaded again with a rule: the rule hides, the deletions stay.
        session.Settings.FilterRules.Add(hide);
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        Assert.True(FindSubject(group, "Buy cheap SPAM now").HasFlag(PostFlags.Hidden));
        Assert.Equal(["Buy cheap SPAM now", "Other topic"], DeletedNames(group));
        Assert.Equal(1, group.UnreadCount);
        session.ReapplyFilterRules(group);
        Assert.Equal(["Buy cheap SPAM now", "Other topic"], DeletedNames(group));
    }

    [Fact]
    public async Task A_deleted_post_takes_its_later_parts_along_and_stays_deleted_when_its_first_part_expires()
    {
        const string name = "alt.binaries.late.delete";
        await using var env = new SessionTestEnv();
        var first = env.StartServer(LatePartsContent(name, low: 1, laterParts: false));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, first.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var multi = FindFile(group, "multi.bin");
        Assert.Single(multi.Segments);
        session.DeletePosts(group, [multi], deleted: true);
        Assert.Equal("1", group.State.Deleted.ToString());
        Assert.Equal((3, 2), (group.Count, group.UnreadCount));

        // Parts 2 and 3 arrive later (articles 4, 5): they join the deleted post, deleted and read.
        var second = env.StartServer(LatePartsContent(name, low: 1, laterParts: true));
        await first.StopAsync();
        server.Port = second.Port;
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        multi = FindFile(group, "multi.bin");
        Assert.Equal(3, multi.Segments.Count);
        Assert.True(multi.HasFlag(PostFlags.Deleted) && multi.IsRead);
        Assert.Equal("1,4-5", group.State.Deleted.ToString());
        Assert.Equal("1,4-5", group.State.Read.ToString());
        Assert.Equal((3, 2), (group.Count, group.UnreadCount));

        // The server expires article 1 (part 1): the marks of parts 2 and 3 keep the post deleted, also after reopening.
        var third = env.StartServer(LatePartsContent(name, low: 2, laterParts: true));
        await second.StopAsync();
        server.Port = third.Port;
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(2, result.ServerLow);
        Assert.Equal(2, FindFile(group, "multi.bin").Segments.Count);
        Assert.Equal("4-5", group.State.Deleted.ToString());
        Assert.Equal((3, 2), (group.Count, group.UnreadCount));
        session.CloseGroup(group);
        Assert.Equal((3, 2), session.GetGroupCounts(server, name));

        var reopened = await session.OpenGroupAsync(server, name);
        var surviving = FindFile(reopened, "multi.bin");
        Assert.Equal(2, surviving.Segments.Count);
        Assert.True(surviving.HasFlag(PostFlags.Deleted) && surviving.IsRead);
        Assert.Equal("4-5", reopened.State.Deleted.ToString());
        Assert.Equal((3, 2), (reopened.Count, reopened.UnreadCount));
    }

    [Fact]
    public async Task Undelete_restores_posts_that_stay_read_and_unread_ones_count_again()
    {
        const string name = "alt.test.undelete";
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup(name, 10));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var posts = Enumerable.Range(1, 4).Select(i => FindSubject(group, "Subject " + i.ToString(CultureInfo.InvariantCulture))).ToArray();
        session.DeletePosts(group, posts, deleted: true);
        Assert.Equal("1-4", group.State.Deleted.ToString());
        Assert.Equal(6, group.UnreadCount);

        // Marked unread while deleted (listed with View > Show Deleted Posts): still deleted, still not counted.
        session.MarkRead(group, [posts[0], posts[1]], read: false);
        Assert.False(posts[0].IsRead);
        Assert.True(posts[0].HasFlag(PostFlags.Deleted));
        Assert.Equal("3-4", group.State.Read.ToString());
        Assert.Equal(6, group.UnreadCount);

        // Undeleting the unread one counts it again; the read one stays read. Undeleting a post twice changes nothing.
        session.DeletePosts(group, [posts[0], posts[2]], deleted: false);
        Assert.False(posts[0].HasFlag(PostFlags.Deleted) || posts[2].HasFlag(PostFlags.Deleted));
        Assert.False(posts[0].IsRead);
        Assert.True(posts[2].IsRead);
        Assert.Equal("2,4", group.State.Deleted.ToString());
        Assert.Equal(7, group.UnreadCount);
        session.DeletePosts(group, [posts[2]], deleted: false);
        Assert.Equal(7, group.UnreadCount);

        session.CloseGroup(group);
        Assert.Equal((10, 7), session.GetGroupCounts(server, name));
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(["Subject 2", "Subject 4"], DeletedNames(group));
        Assert.False(FindSubject(group, "Subject 2").IsRead);
        Assert.True(FindSubject(group, "Subject 3").IsRead);
        Assert.Equal(7, group.UnreadCount);

        // Purge drops the delete marks with everything else; posts that are gone meanwhile are ignored.
        var stale = group.GetPostsSnapshot();
        session.PurgeGroup(group);
        Assert.True(group.State.Deleted.IsEmpty);
        session.DeletePosts(group, stale, deleted: true);
        Assert.True(group.State.Deleted.IsEmpty);
        Assert.True(group.State.Read.IsEmpty);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Empty(DeletedNames(group));
        Assert.Equal((10, 10), (group.Count, group.UnreadCount));
    }

    [Fact]
    public async Task A_delete_mark_on_any_part_deletes_the_post_when_it_is_loaded()
    {
        const string name = "alt.binaries.repair";
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteCachedPosts(env, server, name, posts: 3, parts: 3); // file000001.bin is at articles 4..6
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal((3, 3), (group.Count, group.UnreadCount));
        lock (group.SyncRoot) group.State.Deleted.Add(5); // a mark on one part only (e.g. the others expired meanwhile)
        session.CloseGroup(group);

        group = await session.OpenGroupAsync(server, name);
        var post = FindFile(group, "file000001.bin");
        Assert.True(post.HasFlag(PostFlags.Deleted));
        Assert.False(post.IsRead); // only Delete marks read; a mark from elsewhere is taken as it is
        Assert.Equal("4-6", group.State.Deleted.ToString());
        Assert.Equal(["file000001.bin"], DeletedNames(group));
        Assert.Equal((3, 2), (group.Count, group.UnreadCount));
    }

    [Fact]
    public async Task A_state_file_from_before_deletions_loads_and_is_saved_with_them()
    {
        const string name = "alt.binaries.old.state";
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteCachedPosts(env, server, name, posts: 4, parts: 2);
        string file = env.Paths.GetGroupStateFile(server.Id, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $$"""
            {
              "ServerId": "{{server.Id}}",
              "Group": "{{name}}",
              "Fetched": "1-8",
              "Read": "3-4",
              "ServerLow": 1,
              "ServerHigh": 8,
              "ServerCount": 8,
              "TotalPosts": 4,
              "UnreadPosts": 3
            }
            """);
        Assert.Equal((4, 3), session.GetGroupCounts(server, name));

        var group = await session.OpenGroupAsync(server, name);
        Assert.True(group.State.Deleted.IsEmpty);
        Assert.Empty(DeletedNames(group));
        Assert.True(FindFile(group, "file000001.bin").IsRead);
        Assert.Equal((4, 3), (group.Count, group.UnreadCount));

        session.DeletePosts(group, [FindFile(group, "file000002.bin")], deleted: true);
        session.CloseGroup(group);
        Assert.Contains("\"Deleted\": \"5-6\"", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.Equal((4, 2), session.GetGroupCounts(server, name));
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Deleting_and_undeleting_200000_posts_in_any_order_is_fast_and_exact()
    {
        const string name = "alt.binaries.bulk.delete";
        const int Posts = 200_000; // 400,000 headers
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteCachedPosts(env, server, name, Posts, parts: 2);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(Posts, group.Count);
        var posts = group.GetPostsSnapshot();
        var random = new Random(20_261_204);
        var watch = new Stopwatch();
        long Time(Action action)
        {
            watch.Restart();
            action();
            return watch.ElapsedMilliseconds;
        }

        // A random half in a random order (the selection of any sort order), then everything newest first.
        var half = posts.Where(_ => random.NextDouble() < 0.5).ToArray();
        random.Shuffle(half);
        long partMs = Time(() => session.DeletePosts(group, half, deleted: true));
        Assert.Equal(Marks(half), group.State.Deleted.ToString());
        Assert.Equal(Posts - half.Length, group.UnreadCount);

        var newestFirst = posts.OrderByDescending(p => p.DateUtc).ToArray();
        long allMs = Time(() => session.DeletePosts(group, newestFirst, deleted: true));
        Assert.Equal("1-400000", group.State.Deleted.ToString());
        Assert.Equal("1-400000", group.State.Read.ToString());
        Assert.Equal(0, group.UnreadCount);

        // Undelete another random half in a random order: they stay read.
        var restored = posts.Where(_ => random.NextDouble() < 0.5).ToArray();
        random.Shuffle(restored);
        long undeleteMs = Time(() => session.DeletePosts(group, restored, deleted: false));
        var undeleted = new HashSet<PostItem>(restored, ReferenceEqualityComparer.Instance);
        var stillDeleted = posts.Where(p => !undeleted.Contains(p)).ToArray();
        Assert.Equal(Marks(stillDeleted), group.State.Deleted.ToString());
        Assert.All(posts, p => Assert.Equal(!undeleted.Contains(p), p.HasFlag(PostFlags.Deleted)));
        Assert.Equal(0, group.UnreadCount);
        _output.WriteLine($"DeletePosts of {Posts:N0} posts: random half {partMs:N0} ms, all newest first {allMs:N0} ms, "
                          + $"undelete of a random half {undeleteMs:N0} ms");

        session.CloseGroup(group);
        var reopened = await session.OpenGroupAsync(server, name);
        var deletedFiles = stillDeleted.Select(p => p.FileName!).ToHashSet(StringComparer.Ordinal);
        Assert.All(reopened.GetPostsSnapshot(), p => Assert.Equal(deletedFiles.Contains(p.FileName!), p.HasFlag(PostFlags.Deleted)));
        Assert.Equal(Marks(stillDeleted), reopened.State.Deleted.ToString());
        Assert.Equal((Posts, 0), (reopened.Count, reopened.UnreadCount));

        // Generous limits (UI thread, under SyncRoot): they guard against quadratic behaviour, not against a slow machine.
        Assert.True(partMs < TestTiming.Ms(1_500), $"Deleting a random half took {partMs:N0} ms.");
        Assert.True(allMs < TestTiming.Ms(1_500), $"Deleting all newest first took {allMs:N0} ms.");
        Assert.True(undeleteMs < TestTiming.Ms(1_500), $"Undeleting a random half took {undeleteMs:N0} ms.");
    }
}
