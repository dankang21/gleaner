using System.Globalization;
using Gleaner.Core.Nntp;
using Gleaner.DemoServer;
using Gleaner.Tests.DemoServer;

namespace Gleaner.Tests.Nntp;

/// <summary>
/// NntpClient.OverviewAsync against a demo server whose overview fails (<see cref="DemoServerOptions.OverviewFault"/>):
/// a 423 gives no headers; another code, also after the fallback from XOVER to OVER, is an error.
/// </summary>
public sealed class NntpClientOverviewFaultTests
{
    [Fact]
    public async Task ClientGetsTheFaultAsAnEmptyRangeOrAnErrorAlsoAfterFallingBackToOver()
    {
        await using var server = DemoContent.StartServer(DemoData.Now, bulkPosts: 0);
        long first = DemoData.Text.Articles[0].Number, last = DemoData.Text.Articles[^1].Number;
        await using var client = await DemoNntp.ConnectAsync(server);
        await client.GroupAsync(DemoContent.TextGroup);

        server.Options.OverviewFault = (_, _, _) => 423;
        Assert.Equal(0, await client.OverviewAsync(first, last, _ => Assert.Fail("A header came with the 423.")));

        server.Options.RejectXover = true;
        server.Options.OverviewFault = (_, _, _) => 503;
        var error = await Assert.ThrowsAsync<NntpProtocolException>(() => client.OverviewAsync(first, last, _ => { }));
        Assert.Equal(503, error.Code);
        string range = Invariant($"{first}-{last}");
        Assert.Equal(new[] { "XOVER " + range, "XOVER " + range, "OVER " + range },
            server.GetCommandLog().Where(c => c.StartsWith("XOVER ", StringComparison.Ordinal) || c.StartsWith("OVER ", StringComparison.Ordinal)));
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
