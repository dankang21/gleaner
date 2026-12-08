using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Gleaner.Core.Nntp;

namespace Gleaner.DemoServer;

/// <summary>An article served by the demo server.</summary>
public sealed class DemoArticle
{
    public long Number { get; set; }
    /// <summary>Without angle brackets.</summary>
    public string MessageId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string From { get; set; } = "";
    public DateTime DateUtc { get; set; }
    /// <summary>Extra header lines (name → value) for ARTICLE/HEAD, e.g. MIME headers.</summary>
    public Dictionary<string, string> ExtraHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Raw body: CRLF lines, NOT dot-stuffed (the server stuffs on output).</summary>
    public byte[] Body { get; set; } = Array.Empty<byte>();
}

public sealed class DemoGroup
{
    public DemoGroup(string name, string description = "")
    {
        Name = name;
        Description = description;
    }

    public string Name { get; }
    public string Description { get; }
    /// <summary>Articles ordered by Number.</summary>
    public List<DemoArticle> Articles { get; } = new();
}

/// <summary>Behaviour switches, changeable while running (thread-safe reads).</summary>
public sealed class DemoServerOptions
{
    /// <summary>An <see cref="OverviewFault"/> result: close the connection without answering.</summary>
    public const int CloseWithoutAnswer = 0;

    /// <summary>When set, reader commands answer 480 until AUTHINFO USER/PASS succeeds with these credentials.</summary>
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Concurrent connection limit (0 = unlimited); extra connections get "502 Too many connections" and are closed.</summary>
    public int MaxConnections { get; set; }
    /// <summary>
    /// Message-IDs (without brackets) answered with 430 although they exist.
    /// Lock the set while modifying it when the server is running.
    /// </summary>
    public HashSet<string> MissingMessageIds { get; } = new(StringComparer.Ordinal);
    /// <summary>Artificial delay before each response (ms).</summary>
    public int ResponseDelayMs { get; set; }
    /// <summary>Close the connection without answering after this many BODY commands per connection (0 = never). Fault injection.</summary>
    public int DropAfterBodies { get; set; }
    /// <summary>Answer XOVER with 500 (forces OVER).</summary>
    public bool RejectXover { get; set; }
    /// <summary>
    /// Fault injection for XOVER and OVER over article numbers of the selected group (not by message-id; XOVER is
    /// rejected first when <see cref="RejectXover"/> is set). Called on the connection's task with the group and the
    /// range asked for ("a" is a-a, "a-" ends at <see cref="long.MaxValue"/>, no range is the current article). Returns
    /// null to answer normally, a status code to answer with instead (for example 503, 502 or 423; after 400 the server
    /// closes the connection), or <see cref="CloseWithoutAnswer"/>.
    /// </summary>
    public Func<string, long, long, int?>? OverviewFault { get; set; }
    /// <summary>Code of the greeting (default 200). Anything but 200/201 closes the connection after the greeting.</summary>
    public int GreetingCode { get; set; } = 200;
    /// <summary>Answer CAPABILITIES with 500, like a pre-RFC 3977 server.</summary>
    public bool DisableCapabilities { get; set; }
    /// <summary>MODE READER answers 480 until authenticated (when credentials are configured).</summary>
    public bool ModeReaderRequiresAuth { get; set; }
    /// <summary>Advertise and accept RFC 8054 "COMPRESS DEFLATE".</summary>
    public bool EnableCompression { get; set; }
    /// <summary>When set, connections use implicit TLS with this certificate (must include the private key).</summary>
    public X509Certificate2? TlsCertificate { get; set; }
}

/// <summary>
/// Small in-process NNTP server on 127.0.0.1 for tests and the --demo mode. Implements: greeting 200, CAPABILITIES,
/// MODE READER, AUTHINFO USER/PASS, DATE, LIST / LIST ACTIVE [wildmat] / LIST NEWSGROUPS [wildmat] / LIST OVERVIEW.FMT,
/// GROUP, XOVER/OVER (range "a-b", "a-", "a"), ARTICLE/HEAD/BODY/STAT by &lt;message-id&gt; or number (current group),
/// QUIT; 500 for unknown commands. Multi-line responses are dot-stuffed. Handles many concurrent clients (one task each).
/// Records received commands (with AUTHINFO PASS masked) for test assertions.
/// Also: HELP, LISTGROUP, COMPRESS DEFLATE (optional), implicit TLS (optional).
/// Overview ":bytes" is the size of the ARTICLE response (headers + blank line + body, CRLF, before dot-stuffing) and
/// ":lines" the number of body lines. Bodies are served line by line: a bare LF ends a line too, and a final line
/// without line ending gets CRLF appended.
/// </summary>
public sealed class DemoNntpServer : IAsyncDisposable
{
    private const int MaxCommandLog = 10_000;
    private const string PathHost = "demo.invalid";
    private const string GreetingText = "Gleaner demo server ready";

    private readonly DemoServerOptions _options;
    private readonly Lock _dataLock = new();
    private readonly Dictionary<string, GroupStore> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (GroupStore Group, DemoArticle Article)> _byMessageId = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _commandLog = new();
    private readonly ConcurrentDictionary<long, Connection> _connections = new();
    private readonly Lock _stateLock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _commandLogCount;
    private long _nextConnectionId;
    private int _port;
    private int _active;
    private int _total;
    private int _peak;

    public DemoNntpServer(IEnumerable<DemoGroup> groups, DemoServerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(groups);
        _options = options ?? new DemoServerOptions();
        foreach (var group in groups)
        {
            ArgumentNullException.ThrowIfNull(group);
            if (!IsValidToken(group.Name)) throw new ArgumentException($"Invalid newsgroup name \"{group.Name}\".", nameof(groups));
            if (_groups.ContainsKey(group.Name)) throw new ArgumentException($"Duplicate newsgroup \"{group.Name}\".", nameof(groups));
            var store = new GroupStore(group.Name, group.Description ?? "");
            _groups.Add(group.Name, store);
            foreach (var article in group.Articles) AddLocked(store, article, assignNumber: article.Number <= 0);
        }
    }

    public DemoServerOptions Options => _options;

    /// <summary>Listening port (valid after <see cref="Start"/>).</summary>
    public int Port => Volatile.Read(ref _port);

    public int ActiveConnections => Volatile.Read(ref _active);

    /// <summary>Total connections accepted since start.</summary>
    public int TotalConnections => Volatile.Read(ref _total);

    /// <summary>Highest number of simultaneously served connections since start.</summary>
    public int PeakConnections => Volatile.Read(ref _peak);

    /// <summary>Starts listening on 127.0.0.1:<paramref name="port"/> (0 = any free port).</summary>
    public void Start(int port = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        lock (_stateLock)
        {
            if (_listener is not null) throw new InvalidOperationException("The demo server is already running.");
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var cts = new CancellationTokenSource();
            _listener = listener;
            _cts = cts;
            Volatile.Write(ref _port, ((IPEndPoint)listener.LocalEndpoint).Port);
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        }
    }

    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;
        lock (_stateLock)
        {
            listener = _listener;
            cts = _cts;
            acceptLoop = _acceptLoop;
            _listener = null;
            _cts = null;
            _acceptLoop = null;
        }
        if (listener is null || cts is null) return;

        cts.Cancel();
        listener.Stop();
        var tasks = new List<Task>();
        if (acceptLoop is not null) tasks.Add(acceptLoop);
        foreach (var connection in _connections.Values)
        {
            connection.Abort();
            if (connection.Task is { } task) tasks.Add(task);
        }
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or SocketException)
        {
            // Sessions end on their own once their sockets are gone.
        }
        cts.Dispose();
    }

    /// <summary>Snapshot of received command lines (most recent 10,000).</summary>
    public IReadOnlyList<string> GetCommandLog() => _commandLog.ToArray();

    /// <summary>
    /// Adds an article to a group at runtime (Number assigned = current high + 1; a missing group is created).
    /// The message-id is normalized (brackets removed; generated when empty). Thread-safe.
    /// </summary>
    public DemoArticle AddArticle(string group, DemoArticle article)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(article);
        if (!IsValidToken(group)) throw new ArgumentException($"Invalid newsgroup name \"{group}\".", nameof(group));
        lock (_dataLock)
        {
            bool exists = _groups.TryGetValue(group, out var store);
            store ??= new GroupStore(group, "");
            AddLocked(store, article, assignNumber: true);
            if (!exists) _groups.Add(group, store); // only once the article was accepted
        }
        return article;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    // ---- data ----------------------------------------------------------------------------------------------

    private void AddLocked(GroupStore store, DemoArticle article, bool assignNumber)
    {
        ArgumentNullException.ThrowIfNull(article);
        string id = (article.MessageId ?? "").Trim().TrimStart('<').TrimEnd('>');
        if (id.Length == 0) id = $"{Guid.NewGuid():N}@{PathHost}";
        if (!IsValidToken(id) || id.Contains('<') || id.Contains('>'))
        {
            throw new ArgumentException($"Invalid message-id \"{article.MessageId}\".", nameof(article));
        }
        if (_byMessageId.ContainsKey(id)) throw new ArgumentException($"Duplicate message-id \"{id}\".", nameof(article));
        if (assignNumber) article.Number = store.High + 1;
        if (store.IndexOf(article.Number) >= 0)
        {
            throw new ArgumentException($"Duplicate article number {article.Number} in {store.Name}.", nameof(article));
        }
        article.MessageId = id;
        store.Insert(article);
        _byMessageId.Add(id, (store, article));
    }

    private GroupStore? FindGroup(string name)
    {
        lock (_dataLock) return _groups.TryGetValue(name, out var g) ? g : null;
    }

    private bool IsMissing(string messageId)
    {
        var set = _options.MissingMessageIds;
        lock (set) return set.Contains(messageId);
    }

    // ---- networking ------------------------------------------------------------------------------------------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
            }
            catch (SocketException) when (!ct.IsCancellationRequested)
            {
                // E.g. a client reset the connection while it was queued; avoid spinning on persistent errors.
                try
                {
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException
                                           or InvalidOperationException)
            {
                return;
            }

            Interlocked.Increment(ref _total);
            int max = _options.MaxConnections;
            int active = Interlocked.Increment(ref _active);
            bool rejected = max > 0 && active > max;
            if (rejected) Interlocked.Decrement(ref _active);
            else UpdatePeak(active);

            var connection = new Connection(Interlocked.Increment(ref _nextConnectionId), socket);
            _connections[connection.Id] = connection;
            connection.Task = Task.Run(() => RunConnectionAsync(connection, rejected, ct));
        }
    }

    private void UpdatePeak(int active)
    {
        int peak;
        while (active > (peak = Volatile.Read(ref _peak)))
        {
            if (Interlocked.CompareExchange(ref _peak, active, peak) == peak) return;
        }
    }

    private async Task RunConnectionAsync(Connection connection, bool rejected, CancellationToken ct)
    {
        Stream? stream = null;
        Session? session = null;
        try
        {
            connection.Socket.NoDelay = true;
            stream = new NetworkStream(connection.Socket, ownsSocket: true);
            var certificate = _options.TlsCertificate;
            if (certificate is not null)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = ssl;
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshake.CancelAfter(TimeSpan.FromSeconds(30));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate },
                    handshake.Token).ConfigureAwait(false);
            }

            session = new Session(stream);
            if (rejected)
            {
                await session.Writer.WriteLineAsync("502 Too many connections", ct).ConfigureAwait(false);
                await session.Writer.FlushAsync(ct).ConfigureAwait(false);
                return;
            }

            await DelayAsync(ct).ConfigureAwait(false);
            int greetingCode = _options.GreetingCode;
            await session.Writer.WriteLineAsync($"{greetingCode} {GreetingText}", ct).ConfigureAwait(false);
            await session.Writer.FlushAsync(ct).ConfigureAwait(false);
            if (greetingCode is not (200 or 201)) return;

            while (!ct.IsCancellationRequested)
            {
                var line = await session.Reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) return;
                bool keepOpen;
                if (line.Value.TooLong)
                {
                    LogCommand("(line too long)");
                    await session.Writer.WriteLineAsync("501 Command line too long", ct).ConfigureAwait(false);
                    keepOpen = true;
                }
                else
                {
                    LogCommand(MaskForLog(line.Value.Text));
                    keepOpen = await HandleCommandAsync(session, line.Value.Text, ct).ConfigureAwait(false);
                }
                if (!keepOpen) return;
                await session.Writer.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Client disconnects, server shutdown, TLS/compression failures and anything else end this session only.
        }
        finally
        {
            if (session is not null)
            {
                try
                {
                    // Push out a final response that is still buffered (e.g. "205" before closing).
                    await session.Writer.FlushAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Peer gone.
                }
                session.DisposeCompression();
            }
            try
            {
                stream?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or AuthenticationException)
            {
                // Closing anyway.
            }
            connection.Abort();
            _connections.TryRemove(connection.Id, out _);
            if (!rejected) Interlocked.Decrement(ref _active);
        }
    }

    private Task DelayAsync(CancellationToken ct)
    {
        int delay = _options.ResponseDelayMs;
        return delay > 0 ? Task.Delay(delay, ct) : Task.CompletedTask;
    }

    private void LogCommand(string text)
    {
        _commandLog.Enqueue(text);
        if (Interlocked.Increment(ref _commandLogCount) > MaxCommandLog && _commandLog.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _commandLogCount);
        }
    }

    /// <summary>Command line for the log: AUTHINFO arguments other than the user name (PASS, SASL, ...) are masked.</summary>
    private static string MaskForLog(string line)
    {
        var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].Equals("AUTHINFO", StringComparison.OrdinalIgnoreCase)
            || parts[1].Equals("USER", StringComparison.OrdinalIgnoreCase))
        {
            return line;
        }
        string variant = parts[1].ToUpperInvariant();
        return variant is "PASS" or "SASL" or "GENERIC" or "SIMPLE" ? $"AUTHINFO {variant} ****" : "AUTHINFO ****";
    }

    // ---- commands ----------------------------------------------------------------------------------------------

    private bool CredentialsConfigured => !string.IsNullOrEmpty(_options.Username);

    /// <returns>false to close the connection.</returns>
    private async ValueTask<bool> HandleCommandAsync(Session s, string line, CancellationToken ct)
    {
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            await s.Writer.WriteLineAsync("500 Empty command", ct).ConfigureAwait(false);
            return true;
        }

        string command = parts[0].ToUpperInvariant();
        if (command == "BODY" && _options.DropAfterBodies > 0 && ++s.BodyCount > _options.DropAfterBodies)
        {
            return false; // fault injection: vanish without an answer
        }

        await DelayAsync(ct).ConfigureAwait(false);
        var w = s.Writer;

        if (CredentialsConfigured && !s.Authenticated && RequiresAuthentication(command, parts))
        {
            await w.WriteLineAsync("480 Authentication required", ct).ConfigureAwait(false);
            return true;
        }

        switch (command)
        {
            case "CAPABILITIES":
                await CapabilitiesAsync(s, ct).ConfigureAwait(false);
                return true;
            case "MODE":
                await w.WriteLineAsync(parts.Length >= 2 && parts[1].Equals("READER", StringComparison.OrdinalIgnoreCase)
                    ? "201 Reader mode, posting prohibited"
                    : "501 Unknown MODE variant", ct).ConfigureAwait(false);
                return true;
            case "AUTHINFO":
                await AuthInfoAsync(s, line, parts, ct).ConfigureAwait(false);
                return true;
            case "DATE":
                await w.WriteLineAsync("111 " + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), ct)
                    .ConfigureAwait(false);
                return true;
            case "HELP":
                await w.WriteLineAsync("100 Help text follows", ct).ConfigureAwait(false);
                foreach (var text in new[]
                         {
                             "ARTICLE BODY HEAD STAT [message-id|number]", "AUTHINFO USER|PASS", "CAPABILITIES",
                             "DATE", "GROUP newsgroup", "LIST [ACTIVE|NEWSGROUPS|OVERVIEW.FMT] [wildmat]",
                             "LISTGROUP [newsgroup [range]]", "MODE READER", "OVER|XOVER [range|message-id]", "QUIT",
                         })
                {
                    await w.WriteStuffedLineAsync(" " + text, ct).ConfigureAwait(false);
                }
                await w.WriteLineAsync(".", ct).ConfigureAwait(false);
                return true;
            case "QUIT":
                await w.WriteLineAsync("205 Bye", ct).ConfigureAwait(false);
                return false;
            case "LIST":
                await ListAsync(s, parts, ct).ConfigureAwait(false);
                return true;
            case "GROUP":
                await GroupAsync(s, parts, ct).ConfigureAwait(false);
                return true;
            case "LISTGROUP":
                await ListGroupAsync(s, parts, ct).ConfigureAwait(false);
                return true;
            case "XOVER" when _options.RejectXover:
                await w.WriteLineAsync("500 Unknown command", ct).ConfigureAwait(false);
                return true;
            case "XOVER" or "OVER":
                return await OverviewAsync(s, parts, ct).ConfigureAwait(false);
            case "ARTICLE" or "HEAD" or "BODY" or "STAT":
                await ArticleAsync(s, command, parts, ct).ConfigureAwait(false);
                return true;
            case "POST" or "IHAVE":
                await w.WriteLineAsync("440 Posting not permitted", ct).ConfigureAwait(false);
                return true;
            case "COMPRESS":
                await CompressAsync(s, parts, ct).ConfigureAwait(false);
                return true;
            default:
                await w.WriteLineAsync("500 Unknown command", ct).ConfigureAwait(false);
                return true;
        }
    }

    private bool RequiresAuthentication(string command, string[] parts) => command switch
    {
        "CAPABILITIES" or "AUTHINFO" or "QUIT" or "HELP" or "DATE" or "COMPRESS" => false,
        "MODE" => _options.ModeReaderRequiresAuth && parts.Length >= 2
                  && parts[1].Equals("READER", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };

    private async ValueTask CapabilitiesAsync(Session s, CancellationToken ct)
    {
        var w = s.Writer;
        if (_options.DisableCapabilities)
        {
            await w.WriteLineAsync("500 Unknown command", ct).ConfigureAwait(false);
            return;
        }
        await w.WriteLineAsync("101 Capability list:", ct).ConfigureAwait(false);
        await w.WriteStuffedLineAsync("VERSION 2", ct).ConfigureAwait(false);
        await w.WriteStuffedLineAsync("READER", ct).ConfigureAwait(false);
        await w.WriteStuffedLineAsync("IMPLEMENTATION Gleaner demo server", ct).ConfigureAwait(false);
        if (CredentialsConfigured && !s.Authenticated) await w.WriteStuffedLineAsync("AUTHINFO USER", ct).ConfigureAwait(false);
        await w.WriteStuffedLineAsync("OVER MSGID", ct).ConfigureAwait(false);
        await w.WriteStuffedLineAsync("LIST ACTIVE NEWSGROUPS OVERVIEW.FMT", ct).ConfigureAwait(false);
        if (_options.EnableCompression && !s.Compressed) await w.WriteStuffedLineAsync("COMPRESS DEFLATE", ct).ConfigureAwait(false);
        await w.WriteLineAsync(".", ct).ConfigureAwait(false);
    }

    private async ValueTask AuthInfoAsync(Session s, string line, string[] parts, CancellationToken ct)
    {
        var w = s.Writer;
        if (parts.Length < 3)
        {
            await w.WriteLineAsync("501 Syntax error", ct).ConfigureAwait(false);
            return;
        }
        string sub = parts[1].ToUpperInvariant();
        if (sub is not ("USER" or "PASS"))
        {
            await w.WriteLineAsync("501 Unsupported AUTHINFO variant", ct).ConfigureAwait(false);
            return;
        }
        if (s.Authenticated)
        {
            await w.WriteLineAsync("502 Already authenticated", ct).ConfigureAwait(false);
            return;
        }
        string argument = RestAfterTwoTokens(line);
        if (sub == "USER")
        {
            if (!CredentialsConfigured)
            {
                s.Authenticated = true;
                await w.WriteLineAsync("281 Authentication accepted (not required)", ct).ConfigureAwait(false);
                return;
            }
            s.PendingUser = argument;
            await w.WriteLineAsync("381 Password required", ct).ConfigureAwait(false);
            return;
        }

        if (s.PendingUser is null)
        {
            await w.WriteLineAsync("482 Authentication commands issued out of sequence", ct).ConfigureAwait(false);
            return;
        }
        bool ok = string.Equals(s.PendingUser, _options.Username, StringComparison.Ordinal)
                  && string.Equals(argument, _options.Password ?? "", StringComparison.Ordinal);
        s.PendingUser = null;
        if (ok) s.Authenticated = true;
        await w.WriteLineAsync(ok ? "281 Authentication accepted" : "481 Authentication failed", ct).ConfigureAwait(false);
    }

    private async ValueTask ListAsync(Session s, string[] parts, CancellationToken ct)
    {
        var w = s.Writer;
        string keyword = parts.Length >= 2 ? parts[1].ToUpperInvariant() : "ACTIVE";
        string? wildmat = parts.Length >= 3 ? parts[2] : null;
        switch (keyword)
        {
            case "ACTIVE":
            {
                var groups = SnapshotGroups(wildmat);
                await w.WriteLineAsync("215 Newsgroups in form \"group high low status\"", ct).ConfigureAwait(false);
                foreach (var g in groups)
                {
                    await w.WriteStuffedLineAsync(string.Create(CultureInfo.InvariantCulture, $"{g.Name} {g.High} {g.Low} y"), ct)
                        .ConfigureAwait(false);
                }
                break;
            }
            case "NEWSGROUPS":
            {
                var groups = SnapshotGroups(wildmat);
                await w.WriteLineAsync("215 Descriptions in form \"group description\"", ct).ConfigureAwait(false);
                foreach (var g in groups)
                {
                    await w.WriteStuffedLineAsync(g.Name + "\t" + CleanOverview(g.Description), ct).ConfigureAwait(false);
                }
                break;
            }
            case "OVERVIEW.FMT":
                await w.WriteLineAsync("215 Order of fields in overview database", ct).ConfigureAwait(false);
                foreach (var field in new[] { "Subject:", "From:", "Date:", "Message-ID:", "References:", ":bytes", ":lines", "Xref:full" })
                {
                    await w.WriteStuffedLineAsync(field, ct).ConfigureAwait(false);
                }
                break;
            default:
                await w.WriteLineAsync("501 Unknown LIST keyword", ct).ConfigureAwait(false);
                return;
        }
        await w.WriteLineAsync(".", ct).ConfigureAwait(false);
    }

    private List<(string Name, string Description, long High, long Low)> SnapshotGroups(string? wildmat)
    {
        var result = new List<(string, string, long, long)>();
        lock (_dataLock)
        {
            foreach (var g in _groups.Values)
            {
                if (wildmat is not null && !Wildmat.IsMatch(wildmat, g.Name)) continue;
                var (_, low, high) = g.Watermarks();
                result.Add((g.Name, g.Description, high, low));
            }
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return result;
    }

    private async ValueTask GroupAsync(Session s, string[] parts, CancellationToken ct)
    {
        var w = s.Writer;
        if (parts.Length < 2)
        {
            await w.WriteLineAsync("501 Syntax error", ct).ConfigureAwait(false);
            return;
        }
        var group = FindGroup(parts[1]);
        if (group is null)
        {
            await w.WriteLineAsync("411 No such newsgroup", ct).ConfigureAwait(false);
            return;
        }
        long count, low, high;
        lock (_dataLock)
        {
            (count, low, high) = group.Watermarks();
        }
        s.Group = group;
        s.CurrentArticle = count > 0 ? low : 0;
        await w.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"211 {count} {low} {high} {group.Name}"), ct)
            .ConfigureAwait(false);
    }

    private async ValueTask ListGroupAsync(Session s, string[] parts, CancellationToken ct)
    {
        var w = s.Writer;
        var group = parts.Length >= 2 ? FindGroup(parts[1]) : s.Group;
        if (group is null)
        {
            await w.WriteLineAsync(parts.Length >= 2 ? "411 No such newsgroup" : "412 No newsgroup selected", ct)
                .ConfigureAwait(false);
            return;
        }
        long from = long.MinValue, to = long.MaxValue;
        if (parts.Length >= 3 && !TryParseRange(parts[2], out from, out to))
        {
            await w.WriteLineAsync("501 Syntax error", ct).ConfigureAwait(false);
            return;
        }
        long count, low, high;
        List<long> numbers;
        lock (_dataLock)
        {
            (count, low, high) = group.Watermarks();
            numbers = group.Range(from, to).Select(a => a.Number).ToList();
        }
        s.Group = group;
        s.CurrentArticle = count > 0 ? low : 0;
        await w.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"211 {count} {low} {high} {group.Name} list follows"), ct)
            .ConfigureAwait(false);
        foreach (long n in numbers) await w.WriteStuffedLineAsync(n.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await w.WriteLineAsync(".", ct).ConfigureAwait(false);
    }

    /// <returns>false to close the connection (<see cref="DemoServerOptions.OverviewFault"/>).</returns>
    private async ValueTask<bool> OverviewAsync(Session s, string[] parts, CancellationToken ct)
    {
        var w = s.Writer;
        string? argument = parts.Length >= 2 ? parts[1] : null;
        List<(GroupStore Group, DemoArticle Article, long Number)> items = new();

        if (argument is not null && argument.StartsWith('<'))
        {
            var found = LookupMessageId(argument);
            if (found is null)
            {
                await w.WriteLineAsync("430 No such article", ct).ConfigureAwait(false);
                return true;
            }
            var (group, article) = found.Value;
            items.Add((group, article, ReferenceEquals(group, s.Group) ? article.Number : 0));
        }
        else
        {
            var group = s.Group;
            if (group is null)
            {
                await w.WriteLineAsync("412 No newsgroup selected", ct).ConfigureAwait(false);
                return true;
            }
            long from, to;
            if (argument is null)
            {
                if (s.CurrentArticle <= 0)
                {
                    await w.WriteLineAsync("420 No current article selected", ct).ConfigureAwait(false);
                    return true;
                }
                from = to = s.CurrentArticle;
            }
            else if (!TryParseRange(argument, out from, out to))
            {
                await w.WriteLineAsync("501 Syntax error", ct).ConfigureAwait(false);
                return true;
            }
            if (_options.OverviewFault?.Invoke(group.Name, from, to) is int fault)
            {
                if (fault == DemoServerOptions.CloseWithoutAnswer) return false;
                await w.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{fault} Overview fault injected by the demo server"), ct)
                    .ConfigureAwait(false);
                return fault != 400;
            }
            lock (_dataLock)
            {
                foreach (var a in group.Range(from, to)) items.Add((group, a, a.Number));
            }
            if (items.Count == 0)
            {
                await w.WriteLineAsync("423 No articles in that range", ct).ConfigureAwait(false);
                return true;
            }
        }

        await w.WriteLineAsync("224 Overview information follows", ct).ConfigureAwait(false);
        foreach (var (group, article, number) in items)
        {
            await w.WriteStuffedLineAsync(FormatOverview(group, article, number), ct).ConfigureAwait(false);
        }
        await w.WriteLineAsync(".", ct).ConfigureAwait(false);
        return true;
    }

    private async ValueTask ArticleAsync(Session s, string command, string[] parts, CancellationToken ct)
    {
        var w = s.Writer;
        string? argument = parts.Length >= 2 ? parts[1] : null;
        GroupStore group;
        DemoArticle article;
        long number;

        if (argument is not null && argument.StartsWith('<'))
        {
            var found = LookupMessageId(argument);
            if (found is null)
            {
                await w.WriteLineAsync("430 No such article", ct).ConfigureAwait(false);
                return;
            }
            (group, article) = found.Value;
            number = ReferenceEquals(group, s.Group) ? article.Number : 0;
        }
        else
        {
            var current = s.Group;
            if (current is null)
            {
                await w.WriteLineAsync("412 No newsgroup selected", ct).ConfigureAwait(false);
                return;
            }
            long wanted;
            if (argument is null)
            {
                if (s.CurrentArticle <= 0)
                {
                    await w.WriteLineAsync("420 No current article selected", ct).ConfigureAwait(false);
                    return;
                }
                wanted = s.CurrentArticle;
            }
            else if (!long.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out wanted))
            {
                await w.WriteLineAsync("501 Syntax error", ct).ConfigureAwait(false);
                return;
            }
            DemoArticle? byNumber;
            lock (_dataLock) byNumber = current.Find(wanted);
            if (byNumber is null || IsMissing(byNumber.MessageId))
            {
                await w.WriteLineAsync(argument is null ? "420 Current article number is invalid" : "423 No article with that number", ct)
                    .ConfigureAwait(false);
                return;
            }
            group = current;
            article = byNumber;
            number = wanted;
            s.CurrentArticle = wanted;
        }

        string status = command switch
        {
            "ARTICLE" => "220",
            "HEAD" => "221",
            "BODY" => "222",
            _ => "223",
        };
        await w.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{status} {number} <{article.MessageId}>"), ct)
            .ConfigureAwait(false);
        if (command == "STAT") return;

        byte[] body = article.Body ?? Array.Empty<byte>();
        if (command is "ARTICLE" or "HEAD")
        {
            var header = BuildHeader(group, article, MeasureBody(body).Lines);
            await w.WriteStuffedAsync(header, ct).ConfigureAwait(false);
            if (command == "ARTICLE") await w.WriteLineAsync("", ct).ConfigureAwait(false);
        }
        if (command is "ARTICLE" or "BODY") await w.WriteStuffedAsync(body, ct).ConfigureAwait(false);
        await w.WriteLineAsync(".", ct).ConfigureAwait(false);
    }

    private async ValueTask CompressAsync(Session s, string[] parts, CancellationToken ct)
    {
        var w = s.Writer;
        if (!_options.EnableCompression)
        {
            await w.WriteLineAsync("500 Unknown command", ct).ConfigureAwait(false);
            return;
        }
        if (parts.Length < 2 || !parts[1].Equals("DEFLATE", StringComparison.OrdinalIgnoreCase))
        {
            await w.WriteLineAsync("501 Unsupported compression algorithm", ct).ConfigureAwait(false);
            return;
        }
        if (s.Compressed)
        {
            await w.WriteLineAsync("502 Compression already active", ct).ConfigureAwait(false);
            return;
        }
        await w.WriteLineAsync("206 Compression active", ct).ConfigureAwait(false);
        await w.FlushAsync(ct).ConfigureAwait(false);
        s.EnableCompression();
    }

    private (GroupStore Group, DemoArticle Article)? LookupMessageId(string argument)
    {
        string id = argument.Trim().TrimStart('<').TrimEnd('>');
        (GroupStore, DemoArticle) found;
        lock (_dataLock)
        {
            if (!_byMessageId.TryGetValue(id, out found)) return null;
        }
        return IsMissing(id) ? null : found;
    }

    // ---- formatting -----------------------------------------------------------------------------------------

    private static string FormatOverview(GroupStore group, DemoArticle article, long number)
    {
        byte[] body = article.Body ?? Array.Empty<byte>();
        var (bodyBytes, bodyLines) = MeasureBody(body);
        long size = BuildHeader(group, article, bodyLines).Length + 2 + bodyBytes;
        article.ExtraHeaders.TryGetValue("References", out var references);
        return string.Create(CultureInfo.InvariantCulture,
            $"{number}\t{CleanOverview(article.Subject)}\t{CleanOverview(article.From)}\t{FormatDate(article.DateUtc)}\t<{article.MessageId}>\t{CleanOverview(references ?? "")}\t{size}\t{bodyLines}\tXref: {PathHost} {group.Name}:{article.Number}");
    }

    private static byte[] BuildHeader(GroupStore group, DemoArticle article, int bodyLines)
    {
        var sb = new StringBuilder(512);
        void Add(string name, string value) => sb.Append(name).Append(": ").Append(CleanHeader(value)).Append("\r\n");

        Add("Path", PathHost + "!not-for-mail");
        Add("From", article.From ?? "");
        Add("Newsgroups", group.Name);
        Add("Subject", article.Subject ?? "");
        Add("Date", FormatDate(article.DateUtc));
        Add("Message-ID", "<" + article.MessageId + ">");
        foreach (var (name, value) in article.ExtraHeaders)
        {
            if (!IsValidHeaderName(name) || IsGeneratedHeader(name)) continue;
            Add(name, value ?? "");
        }
        Add("Lines", bodyLines.ToString(CultureInfo.InvariantCulture));
        Add("Xref", $"{PathHost} {group.Name}:{article.Number.ToString(CultureInfo.InvariantCulture)}");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>Size and line count of a body as served (line endings normalized to CRLF, final CRLF added).</summary>
    private static (long Bytes, int Lines) MeasureBody(ReadOnlySpan<byte> body)
    {
        long bytes = 0;
        int lines = 0;
        int pos = 0;
        while (pos < body.Length)
        {
            int rel = body[pos..].IndexOf((byte)'\n');
            int lineEnd = rel < 0 ? body.Length : pos + rel;
            int contentEnd = lineEnd > pos && body[lineEnd - 1] == (byte)'\r' ? lineEnd - 1 : lineEnd;
            bytes += contentEnd - pos + 2;
            lines++;
            pos = rel < 0 ? body.Length : lineEnd + 1;
        }
        return (bytes, lines);
    }

    private static string FormatDate(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        return utc.ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture);
    }

    private static string CleanHeader(string value) =>
        value.AsSpan().IndexOfAny('\r', '\n', '\0') < 0 ? value : value.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ');

    private static string CleanOverview(string value) =>
        value.AsSpan().IndexOfAny("\r\n\t\0") < 0
            ? value
            : value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Replace('\0', ' ');

    private static bool IsGeneratedHeader(string name) =>
        name.Equals("Path", StringComparison.OrdinalIgnoreCase) || name.Equals("From", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Newsgroups", StringComparison.OrdinalIgnoreCase) || name.Equals("Subject", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Date", StringComparison.OrdinalIgnoreCase) || name.Equals("Message-ID", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Lines", StringComparison.OrdinalIgnoreCase) || name.Equals("Xref", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidHeaderName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (char c in name)
        {
            if (c <= ' ' || c >= '\u007f' || c == ':') return false;
        }
        return true;
    }

    private static bool IsValidToken(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 500) return false;
        foreach (char c in value)
        {
            if (c <= ' ' || c == '\u007f') return false;
        }
        return true;
    }

    /// <summary>Parses "a-b", "a-" or "a" (RFC 3977 range).</summary>
    private static bool TryParseRange(string text, out long from, out long to)
    {
        from = to = 0;
        int dash = text.IndexOf('-');
        if (dash < 0)
        {
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out from)) return false;
            to = from;
            return true;
        }
        if (!long.TryParse(text.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out from)) return false;
        if (dash == text.Length - 1)
        {
            to = long.MaxValue;
            return true;
        }
        return long.TryParse(text.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out to);
    }

    /// <summary>Text after "VERB SUB " (one separator kept out), e.g. a password that may contain spaces.</summary>
    private static string RestAfterTwoTokens(string line)
    {
        int i = 0;
        for (int token = 0; token < 2; token++)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
        }
        if (i < line.Length) i++;
        return line[i..];
    }

    // ---- helper types --------------------------------------------------------------------------------------

    private sealed class GroupStore
    {
        private readonly List<DemoArticle> _articles = new();

        public GroupStore(string name, string description)
        {
            Name = name;
            Description = description;
        }

        public string Name { get; }
        public string Description { get; }

        /// <summary>Highest number ever assigned (watermarks never go down).</summary>
        public long High { get; private set; }

        public (long Count, long Low, long High) Watermarks() =>
            _articles.Count == 0 ? (0, High + 1, High) : (_articles.Count, _articles[0].Number, High);

        public int IndexOf(long number)
        {
            int lo = 0, hi = _articles.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                long n = _articles[mid].Number;
                if (n == number) return mid;
                if (n < number) lo = mid + 1;
                else hi = mid - 1;
            }
            return ~lo;
        }

        public DemoArticle? Find(long number)
        {
            int i = IndexOf(number);
            return i >= 0 ? _articles[i] : null;
        }

        public void Insert(DemoArticle article)
        {
            int i = IndexOf(article.Number);
            _articles.Insert(i < 0 ? ~i : i, article);
            if (article.Number > High) High = article.Number;
        }

        public IEnumerable<DemoArticle> Range(long from, long to)
        {
            if (to < from) yield break;
            int i = IndexOf(from);
            if (i < 0) i = ~i;
            for (; i < _articles.Count && _articles[i].Number <= to; i++) yield return _articles[i];
        }
    }

    private sealed class Connection
    {
        public Connection(long id, Socket socket)
        {
            Id = id;
            Socket = socket;
        }

        public long Id { get; }
        public Socket Socket { get; }
        public Task? Task { get; set; }

        public void Abort()
        {
            try
            {
                Socket.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed class Session
    {
        private readonly Stream _transport;
        private DeflateStream? _inflate;
        private DeflateStream? _deflate;

        public Session(Stream transport)
        {
            _transport = transport;
            Reader = new CommandReader(transport);
            Writer = new ResponseWriter(transport);
        }

        public CommandReader Reader { get; }
        public ResponseWriter Writer { get; }
        public GroupStore? Group { get; set; }
        public long CurrentArticle { get; set; }
        public bool Authenticated { get; set; }
        public string? PendingUser { get; set; }
        public int BodyCount { get; set; }
        public bool Compressed { get; private set; }

        public void EnableCompression()
        {
            _inflate = new DeflateStream(_transport, CompressionMode.Decompress, leaveOpen: true);
            _deflate = new DeflateStream(_transport, CompressionLevel.Fastest, leaveOpen: true);
            Reader.SetStream(_inflate);
            Writer.SetStream(_deflate);
            Compressed = true;
        }

        public void DisposeCompression()
        {
            foreach (var stream in new Stream?[] { _deflate, _inflate })
            {
                try
                {
                    stream?.Dispose();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                               or SocketException or InvalidDataException)
                {
                    // Peer already gone.
                }
            }
        }
    }

    private readonly record struct CommandLine(string Text, bool TooLong);

    /// <summary>Reads command lines (CRLF or LF) as UTF-8; over-long lines are reported and skipped.</summary>
    private sealed class CommandReader
    {
        private const int MaxLine = 8192;
        private readonly byte[] _buffer = new byte[MaxLine * 2];
        private Stream _stream;
        private int _start;
        private int _end;

        public CommandReader(Stream stream) => _stream = stream;

        public void SetStream(Stream stream) => _stream = stream;

        /// <summary>Next line, or null at end of stream.</summary>
        public async ValueTask<CommandLine?> ReadLineAsync(CancellationToken ct)
        {
            bool tooLong = false;
            while (true)
            {
                int lf = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (lf >= 0)
                {
                    int len = lf - _start;
                    if (len > 0 && _buffer[lf - 1] == (byte)'\r') len--;
                    tooLong |= len > MaxLine;
                    string text = tooLong ? "" : Encoding.UTF8.GetString(_buffer, _start, len);
                    _start = lf + 1;
                    return new CommandLine(text, tooLong);
                }
                if (_end - _start >= MaxLine)
                {
                    tooLong = true;
                    _start = _end = 0;
                }
                else if (_start > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }
                int n = await _stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
                if (n <= 0) return null;
                _end += n;
            }
        }
    }

    /// <summary>Buffered response writer with dot-stuffing helpers.</summary>
    private sealed class ResponseWriter
    {
        private static readonly byte[] CrLf = "\r\n"u8.ToArray();
        private static readonly byte[] Dot = "."u8.ToArray();
        private readonly byte[] _buffer = new byte[64 * 1024];
        private Stream _stream;
        private int _length;

        public ResponseWriter(Stream stream) => _stream = stream;

        public void SetStream(Stream stream) => _stream = stream;

        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            await WriteAsync(Encoding.UTF8.GetBytes(line), ct).ConfigureAwait(false);
            await WriteAsync(CrLf, ct).ConfigureAwait(false);
        }

        /// <summary>One line of a multi-line block (dot-stuffed).</summary>
        public async ValueTask WriteStuffedLineAsync(string line, CancellationToken ct)
        {
            if (line.StartsWith('.')) await WriteAsync(Dot, ct).ConfigureAwait(false);
            await WriteLineAsync(line, ct).ConfigureAwait(false);
        }

        /// <summary>Raw lines (LF or CRLF separated) as a dot-stuffed block body; every line ends with CRLF.</summary>
        public async ValueTask WriteStuffedAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                int rel = data.Span[pos..].IndexOf((byte)'\n');
                int lineEnd = rel < 0 ? data.Length : pos + rel;
                int contentEnd = lineEnd > pos && data.Span[lineEnd - 1] == (byte)'\r' ? lineEnd - 1 : lineEnd;
                if (contentEnd > pos && data.Span[pos] == (byte)'.') await WriteAsync(Dot, ct).ConfigureAwait(false);
                await WriteAsync(data[pos..contentEnd], ct).ConfigureAwait(false);
                await WriteAsync(CrLf, ct).ConfigureAwait(false);
                pos = rel < 0 ? data.Length : lineEnd + 1;
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (_length + data.Length > _buffer.Length) await FlushBufferAsync(ct).ConfigureAwait(false);
            if (data.Length > _buffer.Length)
            {
                await _stream.WriteAsync(data, ct).ConfigureAwait(false);
                return;
            }
            data.Span.CopyTo(_buffer.AsSpan(_length));
            _length += data.Length;
        }

        public async Task FlushAsync(CancellationToken ct)
        {
            await FlushBufferAsync(ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }

        private async ValueTask FlushBufferAsync(CancellationToken ct)
        {
            if (_length == 0) return;
            int length = _length;
            _length = 0;
            await _stream.WriteAsync(_buffer.AsMemory(0, length), ct).ConfigureAwait(false);
        }
    }
}
