using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

[Collection(AppSessionCollection.Name)]
public sealed class AppSessionHeaderTests
{
    static AppSessionHeaderTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [Fact]
    public async Task OpenGroup_on_an_empty_cache_gives_an_empty_group_from_one_shared_load()
    {
        await using var env = new SessionTestEnv();
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        var reports = new List<HeaderProgress>();

        var first = session.OpenGroupAsync(server, "alt.empty", new SyncProgress<HeaderProgress>(p =>
        {
            lock (reports) reports.Add(p);
        }));
        var second = session.OpenGroupAsync(server, "ALT.EMPTY");
        var group = await first;

        Assert.Same(group, await second);
        Assert.Same(group, await session.OpenGroupAsync(server, "alt.empty"));
        Assert.Equal("alt.empty", group.Name);
        Assert.Same(server, group.Server);
        Assert.Equal(0, group.Count);
        Assert.Equal(0, group.UnreadCount);
        Assert.Empty(group.GetPostsSnapshot());
        Assert.True(group.State.Fetched.IsEmpty);
        lock (reports) Assert.NotEmpty(reports);
        Assert.Equal((0, 0), session.GetGroupCounts(server, "alt.empty"));

        session.CloseGroup(group);
        var reopened = await session.OpenGroupAsync(server, "alt.empty");
        Assert.NotSame(group, reopened);
    }

    [Fact]
    public async Task A_corrupt_cache_or_state_never_prevents_opening()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup("alt.test", 20));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(20, group.Count);
        session.CloseGroup(group);

        // Garbage instead of the header cache: the group opens empty and the headers can be fetched again.
        string cacheFile = env.Paths.GetHeaderFile(server.Id, "alt.test");
        File.WriteAllBytes(cacheFile, Bytes(5000, 7));
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(0, group.Count);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(20, result.NewHeaders);
        Assert.Equal(20, group.Count);
        session.CloseGroup(group);

        // Broken state file: the cached headers are still shown and nothing is added twice.
        File.WriteAllText(env.Paths.GetGroupStateFile(server.Id, "alt.test"), "{ this is not json");
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(20, group.Count);
        result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(0, result.NewHeaders);
        Assert.Equal(20, group.Count);
    }

    [Fact]
    public async Task The_result_of_a_fetch_says_one_new_header_in_the_singular()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup("alt.one", 1, "one"), TextGroup("alt.two", 2, "two"));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);

        foreach (var (name, count, text) in new[] { ("alt.one", 1, "1 new header"), ("alt.two", 2, "2 new headers") })
        {
            var group = await session.OpenGroupAsync(server, name);
            string? last = null;
            var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0, new SyncProgress<HeaderProgress>(p => last = p.Message));
            Assert.Equal(count, result.NewHeaders);
            Assert.Equal(text + ".", last);
            Assert.Contains(session.Log.GetRecent(), e => e.Message.StartsWith($"{name}: {text} in ", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// A server with one group holding one single-part post: listing the groups, exporting the post as an NZB, importing
    /// that NZB and opening the group again log their counts in the singular.
    /// </summary>
    [Fact]
    public async Task Log_lines_about_one_group_file_post_or_header_use_the_singular()
    {
        const string name = "alt.binaries.one";
        await using var env = new SessionTestEnv();
        var demo = new DemoGroup(name, "One post");
        demo.Articles.AddRange(Binary("one.bin", Bytes(3_000, 61), 1, "Poster <poster@example.com>", "one"));
        var nntp = env.StartServer(demo);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, nntp.Port);

        await session.DownloadGroupListAsync(server);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        string nzb = Path.Combine(env.Root, "one.nzb");
        session.ExportNzb(group, [FindFile(group, "one.bin")], nzb);
        session.ImportNzb(nzb);
        session.CloseGroup(group);
        await session.OpenGroupAsync(server, name);

        Assert.True(Logged(session, "Test server: 1 group listed."), LogText(session));
        Assert.True(Logged(session, $"Exported 1 file of {name} to "), LogText(session));
        Assert.True(Logged(session, "Imported \"one.nzb\": 1 file as \""), LogText(session));
        Assert.True(Logged(session, $"{name}: 1 post from 1 cached header in "), LogText(session));
        Assert.False(Logged(session, " 1 files") || Logged(session, " 1 posts") || Logged(session, " 1 groups")
                     || Logged(session, " 1 cached headers"), LogText(session));
    }

    [Fact]
    public async Task Fetch_New_takes_the_newest_DefaultHeaderCount_then_only_newer_and_Last_and_All_fill_the_gaps()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup("alt.test", 500));
        var session = env.CreateSession(s =>
        {
            s.DefaultHeaderCount = 100;
            s.HeaderChunkSize = 1000;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");

        var reports = new List<HeaderProgress>();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0, new SyncProgress<HeaderProgress>(p =>
        {
            lock (reports) reports.Add(p);
        }));
        Assert.Equal(new HeaderFetchResult(100, 1, 500, false), result);
        Assert.Equal(100, group.Count);
        Assert.Equal(100, group.UnreadCount);
        Assert.Equal("401-500", group.State.Fetched.ToString());
        Assert.Equal(new[] { (401L, 500L) }, XoverRanges(demo));
        lock (reports)
        {
            Assert.Equal(100, reports[^1].Done);
            Assert.Equal(100, reports[^1].Total);
            Assert.True(reports.Where(r => r.Total == 100).Select(r => r.Done).SequenceEqual(
                reports.Where(r => r.Total == 100).Select(r => r.Done).Order()));
        }
        Assert.Equal(500, group.State.ServerHigh);
        Assert.Equal(1, group.State.ServerLow);
        Assert.Equal(500, group.State.ServerCount);
        Assert.NotNull(group.State.LastCheckedUtc);

        for (int i = 501; i <= 520; i++) demo.AddArticle("alt.test", Text($"n{i}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture)));
        int mark = demo.GetCommandLog().Count;
        result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(new HeaderFetchResult(20, 1, 520, false), result);
        Assert.Equal(new[] { (501L, 520L) }, XoverRanges(demo, mark));
        Assert.Equal(120, group.Count);

        mark = demo.GetCommandLog().Count;
        result = await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 200);
        Assert.Equal(80, result.NewHeaders);
        Assert.Equal(new[] { (321L, 400L) }, XoverRanges(demo, mark));
        Assert.Equal(200, group.Count);
        Assert.Equal("321-520", group.State.Fetched.ToString());

        mark = demo.GetCommandLog().Count;
        result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(320, result.NewHeaders);
        Assert.Equal(new[] { (1L, 320L) }, XoverRanges(demo, mark));
        Assert.Equal(520, group.Count);
        Assert.Equal("1-520", group.State.Fetched.ToString());

        mark = demo.GetCommandLog().Count;
        result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(new HeaderFetchResult(0, 1, 520, false), result);
        Assert.Empty(XoverRanges(demo, mark));
        Assert.Equal(520, group.UnreadCount);
        Assert.Equal(520, group.GetPostsSnapshot().Select(p => p.Subject).Distinct().Count());
    }

    [Fact]
    public async Task Chunks_are_fetched_newest_first()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup("alt.test", 350));
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 100;
            s.HeaderConnections = 1;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");

        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        Assert.Equal(350, result.NewHeaders);
        Assert.Equal(new[] { (251L, 350L), (151L, 250L), (51L, 150L), (1L, 50L) }, XoverRanges(demo));
        Assert.Equal("1-350", group.State.Fetched.ToString());
    }

    [Fact]
    public async Task Chunks_are_fetched_in_parallel_within_the_connection_limits()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(new DemoServerOptions { ResponseDelayMs = 30 }, TextGroup("alt.test", 1000));
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 100;
            s.HeaderConnections = 4;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port, connections: 3);
        var group = await session.OpenGroupAsync(server, "alt.test");

        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        Assert.Equal(1000, result.NewHeaders);
        Assert.Equal(1000, group.Count);
        Assert.InRange(demo.PeakConnections, 2, 3);
        var ranges = XoverRanges(demo);
        Assert.Equal(10, ranges.Count);
        Assert.Equal(1000, ranges.Sum(r => r.High - r.Low + 1));
    }

    [Fact]
    public async Task Concurrent_fetches_of_one_group_are_serialized()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(new DemoServerOptions { ResponseDelayMs = 5 }, TextGroup("alt.test", 600));
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 100;
            s.HeaderConnections = 2;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");

        var results = await Task.WhenAll(
            session.FetchHeadersAsync(group, HeaderFetchMode.All, 0),
            session.FetchHeadersAsync(group, HeaderFetchMode.All, 0));

        Assert.Equal(600, results.Sum(r => r.NewHeaders));
        Assert.Equal(600, group.Count);
        Assert.Equal(600, XoverRanges(demo).Sum(r => r.High - r.Low + 1));
    }

    [Fact]
    public async Task A_cancelled_fetch_keeps_finished_chunks_and_the_next_fetch_does_not_fetch_them_again()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup("alt.test", 1000));
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 100;
            s.HeaderConnections = 1;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");

        var already = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0, null, new CancellationToken(canceled: true));
        Assert.True(already.Cancelled);
        Assert.Equal(0, group.Count);

        using var cts = new CancellationTokenSource();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0, new SyncProgress<HeaderProgress>(p =>
        {
            if (p.Done >= 300) cts.Cancel();
        }), cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(300, result.NewHeaders);
        Assert.Equal(300, group.Count);
        Assert.Equal("701-1000", group.State.Fetched.ToString());

        // What was fetched is on disk.
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(300, group.Count);
        Assert.Equal("701-1000", group.State.Fetched.ToString());

        int mark = demo.GetCommandLog().Count;
        result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.False(result.Cancelled);
        Assert.Equal(700, result.NewHeaders);
        Assert.Equal(1000, group.Count);
        var ranges = XoverRanges(demo, mark);
        Assert.Equal(7, ranges.Count);
        Assert.All(ranges, r => Assert.True(r.High <= 700, $"{r.Low}-{r.High} was fetched again"));
        Assert.Equal(700, ranges.Sum(r => r.High - r.Low + 1));
    }

    [Fact]
    public async Task Closing_the_group_cancels_its_fetch()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(new DemoServerOptions { ResponseDelayMs = 50 }, TextGroup("alt.test", 2000));
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 100;
            s.HeaderConnections = 1;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var fetch = session.FetchHeadersAsync(group, HeaderFetchMode.All, 0, new SyncProgress<HeaderProgress>(p =>
        {
            if (p.Done > 0) started.TrySetResult();
        }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        session.CloseGroup(group);
        var result = await fetch.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(result.Cancelled);
        Assert.True(group.IsClosed);
        var reopened = await session.OpenGroupAsync(server, "alt.test");
        Assert.True(reopened.Count < 2000);
        Assert.Equal(reopened.State.Fetched.Count, reopened.Count);
    }

    [Fact]
    public async Task A_raised_low_watermark_drops_expired_posts_and_read_marks()
    {
        await using var env = new SessionTestEnv();
        var original = env.StartServer(TextGroup("alt.test", 100));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, original.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(100, group.Count);
        session.MarkRead(group, [FindSubject(group, "Subject 10"), FindSubject(group, "Subject 80")], read: true);

        // The server expired 1..50 and received 101..120.
        var later = new DemoGroup("alt.test");
        for (int i = 51; i <= 120; i++)
        {
            later.Articles.Add(Text($"t{i}.alt.test@test", "Subject " + i.ToString(CultureInfo.InvariantCulture), number: i));
        }
        var moved = env.StartServer(later);
        await original.StopAsync();
        server.Port = moved.Port;

        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.Equal(new HeaderFetchResult(20, 51, 120, false), result);
        Assert.Equal(70, group.Count);
        Assert.All(group.GetPostsSnapshot(), p => Assert.True(p.FirstArticleNumber >= 51));
        Assert.Equal("51-120", group.State.Fetched.ToString());
        Assert.False(group.State.Read.Contains(10));
        Assert.True(group.State.Read.Contains(80));
        Assert.Equal(69, group.UnreadCount);

        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(70, group.Count);
        Assert.True(FindSubject(group, "Subject 80").IsRead);
        Assert.Equal(69, group.UnreadCount);
    }

    [Fact]
    public async Task Reopening_in_a_new_session_gives_identical_posts_and_read_marks()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.binaries.test");
        for (int i = 1; i <= 40; i++)
        {
            content.Articles.Add(Text($"t{i}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture),
                from: $"Poster {i % 3} <p{i % 3}@example.com>", date: BaseDate.AddMinutes(i)));
        }
        content.Articles.AddRange(Binary("file1.bin", Bytes(3000, 1), 3, "Poster A <a@example.com>", "f1"));
        content.Articles.AddRange(Binary("file2.bin", Bytes(2000, 2), 2, "Poster B <b@example.com>", "f2"));
        var demo = env.StartServer(content);
        var session = env.CreateSession(s => s.HeaderChunkSize = 7);
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.binaries.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(42, group.Count);
        var file1 = FindFile(group, "file1.bin");
        Assert.Equal(PostKind.Binary, file1.Kind);
        Assert.Equal(3, file1.Segments.Count);
        session.MarkRead(group, [file1, FindSubject(group, "Subject 5")], read: true);
        var before = Describe(group.GetPostsSnapshot());
        await env.CloseSessionAsync(session);

        var next = env.CreateSession();
        var reopened = await next.OpenGroupAsync(next.Settings.FindServer(server.Id)!, "alt.binaries.test");

        Assert.Equal(before, Describe(reopened.GetPostsSnapshot()));
        Assert.Equal(42, reopened.Count);
        Assert.Equal(40, reopened.UnreadCount);
    }

    [Fact]
    public async Task Encoded_words_in_subject_and_from_are_decoded()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.test");
        content.Articles.Add(Text("e1@test", "=?UTF-8?B?7ZWc6riA?= =?UTF-8?Q?caf=C3=A9?= test", "=?ISO-8859-1?Q?J=F6rg?= <j@example.com>"));
        var demo = env.StartServer(content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");

        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        var post = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal("한글café test", post.Subject);
        Assert.Equal("Jörg <j@example.com>", post.From);

        // The decoded text is what the cache keeps.
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal("한글café test", Assert.Single(group.GetPostsSnapshot()).Subject);
    }

    [Fact]
    public async Task Raw_8bit_subjects_are_decoded_with_the_fallback_charset()
    {
        await using var env = new SessionTestEnv();
        const string Subject = "한국어 제목입니다";
        var eucKr = CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        byte[] raw = eucKr.GetBytes(Subject);
        var server8 = new MutableOverviewServer("alt.korean",
            OverviewLine(1, raw, "poster@example.com", BaseDate, "k1@test"), "211 1 1 1 alt.korean");
        env.Track(server8);

        var session = env.CreateSession(s => s.FallbackCharset = "euc-kr");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, server8.Port);
        var group = await session.OpenGroupAsync(server, "alt.korean");
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(1, result.NewHeaders);
        Assert.Equal(Subject, Assert.Single(group.GetPostsSnapshot()).Subject);

        // The same bytes with another fallback charset give other text: the setting is what decides.
        session.PurgeGroup(group);
        session.Settings.FallbackCharset = "windows-1252";
        session.ApplySettings();
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        string other = Assert.Single(group.GetPostsSnapshot()).Subject;
        Assert.NotEqual(Subject, other);
        Assert.DoesNotContain('한', other);
    }

    [Fact]
    public async Task Article_numbers_at_the_64_bit_limit_work_and_an_endless_fetch_can_be_cancelled()
    {
        await using var env = new SessionTestEnv();
        const long Number = long.MaxValue - 1;
        var raw = new MutableOverviewServer("alt.huge",
            OverviewLine(Number, "Huge number"u8.ToArray(), "poster@example.com", BaseDate, "huge@test"),
            groupReply: string.Create(CultureInfo.InvariantCulture, $"211 3 1 {long.MaxValue} alt.huge"));
        env.Track(raw);
        var session = env.CreateSession(s =>
        {
            s.DefaultHeaderCount = 1000;
            s.HeaderChunkSize = 1000;
        });
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, "alt.huge");

        // "All" on an empty cache means about 9.2e15 chunks: it runs (newest first) until cancelled and keeps what it got.
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
        {
            var all = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0, ct: cts.Token);
            Assert.True(all.Cancelled);
            Assert.Equal(1, all.NewHeaders);
            Assert.Equal((1L, long.MaxValue), (all.ServerLow, all.ServerHigh));
        }
        Assert.True(raw.OverviewCommands > 1);
        var post = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal("Huge number", post.Subject);
        Assert.Equal(long.MaxValue, group.State.Fetched.Max);
        long fetchedMin = group.State.Fetched.Min;
        Assert.InRange(fetchedMin, 2, long.MaxValue - 1000);
        session.MarkRead(group, [post], read: true);
        Assert.True(group.State.Read.Contains(Number));

        // Nothing newer than long.MaxValue: no XOVER at all (the count of the server can still move from cancelled commands).
        string? last = null;
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0, new SyncProgress<HeaderProgress>(p => last = p.Message));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.NewHeaders);
        Assert.Equal("No new headers.", last);

        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, "alt.huge");
        Assert.True(Assert.Single(group.GetPostsSnapshot()).IsRead);
        Assert.Equal(fetchedMin, group.State.Fetched.Min);
        var probe = await session.ProbeGroupAsync(server, "alt.huge");
        Assert.Equal(0, probe.NewSinceCached);
        // Parallel chunks: a cancelled one can leave a hole above a finished one.
        long cached = group.State.Fetched.CountInRange(1, long.MaxValue);
        Assert.InRange(cached, 1000, long.MaxValue - fetchedMin + 1);
        Assert.Equal(long.MaxValue - cached, probe.Uncached);
    }

    [Fact]
    public async Task Read_marks_cover_every_part_of_multipart_posts()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.test");
        content.Articles.AddRange(Binary("multi.bin", Bytes(3000, 3), 3, "Poster <p@example.com>", "m"));
        for (int i = 4; i <= 6; i++) content.Articles.Add(Text($"t{i}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture)));
        var demo = env.StartServer(content);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(4, group.Count);
        Assert.Equal(4, group.UnreadCount);

        var multi = FindFile(group, "multi.bin");
        int version = group.Version;
        session.MarkRead(group, [multi], read: true);
        Assert.True(multi.IsRead);
        Assert.Equal(3, group.UnreadCount);
        Assert.True(group.Version > version);
        // Every part carries the mark: the post stays read when the server expires some of its parts.
        Assert.Equal("1-3", group.State.Read.ToString());

        // Unread removes the numbers of all parts.
        session.MarkRead(group, [multi], read: false);
        Assert.False(multi.IsRead);
        Assert.Equal(4, group.UnreadCount);
        Assert.True(group.State.Read.IsEmpty);

        // A mark on any part (a newsrc from elsewhere, an older version) makes the post read when it is loaded, and the
        // other parts get their marks then.
        lock (group.SyncRoot) group.State.Read.Add(2);
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.True(FindFile(group, "multi.bin").IsRead);
        Assert.Equal(3, group.UnreadCount);
        Assert.Equal("1-3", group.State.Read.ToString());

        session.MarkAllRead(group);
        Assert.Equal(0, group.UnreadCount);
        Assert.All(group.GetPostsSnapshot(), p => Assert.True(p.IsRead));
        Assert.Equal("1-6", group.State.Read.ToString());

        demo.AddArticle("alt.test", Text("t7@test", "Subject 7"));
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(5, group.Count);
        Assert.Equal(1, group.UnreadCount);
        Assert.False(FindSubject(group, "Subject 7").IsRead);
        session.CloseGroup(group);
        Assert.Equal((5, 1), session.GetGroupCounts(server, "alt.test"));
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(1, group.UnreadCount);
        Assert.Equal((5, 1), session.GetGroupCounts(server, "alt.test"));
    }

    [Fact]
    public async Task Filter_rules_hide_and_highlight_and_are_reapplied()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.test");
        content.Articles.Add(Text("s1@test", "Buy cheap SPAM now", "Spammer <s@example.com>"));
        content.Articles.Add(Text("f1@test", "Weekly news", "Good Friend <friend@example.com>"));
        content.Articles.Add(Text("o1@test", "Other topic", "Someone <someone@example.com>"));
        var demo = env.StartServer(content);
        var hide = new FilterRule { Field = FilterField.Subject, Pattern = "*spam*", Action = FilterAction.Hide };
        var highlight = new FilterRule { Field = FilterField.From, Pattern = "*friend*", Action = FilterAction.Highlight };
        var elsewhere = new FilterRule { GroupPattern = "alt.other", Field = FilterField.Subject, Pattern = "*", Action = FilterAction.Hide };
        var session = env.CreateSession(s => s.FilterRules.AddRange([hide, highlight, elsewhere]));
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        Assert.True(FindSubject(group, "Buy cheap SPAM now").HasFlag(PostFlags.Hidden));
        Assert.True(FindSubject(group, "Weekly news").HasFlag(PostFlags.Highlighted));
        var other = FindSubject(group, "Other topic");
        Assert.False(other.HasFlag(PostFlags.Hidden) || other.HasFlag(PostFlags.Highlighted));

        session.Settings.FilterRules.Remove(hide);
        session.ReapplyFilterRules(group);
        Assert.False(FindSubject(group, "Buy cheap SPAM now").HasFlag(PostFlags.Hidden));
        Assert.True(FindSubject(group, "Weekly news").HasFlag(PostFlags.Highlighted));

        session.Settings.FilterRules.Clear();
        session.ReapplyFilterRules(group);
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p.HasFlag(PostFlags.Hidden) || p.HasFlag(PostFlags.Highlighted));

        // Rules are applied when the group is loaded.
        session.Settings.FilterRules.Add(hide);
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.True(FindSubject(group, "Buy cheap SPAM now").HasFlag(PostFlags.Hidden));
    }

    [Fact]
    public async Task Expired_posts_are_dropped_on_open_and_the_cache_is_compacted()
    {
        await using var env = new SessionTestEnv();
        var now = DateTime.UtcNow;
        var demo = env.StartServer(TextGroup("alt.test", 100, date: i => i <= 50 ? now.AddDays(-30).AddMinutes(i) : now.AddDays(-1).AddMinutes(i)));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(100, group.Count);
        session.CloseGroup(group);
        string cacheFile = env.Paths.GetHeaderFile(server.Id, "alt.test");
        long fullSize = new FileInfo(cacheFile).Length;

        session.Settings.HeaderExpireDays = 10;
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(50, group.Count);
        Assert.All(group.GetPostsSnapshot(), p => Assert.True(p.DateUtc > now.AddDays(-10)));
        Assert.True(new FileInfo(cacheFile).Length < fullSize);

        // The expired range stays fetched: nothing is fetched again.
        int mark = demo.GetCommandLog().Count;
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(0, result.NewHeaders);
        Assert.Empty(XoverRanges(demo, mark));

        session.CloseGroup(group);
        session.Settings.HeaderExpireDays = 0;
        group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(50, group.Count);
    }

    [Fact]
    public async Task Probe_reports_new_and_uncached_articles_and_updates_the_state()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup("alt.test", 100));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);

        var probe = await session.ProbeGroupAsync(server, "alt.test");
        Assert.Equal(new GroupProbe(1, 100, 100, 100, 100), probe);
        Assert.True(File.Exists(env.Paths.GetGroupStateFile(server.Id, "alt.test")));

        var group = await session.OpenGroupAsync(server, "alt.test");
        Assert.Equal(100, group.State.ServerHigh);
        await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 30);
        Assert.Equal(new GroupProbe(1, 100, 100, 0, 70), await session.ProbeGroupAsync(server, "alt.test"));

        for (int i = 101; i <= 110; i++) demo.AddArticle("alt.test", Text($"n{i}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(new GroupProbe(1, 110, 110, 10, 80), await session.ProbeGroupAsync(server, "alt.test"));
        Assert.Equal(110, group.State.ServerHigh);

        await Assert.ThrowsAsync<NntpNoSuchGroupException>(() => session.ProbeGroupAsync(server, "alt.missing"));
    }

    [Fact]
    public async Task Purge_deletes_cached_headers_and_marks()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup("alt.test", 50));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, "alt.test");
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.MarkAllRead(group);
        Assert.Equal(0, group.UnreadCount);
        Assert.True(File.Exists(env.Paths.GetHeaderFile(server.Id, "alt.test")));
        int version = group.Version;

        session.PurgeGroup(group);

        Assert.Equal(0, group.Count);
        Assert.Equal(0, group.UnreadCount);
        Assert.Empty(group.GetPostsSnapshot());
        Assert.True(group.State.Fetched.IsEmpty);
        Assert.True(group.State.Read.IsEmpty);
        Assert.True(group.Version > version);
        Assert.False(File.Exists(env.Paths.GetHeaderFile(server.Id, "alt.test")));

        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        Assert.Equal(50, result.NewHeaders);
        Assert.Equal(50, group.UnreadCount);
    }

    private static bool Logged(AppSession session, string text) =>
        session.Log.GetRecent().Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    private static string LogText(AppSession session) => "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));

    private static List<string> Describe(IEnumerable<PostItem> posts) =>
        posts.Select(p => string.Join("|", p.Kind, p.Subject, p.From, p.DateUtc.Ticks.ToString(CultureInfo.InvariantCulture), p.FileName,
                p.SetKey, p.FileIndex, p.FileCount, p.TotalParts, p.TotalBytes, p.Lines, p.Flags,
                string.Join(",", p.Segments.Select(s => $"{s.Part}:{s.ArticleNumber}:{s.MessageId}:{s.Bytes}"))))
            .Order(StringComparer.Ordinal)
            .ToList();
}
