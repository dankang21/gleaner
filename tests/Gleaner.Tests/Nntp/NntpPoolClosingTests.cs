using System.Diagnostics;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;

namespace Gleaner.Tests.Nntp;

/// <summary>
/// A connection that is being closed keeps its pool slot until the close has finished, so the pool never has more
/// connections open than its capacity, not even while a QUIT is in flight. Providers that limit connections per account
/// count a connection until it is really closed, and refuse the next one otherwise.
/// </summary>
public sealed class NntpPoolClosingTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Scripted provider account that allows <c>limit</c> open connections. A further connection is refused with
    /// "502 Too many connections" when the limit is still reached after a short grace period (so a socket that was
    /// closed right before reconnecting is not held against the client). QUIT is answered slowly, like a busy server.
    /// </summary>
    private sealed class StrictProvider : IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly List<ScriptedSession> _open = new();
        private int _refused;

        public StrictProvider(int limit, int quitDelayMs = 600)
        {
            Server = new ScriptedNntpServer(
                async (s, line) =>
                {
                    switch (line)
                    {
                        case "QUIT":
                            await Task.Delay(quitDelayMs);
                            await s.SendAsync("205 bye\r\n");
                            s.Close();
                            return true;
                        case "DATE":
                            await s.SendAsync("111 20261204000000\r\n");
                            return true;
                        default:
                            return false;
                    }
                },
                async s =>
                {
                    var grace = Stopwatch.StartNew();
                    while (OpenSessions() >= limit && grace.ElapsedMilliseconds < 250) await Task.Delay(10);
                    bool accepted;
                    lock (_gate)
                    {
                        _open.RemoveAll(x => x.Closed);
                        accepted = _open.Count < limit;
                        if (accepted) _open.Add(s);
                    }
                    if (!accepted)
                    {
                        Interlocked.Increment(ref _refused);
                        await s.SendAsync("502 Too many connections\r\n");
                        s.Close();
                        return;
                    }
                    await s.SendAsync("200 ready\r\n");
                });
        }

        public ScriptedNntpServer Server { get; }

        /// <summary>Connections refused with "502 Too many connections".</summary>
        public int Refused => Volatile.Read(ref _refused);

        public ServerConfig Config(int connections)
        {
            var config = Server.Config();
            config.Connections = connections;
            return config;
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();

        private int OpenSessions()
        {
            lock (_gate)
            {
                _open.RemoveAll(x => x.Closed);
                return _open.Count;
            }
        }
    }

    /// <summary>
    /// Scripted provider account with a limit of ONE connection. A new connection is refused at the greeting with
    /// "502 Too many connections" when the previous connection is still open after a short grace period (so a client
    /// that dropped its socket right before reconnecting is not penalised). QUIT is answered slowly, like a busy server.
    /// </summary>
    private static ScriptedNntpServer StartSingleConnectionServer(int quitDelayMs = 1200)
    {
        var gate = new object();
        ScriptedSession? current = null;
        return new ScriptedNntpServer(
            async (s, line) =>
            {
                if (!line.Equals("QUIT", StringComparison.OrdinalIgnoreCase)) return false;
                await Task.Delay(quitDelayMs);
                await s.SendAsync("205 bye\r\n");
                s.Close();
                return true;
            },
            async s =>
            {
                ScriptedSession? previous;
                lock (gate) previous = current;
                if (previous is not null)
                {
                    var grace = Stopwatch.StartNew();
                    while (!previous.Closed && grace.ElapsedMilliseconds < 250) await Task.Delay(10);
                    if (!previous.Closed)
                    {
                        await s.SendAsync("502 Too many connections\r\n");
                        s.Close();
                        return;
                    }
                }
                lock (gate) current = s;
                await s.SendAsync("200 ready\r\n");
            });
    }

    [Fact]
    public async Task Idle_connection_closed_by_CloseIdle_keeps_its_slot_until_the_quit_is_answered()
    {
        await using var provider = new StrictProvider(limit: 1);
        await using var pool = new NntpConnectionPool(provider.Config(1));
        NntpClient first;
        await using (var lease = await pool.AcquireAsync().WaitAsync(Patience)) first = lease.Client;

        pool.IdleTimeout = TimeSpan.Zero;
        pool.CloseIdle();
        Assert.Equal(0, pool.OpenCount);
        Assert.Equal(1, pool.ClosingCount);

        var next = pool.AcquireAsync();
        Assert.False(next.IsCompleted); // the QUIT is answered after 600 ms
        Assert.Equal(1, pool.WaitingCount);

        pool.IdleTimeout = TimeSpan.FromMinutes(1);
        await using var replacement = await next.WaitAsync(Patience);
        Assert.NotSame(first, replacement.Client);
        Assert.False(first.IsConnected);
        Assert.Equal(0, pool.ClosingCount);
        Assert.Equal(111, (await replacement.Client.SendCommandAsync("DATE")).Code);
        Assert.Equal(0, provider.Refused);
    }

    [Fact]
    public async Task Replacing_an_expired_idle_connection_waits_until_the_old_one_is_closed()
    {
        // Account limit == configured connections (the usual setup). If the pool sent QUIT in the background and
        // connected again at once, two connections of a one-connection pool would be open together and the provider
        // would refuse the replacement.
        await using var server = StartSingleConnectionServer();
        var config = server.Config();
        config.Connections = 1;
        await using var pool = new NntpConnectionPool(config) { IdleTimeout = TimeSpan.FromMilliseconds(50) };

        await using (await pool.AcquireAsync().WaitAsync(Patience))
        {
        }
        // Wait until the idle connection has expired (the pool times it with Environment.TickCount64 from its return).
        long returned = Environment.TickCount64;
        await NntpTestData.WaitUntilAsync(() => Environment.TickCount64 - returned >= (long)pool.IdleTimeout.TotalMilliseconds);

        await using var lease = await pool.AcquireAsync().WaitAsync(Patience);
        Assert.True(lease.Client.IsConnected);
    }

    [Fact]
    public async Task Connections_closed_after_a_settings_change_are_replaced_without_a_backoff()
    {
        // Account limit == configured connections (the usual setup), and both connections are leased when the
        // connection settings change: each is closed with QUIT when it comes back.
        await using var provider = new StrictProvider(limit: 2);
        await using var pool = new NntpConnectionPool(provider.Config(2));
        var a = await pool.AcquireAsync().WaitAsync(Patience);
        var b = await pool.AcquireAsync().WaitAsync(Patience);
        var waiter = pool.AcquireAsync(priority: true);
        await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == 1);

        var changed = pool.Server.Clone();
        changed.TimeoutSeconds = 9;
        pool.Reconfigure(changed);
        var oldClient = a.Client;
        a.Dispose();
        Assert.Equal(1, pool.ClosingCount);
        Assert.Equal(1, pool.OpenCount);
        Assert.False(waiter.IsCompleted);

        await using (var lease = await waiter.WaitAsync(Patience))
        {
            Assert.False(oldClient.IsConnected);
            Assert.Equal(TimeSpan.FromSeconds(9), lease.Client.Timeout);
            Assert.Equal(111, (await lease.Client.SendCommandAsync("DATE")).Code);
        }
        b.Dispose();

        Assert.Equal(0, provider.Refused);
        Assert.Equal(2, pool.EffectiveCapacity); // no needless "too many connections" back-off
    }

    [Fact]
    public async Task Reconfigure_does_not_make_a_waiter_fail_against_a_one_connection_limit()
    {
        await using var server = StartSingleConnectionServer();
        var config = server.Config();
        config.Connections = 1;
        await using var pool = new NntpConnectionPool(config);
        var holder = await pool.AcquireAsync().WaitAsync(Patience);
        var waiter = pool.AcquireAsync();
        await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == 1);

        // A connection setting changes while the only connection is leased: it is closed when it comes back, and
        // the waiter must not be connected while the old connection is still open.
        var changed = pool.Server.Clone();
        changed.TimeoutSeconds = 9;
        pool.Reconfigure(changed);
        holder.Dispose();

        await using var lease = await waiter.WaitAsync(Patience);
        Assert.True(lease.Client.IsConnected);
        Assert.Equal(TimeSpan.FromSeconds(9), lease.Client.Timeout);
    }

    [Fact]
    public async Task Dispose_waits_for_closes_in_progress()
    {
        await using var provider = new StrictProvider(limit: 1);
        var pool = new NntpConnectionPool(provider.Config(1));
        NntpClient client;
        await using (var lease = await pool.AcquireAsync().WaitAsync(Patience)) client = lease.Client;
        pool.IdleTimeout = TimeSpan.Zero;
        pool.CloseIdle();
        Assert.Equal(1, pool.ClosingCount);
        Assert.True(client.IsConnected); // QUIT sent, answer pending

        await pool.DisposeAsync().AsTask().WaitAsync(Patience);
        Assert.Equal(0, pool.ClosingCount);
        Assert.False(client.IsConnected);
        Assert.Contains("QUIT", provider.Server.Commands);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Quit_has_a_total_deadline_so_a_trickling_server_cannot_hold_a_closing_slot()
    {
        // Every byte arrives well within the inactivity timeout, but the whole reply would take about 5 s.
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (line != "QUIT") return false;
            foreach (char c in "205 closing connection - goodbye and have a nice day\r\n")
            {
                await s.SendAsync(c.ToString());
                await Task.Delay(100);
            }
            return true;
        });
        var client = new NntpClient(server.Config()) { Timeout = TimeSpan.FromMilliseconds(400) };
        await client.ConnectAsync();

        var sw = Stopwatch.StartNew();
        await client.QuitAsync().WaitAsync(Patience);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(300), TestTiming.Limit(3_000));
        Assert.False(client.IsConnected);
        client.Dispose();
    }

    [Fact]
    public async Task Connection_limit_at_login_without_other_connections_fails_with_service_unavailable()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "AUTHINFO USER bob":
                    await s.SendAsync("381 more\r\n");
                    return true;
                case "AUTHINFO PASS pw":
                    await s.SendAsync("481 Too many connections for your account\r\n");
                    s.Close();
                    return true;
                default:
                    return false;
            }
        });
        await using var pool = new NntpConnectionPool(server.Config("bob", "pw"));

        var ex = await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => pool.AcquireAsync().WaitAsync(Patience));
        Assert.Equal(481, ex.Code);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.OpenCount);
        Assert.Equal(0, pool.WaitingCount);
        Assert.Equal(pool.Capacity, pool.EffectiveCapacity); // nothing to wait for, so no back-off either
    }

    [Fact]
    public async Task Too_many_connections_reply_to_the_login_triggers_backoff_instead_of_failing_the_waiter()
    {
        // Providers enforce per-account limits when the account is known, i.e. in reply to AUTHINFO.
        // "502 Too many connections", "481/482 ... connection limit" -> lower the
        // connection count and retry later (the pool's back-off), not "bad credentials".
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            switch (line)
            {
                case "AUTHINFO USER bob":
                    await s.SendAsync("381 more\r\n");
                    return true;
                case "AUTHINFO PASS pw":
                    if (s.Index == 0)
                    {
                        await s.SendAsync("281 ok\r\n");
                    }
                    else
                    {
                        await s.SendAsync("502 Too many connections for your account\r\n");
                        s.Close();
                    }
                    return true;
                case "DATE":
                    await s.SendAsync("111 20261204000000\r\n");
                    return true;
                default:
                    return false;
            }
        });
        var config = server.Config("bob", "pw");
        config.Connections = 2;
        await using var pool = new NntpConnectionPool(config);

        var first = await pool.AcquireAsync().WaitAsync(Patience);
        var second = pool.AcquireAsync();
        await NntpTestData.WaitUntilAsync(() => server.Commands.Count(c => c == "AUTHINFO PASS pw") >= 2 || second.IsCompleted);
        first.Dispose();

        await using var lease = await second.WaitAsync(Patience);
        Assert.Equal(111, (await lease.Client.SendCommandAsync("DATE")).Code);
        Assert.Equal(1, pool.EffectiveCapacity);
    }

    [Fact]
    public async Task A_connection_is_only_opened_while_every_other_open_one_fits_in_the_capacity()
    {
        // Every path that closes connections is exercised concurrently: broken leases, idle expiry on reuse,
        // CloseIdle, and settings changes that retire leased and idle connections. At the moment the pool creates a
        // client, the other connected clients (leased, idle, connecting or still closing) must leave room for it.
        const int capacity = 2;
        await using var server = NntpTestData.StartServer();
        var created = new List<NntpClient>();
        int worst = 0;

        NntpClient Create(ServerConfig config)
        {
            lock (created)
            {
                worst = Math.Max(worst, created.Count(c => c.IsConnected));
                var client = new NntpClient(config);
                created.Add(client);
                return client;
            }
        }

        await using var pool = new NntpConnectionPool(NntpTestData.ConfigFor(server.Port, connections: capacity), null, Create)
        {
            IdleTimeout = TimeSpan.FromMilliseconds(15),
        };
        using var stop = new CancellationTokenSource();
        var churn = Task.Run(async () =>
        {
            int seconds = 10;
            while (!stop.IsCancellationRequested)
            {
                var changed = pool.Server.Clone();
                changed.TimeoutSeconds = seconds = seconds == 10 ? 11 : 10;
                pool.Reconfigure(changed);
                pool.CloseIdle();
                await Task.Delay(7);
            }
        });

        var workers = Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            var random = new Random(w);
            for (int i = 0; i < 25; i++)
            {
                await using var lease = await pool.AcquireAsync(priority: random.Next(4) == 0);
                Assert.Equal(111, (await lease.Client.SendCommandAsync("DATE")).Code);
                if (random.Next(5) == 0) lease.MarkBroken();
                if (random.Next(3) == 0) await Task.Delay(random.Next(1, 20));
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(Patience);
        stop.Cancel();
        await churn.WaitAsync(Patience);

        lock (created)
        {
            Assert.InRange(worst, 0, capacity - 1);
            Assert.True(created.Count > capacity, "connections were expected to be replaced");
        }
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.WaitingCount);
    }
}
