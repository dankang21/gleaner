using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Header journeys around the cache and the server's watermarks: the headers read again after a fallback charset
/// change, interrupted and finished after a restart; a group renumbered so far up that the low watermark passes the
/// cache; a low watermark rising over expired articles; a numbering check whose overview comes back empty. Real
/// AppSession against demo NNTP servers (and the raw-byte overview server) on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class HeaderWatermarkJourneyTests
{
    private const string HangulGroup = "alt.binaries.journey.hangul";

    // ---- The headers read again after a charset change, cancelled, then a restart ------------------------------------

    /// <summary>Overview lines with CP949 subjects: five posts, one of them in two parts.</summary>
    private static readonly (long Number, string Subject, string Id)[] HangulArticles =
    [
        (1, "\"한글 노래 01.mp3\" yEnc (1/1)", "hangul1@journey.test"),
        (2, "\"한글 문서.rar\" yEnc (1/2)", "hangul2@journey.test"),
        (3, "\"한글 문서.rar\" yEnc (2/2)", "hangul3@journey.test"),
        (4, "\"한글 노래 04.mp3\" yEnc (1/1)", "hangul4@journey.test"),
        (5, "\"한글 노래 05.mp3\" yEnc (1/1)", "hangul5@journey.test"),
        (6, "\"새 노래 06.mp3\" yEnc (1/1)", "hangul6@journey.test"),
    ];

    [Fact]
    public async Task Headers_read_again_after_a_charset_change_cancelled_midway_and_the_app_restarted_end_decoded_with_their_marks_and_without_duplicates()
    {
        await using var world = new E2eWorld();
        await using var raw = new MutableOverviewServer(HangulGroup, HangulOverview(), $"211 6 1 6 {HangulGroup}");
        var paths = world.Paths();
        var session = world.OpenSession(paths);
        session.Settings.FallbackCharset = "windows-1252";
        var server = E2eWorld.AddDemoServer(session, raw.Port, "Raw server", connections: 2, subscribe: false);
        session.Subscribe(server, HangulGroup);
        session.ApplySettings();
        session.Start();

        var group = await session.OpenGroupAsync(server, HangulGroup);
        Assert.Equal(6, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.Equal(5, group.Count);
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => E2e.HasHangul(p.Subject)); // decoded as Windows-1252
        session.DeletePosts(group, [PostWith(group, "hangul2@journey.test")], deleted: true);
        session.MarkRead(group, [PostWith(group, "hangul4@journey.test")], read: true);

        // The user sets the right fallback charset; the next fetch starts reading the cached headers again and is cancelled.
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        using var cts = new CancellationTokenSource();
        bool rereading = false;
        var progress = new SyncProgress<HeaderProgress>(p =>
        {
            if (!p.Message.Contains("cached headers again", StringComparison.Ordinal)) return;
            rereading = true;
            cts.Cancel();
        });
        var cancelled = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0, progress, cts.Token);
        Assert.True(rereading, "The fetch did not read the cached headers again.");
        Assert.True(cancelled.Cancelled, "The fetch was not cancelled.");
        AssertMarks(group, decoded: false, "after the cancelled fetch");

        // The group is closed and the app restarted; the next fetch reads them again and finishes.
        session.CloseGroup(group);
        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), HangulGroup);
        AssertMarks(reopened, decoded: false, "after the restart, before a fetch");
        var fetched = await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0);
        Assert.False(fetched.Cancelled);
        Assert.Equal(0, fetched.NewHeaders);
        AssertMarks(reopened, decoded: true, "after the fetch that read them again");
        string charset;
        lock (reopened.SyncRoot) charset = reopened.State.HeaderCharset ?? "(none)";
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, charset);

        // Another restart: the cache holds the decoded headers; "Get New" reads nothing again.
        await world.CloseSessionAsync(restarted);
        var third = world.OpenSession(paths);
        third.Start();
        var last = await third.OpenGroupAsync(Assert.Single(third.Settings.Servers), HangulGroup);
        AssertMarks(last, decoded: true, "after another restart");
        int overviews = raw.OverviewCommands;
        Assert.Equal(0, (await third.FetchHeadersAsync(last, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.Equal(overviews, raw.OverviewCommands);
        AssertMarks(last, decoded: true, "after fetching again");
    }

    private static byte[] HangulOverview()
    {
        var date = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(-1);
        var bytes = new List<byte>();
        foreach (var (number, subject, id) in HangulArticles)
        {
            if (bytes.Count > 0) bytes.AddRange("\r\n"u8.ToArray());
            bytes.AddRange(TestContent.OverviewLine(number, JourneyKit.Cp949.GetBytes(subject), "poster@example.com", date.AddMinutes(number), id));
        }
        return bytes.ToArray();
    }

    private static PostItem PostWith(GroupData group, string messageId) =>
        group.GetPostsSnapshot().Single(p => E2e.MessageIds(group, p).Contains(messageId));

    /// <summary>Five posts, decoded (or not yet), the upload deleted and one post read, nothing else marked.</summary>
    private static void AssertMarks(GroupData group, bool decoded, string when)
    {
        var posts = group.GetPostsSnapshot();
        string all = string.Join(" | ", posts.Select(p => $"{p.Subject} [{p.Flags}]"));
        Assert.True(posts.Length == 5, $"Expected 5 posts {when}: {all}");
        foreach (var post in posts)
        {
            bool hangul = E2e.HasHangul(post.Subject) && !post.Subject.Any(c => c is >= '\u0080' and <= 'ÿ');
            Assert.True(hangul == decoded, $"{(decoded ? "Not decoded as CP949" : "Decoded already")} {when}: {post.Subject} ({all})");
        }
        var upload = PostWith(group, "hangul2@journey.test");
        Assert.Equal(new[] { "hangul2@journey.test", "hangul3@journey.test" }, E2e.MessageIds(group, upload));
        Assert.True(upload.HasFlag(PostFlags.Deleted), $"The deleted upload is back {when}: {all}");
        var read = PostWith(group, "hangul4@journey.test");
        Assert.True(read.HasFlag(PostFlags.Read) && !read.HasFlag(PostFlags.Deleted), $"The read post lost its mark {when}: {all}");
        foreach (string id in new[] { "hangul1@journey.test", "hangul5@journey.test", "hangul6@journey.test" })
        {
            var post = PostWith(group, id);
            Assert.False(post.HasFlag(PostFlags.Read) || post.HasFlag(PostFlags.Deleted), $"{post.Subject} got a mark {when}: {all}");
        }
        if (decoded) Assert.Equal("한글 문서.rar", upload.FileName);
    }

    // ---- Renumbering and expiry ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Group_renumbered_so_far_up_that_the_low_watermark_passes_the_cache_is_rebuilt_without_duplicates_across_a_restart()
    {
        await using var world = new E2eWorld();
        var original = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(original);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        int count = group.Count;
        long newest;
        lock (group.SyncRoot) newest = group.State.Fetched.Max;
        session.MarkRead(group, [E2e.File(group, DemoAssets.KoreanName)], read: true);
        session.DeletePosts(group, [E2e.File(group, DemoOriginals.SunsetNames[0])], deleted: true);

        // The provider renumbers the group: every article far above the newest cached number.
        var renumbered = JourneyKit.DemoGroups(world.Now, shift: newest + 1_000);
        await using var after = JourneyKit.StartServer(renumbered, DemoContent.CreateOptions());
        server.Port = after.Port;
        session.ApplySettings();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        AssertServed(group, renumbered, count, "after the renumbering");
        // The marks follow their articles (by message-id) to the new numbers: none lands on another post.
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var sunset = E2e.File(group, DemoOriginals.SunsetNames[0]);
        Assert.True(korean.HasFlag(PostFlags.Read) && sunset.HasFlag(PostFlags.Deleted), "The marks did not follow their articles.");
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p != korean && p != sunset && (p.HasFlag(PostFlags.Read) || p.HasFlag(PostFlags.Deleted)));

        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var nextServer = Assert.Single(restarted.Settings.Servers);
        var reopened = await restarted.OpenGroupAsync(nextServer, DemoContent.BinariesGroup);
        AssertServed(reopened, renumbered, count, "after a restart");
        Assert.Equal(0, (await restarted.ProbeGroupAsync(nextServer, DemoContent.BinariesGroup)).NewSinceCached);
        Assert.Equal(0, (await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0)).NewHeaders);
        AssertServed(reopened, renumbered, count, "after fetching again");
    }

    [Fact]
    public async Task Low_watermark_rising_over_expired_articles_keeps_the_rest_of_the_cache_and_its_marks()
    {
        await using var world = new E2eWorld();
        var full = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(full);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);

        // The oldest third of the articles expires on the server; the numbering stays.
        var numbers = DemoContent.CreateGroups(world.Now, 0).Single(g => g.Name == DemoContent.BinariesGroup).Articles.Select(a => a.Number).Order().ToList();
        long low = numbers[numbers.Count / 3];
        var kept = group.GetPostsSnapshot().Where(p => SegmentNumbers(group, p).Min() >= low).OrderBy(p => p.Subject, StringComparer.Ordinal).ToList();
        Assert.True(kept.Count >= 2, "The demo group has too few posts above the expiry.");
        string readId = E2e.MessageIds(group, kept[0])[0];
        string deletedId = E2e.MessageIds(group, kept[1])[0];
        session.MarkRead(group, [kept[0]], read: true);
        session.DeletePosts(group, [kept[1]], deleted: true);

        var expired = DemoContent.CreateGroups(world.Now, 0);
        expired.Single(g => g.Name == DemoContent.BinariesGroup).Articles.RemoveAll(a => a.Number < low);
        await using var later = JourneyKit.StartServer(expired, DemoContent.CreateOptions());
        server.Port = later.Port;
        session.ApplySettings();
        int mark = JourneyKit.LogMark(session);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.NewHeaders);
        Assert.DoesNotContain(JourneyKit.LogSince(session, mark), e => e.Message.Contains("renumbered", StringComparison.Ordinal));
        AssertServed(group, expired, null, "after the expiry");
        AssertMarked(group, readId, deletedId, "after the expiry");

        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), DemoContent.BinariesGroup);
        AssertServed(reopened, expired, null, "after a restart");
        AssertMarked(reopened, readId, deletedId, "after a restart");
    }

    [Fact]
    public async Task Numbering_check_whose_overview_comes_back_empty_leaves_the_cache_and_the_marks_as_they_are()
    {
        await using var world = new E2eWorld();
        var full = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(full);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        int count = group.Count;
        var served = DemoContent.CreateGroups(world.Now, 0);
        long newest;
        lock (group.SyncRoot) newest = group.State.Fetched.Max;
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var sunset = E2e.File(group, DemoOriginals.SunsetNames[0]);
        string readId = E2e.MessageIds(group, korean)[0];
        string deletedId = E2e.MessageIds(group, sunset)[0];
        session.MarkRead(group, [korean], read: true);
        session.DeletePosts(group, [sunset], deleted: true);

        // Another backend reports a high watermark below the newest cached article, and its overview answers hold no line.
        long high = newest - 2;
        await using var empty = new MutableOverviewServer(DemoContent.BinariesGroup, [],
            $"211 {high} 1 {high} {DemoContent.BinariesGroup}");
        server.Port = empty.Port;
        session.ApplySettings();
        int mark = JourneyKit.LogMark(session);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.NewHeaders);
        Assert.True(empty.OverviewCommands >= 1, "The numbering was not checked.");
        Assert.DoesNotContain(JourneyKit.LogSince(session, mark), e => e.Message.Contains("renumbered", StringComparison.Ordinal));
        AssertServed(group, served, count, "after the empty numbering check");
        AssertMarked(group, readId, deletedId, "after the empty numbering check");

        // Back on the full server: nothing new, nothing doubled.
        server.Port = full.Port;
        session.ApplySettings();
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        AssertServed(group, served, count, "back on the full server");
        AssertMarked(group, readId, deletedId, "back on the full server");
    }

    private static List<long> SegmentNumbers(GroupData group, PostItem post)
    {
        lock (group.SyncRoot) return post.Segments.Select(s => s.ArticleNumber).ToList();
    }

    /// <summary>Every article the server lists is in the group once, under its number there, and nothing else is.</summary>
    private static void AssertServed(GroupData group, IReadOnlyList<DemoGroup> served, int? expectedPosts, string when)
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
        if (lost.Count > 0) problems.Add($"{lost.Count} articles of the server are not in the list, e.g. {lost[0]}");
        Assert.True(problems.Count == 0 && (expectedPosts is null || posts.Length == expectedPosts),
            $"{when}: {posts.Length} posts (expected {expectedPosts?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "any"}); "
            + $"{problems.Count} problems:{Environment.NewLine}" + string.Join(Environment.NewLine, problems.Take(12)));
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
