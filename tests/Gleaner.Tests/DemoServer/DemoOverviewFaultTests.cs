using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.DemoServer;

namespace Gleaner.Tests.DemoServer;

/// <summary><see cref="DemoServerOptions.OverviewFault"/>: XOVER and OVER answered with an error code, or not at all.</summary>
public sealed class DemoOverviewFaultTests
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task FaultCodeAnswersTheRangesItChoosesAndTheSessionGoesOn()
    {
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts: 0);
        var articles = DemoData.Text.Articles;
        long first = articles[0].Number, second = articles[1].Number, last = articles[^1].Number;
        var asked = new ConcurrentQueue<(string Group, long From, long To)>();
        server.Options.OverviewFault = (group, from, to) =>
        {
            asked.Enqueue((group, from, to));
            return from == second ? 503 : null;
        };
        await using var client = await DemoNntp.ConnectAsync(server);
        await client.GroupAsync(DemoContent.TextGroup);

        Assert.Equal(503, (await client.SendCommandAsync(Invariant($"XOVER {second}-{last}"))).Code);
        Assert.Equal(503, (await client.SendCommandAsync(Invariant($"OVER {second}"))).Code);
        Assert.Equal(224, (await client.SendCommandAsync(Invariant($"XOVER {first}-"))).Code);
        Assert.Equal(224, (await client.SendCommandAsync("XOVER")).Code); // the current article: the first one
        Assert.Equal(224, (await client.SendCommandAsync($"OVER <{articles[1].MessageId}>")).Code); // by message-id: not asked

        // The same connection goes on serving.
        byte[] body = await client.BodyAsync(articles[1].MessageId);
        Assert.True(body.AsSpan().SequenceEqual(articles[1].Body));
        var headers = new List<ArticleHeader>();
        Assert.Equal(1, await client.OverviewAsync(first, first, headers.Add));
        Assert.Equal(articles[0].MessageId, Assert.Single(headers).MessageId);
        Assert.Equal(new (string, long, long)[]
        {
            (DemoContent.TextGroup, second, last),
            (DemoContent.TextGroup, second, second),
            (DemoContent.TextGroup, first, long.MaxValue),
            (DemoContent.TextGroup, first, first),
            (DemoContent.TextGroup, first, first),
        }, asked.ToArray());
    }

    [Theory]
    [InlineData(DemoServerOptions.CloseWithoutAnswer, null)]
    [InlineData(400, "400 Overview fault injected by the demo server")]
    public async Task FaultCanEndTheConnection(int fault, string? lastAnswer)
    {
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts: 0);
        server.Options.OverviewFault = (_, _, _) => fault;
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = tcp.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            Assert.StartsWith("200 ", await ReadLineAsync(reader));
            await SendAsync(stream, "GROUP " + DemoContent.TextGroup);
            Assert.StartsWith("211 ", await ReadLineAsync(reader));

            await SendAsync(stream, "XOVER 1-3");
            var rest = new List<string>();
            while (await ReadLineAsync(reader) is { } line) rest.Add(line);
            Assert.Equal(lastAnswer is null ? Array.Empty<string>() : [lastAnswer], rest);
        }

        // Other connections are served normally once the fault is gone.
        server.Options.OverviewFault = null;
        await using var client = await DemoNntp.ConnectAsync(server);
        Assert.Equal(DemoData.Text.Articles.Count, (await DemoNntp.OverviewAsync(client, DemoContent.TextGroup)).Count);
    }

    private static async Task SendAsync(NetworkStream stream, string command) =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\r\n"));

    /// <summary>The next line, or null when the server closed the connection.</summary>
    private static async Task<string?> ReadLineAsync(StreamReader reader)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout);
        return await reader.ReadLineAsync(timeout.Token);
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
