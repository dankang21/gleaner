using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Header journeys around renumbering: a group renumbered lower against real demo servers (no number in common with the
/// cache, and overlapping it) with new articles, a backend lagging behind a small cache, and the headers read again
/// after a fallback charset change while a fill copy of a part takes over from an original that expired, or lies above
/// a lagging high watermark across a restart. Real AppSession against demo NNTP servers and a raw-overview server on
/// loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class HeaderRenumberingJourneyTests
{
    private const string HangulGroup = "alt.binaries.journey.hangul";
    private const string Movie = "한글 영화.mkv";
    private const string Songs = "노래 모음.mp3";

    // ---- Renumbering against demo servers --------------------------------------------------------------------------------

    /// <summary>
    /// The provider renumbers the group lower (the same articles under lower numbers) and three articles were posted
    /// since: the group is fetched afresh, every article once under its new number, the new ones included; the next start
    /// and fetch find nothing new.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Group_renumbered_lower_is_fetched_afresh_with_the_articles_posted_since(bool overlapping)
    {
        await using var world = new E2eWorld();
        var numbers = JourneyKit.DemoGroups(world.Now).Single(g => g.Name == DemoContent.BinariesGroup).Articles.Select(a => a.Number).ToList();
        long span = numbers.Max() - numbers.Min() + 1;
        long shift = overlapping ? span / 2 : 100_000; // the old numbering shares part of the new range, or none of it
        var before = JourneyKit.DemoGroups(world.Now, shift: shift, dropNewest: 3);
        await using var old = JourneyKit.StartServer(before, DemoContent.CreateOptions());
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(old);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        AssertServed(group, before, "before the renumbering");

        var after = JourneyKit.DemoGroups(world.Now);
        await using var renumbered = JourneyKit.StartServer(after, DemoContent.CreateOptions());
        server.Port = renumbered.Port;
        session.ApplySettings();
        int mark = JourneyKit.LogMark(session);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        var log = JourneyKit.LogSince(session, mark);
        Assert.True(log.Exists(e => e.Message.Contains("renumbered the group", StringComparison.Ordinal)),
            "The renumbering was not noticed:" + Environment.NewLine + JourneyKit.Describe(log));
        AssertServed(group, after, "after the renumbering");

        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var nextServer = Assert.Single(restarted.Settings.Servers);
        var reopened = await restarted.OpenGroupAsync(nextServer, DemoContent.BinariesGroup);
        AssertServed(reopened, after, "after a restart");
        Assert.Equal(0, (await restarted.ProbeGroupAsync(nextServer, DemoContent.BinariesGroup)).NewSinceCached);
        Assert.Equal(0, (await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0)).NewHeaders);
        AssertServed(reopened, after, "after fetching again");
    }

    /// <summary>
    /// "Get Headers" with the newest few articles leaves a small cache; the user marks a post read and deletes another.
    /// Then a load-balanced backend that lags behind answers: its newest article lies below every cached one. The cache
    /// and its marks stay; back on the up-to-date backend nothing is new and the marks are still there.
    /// </summary>
    [Fact]
    public async Task Backend_lagging_behind_a_small_cache_keeps_the_cached_headers_and_their_read_and_delete_marks()
    {
        await using var world = new E2eWorld();
        var full = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(full);
        var group = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        // The newest 40 articles: random-data.bin (32 parts), the Korean file and the last parts of the clip.
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 40);
        Assert.False(fetched.Cancelled);
        long cachedMin;
        lock (group.SyncRoot) cachedMin = group.State.Fetched.Min;
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var random = E2e.File(group, DemoAssets.RandomName);
        string readId = E2e.MessageIds(group, korean)[0];
        string deletedId = E2e.MessageIds(group, random)[0];
        session.MarkRead(group, [korean], read: true);
        session.DeletePosts(group, [random], deleted: true);
        var cachedIds = AllIds(group);

        // The lagging backend has nothing at or above the oldest cached number.
        var served = JourneyKit.DemoGroups(world.Now);
        int behind = served.Single(g => g.Name == DemoContent.BinariesGroup).Articles.Count(a => a.Number >= cachedMin) + 2;
        var lagging = JourneyKit.DemoGroups(world.Now, dropNewest: behind);
        await using var backend = JourneyKit.StartServer(lagging, DemoContent.CreateOptions());
        server.Port = backend.Port;
        session.ApplySettings();
        int mark = JourneyKit.LogMark(session);
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);
        var log = JourneyKit.LogSince(session, mark);
        Assert.True(cachedIds.SetEquals(AllIds(group)),
            $"The cached headers changed on a backend lagging behind ({cachedIds.Count} before, {AllIds(group).Count} now):"
            + Environment.NewLine + JourneyKit.Describe(log));
        AssertMarked(group, readId, deletedId, "on the lagging backend");

        server.Port = full.Port;
        session.ApplySettings();
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        AssertMarked(group, readId, deletedId, "back on the up-to-date backend");
    }

    // ---- The headers read again after a charset change, with a fill copy of a part -------------------------------------

    /// <summary>
    /// Fetched with the wrong fallback charset: a Korean post in two parts plus a fill (a repost of its part 1 that the
    /// post does not use), a Korean single post and two plain ones. The user marks the movie read and deletes the songs,
    /// sets the right charset; meanwhile the movie's original part 1 expired. Reading the headers again decodes the posts
    /// and the fill, the fill takes over part 1, the marks stay, and no garbled post is left; also after a restart.
    /// </summary>
    [Fact]
    public async Task Headers_read_again_after_a_charset_change_keep_a_fill_whose_original_expired_and_the_marks_without_garbled_duplicates()
    {
        await using var world = new E2eWorld();
        await using var raw = new MutableOverviewServer(HangulGroup);
        SetHangulArticles(raw);
        var paths = world.Paths();
        var (session, server, group) = await OpenWrongCharsetAsync(world, raw, paths);

        // The right charset; the original part 1 of the movie expired meanwhile (the low watermark passed it).
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        raw.Remove(1);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        AssertReadAgain(group, "movie.part1.fill@journey.test", "after reading the headers again");

        session.CloseGroup(group);
        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), HangulGroup);
        AssertReadAgain(reopened, "movie.part1.fill@journey.test", "after a restart");
        Assert.Equal(0, (await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0)).NewHeaders);
        AssertReadAgain(reopened, "movie.part1.fill@journey.test", "after fetching again");
    }

    /// <summary>
    /// As above, but the server is a backend lagging behind: its high watermark lies below the fill, so the headers cannot
    /// all be read again yet. The app is restarted; the backend has caught up; the next fetch finishes reading them again.
    /// </summary>
    [Fact]
    public async Task Headers_read_again_while_the_server_lags_below_a_fill_finish_on_a_fetch_after_a_restart_with_the_marks_kept()
    {
        await using var world = new E2eWorld();
        await using var raw = new MutableOverviewServer(HangulGroup);
        SetHangulArticles(raw);
        var paths = world.Paths();
        var (session, server, group) = await OpenWrongCharsetAsync(world, raw, paths);
        string before;
        lock (group.SyncRoot) before = group.State.HeaderCharset ?? "(none)";

        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        raw.Remove(4);
        raw.Remove(5);
        raw.Remove(6); // the backend's high watermark (3) is below the fill
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);
        string waiting;
        lock (group.SyncRoot) waiting = group.State.HeaderCharset ?? "(none)";
        Assert.Equal(before, waiting);
        Assert.Equal(4, group.Count);
        AssertMarks(group, "while the reading waits");

        session.CloseGroup(group);
        await world.CloseSessionAsync(session);
        SetHangulArticles(raw); // caught up
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), HangulGroup);
        AssertMarks(reopened, "after a restart");
        Assert.False((await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0)).Cancelled);
        AssertReadAgain(reopened, "movie.part1@journey.test", "after the fetch that finished reading them again");
        string charset;
        lock (reopened.SyncRoot) charset = reopened.State.HeaderCharset ?? "(none)";
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, charset);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------

    /// <summary>Movie part 1 (#1), a plain post (#2), movie part 2 (#3), a fill of part 1 (#4), the songs (#5), a plain post (#6).</summary>
    private static void SetHangulArticles(MutableOverviewServer raw)
    {
        raw.Set(1, Line(1, $"\"{Movie}\" yEnc (1/2)", "movie.part1@journey.test"));
        raw.Set(2, Line(2, "\"plain2.bin\" yEnc (1/1)", "plain2@journey.test"));
        raw.Set(3, Line(3, $"\"{Movie}\" yEnc (2/2)", "movie.part2@journey.test"));
        raw.Set(4, Line(4, $"\"{Movie}\" yEnc (1/2)", "movie.part1.fill@journey.test"));
        raw.Set(5, Line(5, $"\"{Songs}\" yEnc (1/1)", "songs@journey.test"));
        raw.Set(6, Line(6, "\"plain6.bin\" yEnc (1/1)", "plain6@journey.test"));
    }

    private static byte[] Line(long number, string subject, string messageId) =>
        TestContent.OverviewLine(number, JourneyKit.Cp949.GetBytes(subject), "poster@example.com", TestContent.BaseDate.AddMinutes(number), messageId);

    /// <summary>A session fetching the group with windows-1252 (the Korean subjects come out garbled); the movie read, the songs deleted.</summary>
    private static async Task<(AppSession Session, ServerConfig Server, GroupData Group)> OpenWrongCharsetAsync(E2eWorld world, MutableOverviewServer raw,
        Gleaner.Core.Storage.AppPaths paths)
    {
        var session = world.OpenSession(paths);
        session.Settings.FallbackCharset = "windows-1252";
        var server = E2eWorld.AddDemoServer(session, raw.Port, "Raw server", connections: 2, subscribe: false);
        session.Subscribe(server, HangulGroup);
        session.ApplySettings();
        session.Start();
        var group = await session.OpenGroupAsync(server, HangulGroup);
        Assert.Equal(6, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => E2e.HasHangul(p.Subject));
        Assert.Equal(4, group.Count);
        session.MarkRead(group, [PostWith(group, "movie.part1@journey.test")], read: true);
        session.DeletePosts(group, [PostWith(group, "songs@journey.test")], deleted: true);
        AssertMarks(group, "before the charset change");
        return (session, server, group);
    }

    /// <summary>
    /// Four posts, all decoded as CP949 (no garbled subject left), the movie whole with <paramref name="part1"/> as its
    /// part 1 and read, the songs deleted, the plain posts unmarked.
    /// </summary>
    private static void AssertReadAgain(GroupData group, string part1, string when)
    {
        var posts = group.GetPostsSnapshot();
        string all = string.Join(" | ", posts.Select(p => $"{p.Subject} [{p.Flags}]"));
        Assert.True(posts.Length == 4, $"Expected 4 posts {when}: {all}");
        Assert.True(!posts.Any(p => p.Subject.Any(c => c is >= '\u0080' and <= 'ÿ')), $"A garbled subject is left {when}: {all}");
        var movie = posts.SingleOrDefault(p => p.FileName == Movie);
        Assert.True(movie is not null, $"No decoded movie post {when}: {all}");
        Assert.Equal(new[] { part1, "movie.part2@journey.test" }.Order(StringComparer.Ordinal), E2e.MessageIds(group, movie!).Order(StringComparer.Ordinal));
        Assert.True(movie!.PresentParts == 2, $"The movie lacks a part {when}: {all}");
        Assert.True(movie.HasFlag(PostFlags.Read) && !movie.HasFlag(PostFlags.Deleted), $"The movie lost its read mark {when}: {all}");
        var songs = posts.SingleOrDefault(p => p.FileName == Songs);
        Assert.True(songs is not null && songs.HasFlag(PostFlags.Deleted), $"The deleted songs are back or gone {when}: {all}");
        foreach (string id in new[] { "plain2@journey.test", "plain6@journey.test" })
        {
            var plain = PostWith(group, id);
            Assert.False(plain.HasFlag(PostFlags.Read) || plain.HasFlag(PostFlags.Deleted), $"{plain.Subject} got a mark {when}: {all}");
        }
    }

    /// <summary>The movie (by its part 2) is read, the songs deleted, the plain posts unmarked.</summary>
    private static void AssertMarks(GroupData group, string when)
    {
        string all = string.Join(" | ", group.GetPostsSnapshot().Select(p => $"{p.Subject} [{p.Flags}]"));
        var movie = PostWith(group, "movie.part2@journey.test");
        Assert.True(movie.HasFlag(PostFlags.Read) && !movie.HasFlag(PostFlags.Deleted), $"The movie lost its read mark {when}: {all}");
        Assert.True(PostWith(group, "songs@journey.test").HasFlag(PostFlags.Deleted), $"The songs are no longer deleted {when}: {all}");
        foreach (string id in new[] { "plain2@journey.test", "plain6@journey.test" })
        {
            var plain = PostWith(group, id);
            Assert.False(plain.HasFlag(PostFlags.Read) || plain.HasFlag(PostFlags.Deleted), $"{plain.Subject} got a mark {when}: {all}");
        }
    }

    private static PostItem PostWith(GroupData group, string messageId) =>
        group.GetPostsSnapshot().Single(p => E2e.MessageIds(group, p).Contains(messageId));

    private static HashSet<string> AllIds(GroupData group)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var post in group.GetPostsSnapshot()) ids.UnionWith(E2e.MessageIds(group, post));
        return ids;
    }

    /// <summary>Every article the server lists is in the group once, under its number there, and nothing else is.</summary>
    private static void AssertServed(GroupData group, IReadOnlyList<DemoGroup> served, string when)
    {
        var numbers = served.Single(g => g.Name == DemoContent.BinariesGroup).Articles.ToDictionary(a => a.MessageId, a => a.Number, StringComparer.Ordinal);
        var posts = group.GetPostsSnapshot();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var problems = new List<string>();
        lock (group.SyncRoot)
        {
            foreach (var post in posts)
            {
                foreach (var segment in post.Segments)
                {
                    if (!seen.Add(segment.MessageId)) problems.Add($"{segment.MessageId} is listed twice ({post.Subject})");
                    if (!numbers.TryGetValue(segment.MessageId, out long number)) problems.Add($"{segment.MessageId} is not on the server ({post.Subject})");
                    else if (number != segment.ArticleNumber) problems.Add($"{post.Subject}: article {segment.ArticleNumber} is {number} on the server");
                }
            }
        }
        var lost = numbers.Keys.Where(id => !seen.Contains(id)).ToList();
        if (lost.Count > 0) problems.Add(string.Create(CultureInfo.InvariantCulture, $"{lost.Count} articles of the server are not in the list, e.g. {lost[0]}"));
        Assert.True(problems.Count == 0, $"{when}: {posts.Length} posts, {problems.Count} problems:{Environment.NewLine}" + string.Join(Environment.NewLine, problems.Take(12)));
    }

    /// <summary>The post of <paramref name="readId"/> is read, the one of <paramref name="deletedId"/> deleted, no other post is marked deleted.</summary>
    private static void AssertMarked(GroupData group, string readId, string deletedId, string when)
    {
        var read = PostWith(group, readId);
        Assert.True(read.HasFlag(PostFlags.Read) && !read.HasFlag(PostFlags.Deleted), $"{read.Subject} lost its read mark {when} ({read.Flags}).");
        var deleted = PostWith(group, deletedId);
        Assert.True(deleted.HasFlag(PostFlags.Deleted), $"{deleted.Subject} is no longer deleted {when} ({deleted.Flags}).");
        var others = group.GetPostsSnapshot().Where(p => p.HasFlag(PostFlags.Deleted) && !ReferenceEquals(p, deleted)).Select(p => p.Subject).ToList();
        Assert.True(others.Count == 0, $"Posts deleted {when} that the user did not delete: {string.Join(" | ", others)}");
    }
}
