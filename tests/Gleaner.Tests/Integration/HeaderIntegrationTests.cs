using System.Diagnostics;
using System.Globalization;
using Gleaner.Core.Binaries;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// End-to-end: a real AppSession against the in-process demo NNTP server with the real demo content, the way the app
/// runs in "--demo" mode — subscribing, probing, fetching headers, previewing, caching and charset settings.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class HeaderIntegrationTests
{
    private const string KoreanFileName = "한글 파일.txt";

    /// <summary>Posts of alt.binaries.gleaner.demo: 5 text posts, 4 sunsets, the UU text, 6 pack files, video, Korean file, random data.</summary>
    private const int BinariesGroupPosts = 19;

    [Fact]
    public async Task Binaries_group_lists_the_demo_pack_and_sunset_sets_with_their_parts_sizes_and_hangul_subject()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var content = DemoContent.CreateGroups(world.Now, 0).Single(g => g.Name == DemoContent.BinariesGroup);
        Assert.Contains(DemoContent.BinariesGroup, server.SubscribedGroups);

        var probe = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
        Assert.Equal(content.Articles[0].Number, probe.ServerLow);
        Assert.Equal(content.Articles[^1].Number, probe.ServerHigh);
        Assert.Equal(content.Articles.Count, probe.ServerCount);
        Assert.Equal(probe.ServerCount, probe.NewSinceCached);

        var group = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        Assert.Equal(0, group.Count);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        Assert.Equal(content.Articles.Count, result.NewHeaders);
        Assert.Equal(BinariesGroupPosts, group.Count);
        Assert.Equal(BinariesGroupPosts, group.UnreadCount);
        Assert.Equal((BinariesGroupPosts, BinariesGroupPosts), session.GetGroupCounts(server, DemoContent.BinariesGroup));

        // "Gleaner Demo Pack": the zip, its PAR2 index and four volumes, one set, every part listed.
        var pack = E2e.PackPosts(group);
        string[] packNames = [DemoOriginals.ZipName, .. DemoOriginals.Par2Names];
        Assert.Equal(packNames, pack.Select(p => p.FileName));
        Assert.Equal(6, packNames.Length);
        string? packKey = pack[0].SetKey;
        Assert.NotNull(packKey);
        for (int i = 0; i < pack.Count; i++)
        {
            var post = pack[i];
            string name = packNames[i];
            Assert.Equal(PostKind.Binary, post.Kind);
            Assert.Equal(packKey, post.SetKey);
            Assert.Equal(i + 1, post.FileIndex);
            Assert.Equal(6, post.FileCount);
            Assert.Equal(DemoOriginals.Parts(name), post.TotalParts);
            Assert.Equal(DemoOriginals.Parts(name), post.PresentParts);
            Assert.True(post.IsComplete, name);
            AssertPlausibleSize(post, DemoOriginals.Data(name).Length);
        }
        Assert.Equal(10, pack[0].TotalParts); // ~2.5 MB in 256 KiB articles
        string zipDetails = session.GetPostDetails(group, pack[0]);
        Assert.Contains("File: " + DemoOriginals.ZipName, zipDetails);
        Assert.Contains("Parts: 10 of 10 (complete)", zipDetails);
        Assert.Contains("Set: Gleaner Demo Pack (file 1 of 6)", zipDetails);

        // "Sunset Photos": four single-part pictures in their own set.
        var sunsets = group.GetPostsSnapshot().Where(p => p.FileName?.StartsWith("sunset-", StringComparison.Ordinal) == true)
            .OrderBy(p => p.FileIndex).ToList();
        Assert.Equal(DemoOriginals.SunsetNames, sunsets.Select(p => p.FileName));
        Assert.Equal(4, sunsets.Count);
        string? sunsetKey = sunsets[0].SetKey;
        Assert.NotNull(sunsetKey);
        Assert.NotEqual(packKey, sunsetKey);
        for (int i = 0; i < sunsets.Count; i++)
        {
            var post = sunsets[i];
            Assert.Equal(sunsetKey, post.SetKey);
            Assert.Equal(DemoBinariesGroup.SunsetPoster, post.From);
            Assert.Equal((i + 1, 4), (post.FileIndex, post.FileCount));
            Assert.Equal((1, 1), (post.PresentParts, post.TotalParts));
            AssertPlausibleSize(post, DemoOriginals.Data(post.FileName!).Length);
        }

        // The Hangul subject, poster and file name decode (raw UTF-8 in the overview).
        var korean = E2e.File(group, KoreanFileName);
        Assert.Equal("한글 이름 테스트 - \"" + KoreanFileName + "\" yEnc (1/1)", korean.Subject);
        Assert.Equal(DemoBinariesGroup.KoreanPoster, korean.From);
        Assert.True(E2e.HasHangul(korean.Subject));

        // The incomplete video and the other files.
        var video = E2e.File(group, "broken-video.mkv");
        Assert.Equal((15, 20), (video.PresentParts, video.TotalParts));
        Assert.False(video.IsComplete);
        Assert.Contains("Parts: 15 of 20 (missing 5: 4, 9, 13, 17, 20)", session.GetPostDetails(group, video));
        var random = E2e.File(group, "random-data.bin");
        Assert.Equal((32, 32), (random.PresentParts, random.TotalParts));
        AssertPlausibleSize(random, DemoOriginals.Data("random-data.bin").Length);
        Assert.Equal(PostKind.Binary, E2e.File(group, "old-school.txt").Kind);
        Assert.Equal(5, group.GetPostsSnapshot().Count(p => p.Kind == PostKind.Text));
    }

    [Fact]
    public async Task Previews_decode_the_sunset_images_and_the_korean_text_posts()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);
        var binaries = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);

        foreach (string name in DemoOriginals.SunsetNames)
        {
            var post = E2e.File(binaries, name);
            Assert.False(post.IsRead);
            var content = await session.GetArticleAsync(binaries, post);
            Assert.Null(content.Article);
            Assert.Null(content.Info);
            Assert.Equal(name, content.BinaryFileName);
            Assert.True(content.IsImage);
            byte[] image = Assert.IsType<byte[]>(content.BinaryData);
            Assert.True(image.Length > 54 && image[0] == (byte)'B' && image[1] == (byte)'M', $"{name} has no BMP signature.");
            Assert.True(image.AsSpan().SequenceEqual(DemoOriginals.Data(name)), $"The preview of {name} differs from the posted picture.");
            Assert.True(post.IsRead);
        }

        // A yEnc file with a Hangul name previews under its decoded name.
        var koreanFile = await session.GetArticleAsync(binaries, E2e.File(binaries, KoreanFileName));
        Assert.Equal(KoreanFileName, koreanFile.BinaryFileName);
        Assert.True(Assert.IsType<byte[]>(koreanFile.BinaryData).AsSpan().SequenceEqual(DemoOriginals.Data(KoreanFileName)));

        var text = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.TextGroup);
        var utf8 = E2e.Subject(text, DemoTextGroup.KoreanSubject);
        Assert.Equal("김민준 <minjun@example.invalid>", utf8.From);
        var utf8Article = Assert.IsType<ParsedArticle>((await session.GetArticleAsync(text, utf8)).Article);
        Assert.Equal(DemoTextGroup.KoreanSubject, utf8Article.Subject);
        Assert.Equal(string.Join("\r\n", DemoTextGroup.KoreanLines).TrimEnd(), utf8Article.BodyText);

        var reply = E2e.Subject(text, "Re: " + DemoTextGroup.KoreanSubject);
        var replyArticle = Assert.IsType<ParsedArticle>((await session.GetArticleAsync(text, reply)).Article);
        Assert.Contains("네, 제목과 본문 모두 잘 보입니다. 감사합니다!", replyArticle.BodyText);

        var eucKr = E2e.Subject(text, DemoTextGroup.EucKrSubject);
        Assert.True(E2e.HasHangul(eucKr.Subject));
        var eucKrArticle = Assert.IsType<ParsedArticle>((await session.GetArticleAsync(text, eucKr)).Article);
        Assert.Equal(DemoTextGroup.EucKrSubject, eucKrArticle.Subject);
        Assert.Equal(string.Join("\r\n", DemoTextGroup.EucKrLines).TrimEnd(), eucKrArticle.BodyText);

        // The MIME post carries its picture as an attachment.
        var mime = Assert.IsType<ParsedArticle>((await session.GetArticleAsync(text, E2e.Subject(text, DemoTextGroup.MimeSubject))).Article);
        var attachment = Assert.Single(mime.Attachments);
        Assert.Equal(DemoTextGroup.AttachmentName, attachment.FileName);
        Assert.True(attachment.Data.Length > 54 && attachment.Data[0] == (byte)'B' && attachment.Data[1] == (byte)'M');

        // Every previewed post is marked read.
        Assert.True(utf8.IsRead && reply.IsRead && eucKr.IsRead && E2e.Subject(text, DemoTextGroup.MimeSubject).IsRead);
        Assert.Equal(text.Count - 4, text.UnreadCount);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Bulk_group_of_5000_posts_is_fetched_in_parallel_chunks_quickly_and_completely()
    {
        const int bulkPosts = 5000;
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer(bulkPosts);
        var (session, server) = world.StartDemoSession(demo, configure: s =>
        {
            // Real groups are fetched in many chunks: make this one take several, on parallel connections.
            s.HeaderChunkSize = 1000;
            s.HeaderConnections = 4;
        });
        var content = DemoContent.CreateGroups(world.Now, bulkPosts).Single(g => g.Name == DemoContent.BulkGroup);

        var group = await session.OpenGroupAsync(server, DemoContent.BulkGroup);
        var probe = await session.ProbeGroupAsync(server, DemoContent.BulkGroup);
        Assert.Equal(content.Articles.Count, probe.NewSinceCached);
        int logStart = E2e.LogCount(demo);
        var watch = Stopwatch.StartNew();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        watch.Stop();

        Assert.False(result.Cancelled);
        Assert.Equal(content.Articles.Count, result.NewHeaders);
        Assert.True(watch.Elapsed < TestTiming.Limit(30_000), $"Fetching {content.Articles.Count:N0} headers took {watch.Elapsed}.");
        int xovers = demo.GetCommandLog().Skip(logStart).Count(l => l.StartsWith("XOVER ", StringComparison.OrdinalIgnoreCase));
        Assert.True(xovers >= content.Articles.Count / 1000, $"Only {xovers} XOVER commands.");
        Assert.True(demo.PeakConnections >= 2, "The chunks were not fetched in parallel.");

        Assert.Equal(bulkPosts, group.Count);
        Assert.Equal(bulkPosts, group.UnreadCount);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(DemoBulkGroup.PosterCount, posts.Select(p => p.From).Distinct(StringComparer.Ordinal).Count());

        // Chunks applied newest first and in parallel give the same posts (files, parts, articles) as one pass over the
        // whole overview. (Which part's subject a post shows is checked separately.)
        var onePass = OnePass(world.Now, bulkPosts);
        AssertSamePosts(Signatures(onePass), Signatures(group));

        // Reloading the cache gives the same posts again.
        session.CloseGroup(group);
        watch.Restart();
        var reopened = await session.OpenGroupAsync(server, DemoContent.BulkGroup);
        watch.Stop();
        Assert.Equal(bulkPosts, reopened.Count);
        Assert.True(watch.Elapsed < TestTiming.Limit(15_000), $"Loading {bulkPosts:N0} cached posts took {watch.Elapsed}.");
        AssertSamePosts(Signatures(onePass), Signatures(reopened));
    }

    [Fact]
    public async Task Multipart_post_subjects_do_not_depend_on_the_order_header_chunks_arrive_in()
    {
        const int bulkPosts = 5000;
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer(bulkPosts);
        var (session, server) = world.StartDemoSession(demo, configure: s =>
        {
            s.HeaderChunkSize = 1000; // chunk boundaries fall inside multipart posts
            s.HeaderConnections = 1;  // newest chunk first, one after another (deterministic)
        });
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BulkGroup);
        Assert.Equal(bulkPosts, group.Count);

        // One pass in article order meets every post's part 1 first; a post must show that subject however its headers
        // came in (the list, Copy Subject, NZB export and filter rules all use it).
        var expected = OnePass(world.Now, bulkPosts).ToDictionary(p => p.Segments[0].MessageId, p => p.Subject, StringComparer.Ordinal);
        List<string> differing;
        lock (group.SyncRoot)
        {
            differing = group.GetPostsSnapshot().Where(p => expected[p.Segments[0].MessageId] != p.Subject)
                .Select(p => $"\"{p.Subject}\" instead of \"{expected[p.Segments[0].MessageId]}\" ({p.PresentParts}/{p.TotalParts} parts)")
                .ToList();
        }
        Assert.True(differing.Count == 0, $"{differing.Count} of {bulkPosts} posts show the subject of a later part, e.g. "
                                          + string.Join(" | ", differing.Take(3)));
    }

    [Fact]
    public async Task Header_cache_reloads_the_same_posts_and_read_marks_without_the_server()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(demo);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(BinariesGroupPosts, posts.Length);

        var read = posts.Where(p => p.FileName?.StartsWith("sunset-", StringComparison.Ordinal) == true || p.FileName == KoreanFileName
                                    || p.Subject.StartsWith("REQ:", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, read.Count);
        session.MarkRead(group, read, read: true);
        Assert.Equal(BinariesGroupPosts - read.Count, group.UnreadCount);
        var expected = Full(group);

        // Same session: close and open again (from the cache).
        session.CloseGroup(group);
        var again = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        Assert.NotSame(group, again);
        Assert.Equal(expected, Full(again));
        Assert.Equal(BinariesGroupPosts - read.Count, again.UnreadCount);

        // A new session after the server is gone: everything comes from the cache, read marks included.
        await world.CloseSessionAsync(session);
        await demo.StopAsync();
        var offline = world.OpenSession(paths);
        offline.Start();
        var offlineServer = Assert.Single(offline.Settings.Servers);
        Assert.Equal(server.Id, offlineServer.Id);
        Assert.Equal((BinariesGroupPosts, BinariesGroupPosts - read.Count), offline.GetGroupCounts(offlineServer, DemoContent.BinariesGroup));
        var cached = await offline.OpenGroupAsync(offlineServer, DemoContent.BinariesGroup);
        Assert.Equal(expected, Full(cached));
        Assert.Equal(BinariesGroupPosts - read.Count, cached.UnreadCount);
        Assert.Contains("Status: read", offline.GetPostDetails(cached, E2e.File(cached, KoreanFileName)));
        Assert.Contains("Status: unread", offline.GetPostDetails(cached, E2e.File(cached, "random-data.bin")));

        // Marking unread offline persists as well.
        offline.MarkRead(cached, [E2e.File(cached, KoreanFileName)], read: false);
        offline.CloseGroup(cached);
        var last = await offline.OpenGroupAsync(offlineServer, DemoContent.BinariesGroup);
        Assert.False(E2e.File(last, KoreanFileName).IsRead);
        Assert.True(E2e.File(last, "sunset-01.bmp").IsRead);
        Assert.Equal(BinariesGroupPosts - read.Count + 1, last.UnreadCount);
    }

    [Fact]
    public async Task Korean_subjects_decode_with_an_empty_and_an_euc_kr_fallback_charset()
    {
        await using var world = new E2eWorld();
        var demo = world.StartDemoServer();
        var (session, server) = world.StartDemoSession(demo);

        foreach (string charset in new[] { "euc-kr", "" })
        {
            session.Settings.FallbackCharset = charset;
            session.ApplySettings();
            if (charset.Length > 0) Assert.Equal(949, HeaderDecoder.FallbackEncoding.CodePage);

            // Fetched afresh under this setting.
            var text = await session.OpenGroupAsync(server, DemoContent.TextGroup);
            session.PurgeGroup(text);
            Assert.False((await session.FetchHeadersAsync(text, HeaderFetchMode.New, 0)).Cancelled);
            Assert.Equal(DemoTextGroup.KoreanSubject, E2e.Subject(text, DemoTextGroup.KoreanSubject).Subject);
            Assert.Equal("김민준 <minjun@example.invalid>", E2e.Subject(text, DemoTextGroup.KoreanSubject).From);
            Assert.Equal("Re: " + DemoTextGroup.KoreanSubject, E2e.Subject(text, "Re: " + DemoTextGroup.KoreanSubject).Subject);
            Assert.True(E2e.HasHangul(E2e.Subject(text, DemoTextGroup.EucKrSubject).Subject));
            Assert.Equal(DemoTextGroup.QpSubject, E2e.Subject(text, DemoTextGroup.QpSubject).Subject);
            var eucKr = Assert.IsType<ParsedArticle>((await session.GetArticleAsync(text, E2e.Subject(text, DemoTextGroup.EucKrSubject))).Article);
            Assert.Equal(string.Join("\r\n", DemoTextGroup.EucKrLines).TrimEnd(), eucKr.BodyText);
            var utf8 = Assert.IsType<ParsedArticle>((await session.GetArticleAsync(text, E2e.Subject(text, DemoTextGroup.KoreanSubject))).Article);
            Assert.Equal(string.Join("\r\n", DemoTextGroup.KoreanLines).TrimEnd(), utf8.BodyText);

            // Raw UTF-8 subjects (no encoded-words) still decode as UTF-8 first.
            var binaries = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
            session.PurgeGroup(binaries);
            Assert.False((await session.FetchHeadersAsync(binaries, HeaderFetchMode.New, 0)).Cancelled);
            var korean = E2e.File(binaries, KoreanFileName);
            Assert.Equal(DemoBinariesGroup.KoreanPoster, korean.From);
            Assert.StartsWith("한글 이름 테스트 - ", korean.Subject, StringComparison.Ordinal);

            // ... and from the cache after reopening.
            session.CloseGroup(text);
            var reopened = await session.OpenGroupAsync(server, DemoContent.TextGroup);
            Assert.Equal(DemoTextGroup.EucKrSubject, E2e.Subject(reopened, DemoTextGroup.EucKrSubject).Subject);
            session.CloseGroup(reopened);
            session.CloseGroup(binaries);
        }
    }

    /// <summary>The overview counts whole articles (headers + yEnc body): a little more than the decoded size.</summary>
    private static void AssertPlausibleSize(PostItem post, long decodedSize)
    {
        long low = decodedSize;
        long high = (long)(decodedSize * 1.06) + (2048L * Math.Max(1, post.PresentParts));
        Assert.True(post.TotalBytes >= low && post.TotalBytes <= high,
            $"{post.FileName}: {post.TotalBytes:N0} bytes listed for {decodedSize:N0} decoded bytes.");
    }

    private static List<string> Signatures(GroupData group)
    {
        lock (group.SyncRoot) return Signatures(group.GetPostsSnapshot());
    }

    /// <summary>The posts of one pass over the bulk group's whole overview, in article order.</summary>
    private static IReadOnlyList<PostItem> OnePass(DateTime now, int bulkPosts)
    {
        var content = DemoContent.CreateGroups(now, bulkPosts).Single(g => g.Name == DemoContent.BulkGroup);
        var collector = new BinaryCollector();
        collector.AddRange(content.Articles.Select(a => new ArticleHeader
        {
            Number = a.Number,
            Subject = HeaderDecoder.DecodeEncodedWords(a.Subject),
            From = a.From,
            DateUtc = a.DateUtc,
            MessageId = a.MessageId,
            Bytes = a.Body.Length,
            Lines = 1,
        }));
        return collector.Items;
    }

    /// <summary>Compares two signature lists and names the first post that differs (xUnit truncates long strings).</summary>
    private static void AssertSamePosts(List<string> expected, List<string> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(expected[i], actual[i], StringComparison.Ordinal))
                Assert.Fail($"Post #{i} differs.{Environment.NewLine}Expected: {expected[i]}{Environment.NewLine}Actual:   {actual[i]}");
        }
    }

    /// <summary>What identifies a post in the list (not its subject), sorted (order-independent comparison).</summary>
    private static List<string> Signatures(IEnumerable<PostItem> posts) =>
        posts.Select(p => string.Create(CultureInfo.InvariantCulture,
                $"{p.From}|{p.FileName}|{p.Kind}|{p.PresentParts}/{p.TotalParts}|{p.FileIndex}/{p.FileCount}|{p.SetKey}|{string.Join(",", p.Segments.Select(s => s.MessageId))}"))
            .Order(StringComparer.Ordinal).ToList();

    /// <summary>Signatures plus the read state and set key.</summary>
    private static List<string> Full(GroupData group)
    {
        lock (group.SyncRoot)
        {
            return group.GetPostsSnapshot().Select(p => string.Create(CultureInfo.InvariantCulture,
                    $"{p.From}|{p.Subject}|{p.FileName}|{p.Kind}|{p.PresentParts}/{p.TotalParts}|{p.SetKey}|{p.DateUtc:O}|{p.IsRead}|{string.Join(",", p.Segments.Select(s => s.ArticleNumber + ":" + s.MessageId))}"))
                .Order(StringComparer.Ordinal).ToList();
        }
    }
}
