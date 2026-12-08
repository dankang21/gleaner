using System.Diagnostics;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;

namespace Gleaner.Tests.Nntp;

/// <summary>NntpClient against scripted servers that send unusual, broken or hostile responses.</summary>
public sealed class NntpClientProtocolTests
{
    private static Task<bool> NoScript(ScriptedSession session, string line) => Task.FromResult(false);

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

    // ---- greeting ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("481 Too many connections from your IP", 481)]
    [InlineData("502 Access denied", 502)]
    [InlineData("400 Service temporarily unavailable", 400)]
    public async Task Refusing_greetings_throw_service_unavailable(string greeting, int code)
    {
        await using var server = new ScriptedNntpServer(NoScript, s => s.SendAsync(greeting + "\r\n"));
        using var client = new NntpClient(server.Config());
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.ConnectAsync());
        Assert.Equal(code, ex.Code);
        Assert.Contains(greeting, ex.Message);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Garbage_greeting_throws_protocol_exception()
    {
        await using var server = new ScriptedNntpServer(NoScript, s => s.SendAsync("HELLO THERE\r\n"));
        using var client = new NntpClient(server.Config());
        await Assert.ThrowsAsync<NntpProtocolException>(() => client.ConnectAsync());
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Connection_closed_before_the_greeting_throws_connection_exception()
    {
        await using var server = new ScriptedNntpServer(NoScript, s =>
        {
            s.Close();
            return Task.CompletedTask;
        });
        using var client = new NntpClient(server.Config());
        await Assert.ThrowsAsync<NntpConnectionException>(() => client.ConnectAsync());
        Assert.False(client.IsConnected);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Endless_status_line_is_rejected_without_waiting_for_its_end()
    {
        await using var server = new ScriptedNntpServer(NoScript, s => s.SendAsync("200 " + new string('x', 200_000)));
        using var client = new NntpClient(server.Config(timeoutSeconds: 20));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<NntpProtocolException>(() => client.ConnectAsync());
        Assert.InRange(sw.Elapsed, TimeSpan.Zero, TestTiming.Limit(10_000));
        Assert.False(client.IsConnected);
    }

    // ---- line endings, dot-stuffing, framing ---------------------------------------------------------------

    [Fact]
    public async Task Bare_lf_line_endings_are_accepted_everywhere()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "CAPABILITIES":
                    await s.SendAsync("101 caps\nVERSION 2\nREADER\nOVER\n.\n");
                    return true;
                case "GROUP g":
                    await s.SendAsync("211 2 1 2 g\n");
                    return true;
                case "XOVER 1-2":
                    await s.SendAsync("224 ok\n1\tsubj\tfrom\t4 Dec 2026 10:00:00 GMT\t<a@b>\t\t10\t1\n2\tsecond\tf\t\t<c@d>\t\t20\t2\n.\n");
                    return true;
                case "BODY <a@b>":
                    await s.SendAsync("222 1 <a@b>\nline1\n..dot\n\n.\n");
                    return true;
                default:
                    return false;
            }
        }, s => s.SendAsync("200 ok\n"));
        await using var client = await server.ConnectAsync();

        Assert.Equal("200 ok", client.Greeting);
        Assert.Contains("OVER", client.Capabilities);
        Assert.Equal(new NntpGroupInfo("g", 2, 1, 2), await client.GroupAsync("g"));
        var headers = new List<ArticleHeader>();
        Assert.Equal(2, await client.OverviewAsync(1, 2, headers.Add));
        Assert.Equal("subj", headers[0].Subject);
        Assert.Equal(new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc), headers[0].DateUtc);
        Assert.Equal("c@d", headers[1].MessageId);
        Assert.Equal(DateTime.MinValue, headers[1].DateUtc);
        Assert.Equal("line1\r\n.dot\r\n\r\n"u8.ToArray(), await client.BodyAsync("a@b"));
    }

    [Fact]
    public async Task Improperly_stuffed_dots_are_removed_once()
    {
        await using var server = Serve(("BODY <d@x>", "222 0 <d@x>\r\n.x\r\n..\r\n...\r\n.. \r\n.\r\n"));
        await using var client = await server.ConnectAsync();
        Assert.Equal("x\r\n.\r\n..\r\n. \r\n"u8.ToArray(), await client.BodyAsync("d@x"));
    }

    [Fact]
    public async Task Carriage_returns_inside_lines_are_preserved()
    {
        await using var server = Serve(("BODY <cr@x>", "222 0 <cr@x>\r\na\rb\r\n\r\r\nend\r\r\n.\r\n"));
        await using var client = await server.ConnectAsync();
        Assert.Equal("a\rb\r\n\r\r\nend\r\r\n"u8.ToArray(), await client.BodyAsync("cr@x"));
    }

    [Fact]
    public async Task Responses_split_into_single_bytes_are_reassembled()
    {
        var body = NntpTestData.SpecialBody();
        var response = Encoding.ASCII.GetBytes("222 0 <t@x>\r\n").Concat(NntpTestData.DotStuff(body)).Concat(".\r\n"u8.ToArray()).ToArray();
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (line != "BODY <t@x>") return false;
            foreach (byte b in response) await s.SendAsync(new[] { b });
            return true;
        });
        await using var client = await server.ConnectAsync();
        Assert.Equal(body, await client.BodyAsync("t@x"));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Very_long_body_lines_are_streamed_unchanged()
    {
        var line = new string('y', 3_000_000);
        await using var server = Serve(("BODY <long@x>", "222 0 <long@x>\r\n" + line + "\r\nshort\r\n.\r\n"));
        await using var client = await server.ConnectAsync();
        var body = await client.BodyAsync("long@x");
        Assert.Equal(Encoding.Latin1.GetBytes(line + "\r\nshort\r\n"), body);
    }

    [Fact]
    public async Task Overview_headers_are_delivered_while_the_response_is_still_arriving()
    {
        // XOVER is streamed (one callback per line) instead of buffering the whole response. The server holds back
        // the rest of the response until the client has reported header 2 (or gives up after 5 s).
        var firstHeadersSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool restSentAfterCallback = false;
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "GROUP g":
                    await s.SendAsync("211 3 1 3 g\r\n");
                    return true;
                case "XOVER 1-3":
                    await s.SendAsync("224 overview\r\n1\ta\tf\t\t<1@x>\t\t1\t1\r\n2\tb\tf\t\t<2@x>\t\t1\t1\r\n");
                    restSentAfterCallback =
                        await Task.WhenAny(firstHeadersSeen.Task, Task.Delay(5000)) == firstHeadersSeen.Task;
                    await s.SendAsync("3\tc\tf\t\t<3@x>\t\t1\t1\r\n.\r\n");
                    return true;
                default:
                    return false;
            }
        });
        await using var client = await server.ConnectAsync();
        await client.GroupAsync("g");

        var numbers = new List<long>();
        Assert.Equal(3, await client.OverviewAsync(1, 3, h =>
        {
            numbers.Add(h.Number);
            if (h.Number == 2) firstHeadersSeen.TrySetResult();
        }));
        Assert.Equal(new long[] { 1, 2, 3 }, numbers);
        Assert.True(restSentAfterCallback, "headers 1-2 were only delivered after the whole response had arrived");
    }

    [Fact]
    public async Task Malformed_and_over_long_overview_lines_are_skipped()
    {
        var log = new CapturingLog();
        var huge = "3\t" + new string('x', NntpClient.MaxDataLineLength + 10) + "\r\n";
        await using var server = Serve(
            ("GROUP g", "211 5 1 5 g\r\n"),
            ("XOVER 1-5", "224 overview\r\n" +
                          "abc\tnot a number\r\n" +
                          "\r\n" +
                          "1\tgood one\tf\td\t<1@x>\t\t1\t1\r\n" +
                          "\t\t\t\r\n" +
                          "-2\tnegative\r\n" +
                          huge +
                          "4\tafter the long line\r\n" +
                          "5\tbare LF\n" +
                          ".\r\n"));
        await using var client = await server.ConnectAsync(log: log);
        await client.GroupAsync("g");

        var numbers = new List<long>();
        Assert.Equal(3, await client.OverviewAsync(1, 5, h => numbers.Add(h.Number)));
        Assert.Equal(new long[] { 1, 4, 5 }, numbers);
        Assert.Contains("skipped 1 over-long", log.AllText);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Huge_capability_lists_are_bounded()
    {
        var caps = new StringBuilder("101 caps\r\nVERSION 2\r\nREADER\r\n");
        for (int i = 0; i < 2000; i++) caps.Append("X-CAP").Append(i).Append(" arg\r\n");
        caps.Append(".\r\n");
        await using var server = Serve(("CAPABILITIES", caps.ToString()));
        await using var client = await server.ConnectAsync();
        Assert.Contains("READER", client.Capabilities);
        Assert.InRange(client.Capabilities.Count, 2, 512);
        Assert.DoesNotContain("MODE READER", server.Commands);
    }

    [Fact]
    public async Task Over_long_capability_lines_are_ignored()
    {
        await using var server = Serve(("CAPABILITIES",
            "101 caps\r\nVERSION 2\r\nREADER\r\nX-HUGE " + new string('a', 100_000) + "\r\nOVER\r\n.\r\n"));
        await using var client = await server.ConnectAsync();
        Assert.True(client.HasCapability("READER"));
        Assert.True(client.HasCapability("OVER"));
        Assert.False(client.HasCapability("X-HUGE"));
    }

    [Fact]
    public async Task Over_long_group_names_are_skipped_and_descriptions_are_cut()
    {
        string tooLong = "alt." + new string('g', NntpClient.MaxGroupNameLength);    // 1004 characters
        string longest = "alt." + new string('m', NntpClient.MaxGroupNameLength - 4); // exactly the limit
        string description = new('d', 5000);
        await using var server = Serve(
            ("LIST ACTIVE", $"215 list\r\n{tooLong} 2 1 y\r\n{longest} 2 1 y\r\nalt.ok 5 1 m\r\n.\r\n"),
            ("LIST NEWSGROUPS", $"215 descriptions\r\n{tooLong} skipped\r\n{longest} {description}\r\nalt.ok fine\r\n.\r\n"));
        await using var client = await server.ConnectAsync();

        var groups = new List<NewsGroupInfo>();
        Assert.Equal(2, await client.ListActiveAsync(null, groups.Add));
        Assert.Equal(new[] { longest, "alt.ok" }, groups.Select(g => g.Name));

        var descriptions = new List<(string Name, string Description)>();
        Assert.Equal(2, await client.ListNewsgroupsAsync(null, (name, text) => descriptions.Add((name, text))));
        Assert.Equal((longest, new string('d', NntpClient.MaxGroupDescriptionLength)), descriptions[0]);
        Assert.Equal(("alt.ok", "fine"), descriptions[1]);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Connection_failures_are_logged_at_debug_level_and_left_to_the_caller()
    {
        // The caller gets every failure as an exception and decides how loud to be (a download worker warns once per
        // outage), so a server that is down does not leave a warning per connection attempt.
        var log = new CapturingLog();
        await using var down = new ScriptedNntpServer(NoScript, s =>
        {
            s.Close();
            return Task.CompletedTask;
        });
        using (var client = new NntpClient(down.Config(), log))
        {
            await Assert.ThrowsAnyAsync<NntpException>(() => client.ConnectAsync());
        }
        await using var dropping = new ScriptedNntpServer((s, line) =>
        {
            if (!line.StartsWith("BODY ", StringComparison.Ordinal)) return Task.FromResult(false);
            s.Close();
            return Task.FromResult(true);
        });
        await using (var client = await dropping.ConnectAsync(log: log))
        {
            await Assert.ThrowsAsync<NntpConnectionException>(() => client.BodyAsync("a@b"));
            Assert.False(client.IsConnected);
        }

        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("127.0.0.1", StringComparison.Ordinal));
    }

    // ---- error responses -----------------------------------------------------------------------------------

    [Fact]
    public async Task Status_400_mid_session_throws_service_unavailable()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (!line.StartsWith("GROUP", StringComparison.Ordinal)) return false;
            await s.SendAsync("400 Idle timeout, closing\r\n");
            s.Close();
            return true;
        });
        using var client = await server.ConnectAsync();
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.GroupAsync("g"));
        Assert.Equal(400, ex.Code);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Connection_lost_inside_a_body_throws_connection_exception()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (line != "BODY <e@x>") return false;
            await s.SendAsync("222 0 <e@x>\r\npartial data without an end");
            s.Close();
            return true;
        });
        using var client = await server.ConnectAsync();
        await Assert.ThrowsAsync<NntpConnectionException>(() => client.BodyAsync("e@x"));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Unexpected_extra_response_data_is_detected()
    {
        await using var server = Serve(("GROUP g", "211 1 1 1 g\r\n999 surprise\r\n"));
        using var client = await server.ConnectAsync();
        await client.GroupAsync("g");
        // The surplus line is either still buffered (detected before sending) or read as the next answer.
        await Assert.ThrowsAsync<NntpProtocolException>(() => client.StatAsync("a@b"));
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData("211 abc def ghi g")]
    [InlineData("211")]
    [InlineData("211 1 2")]
    [InlineData("21x broken")]
    [InlineData("2111 1 1 1 g")]
    [InlineData("")]
    public async Task Malformed_group_responses_throw_protocol_exception(string response)
    {
        await using var server = Serve(("GROUP g", response + "\r\n"));
        using var client = await server.ConnectAsync();
        await Assert.ThrowsAsync<NntpProtocolException>(() => client.GroupAsync("g"));
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData("500 what", typeof(NntpProtocolException), 500)]
    [InlineData("502 no permission", typeof(NntpServiceUnavailableException), 502)]
    [InlineData("481 not authorized", typeof(NntpAuthenticationException), 481)]
    [InlineData("223 0 <b@x>", typeof(NntpProtocolException), 223)]
    [InlineData("412 no group", typeof(NntpProtocolException), 412)]
    public async Task Unexpected_body_responses_map_to_specific_exceptions(string reply, Type expected, int code)
    {
        await using var server = Serve(("BODY <b@x>", reply + "\r\n"));
        using var client = await server.ConnectAsync();
        var ex = await Assert.ThrowsAnyAsync<NntpException>(() => client.BodyAsync("b@x"));
        Assert.IsType(expected, ex);
        Assert.Equal(code, ex.Code);
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData("430 no such article")]
    [InlineData("423 no article with that number")]
    [InlineData("420 no current article")]
    [InlineData("451 Article removed (DMCA)")] // sent by some providers for taken-down articles
    [InlineData("411 No such article")]       // likewise; the session is fine
    public async Task Not_found_codes_keep_the_connection(string reply)
    {
        await using var server = Serve(("BODY <n@x>", reply + "\r\n"), ("STAT <n@x>", reply + "\r\n"), ("STAT <ok@x>", "223\r\n"));
        await using var client = await server.ConnectAsync();
        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.BodyAsync("n@x"));
        Assert.False(await client.StatAsync("n@x"));
        Assert.True(await client.StatAsync("ok@x"));
        Assert.True(client.IsConnected);
    }

    // ---- authentication ------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_480_triggers_login_and_a_single_retry()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "AUTHINFO USER bob":
                    await s.SendAsync("381 more\r\n");
                    return true;
                case "AUTHINFO PASS pw":
                    await s.SendAsync("281 ok\r\n");
                    return true;
                case "GROUP g":
                    await s.SendAsync(s.Next("group") == 1 ? "480 login again\r\n" : "211 1 1 1 g\r\n");
                    return true;
                default:
                    return false;
            }
        });
        await using var client = await server.ConnectAsync("bob", "pw");
        Assert.True(client.IsAuthenticated);
        Assert.Equal(1, (await client.GroupAsync("g")).Count);
        // The capability list is read again after the login (RFC 4643 2.2).
        Assert.Equal(
            new[]
            {
                "CAPABILITIES", "AUTHINFO USER bob", "AUTHINFO PASS pw", "CAPABILITIES",
                "GROUP g", "AUTHINFO USER bob", "AUTHINFO PASS pw", "GROUP g",
            },
            server.Commands.Take(8).ToArray());
    }

    [Fact]
    public async Task Capabilities_are_reloaded_after_login_and_mode_reader_is_not_sent_afterwards()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "CAPABILITIES":
                    // Before the login: no READER (a mode-switching server); after it: READER and COMPRESS.
                    await s.SendAsync(s.Counters.ContainsKey("auth")
                        ? "101 caps\r\nVERSION 2\r\nREADER\r\nOVER\r\nCOMPRESS DEFLATE\r\n.\r\n"
                        : "101 caps\r\nVERSION 2\r\nMODE-READER\r\nAUTHINFO USER\r\n.\r\n");
                    return true;
                case "MODE READER":
                    await s.SendAsync("480 login first\r\n");
                    return true;
                case "AUTHINFO USER bob":
                    await s.SendAsync("381 more\r\n");
                    return true;
                case "AUTHINFO PASS pw":
                    s.Next("auth");
                    await s.SendAsync("281 ok\r\n");
                    return true;
                default:
                    return false;
            }
        });
        await using var client = await server.ConnectAsync("bob", "pw");
        Assert.True(client.IsAuthenticated);
        Assert.True(client.HasCapability("READER"));
        Assert.True(client.HasCapability("COMPRESS", "DEFLATE"));
        Assert.False(client.HasCapability("AUTHINFO"));
        Assert.False(client.HasCapability("MODE-READER"));
        Assert.Equal(
            new[] { "CAPABILITIES", "MODE READER", "AUTHINFO USER bob", "AUTHINFO PASS pw", "CAPABILITIES" },
            server.Commands.Take(5).ToArray());
        Assert.Single(server.Commands, c => c == "MODE READER");
        Assert.Single(server.Commands, c => c == "AUTHINFO USER bob");
        Assert.Equal(2, server.Commands.Count(c => c == "CAPABILITIES"));
    }

    [Fact]
    public async Task Mode_reader_success_reloads_capabilities()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "CAPABILITIES":
                    await s.SendAsync(s.Counters.ContainsKey("mode")
                        ? "101 caps\r\nVERSION 2\r\nREADER\r\nOVER\r\n.\r\n"
                        : "101 caps\r\nVERSION 2\r\nIHAVE\r\nMODE-READER\r\n.\r\n");
                    return true;
                case "MODE READER":
                    s.Next("mode");
                    await s.SendAsync("200 reader mode\r\n");
                    return true;
                default:
                    return false;
            }
        });
        await using var client = await server.ConnectAsync();
        Assert.True(client.HasCapability("READER"));
        Assert.True(client.HasCapability("OVER"));
        Assert.False(client.HasCapability("IHAVE"));
        Assert.Equal(new[] { "CAPABILITIES", "MODE READER", "CAPABILITIES" }, server.Commands.Take(3).ToArray());
    }

    [Fact]
    public async Task Mode_reader_is_not_followed_by_a_reload_when_capabilities_are_unsupported()
    {
        await using var server = Serve(("CAPABILITIES", "500 unknown\r\n"), ("MODE READER", "200 ok\r\n"));
        await using var client = await server.ConnectAsync();
        Assert.Equal(new[] { "CAPABILITIES", "MODE READER" }, server.Commands.Take(2).ToArray());
        Assert.Single(server.Commands, c => c == "CAPABILITIES");
    }

    [Fact]
    public async Task Repeated_480_after_login_throws_authentication_exception()
    {
        await using var server = Serve(
            ("AUTHINFO USER bob", "381 more\r\n"),
            ("AUTHINFO PASS pw", "281 ok\r\n"),
            ("GROUP g", "480 still no\r\n"));
        using var client = await server.ConnectAsync("bob", "pw");
        var ex = await Assert.ThrowsAsync<NntpAuthenticationException>(() => client.GroupAsync("g"));
        Assert.Equal(480, ex.Code);
        Assert.Equal(2, server.Commands.Count(c => c == "GROUP g"));
    }

    [Theory]
    [InlineData("481 bad user", null, 481)]
    [InlineData("381 pass", "481 no", 481)]
    [InlineData("381 pass", "482 out of sequence", 482)]
    [InlineData("502 not allowed", null, 502)]
    [InlineData("381 pass", "500 what", 500)]
    [InlineData("480 password required", "481 no", 481)]
    [InlineData("480 password required", "480 still no", 480)]
    public async Task Login_failures_throw_authentication_exception(string userReply, string? passReply, int code)
    {
        var script = new List<(string, string)> { ("AUTHINFO USER bob", userReply + "\r\n") };
        if (passReply is not null) script.Add(("AUTHINFO PASS pw", passReply + "\r\n"));
        await using var server = Serve(script.ToArray());
        using var client = new NntpClient(server.Config("bob", "pw"));
        var ex = await Assert.ThrowsAsync<NntpAuthenticationException>(() => client.ConnectAsync());
        Assert.Equal(code, ex.Code);
        Assert.False(client.IsConnected);
        Assert.False(client.IsAuthenticated);
    }

    [Fact]
    public async Task Status_400_during_login_throws_service_unavailable()
    {
        await using var server = Serve(("AUTHINFO USER bob", "400 shutting down\r\n"));
        using var client = new NntpClient(server.Config("bob", "pw"));
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.ConnectAsync());
        Assert.Equal(400, ex.Code);
    }

    [Fact]
    public async Task Reply_480_to_authinfo_user_is_answered_with_the_password_like_381()
    {
        // Not in RFC 4643, but some servers answer AUTHINFO USER with 480 when they want the password
        // (treat it like 381).
        await using var server = Serve(("AUTHINFO USER bob", "480 Password required\r\n"), ("AUTHINFO PASS pw", "281 ok\r\n"));
        await using var client = await server.ConnectAsync("bob", "pw");
        Assert.True(client.IsAuthenticated);
        Assert.Single(server.Commands, c => c == "AUTHINFO USER bob");
        Assert.Single(server.Commands, c => c == "AUTHINFO PASS pw");
    }

    [Fact]
    public async Task Login_accepted_after_user_alone_skips_the_password()
    {
        await using var server = Serve(("AUTHINFO USER bob", "281 welcome\r\n"));
        await using var client = await server.ConnectAsync("bob", "pw");
        Assert.True(client.IsAuthenticated);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("AUTHINFO PASS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Credentials_with_line_breaks_are_never_sent()
    {
        await using var server = Serve(("AUTHINFO USER bob", "381 more\r\n"));
        using var client = new NntpClient(server.Config("bob", "pw\r\nQUIT"));
        await Assert.ThrowsAsync<NntpAuthenticationException>(() => client.ConnectAsync());
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("AUTHINFO", StringComparison.Ordinal) || c == "QUIT");
    }

    [Fact]
    public async Task Mode_reader_is_sent_when_reader_is_not_advertised_and_errors_are_ignored()
    {
        await using var server = Serve(
            ("CAPABILITIES", "101 caps\r\nVERSION 2\r\nIHAVE\r\n.\r\n"),
            ("MODE READER", "502 transit only\r\n"),
            ("GROUP g", "211 0 1 0 g\r\n"));
        await using var client = await server.ConnectAsync();
        Assert.Contains("IHAVE", client.Capabilities);
        Assert.Equal(0, (await client.GroupAsync("g")).Count);
        Assert.Contains("MODE READER", server.Commands);
    }

    [Fact]
    public async Task Mode_reader_400_throws_service_unavailable()
    {
        await using var server = Serve(
            ("CAPABILITIES", "500 unknown\r\n"),
            ("MODE READER", "400 go away\r\n"));
        using var client = new NntpClient(server.Config());
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.ConnectAsync());
        Assert.Equal(400, ex.Code);
    }

    [Fact]
    public async Task Capabilities_480_logs_in_first_and_reloads_them()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "CAPABILITIES":
                    await s.SendAsync(s.Counters.ContainsKey("auth")
                        ? "101 caps\r\nVERSION 2\r\nREADER\r\nOVER\r\n.\r\n"
                        : "480 login first\r\n");
                    return true;
                case "AUTHINFO USER bob":
                    await s.SendAsync("381 more\r\n");
                    return true;
                case "AUTHINFO PASS pw":
                    s.Next("auth");
                    await s.SendAsync("281 ok\r\n");
                    return true;
                default:
                    return false;
            }
        });
        await using var client = await server.ConnectAsync("bob", "pw");
        Assert.True(client.IsAuthenticated);
        Assert.Contains("READER", client.Capabilities);
        Assert.Equal(new[] { "CAPABILITIES", "AUTHINFO USER bob", "AUTHINFO PASS pw", "CAPABILITIES" }, server.Commands.Take(4).ToArray());
        Assert.Equal(2, server.Commands.Count(c => c.StartsWith("AUTHINFO", StringComparison.Ordinal)));
    }

    // ---- overview / list fallbacks -------------------------------------------------------------------------

    [Fact]
    public async Task Overview_420_returns_zero()
    {
        await using var server = Serve(("GROUP g", "211 0 1 0 g\r\n"), ("XOVER 1-5", "420 no articles\r\n"));
        await using var client = await server.ConnectAsync();
        await client.GroupAsync("g");
        Assert.Equal(0, await client.OverviewAsync(1, 5, _ => Assert.Fail("no headers expected")));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Overview_unsupported_entirely_throws_protocol_exception()
    {
        await using var server = Serve(("GROUP g", "211 5 1 5 g\r\n"));
        using var client = await server.ConnectAsync();
        await client.GroupAsync("g");
        var ex = await Assert.ThrowsAsync<NntpProtocolException>(() => client.OverviewAsync(1, 5, _ => { }));
        Assert.Equal(500, ex.Code);
        Assert.Equal(new[] { "XOVER 1-5", "OVER 1-5" }, server.Commands.Where(c => c.Contains("OVER", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task List_active_falls_back_to_list_and_filters_locally()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (line.StartsWith("LIST ACTIVE", StringComparison.Ordinal))
            {
                await s.SendAsync("501 syntax\r\n");
                return true;
            }
            if (line != "LIST") return false;
            await s.SendAsync("215 list\r\nalt.a 10 1 y\r\ncomp.b 5 2 m\r\nbroken\r\nalt.bad x 1 y\r\nalt.c 3 1\r\n\talt.tab\t7\t5\tn\r\n.\r\n");
            return true;
        });
        await using var client = await server.ConnectAsync();
        var groups = new List<NewsGroupInfo>();
        Assert.Equal(3, await client.ListActiveAsync("alt.*", groups.Add));
        Assert.Equal(new[] { "alt.a", "alt.c", "alt.tab" }, groups.Select(g => g.Name).ToArray());
        Assert.Equal(('n', 5L, 7L), (groups[2].Status, groups[2].Low, groups[2].High));
        Assert.Equal(new[] { "LIST ACTIVE alt.*", "LIST" }, server.Commands.Where(c => c.StartsWith("LIST", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task Unsupported_list_newsgroups_returns_nothing()
    {
        await using var server = new ScriptedNntpServer(NoScript); // 500 for everything
        await using var client = await server.ConnectAsync();
        Assert.Equal(0, await client.ListNewsgroupsAsync(null, (_, _) => Assert.Fail("no groups expected")));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task List_newsgroups_tolerates_odd_lines()
    {
        await using var server = Serve(("LIST NEWSGROUPS", "215 descriptions\r\nalt.a\tFirst group\r\nalt.b   Spaces  \r\nalt.c\r\n\r\n..dotted\tStuffed\r\n.\r\n"));
        await using var client = await server.ConnectAsync();
        var result = new List<(string, string)>();
        Assert.Equal(4, await client.ListNewsgroupsAsync(null, (name, description) => result.Add((name, description))));
        Assert.Equal(new[] { ("alt.a", "First group"), ("alt.b", "Spaces"), ("alt.c", ""), (".dotted", "Stuffed") }, result);
    }

    // ---- robustness ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Random_garbage_only_ever_surfaces_as_nntp_exceptions()
    {
        var random = new Random(99);
        var payloads = new List<byte[]>();
        for (int i = 0; i < 30; i++)
        {
            var garbage = new byte[random.Next(1, 3000)];
            random.NextBytes(garbage);
            for (int j = 0; j < garbage.Length; j++) if (random.Next(10) == 0) garbage[j] = (byte)'\n';
            byte[] prefix = (i % 3) switch
            {
                0 => "222 0 <g@x>\r\n"u8.ToArray(),
                1 => Array.Empty<byte>(),
                _ => "222 0 <g@x>\r\n.\r\n"u8.ToArray(),
            };
            payloads.Add(prefix.Concat(garbage).ToArray());
        }

        int index = -1;
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (!line.StartsWith("BODY", StringComparison.Ordinal)) return false;
            await s.SendAsync(payloads[Interlocked.Increment(ref index) % payloads.Count]);
            s.Close();
            return true;
        });
        using var client = new NntpClient(server.Config(timeoutSeconds: 5));
        for (int i = 0; i < payloads.Count; i++)
        {
            await client.ConnectAsync();
            try
            {
                await client.BodyAsync("g@x");
            }
            catch (NntpException)
            {
                // Expected for most payloads; anything else fails the test.
            }
        }
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Server_closing_mid_command_does_not_hang()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (!line.StartsWith("XOVER", StringComparison.Ordinal) && !line.StartsWith("GROUP", StringComparison.Ordinal)) return false;
            if (line.StartsWith("GROUP", StringComparison.Ordinal))
            {
                await s.SendAsync("211 3 1 3 g\r\n");
                return true;
            }
            await s.SendAsync("224 data follows\r\n1\tpartial");
            s.Close();
            return true;
        });
        using var client = await server.ConnectAsync();
        await client.GroupAsync("g");
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<NntpConnectionException>(() => client.OverviewAsync(1, 3, _ => { }));
        Assert.InRange(sw.Elapsed, TimeSpan.Zero, TestTiming.Limit(4_000));
        Assert.False(client.IsConnected);
    }
}
