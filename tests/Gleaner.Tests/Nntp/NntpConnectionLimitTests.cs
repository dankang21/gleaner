using Gleaner.Core.Nntp;

namespace Gleaner.Tests.Nntp;

/// <summary>
/// Connection-limit replies (back off and retry later) versus credential and account errors (ask the user), plus the
/// masking of AUTHINFO secrets and verb detection for raw commands whose words are separated by other whitespace.
/// </summary>
public sealed class NntpConnectionLimitTests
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

    private static ScriptedNntpServer ServeLogin(string userReply, string? passReply)
    {
        var script = new List<(string, string)> { ("AUTHINFO USER bob", userReply + "\r\n") };
        if (passReply is not null) script.Add(("AUTHINFO PASS pw", passReply + "\r\n"));
        return Serve(script.ToArray());
    }

    // ---- classification --------------------------------------------------------------------------------------

    [Theory]
    [InlineData(502, "Too many connections", true)]
    [InlineData(502, "Too many connections for your account", true)]
    [InlineData(481, "Too many connections from your IP", true)]
    [InlineData(481, "TOO MANY CONNECTIONS", true)]
    [InlineData(482, "Connection limit reached", true)]
    [InlineData(481, "Maximum number of simultaneous connections reached", true)]
    [InlineData(502, "You have reached your maximum connection count", true)]
    [InlineData(481, "Max connections exceeded (20)", true)]
    [InlineData(482, "Too many sessions", true)]
    [InlineData(502, "Concurrent login limit reached", true)]
    [InlineData(481, "Authentication failed", false)]
    [InlineData(482, "Authentication rejected", false)]
    [InlineData(502, "Authentication failed", false)]
    [InlineData(502, "Access denied", false)]
    [InlineData(502, "Command unavailable on this connection", false)]
    [InlineData(502, "Account expired", false)]
    [InlineData(482, "Block account exhausted", false)]
    [InlineData(481, "Too many failed login attempts", false)]
    [InlineData(502, "Account suspended: too many connections from different countries", false)]
    [InlineData(481, "", false)]
    [InlineData(500, "Too many connections", false)] // 500 = unknown command, whatever the text says
    [InlineData(400, "Too many connections", false)] // 400 is always "service unavailable"; handled by code alone
    [InlineData(480, "Too many connections", false)]
    public void Connection_limit_replies_are_recognized_by_code_and_text(int code, string text, bool expected) =>
        Assert.Equal(expected, NntpClient.IsConnectionLimitReply(new NntpResponse(code, text)));

    // ---- login -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("502 Too many connections", null, 502)]
    [InlineData("381 more", "481 Too many connections from your IP", 481)]
    [InlineData("381 more", "482 Connection limit reached", 482)]
    [InlineData("381 more", "502 Maximum number of simultaneous connections exceeded", 502)]
    [InlineData("381 more", "400 Server too busy", 400)]
    public async Task Connection_limit_replies_to_the_login_throw_service_unavailable(string userReply, string? passReply, int code)
    {
        await using var server = ServeLogin(userReply, passReply);
        using var client = new NntpClient(server.Config("bob", "pw"));
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.ConnectAsync());
        Assert.Equal(code, ex.Code);
        Assert.Contains((passReply ?? userReply)[4..], ex.Message);
        Assert.False(client.IsConnected);
        Assert.False(client.IsAuthenticated);
    }

    [Theory]
    [InlineData("381 more", "481 Authentication failed", 481)]
    [InlineData("381 more", "482 Authentication rejected", 482)]
    [InlineData("381 more", "502 Authentication failed", 502)]
    [InlineData("381 more", "502 Account expired", 502)]
    [InlineData("381 more", "482 Block account exhausted", 482)]
    [InlineData("381 more", "481 Too many failed login attempts", 481)]
    [InlineData("502 Command unavailable on this connection", null, 502)]
    public async Task Credential_and_account_errors_stay_authentication_errors(string userReply, string? passReply, int code)
    {
        await using var server = ServeLogin(userReply, passReply);
        using var client = new NntpClient(server.Config("bob", "pw"));
        var ex = await Assert.ThrowsAsync<NntpAuthenticationException>(() => client.ConnectAsync());
        Assert.Equal(code, ex.Code);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Connection_limit_reply_to_capabilities_throws_service_unavailable()
    {
        await using var server = Serve(("CAPABILITIES", "502 Too many connections\r\n"));
        using var client = new NntpClient(server.Config());
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.ConnectAsync());
        Assert.Equal(502, ex.Code);
        Assert.False(client.IsConnected);
        Assert.DoesNotContain("MODE READER", server.Commands);
    }

    [Fact]
    public async Task Connection_limit_reply_to_mode_reader_throws_service_unavailable()
    {
        await using var server = Serve(
            ("CAPABILITIES", "101 caps\r\nVERSION 2\r\nMODE-READER\r\n.\r\n"),
            ("MODE READER", "502 Too many connections, try again later\r\n"));
        using var client = new NntpClient(server.Config());
        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.ConnectAsync());
        Assert.Equal(502, ex.Code);
        Assert.False(client.IsConnected);
    }

    // ---- later in the session ----------------------------------------------------------------------------------

    [Fact]
    public async Task Connection_limit_reply_to_a_login_after_480_throws_service_unavailable()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "AUTHINFO USER bob":
                    await s.SendAsync("381 more\r\n");
                    return true;
                case "AUTHINFO PASS pw":
                    await s.SendAsync(s.Next("pass") == 1 ? "281 ok\r\n" : "481 Too many connections for this account\r\n");
                    return true;
                case "GROUP g":
                    await s.SendAsync("480 log in again\r\n");
                    return true;
                default:
                    return false;
            }
        });
        using var client = await server.ConnectAsync("bob", "pw");
        Assert.True(client.IsAuthenticated);

        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => client.GroupAsync("g"));
        Assert.Equal(481, ex.Code);
        Assert.False(client.IsConnected);
        Assert.Single(server.Commands, c => c == "GROUP g"); // not retried after the refused login
    }

    [Theory]
    [InlineData("481 Too many connections", typeof(NntpServiceUnavailableException), 481)]
    [InlineData("482 Connection limit exceeded", typeof(NntpServiceUnavailableException), 482)]
    [InlineData("482 Authentication commands issued out of sequence", typeof(NntpAuthenticationException), 482)]
    [InlineData("502 Account expired", typeof(NntpServiceUnavailableException), 502)] // 502 to a command: stop using it
    public async Task Limit_replies_to_ordinary_commands_are_classified_by_text(string reply, Type expected, int code)
    {
        await using var server = Serve(("BODY <b@x>", reply + "\r\n"));
        using var client = await server.ConnectAsync();
        var ex = await Assert.ThrowsAnyAsync<NntpException>(() => client.BodyAsync("b@x"));
        Assert.IsType(expected, ex);
        Assert.Equal(code, ex.Code);
        Assert.False(client.IsConnected);
    }

    // ---- AUTHINFO secrets ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("AUTHINFO PASS secret", "AUTHINFO PASS ****")]
    [InlineData("AUTHINFO\tPASS secret", "AUTHINFO PASS ****")]
    [InlineData("  authinfo   pass\tsecret words", "AUTHINFO PASS ****")]
    [InlineData("AUTHINFO\u000Bpass secret", "AUTHINFO PASS ****")]
    [InlineData("AUTHINFO PASS", "AUTHINFO PASS ****")]
    [InlineData("AUTHINFO SASL PLAIN AGJvYgBzZWNyZXQ=", "AUTHINFO SASL ****")]
    [InlineData("AUTHINFO GENERIC md5 secret", "AUTHINFO GENERIC ****")]
    [InlineData("AUTHINFO PASSsecret", "AUTHINFO ****")]
    [InlineData("AUTHINFO X-TOKEN secret", "AUTHINFO ****")]
    [InlineData("AUTHINFO USER bob", "AUTHINFO USER bob")]
    [InlineData("AUTHINFO\tUSER\tbob", "AUTHINFO\tUSER\tbob")]
    [InlineData("AUTHINFO", "AUTHINFO")]
    [InlineData("BODY <a@b>", "BODY <a@b>")]
    [InlineData("  ", "  ")]
    public void Authinfo_secrets_are_masked_for_the_log(string command, string expected) =>
        Assert.Equal(expected, NntpClient.MaskCommand(command));

    [Fact]
    public void Commands_without_secrets_are_returned_unchanged()
    {
        const string command = "GROUP alt.binaries.test";
        Assert.Same(command, NntpClient.MaskCommand(command));
    }

    [Theory]
    [InlineData("AUTHINFO\tPASS hunter2-secret")]
    [InlineData(" AUTHINFO PASS hunter2-secret")]
    [InlineData("authinfo  pass\thunter2-secret")]
    [InlineData("AUTHINFO SASL PLAIN hunter2-secret")]
    public async Task Raw_authinfo_secrets_reach_neither_the_client_nor_the_server_log(string command)
    {
        var log = new CapturingLog();
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server, log);

        var reply = await client.SendCommandAsync(command);
        Assert.InRange(reply.Code, 400, 599); // PASS without USER, or an unsupported variant
        Assert.True(client.IsConnected);
        Assert.Contains("> AUTHINFO ", log.AllText);
        Assert.DoesNotContain("hunter2-secret", log.AllText);
        Assert.DoesNotContain(server.GetCommandLog(), c => c.Contains("hunter2-secret", StringComparison.Ordinal));
    }

    // ---- raw command verbs -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Raw_commands_separated_by_tabs_keep_the_session_in_sync()
    {
        await using var server = NntpTestData.StartServer();
        await using var client = await NntpTestData.ConnectAsync(server);
        await client.GroupAsync(NntpTestData.BinGroup);

        // LISTGROUP answers 211 with a data block: it must be drained although the verb is followed by a TAB.
        Assert.Equal(211, (await client.SendCommandAsync("LISTGROUP\t" + NntpTestData.BinGroup)).Code);
        Assert.Null(client.CurrentGroup);
        Assert.Equal(111, (await client.SendCommandAsync("DATE")).Code);

        await client.GroupAsync(NntpTestData.BinGroup);
        Assert.Equal(211, (await client.SendCommandAsync(" GROUP\t" + NntpTestData.TextGroup)).Code);
        Assert.Null(client.CurrentGroup);
        Assert.Equal(2, (await client.GroupAsync(NntpTestData.TextGroup)).Count);

        Assert.Equal(205, (await client.SendCommandAsync("QUIT\t")).Code);
        Assert.False(client.IsConnected);
    }
}
