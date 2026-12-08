using System.Globalization;
using Gleaner.Core.Nntp;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Nntp;

/// <summary>The demo server checked on the wire with a raw byte-level client.</summary>
public sealed class DemoNntpServerTests
{
    private static async Task<RawNntpConnection> OpenAsync(DemoNntpServer server)
    {
        var raw = await RawNntpConnection.OpenAsync(server.Port);
        Assert.Equal("200 Gleaner demo server ready", await raw.ReadLineAsync());
        return raw;
    }

    private static string FirstField(string overviewLine) => overviewLine.Split('\t')[0];

    [Fact]
    public async Task Bodies_are_dot_stuffed_on_the_wire()
    {
        await using var server = NntpTestData.StartServer();
        await using var raw = await OpenAsync(server);

        Assert.Equal("222 0 <part1.test@gleaner>", await raw.CommandAsync("BODY <part1.test@gleaner>"));
        Assert.Equal(new[] { "line one of 1", "..dot line", "...two dots", "last line" }, await raw.ReadTextBlockAsync());

        Assert.Equal("222 0 <special.body@gleaner>", await raw.CommandAsync("BODY <special.body@gleaner>"));
        var wire = await raw.ReadBlockAsync();
        var expected = NntpTestData.SplitCrLfLines(NntpTestData.SpecialBody());
        Assert.Equal(expected.Count, wire.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            var line = expected[i];
            var stuffed = line.Length > 0 && line[0] == (byte)'.' ? new[] { (byte)'.' }.Concat(line).ToArray() : line;
            Assert.Equal(stuffed, wire[i]);
        }

        // A body without a final line end gets one; bare LF becomes CRLF.
        Assert.StartsWith("222", await raw.CommandAsync("BODY <lf.only@gleaner>"));
        Assert.Equal(new[] { "first", "second", "..third", "no newline at end" }, await raw.ReadTextBlockAsync());
    }

    [Fact]
    public async Task Overview_supports_ranges_message_ids_and_the_current_article()
    {
        await using var server = NntpTestData.StartServer();
        await using var raw = await OpenAsync(server);

        Assert.StartsWith("412", await raw.CommandAsync("XOVER 1-5"));
        Assert.Equal("211 30 1 30 alt.binaries.test", await raw.CommandAsync("GROUP alt.binaries.test"));

        async Task<string[]> Numbers(string command)
        {
            Assert.StartsWith("224", await raw.CommandAsync(command));
            return (await raw.ReadTextBlockAsync()).Select(FirstField).ToArray();
        }

        Assert.Equal(new[] { "28", "29", "30" }, await Numbers("XOVER 28-"));
        Assert.Equal(new[] { "5" }, await Numbers("XOVER 5"));
        Assert.Equal(new[] { "2", "3" }, await Numbers("OVER 2-3"));
        Assert.Equal(new[] { "1" }, await Numbers("XOVER"));                        // current article
        Assert.Equal(new[] { "7" }, await Numbers("OVER <part7.test@gleaner>"));
        Assert.Equal(new[] { "0" }, await Numbers("OVER <special.body@gleaner>")); // not in the current group
        Assert.StartsWith("423", await raw.CommandAsync("XOVER 100-200"));
        Assert.StartsWith("423", await raw.CommandAsync("XOVER 5-1"));
        Assert.StartsWith("430", await raw.CommandAsync("OVER <nope@x>"));
        Assert.StartsWith("501", await raw.CommandAsync("XOVER a-b"));

        Assert.StartsWith("224", await raw.CommandAsync("XOVER 1"));
        var fields = Assert.Single(await raw.ReadTextBlockAsync()).Split('\t');
        Assert.Equal(9, fields.Length);
        Assert.Equal("\"file.bin\" yEnc (1/30)", fields[1]);
        Assert.Equal("Poster <poster@example.com>", fields[2]);
        Assert.True(NntpDate.TryParse(fields[3], out var date));
        Assert.Equal(NntpTestData.BaseDate.AddMinutes(1), date);
        Assert.EndsWith(" +0000", fields[3]);
        Assert.Equal("<part1.test@gleaner>", fields[4]);
        Assert.Equal("", fields[5]);
        Assert.True(int.Parse(fields[6], CultureInfo.InvariantCulture) > 0);
        Assert.Equal("4", fields[7]);
        Assert.Equal("Xref: demo.invalid alt.binaries.test:1", fields[8]);

        Assert.Equal("211 30 1 30 alt.binaries.test list follows", await raw.CommandAsync("LISTGROUP alt.binaries.test 3-5"));
        Assert.Equal(new[] { "3", "4", "5" }, await raw.ReadTextBlockAsync());
    }

    [Fact]
    public async Task Articles_by_number_and_message_id_with_proper_status_codes()
    {
        await using var server = NntpTestData.StartServer();
        await using var raw = await OpenAsync(server);

        Assert.StartsWith("412", await raw.CommandAsync("ARTICLE"));
        Assert.StartsWith("412", await raw.CommandAsync("BODY 1"));
        Assert.Equal("211 2 1 2 comp.lang.csharp", await raw.CommandAsync("GROUP comp.lang.csharp"));
        Assert.Equal("223 1 <special.body@gleaner>", await raw.CommandAsync("STAT"));
        Assert.Equal("223 2 <lf.only@gleaner>", await raw.CommandAsync("STAT 2"));
        Assert.Equal("221 2 <lf.only@gleaner>", await raw.CommandAsync("HEAD")); // STAT moved the current article
        var head = await raw.ReadTextBlockAsync();
        Assert.Contains("Subject: bare LF body", head);
        Assert.Contains("Message-ID: <lf.only@gleaner>", head);
        Assert.Contains("Lines: 4", head);
        Assert.Contains("Xref: demo.invalid comp.lang.csharp:2", head);

        Assert.Equal("220 1 <special.body@gleaner>", await raw.CommandAsync("ARTICLE 1"));
        var article = await raw.ReadTextBlockAsync();
        int blank = article.IndexOf("");
        Assert.True(blank > 0);
        Assert.Contains("X-Test: yes", article.Take(blank));
        Assert.Contains("References: <parent@gleaner>", article.Take(blank));

        Assert.Equal("223 0 <part1.test@gleaner>", await raw.CommandAsync("STAT <part1.test@gleaner>")); // other group
        Assert.StartsWith("423", await raw.CommandAsync("BODY 99"));
        Assert.StartsWith("430", await raw.CommandAsync("ARTICLE <missing@x>"));
        Assert.StartsWith("501", await raw.CommandAsync("BODY abc"));
        Assert.Equal("211 0 1 0 alt.test.empty", await raw.CommandAsync("GROUP alt.test.empty"));
        Assert.StartsWith("420", await raw.CommandAsync("ARTICLE"));
        Assert.StartsWith("411", await raw.CommandAsync("GROUP no.such.group"));
        Assert.StartsWith("501", await raw.CommandAsync("GROUP"));
    }

    [Fact]
    public async Task Missing_message_ids_answer_430_and_423()
    {
        var options = new DemoServerOptions();
        options.MissingMessageIds.Add("part2.test@gleaner");
        await using var server = NntpTestData.StartServer(options);
        await using var raw = await OpenAsync(server);
        Assert.StartsWith("430", await raw.CommandAsync("BODY <part2.test@gleaner>"));
        Assert.StartsWith("430", await raw.CommandAsync("STAT <part2.test@gleaner>"));
        Assert.StartsWith("211", await raw.CommandAsync("GROUP alt.binaries.test"));
        Assert.StartsWith("423", await raw.CommandAsync("BODY 2"));
        Assert.StartsWith("222", await raw.CommandAsync("BODY 3"));
        await raw.ReadBlockAsync();
    }

    [Fact]
    public async Task Authinfo_flow_and_480_gating()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { Username = "reader", Password = NntpTestData.Password });
        await using var raw = await OpenAsync(server);

        Assert.StartsWith("480", await raw.CommandAsync("GROUP alt.binaries.test"));
        Assert.StartsWith("480", await raw.CommandAsync("BODY <part1.test@gleaner>"));
        Assert.StartsWith("480", await raw.CommandAsync("LIST"));
        Assert.StartsWith("101", await raw.CommandAsync("CAPABILITIES"));
        Assert.Contains("AUTHINFO USER", await raw.ReadTextBlockAsync());
        Assert.StartsWith("201", await raw.CommandAsync("MODE READER")); // gated only with ModeReaderRequiresAuth
        Assert.StartsWith("111", await raw.CommandAsync("DATE"));
        Assert.StartsWith("482", await raw.CommandAsync("AUTHINFO PASS early"));
        Assert.StartsWith("381", await raw.CommandAsync("AUTHINFO USER reader"));
        Assert.StartsWith("481", await raw.CommandAsync("AUTHINFO PASS wrong"));
        Assert.StartsWith("482", await raw.CommandAsync("AUTHINFO PASS " + NntpTestData.Password)); // USER again first
        Assert.StartsWith("381", await raw.CommandAsync("AUTHINFO USER someone.else"));
        Assert.StartsWith("481", await raw.CommandAsync("AUTHINFO PASS " + NntpTestData.Password));
        Assert.StartsWith("381", await raw.CommandAsync("AUTHINFO USER reader"));
        Assert.StartsWith("281", await raw.CommandAsync("AUTHINFO PASS " + NntpTestData.Password));
        Assert.StartsWith("502", await raw.CommandAsync("AUTHINFO USER reader"));
        Assert.StartsWith("501", await raw.CommandAsync("AUTHINFO SASL PLAIN"));
        Assert.StartsWith("211", await raw.CommandAsync("GROUP alt.binaries.test"));
        Assert.StartsWith("101", await raw.CommandAsync("CAPABILITIES"));
        Assert.DoesNotContain("AUTHINFO USER", await raw.ReadTextBlockAsync());

        var log = server.GetCommandLog();
        Assert.Contains("AUTHINFO PASS ****", log);
        Assert.Contains("AUTHINFO USER reader", log);
        Assert.DoesNotContain(log, c => c.Contains("s3cret", StringComparison.Ordinal) || c.Contains("wrong", StringComparison.Ordinal)
                                        || c.Contains("early", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mode_reader_can_require_authentication()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions
        {
            Username = "reader",
            Password = NntpTestData.Password,
            ModeReaderRequiresAuth = true,
            DisableCapabilities = true,
        });
        await using var raw = await OpenAsync(server);
        Assert.StartsWith("500", await raw.CommandAsync("CAPABILITIES"));
        Assert.StartsWith("480", await raw.CommandAsync("MODE READER"));
        Assert.StartsWith("501", await raw.CommandAsync("MODE STREAM"));
        Assert.StartsWith("381", await raw.CommandAsync("AUTHINFO USER reader"));
        Assert.StartsWith("281", await raw.CommandAsync("AUTHINFO PASS " + NntpTestData.Password));
        Assert.StartsWith("201", await raw.CommandAsync("MODE READER"));
    }

    [Fact]
    public async Task Without_configured_credentials_any_login_is_accepted()
    {
        await using var server = NntpTestData.StartServer();
        await using var raw = await OpenAsync(server);
        Assert.StartsWith("281", await raw.CommandAsync("AUTHINFO USER anybody"));
        Assert.StartsWith("502", await raw.CommandAsync("AUTHINFO PASS whatever"));
        Assert.StartsWith("501", await raw.CommandAsync("AUTHINFO USER"));
    }

    [Fact]
    public async Task Connection_limit_rejects_extra_connections_with_502()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { MaxConnections = 2 });
        var a = await OpenAsync(server);
        await using var b = await OpenAsync(server);
        await using (var c = await RawNntpConnection.OpenAsync(server.Port))
        {
            Assert.Equal("502 Too many connections", await c.ReadLineAsync());
            Assert.Null(await c.ReadLineAsync()); // closed by the server
        }
        Assert.Equal(2, server.ActiveConnections);
        Assert.Equal(3, server.TotalConnections);
        Assert.Equal(2, server.PeakConnections);

        await a.DisposeAsync();
        await NntpTestData.WaitUntilAsync(() => server.ActiveConnections == 1);
        await using var d = await OpenAsync(server);
        Assert.StartsWith("111", await d.CommandAsync("DATE"));
    }

    [Fact]
    public async Task List_variants()
    {
        await using var server = NntpTestData.StartServer();
        await using var raw = await OpenAsync(server);

        Assert.StartsWith("215", await raw.CommandAsync("LIST"));
        Assert.Equal(
            new[] { "alt.binaries.test 30 1 y", "alt.test.empty 0 1 y", "alt.test.other 0 1 y", "comp.lang.csharp 2 1 y", "misc.test 0 1 y" },
            await raw.ReadTextBlockAsync());
        Assert.StartsWith("215", await raw.CommandAsync("LIST ACTIVE comp.*,misc.*"));
        Assert.Equal(new[] { "comp.lang.csharp 2 1 y", "misc.test 0 1 y" }, await raw.ReadTextBlockAsync());
        Assert.StartsWith("215", await raw.CommandAsync("LIST NEWSGROUPS alt.test.*"));
        Assert.Equal(new[] { "alt.test.empty\tNothing here", "alt.test.other\tOther alt group" }, await raw.ReadTextBlockAsync());
        Assert.StartsWith("215", await raw.CommandAsync("LIST NEWSGROUPS comp.lang.csharp"));
        Assert.Equal(new[] { "comp.lang.csharp\tC# discussion, ünïcödé" }, await raw.ReadTextBlockAsync());
        Assert.StartsWith("215", await raw.CommandAsync("LIST OVERVIEW.FMT"));
        Assert.Equal(new[] { "Subject:", "From:", "Date:", "Message-ID:", "References:", ":bytes", ":lines", "Xref:full" },
            await raw.ReadTextBlockAsync());
        Assert.StartsWith("501", await raw.CommandAsync("LIST DISTRIBUTIONS"));
    }

    [Fact]
    public async Task Every_multi_line_block_is_dot_stuffed()
    {
        // RFC 3977 newsgroup-name = 1*wildmat-exact, which includes ".", so a name may start with a dot.
        var hidden = new DemoGroup(".hidden", ".dotted description");
        hidden.Articles.Add(new DemoArticle { MessageId = "h1@x", Subject = ".subject", Body = "body\r\n"u8.ToArray() });
        await using var server = new DemoNntpServer(new[] { hidden, new DemoGroup("a.b", "plain") });
        server.Start();
        await using var raw = await OpenAsync(server);

        Assert.StartsWith("215", await raw.CommandAsync("LIST ACTIVE"));
        Assert.Equal(new[] { "..hidden 1 1 y", "a.b 0 1 y" }, await raw.ReadTextBlockAsync());
        Assert.StartsWith("215", await raw.CommandAsync("LIST"));
        Assert.Equal(new[] { "..hidden 1 1 y", "a.b 0 1 y" }, await raw.ReadTextBlockAsync());
        Assert.StartsWith("215", await raw.CommandAsync("LIST ACTIVE .*"));
        Assert.Equal(new[] { "..hidden 1 1 y" }, await raw.ReadTextBlockAsync());
        Assert.StartsWith("215", await raw.CommandAsync("LIST NEWSGROUPS"));
        Assert.Equal(new[] { "..hidden\t.dotted description", "a.b\tplain" }, await raw.ReadTextBlockAsync());
        Assert.Equal("211 1 1 1 .hidden", await raw.CommandAsync("GROUP .hidden"));
        Assert.StartsWith("224", await raw.CommandAsync("XOVER 1"));
        Assert.StartsWith("1\t.subject\t", Assert.Single(await raw.ReadTextBlockAsync()));

        await using var client = await NntpTestData.ConnectAsync(server);
        var active = new List<string>();
        Assert.Equal(2, await client.ListActiveAsync(".*,a.*", g => active.Add(g.Name)));
        Assert.Equal(new[] { ".hidden", "a.b" }, active);
        Assert.Equal(new NntpGroupInfo(".hidden", 1, 1, 1), await client.GroupAsync(".hidden"));
    }

    [Fact]
    public async Task List_active_lines_are_dot_stuffed_like_every_other_multi_line_block()
    {
        // RFC 3977 newsgroup-name = 1*wildmat-exact, which includes "." (0x2E), so ".hidden" is a valid name that the
        // server dot-stuffs in LIST ACTIVE just as in LIST NEWSGROUPS.
        await using var server = new DemoNntpServer(new[] { new DemoGroup(".hidden", "dot group"), new DemoGroup("a.b", "plain") });
        server.Start();
        await using var client = await NntpTestData.ConnectAsync(server);

        var described = new List<string>();
        await client.ListNewsgroupsAsync(null, (name, _) => described.Add(name));
        Assert.Contains(".hidden", described);

        var active = new List<string>();
        await client.ListActiveAsync(null, g => active.Add(g.Name));
        Assert.Contains(".hidden", active);
    }

    [Fact]
    public async Task Command_log_masks_every_authinfo_secret()
    {
        await using var server = NntpTestData.StartServer();
        await using var raw = await OpenAsync(server);
        Assert.StartsWith("482", await raw.CommandAsync("AUTHINFO\tPASS\tfirst-secret"));
        Assert.StartsWith("501", await raw.CommandAsync("AUTHINFO SASL PLAIN c2Vjb25kLXNlY3JldA=="));
        Assert.StartsWith("501", await raw.CommandAsync("authinfo token third-secret"));

        var log = server.GetCommandLog();
        Assert.Contains("AUTHINFO PASS ****", log);
        Assert.Contains("AUTHINFO SASL ****", log);
        Assert.Contains("AUTHINFO ****", log);
        Assert.DoesNotContain(log, c => c.Contains("secret", StringComparison.Ordinal) || c.Contains("c2Vj", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Misc_commands_and_error_handling()
    {
        await using var server = NntpTestData.StartServer();
        await using var raw = await OpenAsync(server);

        Assert.StartsWith("100", await raw.CommandAsync("HELP"));
        Assert.NotEmpty(await raw.ReadTextBlockAsync());
        Assert.Matches("^111 [0-9]{14}$", await raw.CommandAsync("DATE"));
        Assert.StartsWith("440", await raw.CommandAsync("POST"));
        Assert.StartsWith("440", await raw.CommandAsync("IHAVE <x@y>"));
        Assert.StartsWith("500", await raw.CommandAsync("FROBNICATE"));
        Assert.StartsWith("500", await raw.CommandAsync(""));
        Assert.StartsWith("500", await raw.CommandAsync("COMPRESS DEFLATE")); // not enabled
        Assert.StartsWith("501", await raw.CommandAsync("X" + new string('a', 9000)));
        Assert.StartsWith("111", await raw.CommandAsync("date")); // commands are case-insensitive; still in sync

        // Bare LF command lines are accepted too.
        await raw.SendRawAsync("DATE\n"u8.ToArray());
        Assert.StartsWith("111", await raw.ReadLineAsync());

        Assert.Equal("205 Bye", await raw.CommandAsync("QUIT"));
        Assert.Null(await raw.ReadLineAsync());
        Assert.Contains("(line too long)", server.GetCommandLog());
    }

    [Fact]
    public async Task Fault_injection_drops_the_connection_after_n_bodies()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { DropAfterBodies = 2 });
        await using var raw = await OpenAsync(server);
        for (int i = 1; i <= 2; i++)
        {
            Assert.StartsWith("222", await raw.CommandAsync($"BODY <part{i}.test@gleaner>"));
            await raw.ReadBlockAsync();
        }
        Assert.StartsWith("221", await raw.CommandAsync("HEAD <part3.test@gleaner>")); // HEAD does not count
        await raw.ReadBlockAsync();
        await raw.SendAsync("BODY <part3.test@gleaner>");
        Assert.Null(await raw.ReadLineAsync());
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Response_delay_applies_to_every_answer()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { ResponseDelayMs = 100 });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var raw = await OpenAsync(server);
        Assert.StartsWith("111", await raw.CommandAsync("DATE"));
        Assert.InRange(sw.ElapsedMilliseconds, 180, TestTiming.Ms(10_000));
    }

    [Fact]
    public async Task Articles_can_be_added_while_running()
    {
        await using var server = NntpTestData.StartServer();
        var added = server.AddArticle(NntpTestData.BinGroup,
            new DemoArticle { MessageId = "<new.one@gleaner>", Subject = "new", Body = "hello\r\n"u8.ToArray() });
        Assert.Equal(31, added.Number);
        Assert.Equal("new.one@gleaner", added.MessageId);

        var created = server.AddArticle("alt.brand.new", new DemoArticle { Subject = "first" });
        Assert.Equal(1, created.Number);
        Assert.EndsWith("@demo.invalid", created.MessageId);

        await using var client = await NntpTestData.ConnectAsync(server);
        Assert.Equal(new NntpGroupInfo(NntpTestData.BinGroup, 31, 1, 31), await client.GroupAsync(NntpTestData.BinGroup));
        Assert.Equal("hello\r\n"u8.ToArray(), await client.BodyAsync("new.one@gleaner"));
        Assert.Equal(new NntpGroupInfo("alt.brand.new", 1, 1, 1), await client.GroupAsync("alt.brand.new"));
        Assert.Empty(await client.BodyAsync(created.MessageId));

        Assert.Throws<ArgumentException>(() => server.AddArticle(NntpTestData.BinGroup, new DemoArticle { MessageId = "new.one@gleaner" }));
        Assert.Throws<ArgumentException>(() => server.AddArticle("bad group", new DemoArticle()));
        Assert.Throws<ArgumentException>(() => server.AddArticle("alt.rejected", new DemoArticle { MessageId = "has space@x" }));
        await Assert.ThrowsAsync<NntpNoSuchGroupException>(() => client.GroupAsync("alt.rejected")); // not created
    }

    [Fact]
    public async Task Serves_many_clients_concurrently()
    {
        await using var server = NntpTestData.StartServer();
        var clients = Enumerable.Range(0, 20).Select(async i =>
        {
            await using var client = await NntpTestData.ConnectAsync(server);
            await client.GroupAsync(NntpTestData.BinGroup);
            Assert.NotEmpty(await client.BodyAsync($"part{i % 30 + 1}.test@gleaner"));
            Assert.Equal(30, await client.OverviewAsync(1, 30, _ => { }));
        }).ToArray();
        await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(20, server.TotalConnections);
        await NntpTestData.WaitUntilAsync(() => server.ActiveConnections == 0);
    }

    [Fact]
    public async Task Constructor_validates_input_and_lifecycle_is_safe()
    {
        Assert.Throws<ArgumentException>(() => new DemoNntpServer(new[] { new DemoGroup("a.b"), new DemoGroup("a.b") }));
        Assert.Throws<ArgumentException>(() => new DemoNntpServer(new[] { new DemoGroup("bad name") }));
        var duplicateIds = new DemoGroup("x.y");
        duplicateIds.Articles.Add(new DemoArticle { MessageId = "same@x" });
        duplicateIds.Articles.Add(new DemoArticle { MessageId = "<same@x>" });
        Assert.Throws<ArgumentException>(() => new DemoNntpServer(new[] { duplicateIds }));
        Assert.Throws<ArgumentNullException>(() => new DemoNntpServer(null!));

        var numbered = new DemoGroup("n.g");
        numbered.Articles.Add(new DemoArticle { Number = 100, MessageId = "hundred@x" });
        numbered.Articles.Add(new DemoArticle { MessageId = "next@x" });
        var server = new DemoNntpServer(new[] { numbered });
        server.Start();
        Assert.Throws<InvalidOperationException>(() => server.Start());
        Assert.InRange(server.Port, 1, 65535);
        await using (var client = await NntpTestData.ConnectAsync(server))
        {
            Assert.Equal(new NntpGroupInfo("n.g", 2, 100, 101), await client.GroupAsync("n.g"));
        }
        await server.StopAsync();
        await server.StopAsync();
        await server.DisposeAsync();
    }
}
