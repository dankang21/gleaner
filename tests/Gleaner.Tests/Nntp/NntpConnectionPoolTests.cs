using System.Diagnostics;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Nntp;

public sealed class NntpConnectionPoolTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static ServerConfig Config(DemoNntpServer server, int connections) =>
        NntpTestData.ConfigFor(server.Port, connections: connections);

    private static void UpdateMax(ref int max, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref max)))
        {
            if (Interlocked.CompareExchange(ref max, value, seen) == seen) return;
        }
    }

    [Fact]
    public async Task Fifty_concurrent_acquirers_never_exceed_capacity()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 4));
        int current = 0, peak = 0;

        var workers = Enumerable.Range(0, 50).Select(i => Task.Run(async () =>
        {
            await using var lease = await pool.AcquireAsync(priority: i % 5 == 0);
            UpdateMax(ref peak, Interlocked.Increment(ref current));
            try
            {
                Assert.InRange(pool.ActiveCount, 1, 4);
                Assert.InRange(pool.OpenCount, 1, 4);
                await lease.Client.GroupAsync(NntpTestData.BinGroup);
                Assert.NotEmpty(await lease.Client.BodyAsync($"part{i % 30 + 1}.test@gleaner"));
            }
            finally
            {
                Interlocked.Decrement(ref current);
            }
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(Patience);

        Assert.InRange(peak, 1, 4);
        Assert.InRange(server.PeakConnections, 1, 4);
        Assert.InRange(server.TotalConnections, 1, 4); // connections are reused, not reopened
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.WaitingCount);
        Assert.InRange(pool.OpenCount, 1, 4);
    }

    [Fact]
    public async Task Priority_waiters_are_served_first_and_fifo_within_their_class()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 1));
        var holder = await pool.AcquireAsync();
        var order = new List<string>();

        async Task WaitAndRecord(string name, bool priority)
        {
            await using var lease = await pool.AcquireAsync(priority);
            lock (order) order.Add(name);
            await lease.Client.SendCommandAsync("DATE");
        }

        var waiters = new List<Task>();
        foreach (var (name, priority) in new[] { ("normal-1", false), ("priority-1", true), ("normal-2", false), ("priority-2", true) })
        {
            int before = pool.WaitingCount;
            waiters.Add(WaitAndRecord(name, priority));
            await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == before + 1);
        }

        holder.Dispose();
        await Task.WhenAll(waiters).WaitAsync(Patience);
        Assert.Equal(new[] { "priority-1", "priority-2", "normal-1", "normal-2" }, order);
        Assert.Equal(1, server.TotalConnections);
    }

    [Fact]
    public async Task Healthy_connections_are_reused_and_broken_ones_closed()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 2));

        NntpClient first;
        await using (var lease = await pool.AcquireAsync()) first = lease.Client;
        Assert.Equal(1, pool.OpenCount);
        Assert.Equal(0, pool.ActiveCount);

        await using (var lease = await pool.AcquireAsync())
        {
            Assert.Same(first, lease.Client);
            Assert.False(lease.IsBroken);
            lease.MarkBroken();
            Assert.True(lease.IsBroken);
        }
        Assert.Equal(0, pool.OpenCount);
        Assert.False(first.IsConnected);

        await using (var lease = await pool.AcquireAsync())
        {
            Assert.NotSame(first, lease.Client);
            Assert.True(lease.Client.IsConnected);
        }
        Assert.Equal(2, server.TotalConnections);
    }

    [Fact]
    public async Task Connections_that_failed_or_were_closed_are_not_returned_to_the_pool()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { DropAfterBodies = 1 });
        await using var pool = new NntpConnectionPool(Config(server, 2));

        NntpClient quitted;
        await using (var lease = await pool.AcquireAsync())
        {
            quitted = lease.Client;
            await quitted.QuitAsync();
        }
        Assert.Equal(0, pool.OpenCount);

        NntpClient failed;
        await using (var lease = await pool.AcquireAsync())
        {
            failed = lease.Client;
            Assert.NotSame(quitted, failed);
            await failed.BodyAsync("part1.test@gleaner");
            await Assert.ThrowsAsync<NntpConnectionException>(() => failed.BodyAsync("part2.test@gleaner"));
            // Not marked broken by the caller: the pool notices that the client closed itself.
        }
        Assert.Equal(0, pool.OpenCount);

        await using (var lease = await pool.AcquireAsync())
        {
            Assert.NotSame(failed, lease.Client);
            Assert.NotEmpty(await lease.Client.BodyAsync("part1.test@gleaner"));
        }
    }

    [Fact]
    public async Task Failed_connect_releases_the_slot_for_the_next_waiter()
    {
        await using var good = NntpTestData.StartServer();
        await using var bad = new ScriptedNntpServer((_, _) => Task.FromResult(false), async s =>
        {
            await Task.Delay(200);
            s.Close(); // hang up instead of greeting
        });
        int calls = 0;
        await using var pool = new NntpConnectionPool(Config(good, 1), null,
            config => new NntpClient(Interlocked.Increment(ref calls) == 1 ? bad.Config() : config));

        var first = pool.AcquireAsync();
        await NntpTestData.WaitUntilAsync(() => Volatile.Read(ref calls) == 1);
        var second = pool.AcquireAsync();
        Assert.Equal(1, pool.WaitingCount);

        await Assert.ThrowsAsync<NntpConnectionException>(() => first.WaitAsync(Patience));
        await using (var lease = await second.WaitAsync(Patience))
        {
            Assert.True(lease.Client.IsConnected);
            Assert.Equal(1, pool.ActiveCount);
        }
        Assert.Equal(2, calls);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(1, pool.OpenCount);
    }

    [Fact]
    public async Task Server_connection_limit_triggers_backoff_without_failing_waiters()
    {
        var log = new CapturingLog();
        await using var server = NntpTestData.StartServer(new DemoServerOptions { MaxConnections = 2 });
        await using var pool = new NntpConnectionPool(Config(server, 6), log);

        var workers = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            await using var lease = await pool.AcquireAsync();
            await lease.Client.GroupAsync(NntpTestData.BinGroup);
            Assert.NotEmpty(await lease.Client.BodyAsync($"part{i + 1}.test@gleaner"));
            await Task.Delay(20);
        })).ToArray();
        await Task.WhenAll(workers).WaitAsync(Patience);

        Assert.Equal(6, pool.Capacity);
        Assert.InRange(pool.EffectiveCapacity, 1, 2);
        Assert.InRange(server.PeakConnections, 1, 2);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.WaitingCount);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("refused a connection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Backoff_ends_after_its_duration_and_capacity_comes_back_one_connection_at_a_time()
    {
        var options = new DemoServerOptions { MaxConnections = 1 };
        await using var server = NntpTestData.StartServer(options);
        await using var pool = new NntpConnectionPool(Config(server, 3)) { BackoffDuration = TimeSpan.FromMilliseconds(300) };
        var first = await pool.AcquireAsync();
        var second = pool.AcquireAsync(); // refused by the server, waits for the first connection
        await NntpTestData.WaitUntilAsync(() => pool.EffectiveCapacity == 1);
        first.Dispose();
        await using (var lease = await second.WaitAsync(Patience))
        {
            Assert.True(lease.Client.IsConnected);
        }

        await Task.Delay(400);
        pool.CloseIdle(); // also re-evaluates the back-off: its end opens one more slot, not all of them
        Assert.Equal(2, pool.EffectiveCapacity);

        // The server takes more connections again: each new connection it accepts opens one more slot.
        options.MaxConnections = 0;
        await using var reused = await pool.AcquireAsync().WaitAsync(Patience); // the idle connection
        await using var opened = await pool.AcquireAsync().WaitAsync(Patience); // a new one, accepted
        Assert.True(opened.Client.IsConnected);
        Assert.Equal(3, pool.EffectiveCapacity);
    }

    [Fact]
    public async Task A_limit_still_in_force_costs_one_refused_connection_per_cooldown_and_one_warning()
    {
        var log = new CapturingLog();
        await using var server = NntpTestData.StartServer(new DemoServerOptions { MaxConnections = 1 });
        await using var pool = new NntpConnectionPool(Config(server, 4), log) { BackoffDuration = TimeSpan.FromMilliseconds(100) };
        await using var held = await pool.AcquireAsync().WaitAsync(Patience);
        using var stop = new CancellationTokenSource();
        var waiters = Enumerable.Range(0, 3).Select(_ => pool.AcquireAsync(priority: false, stop.Token)).ToArray();
        await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == 3 && pool.EffectiveCapacity == 1);
        int refusedFirst = server.TotalConnections - 1;

        // Several cool-downs end while the limit is still in force.
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 700)
        {
            pool.CloseIdle();
            await Task.Delay(10);
        }
        int refusedLater = server.TotalConnections - 1 - refusedFirst;
        stop.Cancel();
        foreach (var waiter in waiters)
        {
            // Cancelled while waiting; or, rarely, refused at the very moment of the cancellation.
            var error = await Record.ExceptionAsync(() => waiter);
            Assert.True(error is OperationCanceledException or NntpServiceUnavailableException, error?.ToString());
        }

        // About one per cool-down, not all three waiting slots at every cool-down end.
        Assert.InRange(refusedLater, 1, 10);
        Assert.InRange(pool.EffectiveCapacity, 1, 2);
        var warnings = log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.True(warnings.Count <= 2, string.Join(Environment.NewLine, warnings.Select(w => w.Message)));
        Assert.All(warnings, w => Assert.Contains("refused a connection", w.Message, StringComparison.Ordinal));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("refused a connection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_learned_limit_survives_a_settings_change_that_keeps_the_connection_settings()
    {
        var options = new DemoServerOptions { MaxConnections = 1 };
        await using var server = NntpTestData.StartServer(options);
        await using var pool = new NntpConnectionPool(Config(server, 3)) { BackoffDuration = TimeSpan.FromMilliseconds(50) };
        var first = await pool.AcquireAsync().WaitAsync(Patience);
        var second = pool.AcquireAsync();
        await NntpTestData.WaitUntilAsync(() => pool.EffectiveCapacity == 1);
        first.Dispose();
        (await second.WaitAsync(Patience)).Dispose();
        await Task.Delay(100);
        pool.CloseIdle();
        Assert.Equal(2, pool.EffectiveCapacity); // recovering: one slot back after the cool-down

        var renamed = pool.Server.Clone();
        renamed.Name = "renamed";
        renamed.Connections = 5;
        pool.Reconfigure(renamed);
        Assert.Equal(5, pool.Capacity);
        Assert.Equal(2, pool.EffectiveCapacity); // still the limit the server taught us, not 5 at once

        var moved = pool.Server.Clone();
        moved.TimeoutSeconds = 9; // a connection setting: the old limit says nothing about the new connections
        pool.Reconfigure(moved);
        Assert.Equal(5, pool.EffectiveCapacity);
    }

    [Fact]
    public async Task Refusal_without_any_open_connection_fails_every_waiter()
    {
        await using var server = NntpTestData.StartServer(new DemoServerOptions { GreetingCode = 502 });
        await using var pool = new NntpConnectionPool(Config(server, 3));
        var attempts = Enumerable.Range(0, 6).Select(_ => pool.AcquireAsync()).ToArray();
        foreach (var attempt in attempts)
        {
            await Assert.ThrowsAsync<NntpServiceUnavailableException>(() => attempt.WaitAsync(Patience));
        }
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.OpenCount);
        Assert.Equal(0, pool.WaitingCount);
    }

    [Fact]
    public async Task Idle_connections_are_closed_with_quit_after_the_idle_timeout()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 2)) { IdleTimeout = Timeout.InfiniteTimeSpan };
        NntpClient client;
        await using (var lease = await pool.AcquireAsync()) client = lease.Client;

        pool.CloseIdle(); // never expires
        Assert.Equal(1, pool.OpenCount);

        pool.IdleTimeout = TimeSpan.FromMilliseconds(50);
        Assert.Equal(TimeSpan.FromMilliseconds(50), pool.IdleTimeout);
        await Task.Delay(150);
        pool.CloseIdle();
        Assert.Equal(0, pool.OpenCount);
        await NntpTestData.WaitUntilAsync(() => server.ActiveConnections == 0 && !client.IsConnected);
        Assert.Contains("QUIT", server.GetCommandLog());
    }

    [Fact]
    public async Task Expired_idle_connection_is_replaced_on_acquire()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 2)) { IdleTimeout = TimeSpan.FromMilliseconds(50) };
        NntpClient first;
        await using (var lease = await pool.AcquireAsync()) first = lease.Client;
        await Task.Delay(150);
        await using (var lease = await pool.AcquireAsync()) Assert.NotSame(first, lease.Client);
        await NntpTestData.WaitUntilAsync(() => !first.IsConnected);
        Assert.Equal(2, server.TotalConnections);
    }

    [Fact]
    public async Task Idle_connections_closed_by_the_server_are_detected()
    {
        await using var server = new ScriptedNntpServer(async (s, line) =>
        {
            if (line != "DATE") return false;
            await s.SendAsync("111 20261204000000\r\n");
            s.Close(); // hang up while the connection sits idle in the pool
            return true;
        });
        await using var pool = new NntpConnectionPool(server.Config());

        // Detected when the idle connection is about to be reused.
        NntpClient first;
        await using (var lease = await pool.AcquireAsync())
        {
            first = lease.Client;
            Assert.Equal(111, (await first.SendCommandAsync("DATE")).Code);
        }
        await NntpTestData.WaitUntilAsync(() => !first.IsIdleConnectionAlive());
        Assert.Equal(1, pool.OpenCount);
        NntpClient second;
        await using (var lease = await pool.AcquireAsync())
        {
            second = lease.Client;
            Assert.NotSame(first, second);
            Assert.Equal(111, (await second.SendCommandAsync("DATE")).Code);
        }
        Assert.False(first.IsConnected);
        Assert.Equal(2, server.Connections);

        // Detected by the periodic CloseIdle.
        Assert.Equal(1, pool.OpenCount);
        await NntpTestData.WaitUntilAsync(() => !second.IsIdleConnectionAlive());
        pool.CloseIdle();
        Assert.Equal(0, pool.OpenCount);
        Assert.False(second.IsConnected);
    }

    [Fact]
    public async Task Reconfigure_raises_capacity_and_drops_connections_with_old_settings()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 1));
        var holder = await pool.AcquireAsync();
        var waiter = pool.AcquireAsync();
        await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == 1);

        var bigger = pool.Server.Clone();
        bigger.Connections = 2;
        pool.Reconfigure(bigger);
        Assert.Equal(2, pool.Capacity);
        await using (var second = await waiter.WaitAsync(Patience))
        {
            Assert.NotSame(holder.Client, second.Client);
        }
        Assert.Equal(2, pool.OpenCount); // one leased, one idle

        // Connection settings changed: idle connections close now, leased ones when they come back.
        var changed = pool.Server.Clone();
        changed.TimeoutSeconds = 7;
        pool.Reconfigure(changed);
        Assert.Equal(1, pool.OpenCount);
        var oldClient = holder.Client;
        holder.Dispose();
        Assert.Equal(0, pool.OpenCount);
        await using (var lease = await pool.AcquireAsync())
        {
            Assert.NotSame(oldClient, lease.Client);
            Assert.Equal(TimeSpan.FromSeconds(7), lease.Client.Timeout);
        }

        // Fewer connections: surplus idle connections are closed.
        await using (var a = await pool.AcquireAsync())
        await using (var b = await pool.AcquireAsync())
        {
            Assert.Equal(2, pool.ActiveCount);
        }
        Assert.Equal(2, pool.OpenCount);
        var smaller = pool.Server.Clone();
        smaller.Connections = 1;
        pool.Reconfigure(smaller);
        Assert.Equal(1, pool.OpenCount);
    }

    [Fact]
    public async Task Dispose_cancels_waiters_and_closes_returned_connections()
    {
        await using var server = NntpTestData.StartServer();
        var pool = new NntpConnectionPool(Config(server, 1));
        var holder = await pool.AcquireAsync();
        var waiter = pool.AcquireAsync();
        await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == 1);

        await pool.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.WaitAsync(Patience));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.AcquireAsync());

        var client = holder.Client;
        Assert.True(client.IsConnected);
        holder.Dispose();
        await NntpTestData.WaitUntilAsync(() => !client.IsConnected);
        Assert.Equal(0, pool.OpenCount);
        await pool.DisposeAsync(); // idempotent
        pool.Reconfigure(Config(server, 5)); // ignored after disposal
    }

    [Fact]
    public async Task Cancelled_waiters_leave_the_queue_without_leaking_slots()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 1));
        var holder = await pool.AcquireAsync();
        using var cts = new CancellationTokenSource();
        var cancelled = pool.AcquireAsync(ct: cts.Token);
        var other = pool.AcquireAsync();
        await NntpTestData.WaitUntilAsync(() => pool.WaitingCount == 2);

        cts.Cancel();
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Patience));
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Equal(1, pool.WaitingCount);

        holder.Dispose();
        await using (var lease = await other.WaitAsync(Patience))
        {
            Assert.Equal(1, pool.ActiveCount);
        }
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(1, pool.OpenCount);
        Assert.Equal(1, server.TotalConnections);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pool.AcquireAsync(ct: cts.Token));
    }

    [Fact]
    public async Task Lease_dispose_is_idempotent()
    {
        await using var server = NntpTestData.StartServer();
        await using var pool = new NntpConnectionPool(Config(server, 2));
        var lease = await pool.AcquireAsync();
        Assert.Same(pool, lease.Pool);
        Assert.Equal(1, pool.ActiveCount);

        lease.Dispose();
        lease.Dispose();
        await lease.DisposeAsync();
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(1, pool.OpenCount);
        Assert.Throws<ObjectDisposedException>(() => lease.Client);
    }

    [Fact]
    public async Task Pool_keeps_its_own_copy_of_the_settings()
    {
        var config = new ServerConfig { Host = "news.example", Connections = 0 };
        await using var pool = new NntpConnectionPool(config);
        Assert.NotSame(config, pool.Server);
        Assert.Equal(1, pool.Capacity);
        Assert.Equal(1, pool.EffectiveCapacity);
        config.Host = "changed.example";
        Assert.Equal("news.example", pool.Server.Host);
        Assert.Equal(TimeSpan.FromSeconds(60), pool.IdleTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), pool.BackoffDuration);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.BackoffDuration = TimeSpan.FromSeconds(-1));
        Assert.Throws<ArgumentNullException>(() => new NntpConnectionPool(null!));
    }

    [Fact]
    public async Task Registry_creates_reconfigures_and_removes_pools()
    {
        await using var server = NntpTestData.StartServer();
        var registry = new ServerPoolRegistry();
        var config = Config(server, 2);

        var pool = registry.GetPool(config);
        Assert.Same(pool, registry.GetPool(config));
        Assert.NotSame(config, pool.Server);

        var lease = await pool.AcquireAsync();
        Assert.Equal(1, registry.ActiveConnections);

        var changed = config.Clone();
        changed.Connections = 5;
        Assert.Same(pool, registry.GetPool(changed));
        Assert.Equal(5, pool.Capacity);
        Assert.True(lease.Client.IsConnected); // the leased connection survives a capacity change

        lease.Dispose();
        Assert.Equal(0, registry.ActiveConnections);
        registry.CloseIdle();
        Assert.Equal(1, pool.OpenCount);

        var other = NntpTestData.ConfigFor(server.Port);
        var otherPool = registry.GetPool(other);
        Assert.NotSame(pool, otherPool);

        var otherChanged = other.Clone();
        otherChanged.Connections = 3;
        registry.Sync(new[] { otherChanged });
        Assert.Equal(3, otherPool.Capacity);
        Assert.Same(otherPool, registry.GetPool(otherChanged));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.AcquireAsync()); // removed → disposed
        await NntpTestData.WaitUntilAsync(() => pool.OpenCount == 0);

        await registry.DisposeAsync();
        await registry.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => registry.GetPool(config));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => otherPool.AcquireAsync());
    }
}
