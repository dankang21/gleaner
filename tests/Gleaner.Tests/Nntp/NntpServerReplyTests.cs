using System.Diagnostics;
using Gleaner.Core.Binaries;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Gleaner.Tests.Download;

namespace Gleaner.Tests.Nntp;

/// <summary>
/// NntpClient against server replies that need special handling: articles that are not available, a password request in
/// reply to AUTHINFO USER, and overview or group-list fields far longer than any real one.
/// </summary>
public sealed class NntpServerReplyTests
{
    /// <summary>Answers the listed commands with fixed raw responses; everything else gets the defaults.</summary>
    private static ScriptedNntpServer Serve(params (string Command, string Response)[] script) =>
        new(async (s, line) =>
        {
            foreach (var (command, response) in script)
            {
                if (!string.Equals(command, line, StringComparison.Ordinal)) continue;
                await s.SendAsync(response);
                return true;
            }
            return false;
        });

    // ---- 451 / 411 to BODY and STAT mean "not on this server" -------------------------------------------------

    [Theory]
    [InlineData("451 Article removed (DMCA)")]
    [InlineData("411 No such article")]
    public async Task Unavailable_article_replies_are_not_found_and_keep_the_connection(string reply)
    {
        await using var server = Serve(
            ("BODY <gone@x>", reply + "\r\n"),
            ("STAT <gone@x>", reply + "\r\n"),
            ("STAT <ok@x>", "223 0 <ok@x>\r\n"));
        await using var client = await server.ConnectAsync();

        var bodyError = await Record.ExceptionAsync(() => client.BodyAsync("gone@x"));
        Assert.True(bodyError is NntpArticleNotFoundException,
            $"BODY answered \"{reply}\" threw {bodyError?.GetType().Name}: {bodyError?.Message} (connected afterwards: {client.IsConnected})");
        Assert.True(client.IsConnected);

        var statError = await Record.ExceptionAsync(async () => Assert.False(await client.StatAsync("gone@x")));
        Assert.True(statError is null, $"STAT answered \"{reply}\" threw {statError?.GetType().Name}: {statError?.Message}");
        Assert.True(await client.StatAsync("ok@x"));
        Assert.Equal(1, server.Connections);
    }

    // ---- 480 to AUTHINFO USER is treated like 381 -------------------------------------------------------------

    [Fact]
    public async Task Reply_480_to_authinfo_user_is_answered_with_pass()
    {
        await using var server = Serve(
            ("AUTHINFO USER fred", "480 Password required\r\n"),
            ("AUTHINFO PASS pw", "281 Ok\r\n"));
        using var client = new NntpClient(server.Config("fred", "pw"));

        var error = await Record.ExceptionAsync(() => client.ConnectAsync());

        Assert.True(error is null,
            $"{error?.GetType().Name}: {error?.Message}; commands sent: {string.Join(" | ", server.Commands)}");
        Assert.True(client.IsAuthenticated);
        Assert.Contains("AUTHINFO PASS pw", server.Commands);
    }

    // ---- overview and group-list fields are bounded, although a line may be up to 4 MiB long ------------------

    [Fact]
    public async Task Overview_and_group_list_fields_are_bounded_when_parsed()
    {
        string hugeSubject = "\"huge.bin\" yEnc (1/2) " + new string('S', 3 * 1024 * 1024);
        string hugeFrom = new string('F', 1024 * 1024) + "@example.com";
        string hugeId = new string('i', 1024 * 1024) + "@x";
        string hugeGroup = "alt." + new string('g', 1024 * 1024);
        string hugeDescription = new string('d', 1024 * 1024);
        await using var server = Serve(
            ("GROUP g", "211 2 1 2 g\r\n"),
            ("XOVER 1-2", "224 overview follows\r\n"
                + $"1\t{hugeSubject}\tposter@example.com\tSat, 04 Dec 2026 12:00:00 +0000\t<a@x>\t\t1000\t10\r\n"
                + $"2\tsmall\t{hugeFrom}\tSat, 04 Dec 2026 12:00:00 +0000\t<{hugeId}>\t\t1000\t10\r\n.\r\n"),
            ("LIST ACTIVE", $"215 list follows\r\n{hugeGroup} 2 1 y\r\n.\r\n"),
            ("LIST NEWSGROUPS", $"215 descriptions follow\r\nalt.test {hugeDescription}\r\n.\r\n"));
        await using var client = await server.ConnectAsync();
        await client.GroupAsync("g");
        var headers = new List<ArticleHeader>();
        await client.OverviewAsync(1, 2, headers.Add);
        var groups = new List<NewsGroupInfo>();
        await client.ListActiveAsync(null, groups.Add);
        var descriptions = new List<string>();
        await client.ListNewsgroupsAsync(null, (_, d) => descriptions.Add(d));

        Assert.Equal(2, headers.Count);
        var binary = new BinaryCollector().Add(headers[0]);
        long retainedChars = (long)binary.Subject.Length + binary.GroupingKey.Length;
        var problems = new List<string>();
        if (headers[0].Subject.Length > HeaderCache.MaxStringLength)
        {
            problems.Add($"Subject kept at {headers[0].Subject.Length:N0} chars; the collected post holds {retainedChars * 2:N0} bytes "
                + $"(Subject + GroupingKey {binary.GroupingKey.Length:N0} chars)");
        }
        if (headers[1].From.Length > HeaderCache.MaxStringLength) problems.Add($"From kept at {headers[1].From.Length:N0} chars");
        if (headers[1].MessageId.Length > 250) problems.Add($"Message-ID kept at {headers[1].MessageId.Length:N0} chars");
        if (groups.Count > 0 && groups[0].Name.Length > GroupListStore.MaxNameLength)
        {
            problems.Add($"group name kept at {groups[0].Name.Length:N0} chars");
        }
        if (descriptions.Count > 0 && descriptions[0].Length > GroupListStore.MaxDescriptionLength)
        {
            problems.Add($"group description kept at {descriptions[0].Length:N0} chars");
        }
        Assert.True(problems.Count == 0, string.Join("; ", problems));
    }
}

/// <summary>
/// How the pool and the download manager react to an unavailable article, a connection limit and a server that is down.
/// The tests depend on timing and run alone.
/// </summary>
[Collection(DownloadTimingCollection.Name)]
public sealed class NntpServerReplyTimingTests
{
    // ---- a 451 from the primary server hands the segment to the fill server -----------------------------------

    [Fact]
    public async Task Primary_answering_451_hands_the_segment_to_the_fill_server_after_one_body()
    {
        using var temp = new TempFolder();
        await using var fill = new TestServer();
        var post = Posts.YEncFile("dmca", "dmca.bin", "dmca.bin", Posts.RandomData(451, 40_000), 1);
        fill.Add(post);
        await using var primary = new ScriptedNntpServer(async (s, line) =>
        {
            if (!line.StartsWith("BODY ", StringComparison.Ordinal)) return false;
            await s.SendAsync("451 Article removed (DMCA)\r\n");
            return true;
        });
        var primaryConfig = primary.Config();
        primaryConfig.Name = "primary";
        primaryConfig.Connections = 2;
        primaryConfig.Priority = 0;
        await using var h = new Harness(temp, new[] { primaryConfig, fill.Config("fill", 2, priority: 1) });
        h.Manager.Start();

        var job = h.Enqueue("dmca", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        FileAssert.Content(post.Data, Assert.Single(done.Files).OutputPath);
        int primaryBodies = primary.Commands.Count(c => c.StartsWith("BODY ", StringComparison.Ordinal));
        Assert.True(primaryBodies == 1,
            $"the primary was sent BODY {primaryBodies} times over {primary.Connections} connections before the fill server "
            + $"was asked; warnings: {h.Log.Entries.Count(e => e.Level == LogLevel.Warning)}{Environment.NewLine}{h.Log}");
    }

    // ---- the end of a cool-down does not reopen every refused slot at once ------------------------------------

    [Fact]
    public async Task End_of_a_connection_limit_cooldown_does_not_reopen_every_refused_slot()
    {
        var log = new CapturingLog();
        await using var server = NntpTestData.StartServer(new DemoServerOptions { MaxConnections = 2 });
        await using var pool = new NntpConnectionPool(NntpTestData.ConfigFor(server.Port, connections: 10), log)
        {
            BackoffDuration = TimeSpan.FromMilliseconds(200),
        };
        // The account's real limit (2) stays in use; eight more callers wait, like the download workers of the server.
        var held = new[] { await pool.AcquireAsync(), await pool.AcquireAsync() };
        using var stop = new CancellationTokenSource();
        var waiting = Enumerable.Range(0, 8).Select(_ => pool.AcquireAsync(priority: false, stop.Token)).ToArray();
        await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == 8 && pool.EffectiveCapacity == 2);
        int firstEpisode = server.TotalConnections - 2; // refused while the limit was still unknown: expected
        int warningsFirstEpisode = log.Entries.Count(e => e.Level == LogLevel.Warning);

        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 1300) // about six cool-down periods while the limit is still in force
        {
            pool.CloseIdle(); // the session's periodic housekeeping; it also ends an expired back-off
            await Task.Delay(20);
        }
        int refusedLater = server.TotalConnections - 2 - firstEpisode;
        int warningsLater = log.Entries.Count(e => e.Level == LogLevel.Warning) - warningsFirstEpisode;

        stop.Cancel();
        foreach (var lease in held) lease.Dispose();
        foreach (var attempt in waiting)
        {
            try
            {
                (await attempt).Dispose();
            }
            catch (Exception ex) when (ex is OperationCanceledException or NntpException)
            {
            }
        }

        Assert.True(refusedLater <= 8,
            $"after the first {firstEpisode} refusals, {refusedLater} more connections were opened and refused in ~6 cool-downs "
            + $"(limit 2, 10 configured), with {warningsLater} more warnings.");
    }

    // ---- a server that is down is not reported once per connection attempt ------------------------------------

    [Fact]
    public async Task A_server_that_is_down_does_not_log_a_warning_per_connection_attempt()
    {
        using var temp = new TempFolder();
        // Accepts TCP and drops it at once: every connection attempt fails, like a server that is down.
        await using var down = new ScriptedNntpServer((_, _) => Task.FromResult(false), s =>
        {
            s.Close();
            return Task.CompletedTask;
        });
        var config = down.Config();
        config.Name = "down";
        config.Connections = 4;
        await using var h = new Harness(temp, new[] { config });
        h.Manager.Start();
        h.Enqueue("outage", Posts.YEncFile("outage", "outage.bin", "outage.bin", Posts.RandomData(2, 10_000), 1));

        await h.WaitUntilAsync(() => down.Connections >= 20, what: "20 connection attempts");

        var warnings = h.Log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.True(warnings.Count <= config.Connections,
            $"{warnings.Count} warnings ({warnings.Count(w => w.Source == "Nntp")} from Nntp) for {down.Connections} failed connection "
            + $"attempts during one outage:{Environment.NewLine}"
            + string.Join(Environment.NewLine, warnings.Take(6).Select(w => $"{w.Source}: {w.Message}")));
    }
}
