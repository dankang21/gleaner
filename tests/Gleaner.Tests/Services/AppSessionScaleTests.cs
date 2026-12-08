using System.Diagnostics;
using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Xunit.Abstractions;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

[Collection(AppSessionCollection.Name)]
public sealed class AppSessionScaleTests
{
    private const string GroupName = "alt.binaries.big";
    private const string Poster = "Poster A <a@example.com>";
    private const int Files = 40_000;
    private const int PartsPerFile = 5;
    private const int Headers = Files * PartsPerFile;

    private readonly ITestOutputHelper _output;

    public AppSessionScaleTests(ITestOutputHelper output) => _output = output;

    /// <summary>40,000 files of 5 parts in sets of 50 by 97 posters; parts of neighbouring files are interleaved.</summary>
    private static DemoGroup BigGroup()
    {
        var group = new DemoGroup(GroupName);
        group.Articles.Capacity = Headers;
        byte[] body = Encoding.ASCII.GetBytes("=ybegin part=1 total=5 line=128 size=10 name=x.rar\r\n=ypart begin=1 end=2\r\nab\r\n=yend size=2 part=1\r\n");
        for (int block = 0; block < Files; block += 4)
        {
            for (int p = 1; p <= PartsPerFile; p++)
            {
                for (int f = block; f < Math.Min(block + 4, Files); f++)
                {
                    int poster = f % 97;
                    group.Articles.Add(new DemoArticle
                    {
                        MessageId = $"f{f}.p{p}@big.test",
                        Subject = $"Set {f / 50} [{f % 50 + 1}/50] - \"file{f:D6}.rar\" yEnc ({p}/{PartsPerFile})",
                        From = $"Poster {poster} <p{poster}@example.com>",
                        DateUtc = BaseDate.AddSeconds(f),
                        Body = body,
                    });
                }
            }
        }
        return group;
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Two_hundred_thousand_headers_are_fetched_and_reloaded_in_reasonable_time()
    {
        await using var env = new SessionTestEnv();
        var watch = Stopwatch.StartNew();
        var demo = env.StartServer(BigGroup());
        _output.WriteLine($"Demo server with {Headers:N0} articles: {watch.ElapsedMilliseconds:N0} ms");

        var session = env.CreateSession(s =>
        {
            s.DefaultHeaderCount = Headers;
            s.HeaderChunkSize = 20_000;
            s.HeaderConnections = 4;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port, connections: 4);
        var group = await session.OpenGroupAsync(server, GroupName);
        var reports = 0;

        watch.Restart();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0,
            new SyncProgress<HeaderProgress>(_ => Interlocked.Increment(ref reports)));
        long fetchMs = watch.ElapsedMilliseconds;
        _output.WriteLine($"Fetch of {Headers:N0} headers: {fetchMs:N0} ms ({demo.PeakConnections} connections, {reports} progress reports)");

        Assert.False(result.Cancelled);
        Assert.Equal(Headers, result.NewHeaders);
        Assert.Equal((1L, (long)Headers), (result.ServerLow, result.ServerHigh));
        Assert.Equal(Files, group.Count);
        Assert.Equal(Files, group.UnreadCount);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(Files, posts.Length);
        Assert.All(posts, p =>
        {
            Assert.Equal(PostKind.Binary, p.Kind);
            Assert.Equal(PartsPerFile, p.Segments.Count);
            Assert.Equal(PartsPerFile, p.TotalParts);
            Assert.Equal(50, p.FileCount);
        });
        Assert.Equal(Headers / 20_000, XoverRanges(demo).Count);
        Assert.InRange(demo.PeakConnections, 1, 4);
        Assert.True(reports > 0);

        watch.Restart();
        var again = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        _output.WriteLine($"Fetch with nothing new: {watch.ElapsedMilliseconds:N0} ms");
        Assert.Equal(0, again.NewHeaders);
        Assert.Equal(Headers / 20_000, XoverRanges(demo).Count);

        watch.Restart();
        session.MarkRead(group, posts.Where((_, i) => i % 4 == 0), read: true);
        _output.WriteLine($"Marking {Files / 4:N0} posts read: {watch.ElapsedMilliseconds:N0} ms");
        Assert.Equal(Files - Files / 4, group.UnreadCount);
        var expected = Snapshot(posts);

        watch.Restart();
        session.CloseGroup(group);
        _output.WriteLine($"Close (saves the state): {watch.ElapsedMilliseconds:N0} ms");

        watch.Restart();
        var reopened = await session.OpenGroupAsync(server, GroupName);
        long reopenMs = watch.ElapsedMilliseconds;
        _output.WriteLine($"Reopen from the cache: {reopenMs:N0} ms");
        Assert.Equal(Files, reopened.Count);
        Assert.Equal(Files - Files / 4, reopened.UnreadCount);
        Assert.Equal(expected, Snapshot(reopened.GetPostsSnapshot()));

        // A cold start in a new session loads the same posts and read marks.
        await env.CloseSessionAsync(session);
        var cold = env.CreateSession();
        var coldServer = cold.Settings.FindServer(server.Id)!;
        Assert.Equal((Files, Files - Files / 4), cold.GetGroupCounts(coldServer, GroupName));
        watch.Restart();
        var loaded = await cold.OpenGroupAsync(coldServer, GroupName);
        long coldMs = watch.ElapsedMilliseconds;
        _output.WriteLine($"Open in a new session: {coldMs:N0} ms");
        Assert.Equal(Files, loaded.Count);
        Assert.Equal(Files - Files / 4, loaded.UnreadCount);
        Assert.Equal(expected, Snapshot(loaded.GetPostsSnapshot()));

        watch.Restart();
        cold.MarkAllRead(loaded);
        _output.WriteLine($"Mark all read: {watch.ElapsedMilliseconds:N0} ms");
        Assert.Equal(0, loaded.UnreadCount);

        // Generous limits: these guard against quadratic behaviour, not against a slow machine.
        Assert.True(fetchMs < TestTiming.Ms(60_000), $"Fetching took {fetchMs:N0} ms.");
        Assert.True(reopenMs < TestTiming.Ms(20_000), $"Reopening took {reopenMs:N0} ms.");
        Assert.True(coldMs < TestTiming.Ms(20_000), $"Loading in a new session took {coldMs:N0} ms.");
    }

    /// <summary>Writes <paramref name="posts"/> two-part yEnc posts (articles 2k-1, 2k; newer posts have higher numbers).</summary>
    private static void WriteTwoPartPosts(SessionTestEnv env, ServerConfig server, string group, int posts)
    {
        var headers = new List<ArticleHeader>(posts * 2);
        for (int k = 0; k < posts; k++)
        {
            for (int p = 1; p <= 2; p++)
            {
                headers.Add(new ArticleHeader
                {
                    Number = 2L * k + p,
                    Subject = string.Create(CultureInfo.InvariantCulture, $"\"img{k:D6}.jpg\" yEnc ({p}/2)"),
                    From = Poster,
                    DateUtc = BaseDate.AddSeconds(k),
                    MessageId = string.Create(CultureInfo.InvariantCulture, $"img{k}.p{p}@sample.test"),
                    Bytes = 50_000,
                    Lines = 390,
                });
            }
        }
        new HeaderCache(env.Paths).Append(server.Id, group, headers);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Marking_a_large_selection_read_newest_first_is_not_quadratic()
    {
        const string name = "alt.binaries.pictures";
        const int Posts = 200_000; // 400,000 headers ("groups can have millions of headers")
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteTwoPartPosts(env, server, name, Posts);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(Posts, group.Count);

        // Ctrl+A, R in the post list: the selection in display order, newest first (the default sort).
        var selection = group.GetPostsSnapshot().OrderByDescending(p => p.DateUtc).ToArray();
        var watch = Stopwatch.StartNew();
        session.MarkRead(group, selection, read: true);
        watch.Stop();
        _output.WriteLine($"MarkRead(read) of {Posts:N0} posts, newest first: {watch.ElapsedMilliseconds:N0} ms");

        Assert.Equal(0, group.UnreadCount);
        Assert.True(watch.ElapsedMilliseconds < TestTiming.Ms(1_500),
            $"MarkRead(read) of {Posts:N0} posts newest-first took {watch.ElapsedMilliseconds:N0} ms (UI thread, under SyncRoot)");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Marking_a_large_selection_unread_oldest_first_is_not_quadratic()
    {
        const string name = "alt.binaries.pictures";
        const int Posts = 60_000;
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        WriteTwoPartPosts(env, server, name, Posts);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(Posts, group.Count);
        var oldestFirst = group.GetPostsSnapshot().OrderBy(p => p.DateUtc).ToArray();
        session.MarkRead(group, oldestFirst, read: true);
        Assert.Equal(0, group.UnreadCount);

        // Ctrl+A, U with the list sorted oldest first (or by file name).
        var watch = Stopwatch.StartNew();
        session.MarkRead(group, oldestFirst, read: false);
        watch.Stop();
        _output.WriteLine($"MarkRead(unread) of {Posts:N0} posts, oldest first: {watch.ElapsedMilliseconds:N0} ms");

        Assert.Equal(Posts, group.UnreadCount);
        Assert.True(watch.ElapsedMilliseconds < TestTiming.Ms(1_000),
            $"MarkRead(unread) of {Posts:N0} posts oldest-first took {watch.ElapsedMilliseconds:N0} ms (UI thread, under SyncRoot)");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Queueing_thousands_of_sets_at_once_is_not_quadratic()
    {
        const string name = "alt.binaries.sets";
        const int Sets = 6_000;
        await using var env = new SessionTestEnv();
        var session = env.CreateSession(s => s.AutoAddPar2ForSets = true);
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        var headers = new List<ArticleHeader>(Sets * 2);
        for (int s = 0; s < Sets; s++)
        {
            for (int f = 1; f <= 2; f++)
            {
                headers.Add(new ArticleHeader
                {
                    Number = headers.Count + 1,
                    Subject = string.Create(CultureInfo.InvariantCulture, $"Release {s:D5} [{f}/2] - \"rel{s:D5}.part{f}.rar\" yEnc (1/1)"),
                    From = Poster,
                    DateUtc = BaseDate.AddSeconds(s),
                    MessageId = string.Create(CultureInfo.InvariantCulture, $"rel{s}.f{f}@sample.test"),
                    Bytes = 4_000,
                    Lines = 30,
                });
            }
        }
        new HeaderCache(env.Paths).Append(server.Id, name, headers);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(Sets * 2, group.Count);
        var posts = group.GetPostsSnapshot();
        Assert.All(posts, p => Assert.Equal(2, p.FileCount));

        var watch = Stopwatch.StartNew();
        var jobs = session.QueueDownload(group, posts);
        watch.Stop();
        _output.WriteLine($"QueueDownload of {Sets:N0} two-file sets: {watch.ElapsedMilliseconds:N0} ms");

        Assert.Equal(Sets, jobs.Count);
        Assert.True(watch.ElapsedMilliseconds < TestTiming.Ms(2_000),
            $"QueueDownload of {Sets:N0} sets took {watch.ElapsedMilliseconds:N0} ms (UI thread, under the queue lock)");
    }

    private static List<string> Snapshot(IEnumerable<PostItem> posts) =>
        posts.Select(p => string.Join("|", p.Subject, p.From, p.DateUtc.Ticks, p.FileName, p.SetKey, p.FileIndex, p.FileCount, p.TotalBytes,
                p.IsRead, string.Join(",", p.Segments.Select(s => $"{s.Part}:{s.ArticleNumber}:{s.MessageId}:{s.Bytes}"))))
            .Order(StringComparer.Ordinal)
            .ToList();
}
