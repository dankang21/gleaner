using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.Nntp;

/// <summary>
/// Per-server connection pool. Never opens more than <see cref="Capacity"/> connections; downloads and
/// browsing (headers, group lists, article view) all go through it. Waiters with priority (interactive
/// browsing) are served before normal waiters (download workers). Connections are opened lazily and reused;
/// idle connections older than <see cref="IdleTimeout"/> are closed by <see cref="CloseIdle"/>.
/// When the server refuses a connection as "too many connections" (NntpServiceUnavailableException from
/// <see cref="NntpClient.ConnectAsync"/>: a refused greeting, or a connection-limit reply to the login), the effective
/// capacity is lowered to the number of currently open connections for a cool-down
/// period (2 minutes) and the waiter keeps waiting instead of failing (unless no connection at all can be opened).
/// Capacity then comes back one connection at a time: one more when a cool-down ends, and one more for each new
/// connection the server accepts while no cool-down runs. A server whose limit stays in force therefore sees one
/// refused connection per cool-down, not one per configured connection. The first refusal of such an episode is
/// logged as a warning, and so is a later one that changes the learned limit once no other connection attempt is under
/// way; repeated refusals at the known limit are logged at Debug level.
/// Thread-safe.
///
/// Details: waiters are served FIFO within their priority class; the pool keeps its own copy of the settings
/// (<see cref="Server"/>); idle connections are reused most-recently-used first and are checked for a server-side
/// close before reuse; connections that are not connected any more when returned are closed instead of reused.
/// A connection that is being closed (QUIT after an idle timeout, a settings change or a lowered limit; see
/// <see cref="ClosingCount"/>) keeps its slot until the close has finished, so a replacement is never opened while
/// the connection it replaces is still open (providers count both).
/// </summary>
public sealed class NntpConnectionPool : IAsyncDisposable
{
    private const string LogSource = "Nntp";

    private readonly Lock _lock = new();
    private readonly ILog _log;
    private readonly Func<ServerConfig, NntpClient> _factory;
    private readonly LinkedList<Waiter> _priorityWaiters = new();
    private readonly LinkedList<Waiter> _normalWaiters = new();
    private readonly List<IdleEntry> _idle = new();
    private int _capacity;
    private int _effectiveCapacity;
    private long _backoffUntil;
    /// <summary>The limit the last "refused a connection" warning reported; 0 = no refusal episode in progress.</summary>
    private int _warnedLimit;
    private int _leased;
    private int _connecting;
    private int _closing;
    private int _generation;
    private bool _disposed;
    private TaskCompletionSource? _closingDone;
    private TimeSpan _idleTimeout = TimeSpan.FromSeconds(60);
    private TimeSpan _backoffDuration = TimeSpan.FromMinutes(2);

    public NntpConnectionPool(ServerConfig server, ILog? log = null, Func<ServerConfig, NntpClient>? clientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        Server = server.Clone();
        var effectiveLog = log ?? NullLog.Instance;
        _log = effectiveLog;
        _factory = clientFactory ?? (s => new NntpClient(s, effectiveLog));
        _capacity = _effectiveCapacity = Math.Max(1, server.Connections);
    }

    /// <summary>Copy of the settings this pool connects with (updated by <see cref="Reconfigure"/>).</summary>
    public ServerConfig Server { get; private set; }

    /// <summary>Configured maximum (server.Connections, at least 1).</summary>
    public int Capacity
    {
        get { lock (_lock) return _capacity; }
    }

    /// <summary>
    /// Current limit: <see cref="Capacity"/>, or less during a "too many connections" back-off and while capacity comes
    /// back after it (one connection at a time).
    /// </summary>
    public int EffectiveCapacity
    {
        get { lock (_lock) return _effectiveCapacity; }
    }

    /// <summary>Connections currently leased.</summary>
    public int ActiveCount
    {
        get { lock (_lock) return _leased; }
    }

    /// <summary>Leased + idle open connections.</summary>
    public int OpenCount
    {
        get { lock (_lock) return _leased + _idle.Count; }
    }

    /// <summary>
    /// Connections being closed (QUIT in progress). Not part of <see cref="OpenCount"/> because they cannot be used any
    /// more, but they still count against the limit until the close has finished.
    /// </summary>
    public int ClosingCount
    {
        get { lock (_lock) return _closing; }
    }

    /// <summary>Callers waiting in <see cref="AcquireAsync"/>.</summary>
    public int WaitingCount
    {
        get { lock (_lock) return _priorityWaiters.Count + _normalWaiters.Count; }
    }

    /// <summary>Idle connections older than this are closed (on reuse or by <see cref="CloseIdle"/>). Infinite = never.</summary>
    public TimeSpan IdleTimeout
    {
        get { lock (_lock) return _idleTimeout; }
        set { lock (_lock) _idleTimeout = value; }
    }

    /// <summary>Cool-down after a "too many connections" refusal (default 2 minutes).</summary>
    public TimeSpan BackoffDuration
    {
        get { lock (_lock) return _backoffDuration; }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            lock (_lock) _backoffDuration = value;
        }
    }

    /// <summary>
    /// Applies new settings. When <see cref="ServerConfig.ConnectionSettingsDiffer"/> reports a change, idle
    /// connections are closed immediately and leased ones are closed when returned.
    /// A changed <see cref="ServerConfig.UseHeaderCompression"/> is treated the same way (it is negotiated at connect).
    /// A lower connection count closes surplus idle connections; a higher one serves waiters immediately, unless the
    /// server refused connections at a lower count: a limit learned that way is kept (and comes back one connection at
    /// a time) until the connection settings change.
    /// Replacements for closed connections are opened once the old ones are closed.
    /// </summary>
    public void Reconfigure(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        List<IdleEntry>? toClose = null;
        lock (_lock)
        {
            if (_disposed) return;
            bool reconnect = Server.ConnectionSettingsDiffer(server) || Server.UseHeaderCompression != server.UseHeaderCompression;
            Server = server.Clone();
            bool limited = !reconnect && (_backoffUntil != 0 || _effectiveCapacity < _capacity);
            _capacity = Math.Max(1, server.Connections);
            if (reconnect)
            {
                _generation++;
                _backoffUntil = 0;
                toClose = new List<IdleEntry>(_idle);
                _idle.Clear();
            }
            _effectiveCapacity = limited ? Math.Min(_effectiveCapacity, _capacity) : _capacity;
            EndRefusalEpisodeIfRecoveredLocked();
            while (_idle.Count > 0 && _leased + _connecting + _idle.Count > _effectiveCapacity)
            {
                (toClose ??= new List<IdleEntry>()).Add(_idle[0]);
                _idle.RemoveAt(0);
            }
            if (toClose is not null) _closing += toClose.Count;
            PumpLocked();
        }
        if (toClose is null) return;
        foreach (var entry in toClose) CloseCounted(entry.Client, graceful: true);
    }

    /// <summary>
    /// Waits for a slot and returns a connected client. Reuses an idle connection when available (idle longer than
    /// IdleTimeout → closed and replaced). Connection failures propagate (the slot is released).
    /// Throws OperationCanceledException when <paramref name="ct"/> is cancelled or the pool is disposed while
    /// waiting, ObjectDisposedException when called after disposal.
    /// </summary>
    public async Task<NntpLease> AcquireAsync(bool priority = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool keepPlace = false;
        while (true)
        {
            Ticket ticket;
            Waiter? waiter = null;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                CheckBackoffLocked();
                bool waitersAhead = _priorityWaiters.Count > 0 || (!priority && _normalWaiters.Count > 0);
                if (waitersAhead || !TryReserveLocked(out ticket))
                {
                    waiter = new Waiter();
                    var queue = priority ? _priorityWaiters : _normalWaiters;
                    if (keepPlace) queue.AddFirst(waiter.Node);
                    else queue.AddLast(waiter.Node);
                    ticket = default;
                }
            }

            if (waiter is not null) ticket = await WaitForTicketAsync(waiter, ct).ConfigureAwait(false);

            var lease = await RedeemAsync(ticket, ct).ConfigureAwait(false);
            if (lease is not null) return lease;
            keepPlace = true; // refused with "too many connections": wait again at the head of the queue
        }
    }

    /// <summary>
    /// Closes idle connections that exceeded <see cref="IdleTimeout"/> (with QUIT) or were closed by the server.
    /// Call periodically (e.g. every 15 s).
    /// </summary>
    public void CloseIdle()
    {
        List<(NntpClient Client, bool Alive)>? toClose = null;
        lock (_lock)
        {
            CheckBackoffLocked();
            for (int i = _idle.Count - 1; i >= 0; i--)
            {
                var entry = _idle[i];
                bool alive = entry.Client.IsIdleConnectionAlive();
                if (alive && !IsExpiredLocked(entry)) continue;
                (toClose ??= new()).Add((entry.Client, alive));
                _idle.RemoveAt(i);
            }
            if (toClose is null) return;
            _closing += toClose.Count;
        }
        foreach (var (client, alive) in toClose) CloseCounted(client, graceful: alive);
    }

    /// <summary>
    /// Closes every idle connection now (leased ones close on return) and waits for closes already in progress.
    /// Pending waiters are cancelled.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<IdleEntry> idle;
        List<Waiter> waiters;
        Task closing = Task.CompletedTask;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            idle = new List<IdleEntry>(_idle);
            _idle.Clear();
            waiters = new List<Waiter>(_priorityWaiters.Count + _normalWaiters.Count);
            waiters.AddRange(_priorityWaiters);
            waiters.AddRange(_normalWaiters);
            _priorityWaiters.Clear();
            _normalWaiters.Clear();
            if (_closing > 0)
            {
                _closingDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                closing = _closingDone.Task;
            }
        }
        foreach (var waiter in waiters) waiter.Completion.TrySetCanceled();
        var tasks = new Task[idle.Count + 1];
        for (int i = 0; i < idle.Count; i++) tasks[i] = QuitAndDisposeAsync(idle[i].Client);
        tasks[^1] = closing; // every background QUIT is bounded by the client's QUIT timeout
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>True when <paramref name="server"/> differs from the pool's copy in any setting.</summary>
    internal bool SettingsDiffer(ServerConfig server)
    {
        var current = Server;
        return current.ConnectionSettingsDiffer(server)
               || current.Connections != server.Connections
               || current.UseHeaderCompression != server.UseHeaderCompression
               || current.Priority != server.Priority
               || current.Enabled != server.Enabled
               || !string.Equals(current.Name, server.Name, StringComparison.Ordinal)
               || !current.SubscribedGroups.SequenceEqual(server.SubscribedGroups, StringComparer.Ordinal);
    }

    /// <summary>Called by <see cref="NntpLease.Dispose"/>.</summary>
    internal void Return(NntpClient client, bool broken, int generation)
    {
        bool reusable = !broken && client.IsConnected;
        // A broken or dead client is closed before its slot can go to anybody else.
        if (!reusable) client.Dispose();
        bool quit = false;
        lock (_lock)
        {
            CheckBackoffLocked(); // may serve waiters: the client still counts as leased here
            _leased--;
            if (reusable)
            {
                quit = _disposed || generation != _generation || _leased + _connecting + _idle.Count >= _effectiveCapacity;
                if (quit) _closing++; // the slot stays taken until the server has answered QUIT
                else _idle.Add(new IdleEntry(client, generation, Environment.TickCount64));
            }
            PumpLocked();
        }
        if (quit) CloseCounted(client, graceful: true);
    }

    // ---- internals -----------------------------------------------------------------------------------------

    private async Task<Ticket> WaitForTicketAsync(Waiter waiter, CancellationToken ct)
    {
        Ticket ticket;
        using (ct.UnsafeRegister(static (state, token) =>
               {
                   var (pool, w) = ((NntpConnectionPool, Waiter))state!;
                   pool.CancelWaiter(w, token);
               }, (this, waiter)))
        {
            ticket = await waiter.Completion.Task.ConfigureAwait(false);
        }
        if (ct.IsCancellationRequested)
        {
            // Granted and cancelled at the same moment: hand the slot back.
            ReleaseTicket(ticket);
            ct.ThrowIfCancellationRequested();
        }
        return ticket;
    }

    private void CancelWaiter(Waiter waiter, CancellationToken token)
    {
        lock (_lock)
        {
            var list = waiter.Node.List;
            if (list is null) return; // already served (or the pool was disposed)
            list.Remove(waiter.Node);
        }
        waiter.Completion.TrySetCanceled(token);
    }

    /// <summary>Turns a ticket into a lease: reuse the idle client or connect a new one. Null = back-off, wait again.</summary>
    private async Task<NntpLease?> RedeemAsync(Ticket ticket, CancellationToken ct)
    {
        if (ticket.Client is { } reused) return new NntpLease(this, reused, ticket.Generation);

        NntpClient? client = null;
        try
        {
            client = _factory(ticket.Config!);
            await client.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (NntpServiceUnavailableException ex) when (!ct.IsCancellationRequested)
        {
            client?.Dispose();
            if (OnConnectionRefused(ex)) return null;
            throw;
        }
        catch
        {
            client?.Dispose();
            lock (_lock)
            {
                _connecting--;
                PumpLocked();
            }
            throw;
        }

        lock (_lock)
        {
            _connecting--;
            if (!_disposed)
            {
                _leased++;
                OnConnectedLocked();
                return new NntpLease(this, client, ticket.Generation);
            }
        }
        client.Dispose();
        throw new ObjectDisposedException(nameof(NntpConnectionPool));
    }

    /// <summary>
    /// A new connection was accepted. While capacity comes back after a back-off (no cool-down running), the server
    /// has just taken one more connection than before, so one more slot opens: a limit that has gone away is recovered
    /// quickly, and one that is still in force costs a single refused connection.
    /// </summary>
    private void OnConnectedLocked()
    {
        if (_backoffUntil != 0 || _effectiveCapacity >= _capacity) return;
        _effectiveCapacity++;
        EndRefusalEpisodeIfRecoveredLocked();
        PumpLocked();
    }

    /// <summary>Back-off after "too many connections". Returns true when the caller should keep waiting.</summary>
    private bool OnConnectionRefused(NntpServiceUnavailableException ex)
    {
        bool keepWaiting;
        bool warn = false;
        int limit;
        TimeSpan duration;
        lock (_lock)
        {
            _connecting--;
            // Connections still being closed count: the server may well have refused because of them.
            int others = _leased + _idle.Count + _connecting + _closing;
            keepWaiting = !_disposed && others > 0;
            limit = Math.Max(1, others);
            duration = _backoffDuration;
            if (keepWaiting)
            {
                _effectiveCapacity = Math.Min(_effectiveCapacity, limit);
                _backoffUntil = Environment.TickCount64 + Math.Max(1L, (long)duration.TotalMilliseconds);
                limit = _effectiveCapacity;
                // Warn at the first refusal of an episode, and again when the limit learned from a settled burst
                // (no other attempt still connecting) differs from the one reported; repeats are only Debug.
                warn = _warnedLimit == 0 || (_connecting == 0 && limit != _warnedLimit);
                if (warn) _warnedLimit = limit;
            }
            PumpLocked();
        }
        if (keepWaiting)
        {
            string text = $"{Server.DisplayName} refused a connection ({ex.Message}); using at most {limit} connection(s) for "
                          + $"{duration.TotalSeconds:0} s, then adding them back one at a time.";
            if (warn) _log.Warn(LogSource, text);
            else _log.Debug(LogSource, text);
        }
        return keepWaiting;
    }

    private void ReleaseTicket(Ticket ticket)
    {
        if (ticket.Client is { } client)
        {
            Return(client, broken: false, ticket.Generation);
            return;
        }
        lock (_lock)
        {
            _connecting--;
            PumpLocked();
        }
    }

    /// <summary>
    /// Reserves an idle connection or a slot for a new one, if the limit allows. Unusable idle connections met on the
    /// way are closed; a live one keeps its slot until its QUIT is done, a dead one is gone at once.
    /// </summary>
    private bool TryReserveLocked(out Ticket ticket)
    {
        while (_idle.Count > 0)
        {
            var entry = _idle[^1];
            _idle.RemoveAt(_idle.Count - 1);
            bool alive = entry.Client.IsIdleConnectionAlive();
            if (alive && entry.Generation == _generation && !IsExpiredLocked(entry))
            {
                _leased++;
                ticket = new Ticket(entry.Client, entry.Generation, null);
                return true;
            }
            if (alive)
            {
                _closing++;
                StartQuit(entry.Client);
            }
            else
            {
                entry.Client.Dispose(); // closed by the server (or it sent "400"): closing our end is immediate
            }
        }
        if (_leased + _connecting + _closing < _effectiveCapacity)
        {
            _connecting++;
            ticket = new Ticket(null, _generation, Server);
            return true;
        }
        ticket = default;
        return false;
    }

    /// <summary>Serves queued waiters (priority first, FIFO) while connections or slots are available.</summary>
    private void PumpLocked()
    {
        while (true)
        {
            var queue = _priorityWaiters.Count > 0 ? _priorityWaiters : _normalWaiters.Count > 0 ? _normalWaiters : null;
            if (queue is null || !TryReserveLocked(out var ticket)) return;
            var waiter = queue.First!.Value;
            queue.RemoveFirst();
            if (waiter.Completion.TrySetResult(ticket)) continue;

            // Defensive: the waiter already completed; undo the reservation.
            if (ticket.Client is { } client)
            {
                _leased--;
                _idle.Add(new IdleEntry(client, ticket.Generation, Environment.TickCount64));
            }
            else
            {
                _connecting--;
            }
        }
    }

    /// <summary>
    /// Ends an expired cool-down with one more slot (not all of them: a limit still in force would refuse every slot
    /// at once). Further slots come back through <see cref="OnConnectedLocked"/> or the next cool-down.
    /// </summary>
    private void CheckBackoffLocked()
    {
        if (_backoffUntil == 0 || Environment.TickCount64 < _backoffUntil) return;
        _backoffUntil = 0;
        if (_effectiveCapacity < _capacity) _effectiveCapacity++;
        EndRefusalEpisodeIfRecoveredLocked();
        PumpLocked();
    }

    /// <summary>Once the full capacity is back and no cool-down runs, the next refusal starts a new episode (and warns).</summary>
    private void EndRefusalEpisodeIfRecoveredLocked()
    {
        if (_backoffUntil == 0 && _effectiveCapacity >= _capacity) _warnedLimit = 0;
    }

    private bool IsExpiredLocked(IdleEntry entry) =>
        _idleTimeout != System.Threading.Timeout.InfiniteTimeSpan
        && Environment.TickCount64 - entry.SinceMs >= (long)_idleTimeout.TotalMilliseconds;

    /// <summary>
    /// Closes a client that is already counted as closing (call outside the lock): graceful = QUIT in the
    /// background. The slot is released when the close has finished.
    /// </summary>
    private void CloseCounted(NntpClient client, bool graceful)
    {
        if (graceful)
        {
            StartQuit(client);
            return;
        }
        try
        {
            client.Dispose();
        }
        finally
        {
            OnClosed();
        }
    }

    /// <summary>QUIT (bounded by the client's QUIT timeout) and dispose in the background, then release the slot.</summary>
    private void StartQuit(NntpClient client) => _ = Task.Run(async () =>
    {
        try
        {
            await QuitAndDisposeAsync(client).ConfigureAwait(false);
        }
        finally
        {
            OnClosed();
        }
    });

    private void OnClosed()
    {
        lock (_lock)
        {
            _closing--;
            if (_closing == 0) _closingDone?.TrySetResult();
            PumpLocked();
        }
    }

    private static async Task QuitAndDisposeAsync(NntpClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            client.Dispose();
        }
    }

    private readonly record struct Ticket(NntpClient? Client, int Generation, ServerConfig? Config);

    private readonly record struct IdleEntry(NntpClient Client, int Generation, long SinceMs);

    private sealed class Waiter
    {
        public Waiter() => Node = new LinkedListNode<Waiter>(this);

        public LinkedListNode<Waiter> Node { get; }

        public TaskCompletionSource<Ticket> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>
/// A connection borrowed from a pool. Dispose returns it; call <see cref="MarkBroken"/> first when the
/// connection hit an I/O, timeout or protocol error so it gets closed instead of reused.
/// (A client that closed itself after an error is never reused either.) Dispose is idempotent;
/// <see cref="Client"/> throws ObjectDisposedException after the lease was returned.
/// </summary>
public sealed class NntpLease : IDisposable, IAsyncDisposable
{
    private readonly int _generation;
    private NntpClient? _client;
    private volatile bool _broken;
    private int _returned;

    internal NntpLease(NntpConnectionPool pool, NntpClient client, int generation)
    {
        Pool = pool;
        _client = client;
        _generation = generation;
    }

    public NntpClient Client => Volatile.Read(ref _client) ?? throw new ObjectDisposedException(nameof(NntpLease));

    public NntpConnectionPool Pool { get; }

    /// <summary>True after <see cref="MarkBroken"/>.</summary>
    public bool IsBroken => _broken;

    public void MarkBroken() => _broken = true;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _returned, 1) != 0) return;
        var client = Interlocked.Exchange(ref _client, null);
        if (client is not null) Pool.Return(client, _broken, _generation);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Registry of pools keyed by server id. Thread-safe.</summary>
public sealed class ServerPoolRegistry : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, NntpConnectionPool> _pools = new();
    private readonly ILog? _log;
    private readonly Func<ServerConfig, NntpClient>? _clientFactory;
    private bool _disposed;

    public ServerPoolRegistry(ILog? log = null, Func<ServerConfig, NntpClient>? clientFactory = null)
    {
        _log = log;
        _clientFactory = clientFactory;
    }

    /// <summary>Returns the pool for <paramref name="server"/> (by Id), creating it or reconfiguring it with these settings.</summary>
    public NntpConnectionPool GetPool(ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(server);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pools.TryGetValue(server.Id, out var pool))
            {
                if (pool.SettingsDiffer(server)) pool.Reconfigure(server);
                return pool;
            }
            pool = new NntpConnectionPool(server, _log, _clientFactory);
            _pools.Add(server.Id, pool);
            return pool;
        }
    }

    /// <summary>Disposes pools of servers no longer present and reconfigures the others.</summary>
    public void Sync(IEnumerable<ServerConfig> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        var list = servers.ToList();
        List<NntpConnectionPool>? removed = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var ids = new HashSet<Guid>(list.Select(s => s.Id));
            foreach (var (id, pool) in _pools.ToList())
            {
                if (ids.Contains(id)) continue;
                _pools.Remove(id);
                (removed ??= new()).Add(pool);
            }
            foreach (var server in list)
            {
                if (_pools.TryGetValue(server.Id, out var pool) && pool.SettingsDiffer(server)) pool.Reconfigure(server);
            }
        }
        if (removed is null) return;
        foreach (var pool in removed) _ = DisposeQuietlyAsync(pool);
    }

    /// <summary>Calls CloseIdle on every pool.</summary>
    public void CloseIdle()
    {
        foreach (var pool in Snapshot()) pool.CloseIdle();
    }

    /// <summary>Total leased connections across all pools.</summary>
    public int ActiveConnections => Snapshot().Sum(p => p.ActiveCount);

    public async ValueTask DisposeAsync()
    {
        NntpConnectionPool[] pools;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            pools = _pools.Values.ToArray();
            _pools.Clear();
        }
        // Concurrently: each pool may wait for QUIT replies (a few seconds at most).
        await Task.WhenAll(pools.Select(p => p.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    private NntpConnectionPool[] Snapshot()
    {
        lock (_lock) return _pools.Values.ToArray();
    }

    private static async Task DisposeQuietlyAsync(NntpConnectionPool pool)
    {
        try
        {
            await pool.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Background cleanup of a removed server must never surface.
        }
    }
}
