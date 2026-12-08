using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// End-to-end header journeys that combine features: delete and read marks through a fallback charset change, new
/// headers and a restart; a renumbered group and a server that lags behind; an interrupted "Get New" and its "+N".
/// Real AppSession against demo NNTP servers (and the raw-byte overview server for 8-bit headers) on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class JourneyHeaderTests
{
    private const string HangulGroup = "alt.binaries.journey.hangul";

    // ---- Deletes and read marks through a charset change, new headers and a restart ----------------------------------

    /// <summary>Overview lines with CP949 subjects: the first four are on the server at first, 5 and 6 arrive later.</summary>
    private static readonly (long Number, string Subject, string Id)[] HangulArticles =
    [
        (1, "\"한글 노래 01.mp3\" yEnc (1/1)", "h1@journey.test"),
        (2, "\"한글 문서.rar\" yEnc (1/2)", "h2@journey.test"),
        (3, "\"한글 노래 03.mp3\" yEnc (1/1)", "h3@journey.test"),
        (4, "\"한글 노래 04.mp3\" yEnc (1/1)", "h4@journey.test"),
        (5, "\"한글 문서.rar\" yEnc (2/2)", "h5@journey.test"),
        (6, "\"새 노래 06.mp3\" yEnc (1/1)", "h6@journey.test"),
    ];

    [Fact]
    public async Task Deleted_and_read_posts_stay_so_through_a_fallback_charset_change_new_headers_and_a_restart_while_subjects_are_decoded_again()
    {
        await using var world = new E2eWorld();
        await using var first = new MutableOverviewServer(HangulGroup, HangulOverview(4), $"211 4 1 4 {HangulGroup}");
        var paths = world.Paths();
        var session = world.OpenSession(paths);
        session.Settings.FallbackCharset = "windows-1252";
        var server = E2eWorld.AddDemoServer(session, first.Port, "Raw server", connections: 2, subscribe: false);
        session.Subscribe(server, HangulGroup);
        session.ApplySettings();
        session.Start();

        var group = await session.OpenGroupAsync(server, HangulGroup);
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(4, fetched.NewHeaders);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(4, posts.Length);
        Assert.DoesNotContain(posts, p => E2e.HasHangul(p.Subject)); // decoded as Windows-1252
        session.DeletePosts(group, [PostWith(group, "h2@journey.test")], deleted: true);
        session.MarkRead(group, [PostWith(group, "h3@journey.test")], read: true);

        // The user sets the right fallback charset; meanwhile the rest of the deleted upload and a new post arrived.
        await using var second = new MutableOverviewServer(HangulGroup, HangulOverview(6), $"211 6 1 6 {HangulGroup}");
        server.Port = second.Port;
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        var next = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(2, next.NewHeaders);
        AssertHangulJourney(group, "after the charset change");
        string charset;
        lock (group.SyncRoot) charset = group.State.HeaderCharset ?? "(none)";
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, charset);

        // After a restart the cache shows the same, and "Get New" reads nothing again.
        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), HangulGroup);
        AssertHangulJourney(reopened, "after a restart");
        int overviews = second.OverviewCommands;
        var again = await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0);
        Assert.Equal(0, again.NewHeaders);
        Assert.Equal(overviews, second.OverviewCommands);
        AssertHangulJourney(reopened, "after fetching again");
    }

    private static byte[] HangulOverview(int count)
    {
        var date = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(-1);
        var bytes = new List<byte>();
        foreach (var (number, subject, id) in HangulArticles.Take(count))
        {
            if (bytes.Count > 0) bytes.AddRange("\r\n"u8.ToArray());
            bytes.AddRange(TestContent.OverviewLine(number, JourneyKit.Cp949.GetBytes(subject), "poster@example.com",
                date.AddMinutes(number), id));
        }
        return bytes.ToArray();
    }

    private static PostItem PostWith(GroupData group, string messageId) =>
        group.GetPostsSnapshot().Single(p => E2e.MessageIds(group, p).Contains(messageId));

    private static void AssertHangulJourney(GroupData group, string when)
    {
        var posts = group.GetPostsSnapshot();
        string all = string.Join(" | ", posts.Select(p => $"{p.Subject} [{p.Flags}]"));
        Assert.True(posts.Length == 5, $"Expected 5 posts {when}: {all}");
        foreach (var post in posts)
        {
            Assert.True(E2e.HasHangul(post.Subject) && !post.Subject.Any(c => c is >= '\u0080' and <= 'ÿ'),
                $"Not decoded as CP949 {when}: {post.Subject}");
        }
        var upload = PostWith(group, "h2@journey.test");
        Assert.Equal(new[] { "h2@journey.test", "h5@journey.test" }, E2e.MessageIds(group, upload));
        Assert.Equal("한글 문서.rar", upload.FileName);
        Assert.True(upload.HasFlag(PostFlags.Deleted), $"The deleted upload is back {when}: {all}");
        var read = PostWith(group, "h3@journey.test");
        Assert.True(read.HasFlag(PostFlags.Read) && !read.HasFlag(PostFlags.Deleted), $"The read post lost its mark {when}: {all}");
        foreach (string id in new[] { "h1@journey.test", "h4@journey.test", "h6@journey.test" })
        {
            var post = PostWith(group, id);
            Assert.False(post.HasFlag(PostFlags.Read) || post.HasFlag(PostFlags.Deleted), $"{post.Subject} got a mark {when}: {all}");
        }
        Assert.Equal(3, group.UnreadCount);
    }

    // ---- Renumbered group, lagging server ----------------------------------------------------------------------------

    [Fact]
    public async Task Group_renumbered_lower_by_the_server_is_rebuilt_without_duplicates_or_marks_on_the_wrong_posts()
    {
        await using var world = new E2eWorld();
        await using var before = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now, shift: 10), DemoContent.CreateOptions());
        var paths = world.Paths();
        var session = world.OpenSession(paths);
        var server = E2eWorld.AddDemoServer(session, before.Port, "Demo server");
        session.Start();
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        int count = group.Count;
        session.MarkRead(group, [E2e.File(group, DemoAssets.KoreanName)], read: true);
        session.DeletePosts(group, [E2e.File(group, DemoOriginals.SunsetNames[0])], deleted: true);

        // The provider renumbers the group (every article ten lower); the server entry stays the same.
        var renumbered = JourneyKit.DemoGroups(world.Now);
        await using var after = JourneyKit.StartServer(renumbered, DemoContent.CreateOptions());
        server.Port = after.Port;
        session.ApplySettings();
        var probe = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
        Assert.Equal(probe.ServerCount, probe.NewSinceCached);
        int mark = JourneyKit.LogMark(session);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        Assert.Contains(JourneyKit.LogSince(session, mark), e => e.Level == LogLevel.Warning && e.Message.Contains("renumbered", StringComparison.Ordinal));
        AssertNumbering(group, renumbered, count, "after the renumbering");
        // The marks follow their articles (by message-id) to the new numbers: none lands on the post that has an old number now.
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var sunset = E2e.File(group, DemoOriginals.SunsetNames[0]);
        Assert.True(korean.HasFlag(PostFlags.Read) && sunset.HasFlag(PostFlags.Deleted), "The marks did not follow their articles.");
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p != korean && p != sunset && (p.HasFlag(PostFlags.Read) || p.HasFlag(PostFlags.Deleted)));

        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var nextServer = Assert.Single(restarted.Settings.Servers);
        var reopened = await restarted.OpenGroupAsync(nextServer, DemoContent.BinariesGroup);
        AssertNumbering(reopened, renumbered, count, "after a restart");
        Assert.Equal(0, (await restarted.ProbeGroupAsync(nextServer, DemoContent.BinariesGroup)).NewSinceCached);
    }

    [Fact]
    public async Task Group_renumbered_higher_by_the_server_is_rebuilt_without_duplicates_or_lost_posts()
    {
        await using var world = new E2eWorld();
        var original = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(original);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        int count = group.Count;

        // The provider renumbers the group (every article five higher); the server entry stays the same.
        var renumbered = JourneyKit.DemoGroups(world.Now, shift: 5);
        await using var after = JourneyKit.StartServer(renumbered, DemoContent.CreateOptions());
        server.Port = after.Port;
        session.ApplySettings();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        AssertNumbering(group, renumbered, count, "after the renumbering");
    }

    [Fact]
    public async Task Server_whose_high_watermark_dips_for_a_while_keeps_the_cache_and_the_marks()
    {
        await using var world = new E2eWorld();
        var full = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(full);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        int count = group.Count;
        session.MarkRead(group, [E2e.File(group, DemoAssets.KoreanName)], read: true);
        session.DeletePosts(group, [E2e.File(group, DemoOriginals.SunsetNames[0])], deleted: true);
        long newest;
        lock (group.SyncRoot) newest = group.State.Fetched.Max;

        // Another backend of the same provider: same numbering, but the three newest articles have not reached it yet.
        await using var lagging = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now, dropNewest: 3), DemoContent.CreateOptions());
        server.Port = lagging.Port;
        session.ApplySettings();
        int mark = JourneyKit.LogMark(session);
        var probe = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
        Assert.True(probe.ServerHigh < newest, $"The lagging server reports {probe.ServerHigh}, the cache has {newest}.");
        Assert.Equal(0, probe.NewSinceCached);
        var dipped = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(0, dipped.NewHeaders);
        AssertKept(group, count, "while the server lags behind");
        Assert.DoesNotContain(JourneyKit.LogSince(session, mark), e => e.Message.Contains("renumbered", StringComparison.Ordinal));

        // Back on the full backend: nothing is new, nothing doubled.
        server.Port = full.Port;
        session.ApplySettings();
        var back = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(0, back.NewHeaders);
        AssertKept(group, count, "back on the full server");

        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), DemoContent.BinariesGroup);
        AssertKept(reopened, count, "after a restart");
    }

    /// <summary>Every article the server lists is in the group once, under the number the server has it at.</summary>
    private static void AssertNumbering(GroupData group, IReadOnlyList<DemoGroup> served, int expectedPosts, string when)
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
        Assert.True(problems.Count == 0 && posts.Length == expectedPosts,
            $"{when}: {posts.Length} posts (expected {expectedPosts}); {problems.Count} problems:{Environment.NewLine}"
            + string.Join(Environment.NewLine, problems.Take(12)));
    }

    /// <summary>The cache and the marks are as before the server changed.</summary>
    private static void AssertKept(GroupData group, int count, string when)
    {
        Assert.True(group.Count == count, $"{group.Count} posts {when}, {count} before.");
        var korean = E2e.File(group, DemoAssets.KoreanName);
        Assert.True(korean.HasFlag(PostFlags.Read), $"{DemoAssets.KoreanName} lost its read mark {when}.");
        var sunset = E2e.File(group, DemoOriginals.SunsetNames[0]);
        Assert.True(sunset.HasFlag(PostFlags.Deleted), $"{sunset.FileName} is no longer deleted {when}.");
        var random = E2e.File(group, DemoAssets.RandomName);
        Assert.True(random.PresentParts == random.TotalParts, $"{DemoAssets.RandomName} has {random.PresentParts} of {random.TotalParts} parts {when}.");
    }

    // ---- An interrupted "Get New" ------------------------------------------------------------------------------------

    [Fact]
    public async Task Cancelled_new_fetch_leaves_a_gap_that_the_probe_counts_across_a_restart_and_the_next_new_fetch_fills()
    {
        const string name = DemoContent.BulkGroup;
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer(bulkPosts: 3000);
        var paths = world.Paths();
        Action<AppSettings> smallChunks = s =>
        {
            s.HeaderChunkSize = 500;
            s.HeaderConnections = 1;
        };
        var (session, server) = world.StartDemoSession(demo, configure: smallChunks);
        var group = await session.OpenGroupAsync(server, name);
        var first = await session.ProbeGroupAsync(server, name);
        long total = first.ServerCount;
        Assert.True(total > 2_000, $"The bulk group has {total} articles.");
        Assert.Equal(first.ServerHigh - first.ServerLow + 1, total); // numbered without gaps
        Assert.Equal(total, first.NewSinceCached);

        // "Get New" is interrupted (Esc) once the first chunk is in.
        demo.Options.ResponseDelayMs = 100;
        using var cts = new CancellationTokenSource();
        var fetch = session.FetchHeadersAsync(group, HeaderFetchMode.New, 0, ct: cts.Token);
        await E2e.WaitForGroupAsync(group, () => group.Count > 0, "the first chunk of headers");
        cts.Cancel();
        var cancelled = await fetch;
        demo.Options.ResponseDelayMs = 0;
        Assert.True(cancelled.Cancelled, "The fetch was not cancelled.");
        ArticleRangeSet fetchedBefore;
        lock (group.SyncRoot) fetchedBefore = group.State.Fetched.Clone();
        long have = fetchedBefore.CountInRange(first.ServerLow, first.ServerHigh);
        Assert.InRange(have, 1, total - 1);
        long gap = total - have;
        Assert.Equal(gap, (await session.ProbeGroupAsync(server, name)).NewSinceCached);
        int postsBefore = group.Count;

        // After a restart the group tree's "+N" (from the stored state) and the probe still count the gap.
        await world.CloseSessionAsync(session);
        Assert.Equal(gap, GroupProbe.FromState(new GroupStateStore(paths).Load(server.Id, name)).NewSinceCached);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var nextServer = Assert.Single(restarted.Settings.Servers);
        var reopened = await restarted.OpenGroupAsync(nextServer, name);
        Assert.Equal(postsBefore, reopened.Count);
        Assert.Equal(gap, (await restarted.ProbeGroupAsync(nextServer, name)).NewSinceCached);

        // "Get New" fetches exactly the gap.
        int logStart = E2e.LogCount(demo);
        var filled = await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0);
        Assert.False(filled.Cancelled);
        Assert.Equal(gap, (long)filled.NewHeaders);
        foreach (var (low, high) in TestContent.XoverRanges(demo, logStart))
        {
            Assert.True(fetchedBefore.CountInRange(low, high) == 0, $"XOVER {low}-{high} asked again for headers fetched before the interruption.");
        }
        var after = await restarted.ProbeGroupAsync(nextServer, name);
        Assert.Equal(0, after.NewSinceCached);
        Assert.Equal(0, after.Uncached);

        // The same list as one uninterrupted fetch.
        var (fresh, freshServer) = world.StartDemoSession(demo, "fresh", smallChunks);
        var full = await E2eWorld.OpenAndFetchAsync(fresh, freshServer, name);
        Assert.Equal(Describe(full), Describe(reopened));

        // Articles posted later: "+N" counts them.
        for (int i = 1; i <= 3; i++)
        {
            demo.AddArticle(name, TestContent.Text(string.Create(CultureInfo.InvariantCulture, $"late{i}@journey.test"),
                string.Create(CultureInfo.InvariantCulture, $"Late post {i}"), date: DateTime.UtcNow));
        }
        Assert.Equal(3, (await restarted.ProbeGroupAsync(nextServer, name)).NewSinceCached);
    }

    /// <summary>The posts as "subject [present/total]" lines, sorted.</summary>
    private static List<string> Describe(GroupData group) =>
        group.GetPostsSnapshot().Select(p => $"{p.Subject} [{p.PresentParts}/{p.TotalParts}]").Order(StringComparer.Ordinal).ToList();
}
