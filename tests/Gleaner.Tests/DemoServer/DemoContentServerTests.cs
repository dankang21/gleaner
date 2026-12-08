using System.IO.Compression;
using Gleaner.Core.Binaries;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.PostProcess;
using Gleaner.DemoServer;
using Gleaner.Tests.Binaries;

namespace Gleaner.Tests.DemoServer;

/// <summary><see cref="DemoContent.StartServer"/>: the content served over NNTP on a loopback port.</summary>
public sealed class DemoContentServerTests
{
    [Fact]
    public async Task ServesEveryGroupWithOverviewAndBodies()
    {
        const int bulkPosts = 300;
        var expected = DemoContent.CreateGroups(DemoData.Now, bulkPosts);
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts);
        Assert.InRange(server.Port, 1, 65535);
        Assert.Equal(20, server.Options.MaxConnections);
        await using var client = await DemoNntp.ConnectAsync(server);

        var listed = new List<string>();
        await client.ListActiveAsync(null, g => listed.Add(g.Name));
        Assert.Equal(expected.Select(g => g.Name).Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));

        foreach (var group in expected)
        {
            var info = await client.GroupAsync(group.Name);
            Assert.Equal(group.Articles.Count, info.Count);
            Assert.Equal(group.Articles[0].Number, info.Low);
            Assert.Equal(group.Articles[^1].Number, info.High);

            var headers = new List<ArticleHeader>();
            Assert.Equal(group.Articles.Count, await client.OverviewAsync(info.Low, info.High, headers.Add));
            Assert.Equal(group.Articles.Select(a => a.Number), headers.Select(h => h.Number));
            Assert.Equal(group.Articles.Select(a => a.MessageId), headers.Select(h => h.MessageId));
            Assert.Equal(group.Articles.Select(a => a.Subject), headers.Select(h => h.Subject));
            Assert.Equal(group.Articles.Select(a => a.From), headers.Select(h => h.From));
            Assert.Equal(group.Articles.Select(a => a.DateUtc), headers.Select(h => h.DateUtc));

            // Every body of the small groups, every tenth of the bulk group.
            int step = group.Name == DemoContent.BulkGroup ? 10 : 1;
            for (int i = 0; i < group.Articles.Count; i += step)
            {
                var article = group.Articles[i];
                if (DemoContent.MissingMessageIds.Contains(article.MessageId)) continue;
                byte[] body = await client.BodyAsync(article.MessageId);
                Assert.True(body.AsSpan().SequenceEqual(article.Body), $"BODY <{article.MessageId}> differs from the content.");
            }
        }
    }

    [Fact]
    public async Task MissingArticleIsListedButNotFound()
    {
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts: 0);
        await using var client = await DemoNntp.ConnectAsync(server);
        var headers = await DemoNntp.OverviewAsync(client, DemoContent.BinariesGroup);
        string missing = Assert.Single(DemoContent.MissingMessageIds);
        Assert.Contains(headers, h => h.MessageId == missing);

        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.BodyAsync(missing));
        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.ArticleAsync(missing));
        Assert.False(await client.StatAsync(missing));

        // The connection stays usable.
        var neighbour = headers[headers.FindIndex(h => h.MessageId == missing) - 1];
        Assert.NotNull(BodyDecoder.Decode(await client.BodyAsync(neighbour.MessageId), out _));
    }

    [Fact]
    public async Task DemoPackDownloadsAndIsRepairedAndExtracted()
    {
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts: 0);
        await using var client = await DemoNntp.ConnectAsync(server);
        var collector = new BinaryCollector();
        collector.AddRange(await DemoNntp.OverviewAsync(client, DemoContent.BinariesGroup));
        var pack = Assert.Single(PostSetBuilder.Build(collector.Items), s => s.Files.Exists(f => f.FileName == "gleaner-demo.zip"));
        Assert.Equal(6, pack.Files.Count);
        Assert.True(pack.HasPar2);

        using var folder = new DemoTempFolder();
        int notFound = 0;
        var par2Paths = new List<string>();
        foreach (var file in pack.Files)
        {
            byte[]? data = null;
            foreach (var segment in file.Segments)
            {
                byte[] body;
                try
                {
                    body = await client.BodyAsync(segment.MessageId);
                }
                catch (NntpArticleNotFoundException)
                {
                    notFound++;
                    continue;
                }
                var part = BodyDecoder.Decode(body, out byte[] bytes);
                Assert.NotNull(part);
                Assert.False(part.CrcMismatch, segment.MessageId);
                data ??= new byte[part.FileSize];
                bytes.CopyTo(data.AsSpan(checked((int)part.Offset)));
            }
            Assert.NotNull(data);
            string path = folder.Write(file.FileName!, data);
            if (path.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)) par2Paths.Add(path);
        }
        Assert.Equal(1, notFound);

        var set = Par2Set.Load(par2Paths);
        var verify = Par2Verifier.Verify(set, folder.Root);
        Assert.Equal(4, verify.MissingBlocks);
        Assert.True(verify.Repairable);
        Assert.True(await Par2Repairer.RepairAsync(set, verify, folder.Root));

        string extracted = folder.PathOf("extracted");
        ZipFile.ExtractToDirectory(folder.PathOf("gleaner-demo.zip"), extracted);
        Assert.True(File.Exists(Path.Combine(extracted, "readme.txt")));
        string[] bitmaps = Directory.GetFiles(extracted, "*.bmp");
        Assert.Equal(4, bitmaps.Length);
        foreach (string bitmap in bitmaps) DemoAssert.Bitmap(File.ReadAllBytes(bitmap), bitmap);
    }

    [Fact]
    public async Task RandomDataDownloadsOverParallelConnections()
    {
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts: 0);
        var file = DemoData.BinaryFile("random-data.bin");
        var data = new byte[file.Last.FileSize];
        var segments = file.Parts.Select(p => p.Article.MessageId).ToArray();

        async Task FetchAsync(int connection)
        {
            await using var client = await DemoNntp.ConnectAsync(server);
            for (int i = connection; i < segments.Length; i += 4)
            {
                var part = BodyDecoder.Decode(await client.BodyAsync(segments[i]), out byte[] bytes);
                Assert.NotNull(part);
                Assert.False(part.CrcMismatch, segments[i]);
                bytes.CopyTo(data.AsSpan(checked((int)part.Offset)));
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 4).Select(FetchAsync));
        Assert.Equal(file.Last.FileCrc, Crc32.Compute(data));
        Assert.InRange(server.PeakConnections, 1, server.Options.MaxConnections);
    }

    [Fact]
    public async Task TextArticlesParseWithTheirCharsets()
    {
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts: 0);
        await using var client = await DemoNntp.ConnectAsync(server);
        var headers = await DemoNntp.OverviewAsync(client, DemoContent.TextGroup);
        Assert.Equal(DemoData.Text.Articles.Count, headers.Count);

        var parsed = new List<ParsedArticle>();
        foreach (var header in headers) parsed.Add(ArticleParser.Parse(await client.ArticleAsync(header.MessageId)));
        Assert.Equal(headers.Select(h => HeaderDecoder.DecodeEncodedWords(h.Subject)), parsed.Select(p => p.Subject));
        Assert.Equal(headers.Select(h => h.MessageId), parsed.Select(p => p.MessageId));

        var eucKr = Assert.Single(parsed, p => p.Subject == DemoTextGroup.EucKrSubject);
        Assert.Equal(string.Join("\r\n", DemoTextGroup.EucKrLines).TrimEnd(), eucKr.BodyText);
        var korean = Assert.Single(parsed, p => p.Subject == DemoTextGroup.KoreanSubject);
        Assert.Equal(string.Join("\r\n", DemoTextGroup.KoreanLines).TrimEnd(), korean.BodyText);
        var qp = Assert.Single(parsed, p => p.Subject == DemoTextGroup.QpSubject);
        Assert.Equal(DemoTextGroup.QuotedPrintableText.TrimEnd(), qp.BodyText);
        var mime = Assert.Single(parsed, p => p.Subject == DemoTextGroup.MimeSubject);
        Assert.Equal(DemoTextGroup.AttachmentName, Assert.Single(mime.Attachments).FileName);
        var welcome = parsed[0];
        Assert.Contains("\r\n..\r\n", welcome.BodyText);
    }
}
