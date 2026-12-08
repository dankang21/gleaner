using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Nntp;

/// <summary>NntpClient against the in-process demo server.</summary>
public sealed class NntpClientTests
{
    private const string User = "reader";

    private static DemoServerOptions AuthOptions(bool modeReaderRequiresAuth = false, bool disableCapabilities = false) => new()
    {
        Username = User,
        Password = NntpTestData.Password,
        ModeReaderRequiresAuth = modeReaderRequiresAuth,
        DisableCapabilities = disableCapabilities,
    };

    // ---- connect / greeting / capabilities -----------------------------------------------------------------

    [Fact]
    public async Task Connect_reads_greeting_and_capabilities()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);

        Assert.True(client.IsConnected);
        Assert.Equal("200 Gleaner demo server ready", client.Greeting);
        Assert.Contains("READER", client.Capabilities);
        Assert.Contains("VERSION", client.Capabilities);
        Assert.True(client.HasCapability("over", "msgid"));
        Assert.True(client.HasCapability("LIST", "NEWSGROUPS"));
        Assert.False(client.HasCapability("LIST", "DISTRIBUTIONS"));
        Assert.False(client.HasCapability("COMPRESS"));
        Assert.False(client.IsAuthenticated);
        Assert.False(client.IsCompressed);
        Assert.Null(client.CurrentGroup);
        Assert.InRange(DateTime.UtcNow - client.LastActivityUtc, TimeSpan.Zero, TimeSpan.FromMinutes(1));

        var commands = server.GetCommandLog();
        Assert.Contains("CAPABILITIES", commands);
        Assert.DoesNotContain(commands, c => c.StartsWith("MODE", StringComparison.Ordinal)); // READER is advertised
    }

    [Fact]
    public async Task Greeting_201_is_accepted()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { GreetingCode = 201 });
        await using var client = await NntpTestData.ConnectAsync(server);
        Assert.StartsWith("201 ", client.Greeting);
        Assert.Equal(30, (await client.GroupAsync(NntpTestData.BinGroup)).Count);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(481)]
    [InlineData(502)]
    public async Task Refusing_greeting_throws_service_unavailable(int code)
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { GreetingCode = code });
        using var client = new NntpClient(NntpTestData.ConfigFor(server.Port));
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.ConnectAsync());
        Assert.Equal(code, ex.Code);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Server_connection_limit_is_reported_as_service_unavailable()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { MaxConnections = 1 });
        await using var first = await NntpTestData.ConnectAsync(server);
        using var second = new NntpClient(NntpTestData.ConfigFor(server.Port));
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => second.ConnectAsync());
        Assert.Equal(502, ex.Code);
        Assert.False(second.IsConnected);
        Assert.Equal(30, (await first.GroupAsync(NntpTestData.BinGroup)).Count); // the first session is unaffected
    }

    [Fact]
    public async Task Connecting_to_a_closed_port_throws_connection_exception()
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        using var client = new NntpClient(NntpTestData.ConfigFor(port)) { Timeout = TimeSpan.FromSeconds(1) };
        await Assert.ThrowsAsync<NntpConnectionException>(() => client.ConnectAsync());
        Assert.False(client.IsConnected);

        using var noHost = new NntpClient(new ServerConfig { Host = " ", Port = 119, UseSsl = false });
        await Assert.ThrowsAsync<NntpConnectionException>(() => noHost.ConnectAsync());
        using var badPort = new NntpClient(new ServerConfig { Host = "127.0.0.1", Port = 70000, UseSsl = false });
        await Assert.ThrowsAsync<NntpConnectionException>(() => badPort.ConnectAsync());
    }

    // ---- authentication ------------------------------------------------------------------------------------

    [Fact]
    public async Task Authenticates_and_never_logs_the_password()
    {
        var log = new CapturingLog();
        await using var server = NntpTestData.StartServer(AuthOptions());
        await using (var client = await NntpTestData.ConnectAsync(server, log, User, NntpTestData.Password))
        {
            Assert.True(client.IsAuthenticated);
            // The capability list was read again after the login: AUTHINFO is no longer advertised.
            Assert.False(client.HasCapability("AUTHINFO"));
            Assert.True(client.HasCapability("READER"));
            Assert.Equal(30, (await client.GroupAsync(NntpTestData.BinGroup)).Count);
        }

        var commands = server.GetCommandLog();
        Assert.Equal(2, commands.Count(c => c == "CAPABILITIES"));
        Assert.Contains("AUTHINFO USER " + User, commands);
        Assert.Contains("AUTHINFO PASS ****", commands);
        Assert.DoesNotContain(commands, c => c.Contains("s3cret", StringComparison.Ordinal));
        Assert.Contains("> AUTHINFO PASS ****", log.AllText);
        Assert.DoesNotContain("s3cret", log.AllText);
    }

    [Fact]
    public async Task Wrong_password_throws_authentication_exception()
    {
        var log = new CapturingLog();
        await using var server = NntpTestData.StartServer(AuthOptions());
        using var client = new NntpClient(NntpTestData.ConfigFor(server.Port, User, "wrong password"), log);
        var ex = await Assert.ThrowsAsync<NntpAuthenticationException>(() => client.ConnectAsync());
        Assert.Equal(481, ex.Code);
        Assert.False(client.IsConnected);
        Assert.False(client.IsAuthenticated);
        Assert.DoesNotContain("wrong password", log.AllText);
    }

    [Fact]
    public async Task Missing_credentials_surface_as_authentication_exception()
    {
        await using var server = NntpTestData.StartServer(AuthOptions());
        using var client = await NntpTestData.ConnectAsync(server); // CAPABILITIES works without login
        Assert.Contains("AUTHINFO", client.Capabilities);
        var ex = await Assert.ThrowsAsync<NntpAuthenticationException>(() => client.GroupAsync(NntpTestData.BinGroup));
        Assert.Equal(480, ex.Code);
    }

    [Fact]
    public async Task Mode_reader_480_triggers_login_on_servers_without_capabilities()
    {
        await using var server = NntpTestData.StartServer(AuthOptions(modeReaderRequiresAuth: true, disableCapabilities: true));
        await using var client = await NntpTestData.ConnectAsync(server, null, User, NntpTestData.Password);
        Assert.True(client.IsAuthenticated);
        Assert.Empty(client.Capabilities);
        Assert.Equal(30, (await client.GroupAsync(NntpTestData.BinGroup)).Count);

        // CAPABILITIES (500), MODE READER (480), login; MODE READER is not repeated afterwards.
        Assert.Equal(
            new[] { "CAPABILITIES", "MODE READER", "AUTHINFO USER " + User, "AUTHINFO PASS ****", "GROUP " + NntpTestData.BinGroup },
            server.GetCommandLog().ToArray());
    }

    [Fact]
    public async Task Credentials_are_accepted_by_servers_without_authentication()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server, null, User, NntpTestData.Password);
        Assert.True(client.IsAuthenticated);
        Assert.DoesNotContain("AUTHINFO PASS ****", server.GetCommandLog()); // 281 right after USER
    }

    // ---- GROUP ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Group_reports_counts_and_watermarks()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);

        Assert.Equal(new NntpGroupInfo(NntpTestData.BinGroup, 30, 1, 30), await client.GroupAsync(" " + NntpTestData.BinGroup + " "));
        Assert.Equal(NntpTestData.BinGroup, client.CurrentGroup);
        Assert.Equal(new NntpGroupInfo(NntpTestData.EmptyGroup, 0, 1, 0), await client.GroupAsync(NntpTestData.EmptyGroup));
        Assert.Equal(NntpTestData.EmptyGroup, client.CurrentGroup);
    }

    [Fact]
    public async Task Unknown_group_throws_and_the_connection_stays_usable()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        await client.GroupAsync(NntpTestData.BinGroup);

        var ex = await Assert.ThrowsAsync<NntpNoSuchGroupException>(() => client.GroupAsync("no.such.group"));
        Assert.Equal(411, ex.Code);
        Assert.True(client.IsConnected);
        Assert.Equal(30, (await client.GroupAsync(NntpTestData.BinGroup)).Count);
    }

    [Fact]
    public async Task Invalid_group_names_are_rejected_without_sending_anything()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        foreach (var name in new[] { "", "   ", "two words", "alt.test\r\nQUIT", "tab\tgroup", "nul\0group", new string('a', 1001) })
        {
            await Assert.ThrowsAsync<NntpNoSuchGroupException>(() => client.GroupAsync(name));
        }
        Assert.True(client.IsConnected);
        Assert.DoesNotContain(server.GetCommandLog(), c => c.StartsWith("GROUP", StringComparison.Ordinal) || c == "QUIT");
    }

    // ---- XOVER / OVER --------------------------------------------------------------------------------------

    [Fact]
    public async Task Overview_streams_every_header_with_correct_fields()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        await client.GroupAsync(NntpTestData.BinGroup);

        var headers = new List<ArticleHeader>();
        Assert.Equal(30, await client.OverviewAsync(1, 30, headers.Add));
        Assert.Equal(30, headers.Count);
        for (int i = 1; i <= 30; i++)
        {
            var h = headers[i - 1];
            Assert.Equal(i, h.Number);
            Assert.Equal($"\"file.bin\" yEnc ({i}/30)", h.Subject);
            Assert.Equal("Poster <poster@example.com>", h.From);
            Assert.Equal(NntpTestData.BaseDate.AddMinutes(i), h.DateUtc);
            Assert.Equal(DateTimeKind.Utc, h.DateUtc.Kind);
            Assert.Equal($"part{i}.test@gleaner", h.MessageId);
            Assert.Equal(4, h.Lines);
        }

        // :bytes is the size of the whole article as ARTICLE returns it.
        Assert.Equal((await client.ArticleAsync(headers[0].MessageId)).Length, headers[0].Bytes);
        Assert.Equal((await client.ArticleAsync(headers[29].MessageId)).Length, headers[29].Bytes);
    }

    [Fact]
    public async Task Overview_handles_partial_empty_and_inverted_ranges()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        await client.GroupAsync(NntpTestData.BinGroup);

        var numbers = new List<long>();
        Assert.Equal(6, await client.OverviewAsync(25, 1000, h => numbers.Add(h.Number)));
        Assert.Equal(new long[] { 25, 26, 27, 28, 29, 30 }, numbers);
        Assert.Equal(0, await client.OverviewAsync(31, 40, _ => Assert.Fail("no headers expected")));       // 423
        Assert.Equal(0, await client.OverviewAsync(10, 9, _ => Assert.Fail("no headers expected")));        // no command
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.OverviewAsync(-1, 5, _ => { }));
        Assert.True(client.IsConnected);
        Assert.DoesNotContain("XOVER 10-9", server.GetCommandLog());

        await client.GroupAsync(NntpTestData.EmptyGroup);
        Assert.Equal(0, await client.OverviewAsync(1, 100, _ => Assert.Fail("no headers expected")));
    }

    [Fact]
    public async Task Overview_without_a_selected_group_throws_protocol_exception()
    {
        await using var server = NntpTestData.StartServer();
        using var client = await NntpTestData.ConnectAsync(server);
        var ex = await Assert.ThrowsAsync<NntpProtocolException>(() => client.OverviewAsync(1, 10, _ => { }));
        Assert.Equal(412, ex.Code);
    }

    [Fact]
    public async Task Overview_falls_back_to_OVER_once_XOVER_is_rejected()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { RejectXover = true });
        await using var client = await NntpTestData.ConnectAsync(server);
        await client.GroupAsync(NntpTestData.BinGroup);

        Assert.Equal(10, await client.OverviewAsync(1, 10, _ => { }));
        Assert.Equal(5, await client.OverviewAsync(11, 15, _ => { }));
        Assert.Equal(new[] { "XOVER 1-10", "OVER 1-10", "OVER 11-15" },
            server.GetCommandLog().Where(c => c.Contains("OVER", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public async Task Overview_decodes_utf8_subjects_and_senders()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        await client.GroupAsync(NntpTestData.TextGroup);

        var headers = new List<ArticleHeader>();
        Assert.Equal(2, await client.OverviewAsync(0, long.MaxValue, headers.Add));
        var special = Assert.Single(headers, h => h.MessageId == NntpTestData.SpecialId);
        Assert.Equal("Ünïcödé subject ☃", special.Subject);
        Assert.Equal("Jörg <j@example.com>", special.From);
        Assert.Equal(NntpTestData.BaseDate, special.DateUtc);
        Assert.Equal(NntpTestData.SplitCrLfLines(NntpTestData.SpecialBody()).Count, special.Lines);
    }

    // ---- BODY / ARTICLE / HEAD / STAT ------------------------------------------------------------------------

    [Fact]
    public async Task Body_is_byte_exact_including_dot_lines_and_all_byte_values()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        var expected = NntpTestData.SpecialBody();

        Assert.Equal(expected, await client.BodyAsync(NntpTestData.SpecialId));
        Assert.Equal(expected, await client.BodyAsync("<" + NntpTestData.SpecialId + ">"));

        var writer = new ArrayBufferWriter<byte>();
        Assert.Equal(expected.Length, await client.BodyAsync(NntpTestData.SpecialId, writer));
        Assert.Equal(expected, writer.WrittenSpan.ToArray());
    }

    [Fact]
    public async Task Bare_lf_bodies_are_normalized_to_crlf()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        Assert.Equal("first\r\nsecond\r\n.third\r\nno newline at end\r\n"u8.ToArray(), await client.BodyAsync("lf.only@gleaner"));
    }

    [Fact]
    public async Task Every_binary_article_body_matches()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        for (int i = 1; i <= 30; i++)
        {
            var expected = Encoding.ASCII.GetBytes($"line one of {i}\r\n.dot line\r\n..two dots\r\nlast line\r\n");
            Assert.Equal(expected, await client.BodyAsync($"part{i}.test@gleaner"));
        }
    }

    [Fact]
    public async Task Missing_article_throws_not_found_and_the_connection_stays_usable()
    {
        var options = new DemoServerOptions();
        options.MissingMessageIds.Add("part3.test@gleaner");
        await using var server = NntpTestData.StartServer(options);
        await using var client = await NntpTestData.ConnectAsync(server);

        var ex = await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.BodyAsync("part3.test@gleaner"));
        Assert.Equal(430, ex.Code);
        Assert.True(client.IsConnected);
        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.ArticleAsync("part3.test@gleaner"));
        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.HeadAsync("<part3.test@gleaner>"));
        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.BodyAsync("never.posted@nowhere"));
        Assert.False(await client.StatAsync("part3.test@gleaner"));
        Assert.True(client.IsConnected);
        Assert.NotEmpty(await client.BodyAsync("part4.test@gleaner"));

        lock (options.MissingMessageIds) options.MissingMessageIds.Remove("part3.test@gleaner");
        Assert.True(await client.StatAsync("part3.test@gleaner"));
    }

    [Fact]
    public async Task Impossible_message_ids_are_rejected_without_sending_anything()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        string[] ids = { "", "<>", "   ", "has space@x", "a@b>\r\nQUIT", "nul\0@x", "<<double@x>>", "del\u007f@x", new string('a', 249) };
        foreach (var id in ids)
        {
            var ex = await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.BodyAsync(id));
            Assert.Equal(430, ex.Code);
            await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.ArticleAsync(id));
            await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.HeadAsync(id));
            Assert.False(await client.StatAsync(id));
        }
        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.BodyAsync(null!));
        Assert.True(client.IsConnected);
        Assert.Equal(new[] { "CAPABILITIES" }, server.GetCommandLog());
    }

    [Fact]
    public async Task Article_is_head_plus_blank_line_plus_body()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        var body = NntpTestData.SpecialBody();
        var article = await client.ArticleAsync(NntpTestData.SpecialId);
        var head = await client.HeadAsync(NntpTestData.SpecialId);

        Assert.Equal(head.Length + 2 + body.Length, article.Length);
        Assert.Equal(head, article[..head.Length]);
        Assert.Equal("\r\n"u8.ToArray(), article[head.Length..(head.Length + 2)]);
        Assert.Equal(body, article[(head.Length + 2)..]);

        string headText = Encoding.UTF8.GetString(head);
        Assert.Contains("Message-ID: <special.body@gleaner>\r\n", headText);
        Assert.Contains("Subject: Ünïcödé subject ☃\r\n", headText);
        Assert.Contains("References: <parent@gleaner>\r\n", headText);
        Assert.Contains("X-Test: yes\r\n", headText);
        Assert.Contains("Newsgroups: comp.lang.csharp\r\n", headText);
        Assert.EndsWith("\r\n", headText);

        var writer = new ArrayBufferWriter<byte>();
        Assert.Equal(article.Length, await client.ArticleAsync(NntpTestData.SpecialId, writer));
        Assert.Equal(article, writer.WrittenSpan.ToArray());

        Assert.True(await client.StatAsync(NntpTestData.SpecialId));
        Assert.True(await client.StatAsync("<part1.test@gleaner>"));
    }

    [Fact]
    public async Task Oversized_article_is_refused_and_the_connection_closed()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        client.MaxArticleBytes = 100;
        await Assert.ThrowsAsync<NntpProtocolException>(() => client.BodyAsync(NntpTestData.SpecialId));
        Assert.False(client.IsConnected);

        Assert.Throws<ArgumentOutOfRangeException>(() => client.MaxArticleBytes = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => client.Timeout = TimeSpan.Zero);
        client.Timeout = TimeSpan.FromDays(30);
        Assert.Equal(TimeSpan.FromDays(1), client.Timeout);
    }

    // ---- LIST --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task List_active_with_and_without_wildmat()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);

        var all = new List<NewsGroupInfo>();
        Assert.Equal(5, await client.ListActiveAsync(null, all.Add));
        Assert.Equal(new[] { "alt.binaries.test", "alt.test.empty", "alt.test.other", "comp.lang.csharp", "misc.test" },
            all.Select(g => g.Name).ToArray());
        Assert.Equal((1L, 30L, 'y'), (all[0].Low, all[0].High, all[0].Status));
        Assert.Equal((1L, 0L), (all[1].Low, all[1].High));
        Assert.Equal(0, all[1].EstimatedCount);

        var alt = new List<string>();
        Assert.Equal(3, await client.ListActiveAsync("alt.*", g => alt.Add(g.Name)));
        Assert.Equal(new[] { "alt.binaries.test", "alt.test.empty", "alt.test.other" }, alt);

        var negated = new List<string>();
        Assert.Equal(1, await client.ListActiveAsync("alt.*,!alt.test.*", g => negated.Add(g.Name)));
        Assert.Equal(new[] { "alt.binaries.test" }, negated);

        Assert.Equal(0, await client.ListActiveAsync("nothing.*", _ => Assert.Fail("no groups expected")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.ListActiveAsync("two words", _ => { }));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task List_newsgroups_returns_descriptions()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);

        var descriptions = new Dictionary<string, string>();
        Assert.Equal(5, await client.ListNewsgroupsAsync(null, (name, description) => descriptions[name] = description));
        Assert.Equal("C# discussion, ünïcödé", descriptions[NntpTestData.TextGroup]);
        Assert.Equal("Binary test group", descriptions[NntpTestData.BinGroup]);
        Assert.Equal("Nothing here", descriptions[NntpTestData.EmptyGroup]);

        var misc = new List<string>();
        Assert.Equal(1, await client.ListNewsgroupsAsync("misc.*", (name, _) => misc.Add(name)));
        Assert.Equal(new[] { NntpTestData.MiscGroup }, misc);
    }

    // ---- timeouts, cancellation, failures ----------------------------------------------------------------------

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Unresponsive_server_times_out_with_connection_exception()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { ResponseDelayMs = 30_000 });
        using var client = new NntpClient(NntpTestData.ConfigFor(server.Port)) { Timeout = TimeSpan.FromMilliseconds(500) };
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<NntpConnectionException>(() => client.ConnectAsync());
        sw.Stop();
        Assert.Contains("Timed out", ex.Message);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(400), TestTiming.Limit(10_000));
        Assert.False(client.IsConnected);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Timeout_mid_session_closes_the_connection_and_reconnect_recovers()
    {
        await using var server = NntpTestData.StartServer();
        using var client = new NntpClient(NntpTestData.ConfigFor(server.Port, timeoutSeconds: 1));
        Assert.Equal(TimeSpan.FromSeconds(1), client.Timeout);
        await client.ConnectAsync();

        server.Options.ResponseDelayMs = 30_000;
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<NntpConnectionException>(() => client.GroupAsync(NntpTestData.BinGroup));
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(800), TestTiming.Limit(10_000));
        Assert.False(client.IsConnected);
        Assert.Null(client.CurrentGroup);

        server.Options.ResponseDelayMs = 0;
        await client.ConnectAsync();
        Assert.Equal(30, (await client.GroupAsync(NntpTestData.BinGroup)).Count);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Caller_cancellation_throws_operation_canceled_not_connection_exception()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { ResponseDelayMs = 30_000 });
        using var client = new NntpClient(NntpTestData.ConfigFor(server.Port, timeoutSeconds: 20));

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
        {
            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(cts.Token));
            Assert.Equal(cts.Token, ex.CancellationToken);
            Assert.InRange(sw.Elapsed, TimeSpan.Zero, TestTiming.Limit(10_000));
            Assert.False(client.IsConnected);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(new CancellationToken(canceled: true)));

        // Cancellation in the middle of a session also closes the (now out of sync) connection.
        server.Options.ResponseDelayMs = 0;
        await client.ConnectAsync();
        server.Options.ResponseDelayMs = 30_000;
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.BodyAsync(NntpTestData.SpecialId, cts.Token));
        }
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Dropped_connection_throws_connection_exception_and_reconnect_recovers()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { DropAfterBodies = 1 });
        using var client = await NntpTestData.ConnectAsync(server);
        Assert.NotEmpty(await client.BodyAsync("part1.test@gleaner"));
        await Assert.ThrowsAsync<NntpConnectionException>(() => client.BodyAsync("part2.test@gleaner"));
        Assert.False(client.IsConnected);
        await Assert.ThrowsAsync<NntpConnectionException>(() => client.GroupAsync(NntpTestData.BinGroup)); // not connected

        await client.ConnectAsync();
        Assert.NotEmpty(await client.BodyAsync("part2.test@gleaner"));
    }

    [Fact]
    public async Task Concurrent_calls_are_rejected_instead_of_corrupting_the_session()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        server.Options.ResponseDelayMs = 300;
        var first = client.GroupAsync(NntpTestData.BinGroup);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GroupAsync(NntpTestData.TextGroup));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.BodyAsync(NntpTestData.SpecialId));
        Assert.Equal(30, (await first).Count);
        server.Options.ResponseDelayMs = 0;
        Assert.True(client.IsConnected);
        Assert.Equal(NntpTestData.SpecialBody(), await client.BodyAsync(NntpTestData.SpecialId));
    }

    [Fact]
    public async Task Quit_and_dispose()
    {
        await using var server = NntpTestData.StartServer();
        var client = await NntpTestData.ConnectAsync(server);
        await client.QuitAsync();
        Assert.False(client.IsConnected);
        Assert.Contains("QUIT", server.GetCommandLog());
        await client.QuitAsync(); // nothing to do

        await client.ConnectAsync();
        Assert.True(client.IsConnected);
        await client.DisposeAsync();
        Assert.False(client.IsConnected);
        Assert.Equal(2, server.GetCommandLog().Count(c => c == "QUIT"));

        client.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GroupAsync(NntpTestData.BinGroup));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ConnectAsync());
        await NntpTestData.WaitUntilAsync(() => server.ActiveConnections == 0);
    }

    [Fact]
    public async Task Raw_commands_keep_the_session_in_sync()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);

        var date = await client.SendCommandAsync("DATE");
        Assert.Equal(111, date.Code);
        Assert.Matches("^[0-9]{14}$", date.Text);
        Assert.Equal(100, (await client.SendCommandAsync("HELP")).Code);              // multi-line block drained
        Assert.Equal(215, (await client.SendCommandAsync("LIST OVERVIEW.FMT")).Code); // multi-line block drained
        Assert.Equal(211, (await client.SendCommandAsync("LISTGROUP " + NntpTestData.BinGroup)).Code);
        Assert.Equal(111, (await client.SendCommandAsync("DATE")).Code);

        await client.GroupAsync(NntpTestData.BinGroup);
        Assert.Equal(211, (await client.SendCommandAsync("GROUP " + NntpTestData.TextGroup)).Code);
        Assert.Null(client.CurrentGroup); // a raw GROUP cannot be tracked
        Assert.Equal(500, (await client.SendCommandAsync("FROBNICATE")).Code);
        await Assert.ThrowsAsync<ArgumentException>(() => client.SendCommandAsync("DATE\r\nQUIT"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SendCommandAsync(""));
        Assert.True(client.IsConnected);

        Assert.Equal(205, (await client.SendCommandAsync("QUIT")).Code);
        Assert.False(client.IsConnected);
    }

    // ---- compression and TLS -----------------------------------------------------------------------------------

    [Fact]
    public async Task Deflate_compression_is_negotiated_and_transparent()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { EnableCompression = true });
        var config = NntpTestData.ConfigFor(server.Port);
        config.UseHeaderCompression = true;
        await using var client = new NntpClient(config);
        await client.ConnectAsync();
        Assert.True(client.IsCompressed);
        Assert.Contains("COMPRESS DEFLATE", server.GetCommandLog());

        await client.GroupAsync(NntpTestData.BinGroup);
        Assert.Equal(30, await client.OverviewAsync(1, 30, _ => { }));
        Assert.Equal(NntpTestData.SpecialBody(), await client.BodyAsync(NntpTestData.SpecialId));
        var names = new List<string>();
        Assert.Equal(5, await client.ListActiveAsync(null, g => names.Add(g.Name)));
        await Assert.ThrowsAsync<NntpArticleNotFoundException>(() => client.BodyAsync("never.posted@nowhere"));
        Assert.Equal(NntpTestData.SpecialBody(), await client.BodyAsync(NntpTestData.SpecialId));

        await client.QuitAsync();
        Assert.False(client.IsConnected);
        Assert.False(client.IsCompressed);
    }

    [Fact]
    public async Task Compression_is_only_requested_when_enabled()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { EnableCompression = true });
        await using var client = await NntpTestData.ConnectAsync(server);
        Assert.True(client.HasCapability("COMPRESS", "DEFLATE"));
        Assert.False(client.IsCompressed);
        Assert.DoesNotContain("COMPRESS DEFLATE", server.GetCommandLog());

        // Enabled in the settings but not offered by the server: plain session.
        await using var plainServer = NntpTestData.StartServer();
        var config = NntpTestData.ConfigFor(plainServer.Port);
        config.UseHeaderCompression = true;
        await using var plain = new NntpClient(config);
        await plain.ConnectAsync();
        Assert.False(plain.IsCompressed);
        Assert.Equal(30, (await plain.GroupAsync(NntpTestData.BinGroup)).Count);
    }

    [Fact]
    public async Task Tls_works_and_untrusted_certificates_are_rejected_by_default()
    {
        using var certificate = CreateSelfSignedCertificate();
        await using var server = NntpTestData.StartServer(new DemoServerOptions { TlsCertificate = certificate });

        var config = NntpTestData.ConfigFor(server.Port);
        config.UseSsl = true;
        using (var strict = new NntpClient(config))
        {
            var ex = await Assert.ThrowsAsync<NntpConnectionException>(() => strict.ConnectAsync());
            Assert.Contains("TLS", ex.Message);
            Assert.False(strict.IsConnected);
        }

        config.AllowInvalidCertificate = true;
        await using var client = new NntpClient(config);
        await client.ConnectAsync();
        Assert.True(client.IsConnected);
        Assert.Equal(NntpTestData.SpecialBody(), await client.BodyAsync(NntpTestData.SpecialId));
        await client.GroupAsync(NntpTestData.BinGroup);
        Assert.Equal(30, await client.OverviewAsync(1, 30, _ => { }));
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var ephemeral = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        // SChannel cannot use an ephemeral key for a server certificate: round-trip through PKCS#12.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    [Fact]
    public void Status_lines_are_parsed_strictly()
    {
        Assert.Equal(new NntpResponse(211, "1 2 3 g"), NntpClient.ParseStatusLine("211 1 2 3 g"u8));
        Assert.Equal(new NntpResponse(223, ""), NntpClient.ParseStatusLine("223"u8));
        Assert.Equal(new NntpResponse(200, "tab"), NntpClient.ParseStatusLine("200\ttab"u8));
        Assert.Equal("205 bye", new NntpResponse(205, "bye").ToString());
        foreach (var bad in new[] { "", "20", "abc", "2x0 no", "2000 too long", "-20 x" })
        {
            Assert.Throws<NntpProtocolException>(() => NntpClient.ParseStatusLine(Encoding.ASCII.GetBytes(bad)));
        }
    }

    [Fact]
    public void Active_lines_are_parsed_leniently()
    {
        Assert.True(NntpClient.TryParseActiveLine("alt.binaries.x 0000012345 0000000100 m"u8, out var info));
        Assert.Equal(("alt.binaries.x", 100L, 12345L, 'm'), (info.Name, info.Low, info.High, info.Status));
        Assert.True(NntpClient.TryParseActiveLine("\tgrp\t5\t1"u8, out var tabs));
        Assert.Equal(("grp", 1L, 5L, 'y'), (tabs.Name, tabs.Low, tabs.High, tabs.Status));
        Assert.True(NntpClient.TryParseActiveLine("big 99999999999999999999999 1 y"u8, out var big));
        Assert.Equal(long.MaxValue, big.High);
        Assert.False(NntpClient.TryParseActiveLine(""u8, out _));
        Assert.False(NntpClient.TryParseActiveLine("only.name"u8, out _));
        Assert.False(NntpClient.TryParseActiveLine("name x 1 y"u8, out _));
        Assert.False(NntpClient.TryParseActiveLine("name 1 -1 y"u8, out _));
    }

    [Fact]
    public void Message_ids_are_bracketed_and_validated()
    {
        Assert.True(NntpClient.TryFormatMessageId("a@b", out var plain));
        Assert.Equal("<a@b>", plain);
        Assert.True(NntpClient.TryFormatMessageId(" <a@b> ", out var bracketed));
        Assert.Equal("<a@b>", bracketed);
        Assert.True(NntpClient.TryFormatMessageId("ünï@côdé", out var unicode));
        Assert.Equal("<ünï@côdé>", unicode);
        Assert.True(NntpClient.TryFormatMessageId(new string('x', 248), out _));
        Assert.False(NntpClient.TryFormatMessageId(new string('x', 249), out _));
        Assert.False(NntpClient.TryFormatMessageId(new string('ü', 130), out _)); // 260 UTF-8 bytes
        Assert.False(NntpClient.TryFormatMessageId(null, out _));
        Assert.False(NntpClient.TryFormatMessageId("a b@c", out _));
    }

    [Fact]
    public void Constructor_and_defaults()
    {
        Assert.Throws<ArgumentNullException>(() => new NntpClient(null!));
        var config = new ServerConfig { Host = "news.example", TimeoutSeconds = 0 };
        using var client = new NntpClient(config);
        Assert.Same(config, client.Server);
        Assert.Equal(TimeSpan.FromSeconds(60), client.Timeout);
        Assert.Equal(256 * 1024 * 1024, client.MaxArticleBytes);
        Assert.False(client.IsConnected);
        Assert.Null(client.Greeting);
        Assert.Empty(client.Capabilities);
        Assert.Equal(DateTime.MinValue.Ticks, client.LastActivityUtc.Ticks);
        Assert.Equal(DateTimeKind.Utc, client.LastActivityUtc.Kind);
        Assert.False(client.IsIdleConnectionAlive());
    }
}
