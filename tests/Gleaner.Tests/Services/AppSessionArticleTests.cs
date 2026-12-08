using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

[Collection(AppSessionCollection.Name)]
public sealed class AppSessionArticleTests
{
    private const string Poster = "Poster <poster@example.com>";

    private static async Task<(AppSession Session, ServerConfig Server, GroupData Group)> OpenAsync(SessionTestEnv env, DemoNntpServer demo,
        string group = "alt.test")
    {
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var data = await session.OpenGroupAsync(server, group);
        await session.FetchHeadersAsync(data, HeaderFetchMode.All, 0);
        return (session, server, data);
    }

    [Fact]
    public async Task Text_article_is_parsed_and_marked_read()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.test");
        var article = Text("qp1@test", "Quoted printable", body: "Caf=C3=A9 au lait =E2=82=AC 5=\r\nsoft break\r\nSecond line");
        article.ExtraHeaders["MIME-Version"] = "1.0";
        article.ExtraHeaders["Content-Type"] = "text/plain; charset=utf-8";
        article.ExtraHeaders["Content-Transfer-Encoding"] = "quoted-printable";
        content.Articles.Add(article);
        var demo = env.StartServer(content);
        var (session, _, group) = await OpenAsync(env, demo);
        var post = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal(PostKind.Text, post.Kind);
        Assert.False(post.IsRead);

        var result = await session.GetArticleAsync(group, post);

        var parsed = Assert.IsType<Gleaner.Core.Decoding.ParsedArticle>(result.Article);
        Assert.Equal("Quoted printable", parsed.Subject);
        Assert.Contains("Café au lait € 5soft break", parsed.BodyText, StringComparison.Ordinal);
        Assert.Contains("Second line", parsed.BodyText, StringComparison.Ordinal);
        Assert.Null(result.BinaryData);
        Assert.True(post.IsRead);
        Assert.Equal(0, group.UnreadCount);
        Assert.Contains("ARTICLE <qp1@test>", demo.GetCommandLog());
    }

    [Fact]
    public async Task Single_part_binary_is_decoded_for_the_image_preview()
    {
        await using var env = new SessionTestEnv();
        byte[] image = Bytes(5000, 21);
        var content = new DemoGroup("alt.test");
        content.Articles.AddRange(Binary("picture.png", image, 1, Poster, "img"));
        var demo = env.StartServer(content);
        var (session, _, group) = await OpenAsync(env, demo);
        var post = FindFile(group, "picture.png");
        Assert.Equal(PostKind.Binary, post.Kind);

        var result = await session.GetArticleAsync(group, post);

        Assert.Equal(image, result.BinaryData);
        Assert.Equal("picture.png", result.BinaryFileName);
        Assert.True(result.IsImage);
        Assert.Null(result.Info);
        Assert.Null(result.Article);
        Assert.True(post.IsRead);
    }

    [Fact]
    public async Task Small_multipart_binary_is_assembled_from_its_parts()
    {
        await using var env = new SessionTestEnv();
        byte[] data = Bytes(10_000, 22);
        var content = new DemoGroup("alt.test");
        var parts = Binary("photo.jpg", data, 3, Poster, "ph");
        parts.Reverse(); // posted in reverse order: the offsets decide
        content.Articles.AddRange(parts);
        var demo = env.StartServer(content);
        var (session, _, group) = await OpenAsync(env, demo);
        var post = FindFile(group, "photo.jpg");
        Assert.Equal(3, post.Segments.Count);

        var result = await session.GetArticleAsync(group, post);

        Assert.Equal(data, result.BinaryData);
        Assert.Equal("photo.jpg", result.BinaryFileName);
        Assert.True(result.IsImage);
        Assert.Null(result.Info);
        Assert.Equal(3, demo.GetCommandLog().Count(l => l.StartsWith("BODY ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Multipart_preview_with_a_missing_part_says_so()
    {
        await using var env = new SessionTestEnv();
        byte[] data = Bytes(9_000, 23);
        var options = new DemoServerOptions();
        options.MissingMessageIds.Add("gap.part2@test");
        var content = new DemoGroup("alt.test");
        content.Articles.AddRange(Binary("gap.bin", data, 3, Poster, "gap"));
        var demo = env.StartServer(options, content);
        var (session, _, group) = await OpenAsync(env, demo);

        var result = await session.GetArticleAsync(group, FindFile(group, "gap.bin"));

        var bytes = Assert.IsType<byte[]>(result.BinaryData);
        Assert.Equal(data.Length, bytes.Length);
        Assert.Equal(data.AsSpan(0, 3000).ToArray(), bytes.AsSpan(0, 3000).ToArray());
        Assert.Equal(data.AsSpan(6000).ToArray(), bytes.AsSpan(6000).ToArray());
        Assert.All(bytes.AsSpan(3000, 3000).ToArray(), b => Assert.Equal(0, b));
        Assert.NotNull(result.Info);
        Assert.Contains("missing", result.Info, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2", result.Info, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Large_binary_gives_details_without_downloading()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.test");
        content.Articles.AddRange(Binary("big.bin", Bytes(20_000, 24), 10, Poster, "big"));
        var demo = env.StartServer(content);
        var (session, _, group) = await OpenAsync(env, demo);
        var post = FindFile(group, "big.bin");
        int mark = demo.GetCommandLog().Count;

        var result = await session.GetArticleAsync(group, post);

        Assert.Null(result.BinaryData);
        Assert.Null(result.Article);
        Assert.NotNull(result.Info);
        Assert.Contains("big.bin", result.Info, StringComparison.Ordinal);
        Assert.Contains("10 of 10", result.Info, StringComparison.Ordinal);
        Assert.DoesNotContain(demo.GetCommandLog().Skip(mark), l => l.StartsWith("BODY", StringComparison.Ordinal)
                                                                   || l.StartsWith("ARTICLE", StringComparison.Ordinal));
        Assert.True(post.IsRead);
    }

    [Fact]
    public async Task Expired_articles_give_an_info_text()
    {
        await using var env = new SessionTestEnv();
        var options = new DemoServerOptions();
        var content = new DemoGroup("alt.test");
        content.Articles.Add(Text("gone@test", "Gone text"));
        content.Articles.AddRange(Binary("gone.png", Bytes(500, 25), 1, Poster, "goneimg"));
        var demo = env.StartServer(options, content);
        var (session, _, group) = await OpenAsync(env, demo);
        lock (options.MissingMessageIds)
        {
            options.MissingMessageIds.Add("gone@test");
            options.MissingMessageIds.Add("goneimg.part1@test");
        }

        var text = FindSubject(group, "Gone text");
        var result = await session.GetArticleAsync(group, text);
        Assert.Null(result.Article);
        Assert.Contains("no longer on the server", result.Info, StringComparison.Ordinal);
        Assert.True(text.IsRead);

        var image = FindFile(group, "gone.png");
        result = await session.GetArticleAsync(group, image);
        Assert.Null(result.BinaryData);
        Assert.Contains("no longer on the server", result.Info, StringComparison.Ordinal);
        Assert.True(image.IsRead);
    }

    [Fact]
    public async Task Post_details_list_missing_parts_as_compressed_ranges()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.test");
        var parts = Binary("set.rar", Bytes(10_000, 26), 10, Poster, "d", "MySet [1/5] - ");
        content.Articles.AddRange(parts.Where((_, i) => i is 0 or 1 or 3 or 4 or 8)); // parts 1, 2, 4, 5, 9
        var many = Binary("many.bin", Bytes(2_000, 27), 200, Poster, "many");
        content.Articles.AddRange(many.Where((_, i) => i % 2 == 1)); // even parts only
        var demo = env.StartServer(content);
        var (session, _, group) = await OpenAsync(env, demo);
        var post = FindFile(group, "set.rar");
        int mark = demo.GetCommandLog().Count;

        string details = session.GetPostDetails(group, post);

        Assert.Contains("Subject: MySet [1/5] - \"set.rar\" yEnc (1/10)", details, StringComparison.Ordinal);
        Assert.Contains("From: " + Poster, details, StringComparison.Ordinal);
        Assert.Contains("File: set.rar", details, StringComparison.Ordinal);
        Assert.Contains("Parts: 5 of 10 (missing 5: 3, 6-8, 10)", details, StringComparison.Ordinal);
        Assert.Contains("file 1 of 5", details, StringComparison.Ordinal);
        Assert.Contains("Message-ID: <d.part1@test>", details, StringComparison.Ordinal);
        Assert.Contains("unread", details, StringComparison.Ordinal);
        Assert.Contains("Date: ", details, StringComparison.Ordinal);

        string manyDetails = session.GetPostDetails(group, FindFile(group, "many.bin"));
        Assert.Contains("Parts: 100 of 200 (missing 100: 1, 3, 5,", manyDetails, StringComparison.Ordinal);
        Assert.Contains("97, 99, ...", manyDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("101", manyDetails.Split("Parts:")[1].Split('\n')[0], StringComparison.Ordinal);

        Assert.Contains("Size: ", details, StringComparison.Ordinal);
        Assert.Equal(mark, demo.GetCommandLog().Count); // no network
        Assert.False(post.IsRead);
    }
}
