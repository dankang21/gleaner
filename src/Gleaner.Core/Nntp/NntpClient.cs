using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.Nntp;

/// <summary>Status line of a server response.</summary>
public readonly record struct NntpResponse(int Code, string Text)
{
    public override string ToString() => $"{Code} {Text}";
}

/// <summary>Result of GROUP: "211 count low high name".</summary>
public readonly record struct NntpGroupInfo(string Name, long Count, long Low, long High);

/// <summary>
/// One NNTP connection (RFC 3977 / 4643 / 2980). NOT thread-safe: one command at a time.
/// The connection pool hands a client to exactly one user at a time.
///
/// Contract:
/// - All reads are byte-oriented (never a StreamReader): article bodies are 8-bit binary data.
/// - Multi-line responses are terminated by a line containing only "."; lines beginning with ".."
///   are dot-unstuffed. Returned bodies keep CRLF line endings and exclude the terminator line.
/// - Message-IDs may be passed with or without angle brackets; brackets are added when missing.
/// - Every network wait is bounded by <see cref="ServerConfig.TimeoutSeconds"/>; a timeout throws
///   <see cref="NntpConnectionException"/> (unless the caller's token was cancelled, which throws
///   OperationCanceledException). Socket/TLS errors are wrapped in <see cref="NntpConnectionException"/>.
/// - A 480 reply to any command triggers AUTHINFO (when credentials exist) and one retry of the command.
/// - After any exception other than NntpArticleNotFoundException / NntpNoSuchGroupException the
///   connection must be considered broken (IsConnected becomes false or the caller discards it).
///
/// Implementation notes: the timeout is an inactivity timeout (re-armed before every socket read/write, so long
/// transfers that keep making progress never time out). Any failure other than "article not found" / "no such
/// group" closes the connection, so <see cref="IsConnected"/> is false afterwards; <see cref="ConnectAsync"/> may be
/// called again to reconnect. Concurrent calls throw InvalidOperationException instead of corrupting the session.
/// </summary>
public sealed class NntpClient : IDisposable, IAsyncDisposable
{
    private const string LogSource = "Nntp";
    private const int MaxStatusLineLength = 16 * 1024;
    internal const int MaxDataLineLength = 4 * 1024 * 1024;
    private const int MaxCommandLength = 2048;
    private const int MaxArgumentLength = 1000;
    private const int MaxCapabilityLines = 512;
    private const int MaxCapabilityLineLength = 4096;

    /// <summary>
    /// Longest group name kept from LIST ACTIVE / LIST NEWSGROUPS, in characters (the group list store's own limit);
    /// longer entries are skipped, as they could not be stored or selected.
    /// </summary>
    internal const int MaxGroupNameLength = 1000;

    /// <summary>Longest group description kept from LIST NEWSGROUPS, in characters (the group list store's own limit).</summary>
    internal const int MaxGroupDescriptionLength = 1024;
    private const int SocketBufferSize = 256 * 1024;
    private const int BusyIdle = 0, BusyRunning = 1, BusyReleased = 2;
    private static readonly TimeSpan QuitTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromDays(1);

    /// <summary>AUTHINFO variants whose arguments are secret (only AUTHINFO USER is logged as sent).</summary>
    private static readonly string[] SecretAuthInfoVariants = ["PASS", "SASL", "GENERIC", "SIMPLE"];

    // Ad-hoc provider texts for connection limits ("502 Too many connections",
    // "481/482 ... connection limit", "Maximum number of simultaneous connections reached").
    private static readonly string[] ConnectionLimitPhrases =
    [
        "connections", "connection limit", "connection count", "max connection", "maximum connection",
        "too many", "simultaneous", "concurrent", "sessions", "session limit",
    ];

    // Account problems ("502 Account expired", "482 Block exhausted", "Too many failed login attempts") need the user,
    // even when their text also matches a limit phrase.
    private static readonly string[] AccountProblemPhrases = ["expired", "suspended", "exhausted", "quota", "attempt"];

    private readonly ILog _log;
    private Socket? _socket;
    private Stream? _stream;
    private NntpLineReader? _reader;
    private volatile bool _connected;
    private volatile bool _compressed;
    private int _busy;
    private int _disposed;
    private TimeSpan _timeout;
    private int _maxArticleBytes = 256 * 1024 * 1024;
    private volatile string? _greeting;
    private volatile string? _currentGroup;
    private volatile FrozenSet<string> _capabilities = FrozenSet<string>.Empty;
    private volatile FrozenDictionary<string, string[]> _capabilityArgs = FrozenDictionary<string, string[]>.Empty;
    private bool _capabilitiesSupported;
    private volatile bool _authenticated;
    private bool _authenticating;
    private bool _xoverUnsupported;
    private long _lastActivityTicks;

    public NntpClient(ServerConfig server, ILog? log = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        Server = server;
        _log = log ?? NullLog.Instance;
        int seconds = server.TimeoutSeconds > 0 ? server.TimeoutSeconds : 60;
        _timeout = TimeSpan.FromSeconds(Math.Min(seconds, MaxTimeout.TotalSeconds));
    }

    public ServerConfig Server { get; }

    public bool IsConnected => _connected && Volatile.Read(ref _disposed) == 0;

    /// <summary>Greeting line received on connect.</summary>
    public string? Greeting => _greeting;

    /// <summary>Upper-case capability labels from CAPABILITIES (first word of each line); empty when unsupported.</summary>
    public IReadOnlyCollection<string> Capabilities => _capabilities;

    /// <summary>Group selected by the last successful GROUP command, or null.</summary>
    public string? CurrentGroup => _currentGroup;

    public DateTime LastActivityUtc => new(Volatile.Read(ref _lastActivityTicks), DateTimeKind.Utc);

    /// <summary>
    /// Inactivity timeout for connect, TLS handshake and every read/write. Initialized from
    /// <see cref="ServerConfig.TimeoutSeconds"/> (60 s when not positive), at most one day.
    /// </summary>
    public TimeSpan Timeout
    {
        get => _timeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            _timeout = value > MaxTimeout ? MaxTimeout : value;
        }
    }

    /// <summary>
    /// Upper bound for one BODY/ARTICLE/HEAD response (default 256 MB). A larger response throws
    /// <see cref="NntpProtocolException"/> and closes the connection (protection against runaway servers).
    /// </summary>
    public int MaxArticleBytes
    {
        get => _maxArticleBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0);
            _maxArticleBytes = value;
        }
    }

    /// <summary>AUTHINFO succeeded on this connection.</summary>
    public bool IsAuthenticated => _authenticated;

    /// <summary>RFC 8054 DEFLATE compression is active on this connection.</summary>
    public bool IsCompressed => _compressed;

    /// <summary>True when CAPABILITIES listed <paramref name="label"/> (and <paramref name="argument"/>, when given).</summary>
    public bool HasCapability(string label, string? argument = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        string key = label.ToUpperInvariant();
        if (!_capabilities.Contains(key)) return false;
        if (argument is null) return true;
        return _capabilityArgs.TryGetValue(key, out var args) && Array.IndexOf(args, argument.ToUpperInvariant()) >= 0;
    }

    /// <summary>
    /// TCP connect (+ implicit TLS when <see cref="ServerConfig.UseSsl"/>; certificate errors are fatal unless
    /// <see cref="ServerConfig.AllowInvalidCertificate"/>), read greeting (200/201 ok; 400/502 →
    /// <see cref="NntpServiceUnavailableException"/>), CAPABILITIES (failure ignored), MODE READER when needed
    /// (5xx ignored; 480 → authenticate first), AUTHINFO USER/PASS when <see cref="ServerConfig.HasCredentials"/>
    /// (281 ok; 381, or the non-standard 480 some servers send, → PASS; 481/482/502 → <see cref="NntpAuthenticationException"/>).
    /// Any greeting other than 200/201 (e.g. "481 Too many connections") is reported as
    /// <see cref="NntpServiceUnavailableException"/>, and so is a connection-limit reply during the session setup:
    /// providers enforce per-account limits when the login reveals the account, with ad-hoc replies such as
    /// "502 Too many connections" or "481 Connection limit reached" (see <see cref="IsConnectionLimitReply"/>); those are
    /// not credential errors. When <see cref="ServerConfig.UseHeaderCompression"/> is set and
    /// the server advertises "COMPRESS DEFLATE", RFC 8054 compression is activated after authentication.
    /// The capability list is read again after a successful MODE READER or login (it may change then), and MODE READER
    /// is never sent after authentication (RFC 4643 2.2). Calling it on a connected client reconnects.
    /// </summary>
    public Task ConnectAsync(CancellationToken ct = default) =>
        RunAsync(static (c, op, _) => c.ConnectCoreAsync(op), 0, ct, requireConnection: false);

    /// <summary>GROUP name → 211 parsed. 411 → <see cref="NntpNoSuchGroupException"/>.</summary>
    public Task<NntpGroupInfo> GroupAsync(string group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        group = group.Trim();
        if (!IsValidArgument(group))
        {
            return Task.FromException<NntpGroupInfo>(
                new NntpNoSuchGroupException($"Invalid newsgroup name \"{Preview(group)}\".", 411));
        }
        return RunAsync(static (c, op, g) => c.GroupCoreAsync(op, g), group, ct);
    }

    /// <summary>
    /// XOVER low-high (OVER if XOVER is rejected with 500) in the currently selected group, streaming:
    /// <paramref name="onHeader"/> is called for every parsed line as it arrives (no full buffering).
    /// 423/420 (no articles in range) returns 0. Unparseable lines are skipped. Returns the number of headers delivered.
    /// 412 (no group selected) throws <see cref="NntpProtocolException"/>. high &lt; low returns 0 without a command.
    /// When <see cref="ServerConfig.UseHeaderCompression"/> is set, the whole session may be compressed with
    /// RFC 8054 COMPRESS DEFLATE (negotiated in <see cref="ConnectAsync"/>; plain otherwise).
    /// </summary>
    public Task<int> OverviewAsync(long low, long high, Action<ArticleHeader> onHeader, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onHeader);
        ArgumentOutOfRangeException.ThrowIfNegative(low);
        if (high < low) return Task.FromResult(0);
        return RunAsync(static (c, op, a) => c.OverviewCoreAsync(op, a.low, a.high, a.onHeader), (low, high, onHeader), ct);
    }

    /// <summary>
    /// BODY &lt;id&gt;; writes the dot-unstuffed body (CRLF line endings, no terminator) into <paramref name="output"/>.
    /// 430/423/420, and 411/451 (sent by some servers for removed or unavailable articles) →
    /// <see cref="NntpArticleNotFoundException"/>; the connection stays usable. Returns bytes written.
    /// A syntactically impossible message-id (empty, whitespace/control characters, over 250 octets) cannot exist on
    /// any server and is reported as <see cref="NntpArticleNotFoundException"/> (430) without sending a command.
    /// </summary>
    public Task<int> BodyAsync(string messageId, IBufferWriter<byte> output, CancellationToken ct = default) =>
        FetchAsync("BODY", 222, messageId, output, ct);

    /// <summary>Convenience overload of BODY returning a new array.</summary>
    public async Task<byte[]> BodyAsync(string messageId, CancellationToken ct = default)
    {
        using var writer = new PooledBufferWriter(64 * 1024);
        await BodyAsync(messageId, writer, ct).ConfigureAwait(false);
        return writer.ToArray();
    }

    /// <summary>ARTICLE &lt;id&gt;: full raw article (headers, empty line, body), dot-unstuffed, CRLF.</summary>
    public async Task<byte[]> ArticleAsync(string messageId, CancellationToken ct = default)
    {
        using var writer = new PooledBufferWriter(64 * 1024);
        await ArticleAsync(messageId, writer, ct).ConfigureAwait(false);
        return writer.ToArray();
    }

    /// <summary>ARTICLE &lt;id&gt; streamed into <paramref name="output"/>. Returns bytes written.</summary>
    public Task<int> ArticleAsync(string messageId, IBufferWriter<byte> output, CancellationToken ct = default) =>
        FetchAsync("ARTICLE", 220, messageId, output, ct);

    /// <summary>HEAD &lt;id&gt;: raw header block, dot-unstuffed, CRLF.</summary>
    public async Task<byte[]> HeadAsync(string messageId, CancellationToken ct = default)
    {
        using var writer = new PooledBufferWriter(4 * 1024);
        await FetchAsync("HEAD", 221, messageId, writer, ct).ConfigureAwait(false);
        return writer.ToArray();
    }

    /// <summary>STAT &lt;id&gt;: true for 223, false for the "not on this server" replies (430/423/420/411/451).</summary>
    public Task<bool> StatAsync(string messageId, CancellationToken ct = default)
    {
        if (!TryFormatMessageId(messageId, out var id)) return Task.FromResult(false);
        return RunAsync(static (c, op, i) => c.StatCoreAsync(op, i), id, ct);
    }

    /// <summary>
    /// LIST ACTIVE [wildmat] (falls back to LIST when ACTIVE is rejected), streaming each "name high low status" line
    /// to <paramref name="onGroup"/>. Returns the number of groups.
    /// In the LIST fallback the wildmat is applied locally. Malformed lines are skipped.
    /// </summary>
    public Task<int> ListActiveAsync(string? wildmat, Action<NewsGroupInfo> onGroup, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onGroup);
        wildmat = NormalizeWildmat(wildmat);
        return RunAsync(static (c, op, a) => c.ListActiveCoreAsync(op, a.wildmat, a.onGroup), (wildmat, onGroup), ct);
    }

    /// <summary>LIST NEWSGROUPS [wildmat]: (name, description) pairs. Unsupported (5xx) returns 0.</summary>
    public Task<int> ListNewsgroupsAsync(string? wildmat, Action<string, string> onDescription, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onDescription);
        wildmat = NormalizeWildmat(wildmat);
        return RunAsync(static (c, op, a) => c.ListNewsgroupsCoreAsync(op, a.wildmat, a.onDescription),
            (wildmat, onDescription), ct);
    }

    /// <summary>
    /// Sends a single-line command and returns the status line (no multi-line handling). Diagnostics/tests.
    /// No 480 handling. The data block of a multi-line response is read and discarded so the session stays in sync.
    /// </summary>
    public Task<NntpResponse> SendCommandAsync(string command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Length == 0 || command.Length > MaxCommandLength || command.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new ArgumentException("The command must be a single non-empty line.", nameof(command));
        }
        return RunAsync(static (c, op, cmd) => c.SendCommandCoreAsync(op, cmd), command, ct);
    }

    /// <summary>
    /// QUIT (errors ignored) and close. The exchange is bounded in total by the timeout (at most 3 s), so a server that
    /// trickles its reply cannot keep the connection, and the pool slot it occupies while closing, for long.
    /// </summary>
    public async Task QuitAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _busy, BusyRunning, BusyIdle) != BusyIdle)
        {
            // Disposed, or another operation is running: just drop the connection.
            CloseTransport();
            return;
        }
        try
        {
            if (_connected && Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested)
            {
                var limit = _timeout < QuitTimeout ? _timeout : QuitTimeout;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(limit);
                var op = new OperationScope(deadline.Token, limit);
                try
                {
                    await WriteCommandAsync("QUIT", op).ConfigureAwait(false);
                    await ReadStatusAsync(op).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // QUIT is best effort.
                }
                finally
                {
                    op.Dispose();
                }
            }
        }
        finally
        {
            CloseTransport();
            _currentGroup = null;
            EndOperation();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CloseTransport();
        if (Interlocked.CompareExchange(ref _busy, BusyReleased, BusyIdle) == BusyIdle) ReleaseBuffers();
    }

    /// <summary>Sends QUIT when idle and connected (bounded wait), then disposes.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) == 0 && _connected && Volatile.Read(ref _busy) == BusyIdle)
        {
            await QuitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        Dispose();
    }

    /// <summary>
    /// For pools: true when the idle connection still looks usable (not closed by the server, no unsolicited data such
    /// as "400 idle timeout" waiting). Never blocks.
    /// </summary>
    internal bool IsIdleConnectionAlive()
    {
        if (!IsConnected || Volatile.Read(ref _busy) != BusyIdle) return false;
        var socket = _socket;
        var reader = _reader;
        if (socket is null || reader is null || reader.Buffered > 0) return false;
        try
        {
            return !socket.Poll(0, SelectMode.SelectRead);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    // ---- Operations ----------------------------------------------------------------------------------------

    private async Task<bool> ConnectCoreAsync(OperationScope op)
    {
        CloseTransport();
        ResetSessionState();

        string host = Server.Host?.Trim() ?? "";
        if (host.Length == 0) throw new NntpConnectionException("No server host name is configured.");
        if (Server.Port is < 1 or > 65535) throw new NntpConnectionException($"Invalid server port {Server.Port}.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        _socket = socket;
        ConfigureSocket(socket);
        op.Arm();
        await socket.ConnectAsync(host, Server.Port, op.Token).ConfigureAwait(false);
        op.Disarm();

        Stream stream = new NetworkStream(socket, ownsSocket: true);
        _stream = stream;
        if (Server.UseSsl)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            _stream = stream = ssl;
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.None, // OS defaults
            };
            if (Server.AllowInvalidCertificate) options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
            op.Arm();
            await ssl.AuthenticateAsClientAsync(options, op.Token).ConfigureAwait(false);
            op.Disarm();
        }

        if (_reader is null) _reader = new NntpLineReader(stream);
        else _reader.Reset(stream);
        _connected = true;

        var greeting = await ReadStatusAsync(op).ConfigureAwait(false);
        _greeting = greeting.ToString();
        if (greeting.Code is not (200 or 201))
        {
            throw new NntpServiceUnavailableException($"{host} refused the connection: {greeting}", greeting.Code);
        }
        _log.Info(LogSource, $"Connected to {host}:{Server.Port}{(Server.UseSsl ? " (TLS)" : "")}: {greeting}");

        await SetupSessionAsync(op).ConfigureAwait(false);
        return true;
    }

    private async Task SetupSessionAsync(OperationScope op)
    {
        int capabilitiesCode = await LoadCapabilitiesAsync(op).ConfigureAwait(false);
        if (capabilitiesCode == 480)
        {
            await AuthenticateAsync(op, "CAPABILITIES").ConfigureAwait(false);
            await LoadCapabilitiesAsync(op).ConfigureAwait(false);
        }

        bool capabilitiesStale = false;
        // RFC 4643 2.2: MODE READER must not be sent after authentication.
        if (!_capabilities.Contains("READER") && !_authenticated)
        {
            var r = await CommandAsync("MODE READER", op, log: true).ConfigureAwait(false);
            switch (r.Code)
            {
                case 200 or 201:
                    capabilitiesStale = _capabilitiesSupported;
                    break;
                case 480:
                    await AuthenticateAsync(op, "MODE READER").ConfigureAwait(false);
                    capabilitiesStale = _capabilitiesSupported;
                    break;
                case 400:
                    throw new NntpServiceUnavailableException($"{Server.Host}: {r}", r.Code);
                default:
                    if (IsConnectionLimitReply(r)) throw Refused(r);
                    _log.Debug(LogSource, $"MODE READER not accepted ({r}); continuing.");
                    break;
            }
        }

        if (Server.HasCredentials && !_authenticated)
        {
            await AuthenticateAsync(op, null).ConfigureAwait(false);
            capabilitiesStale |= _capabilitiesSupported;
        }

        // The capability list may change after MODE READER and after AUTHINFO (RFC 3977 5.3, RFC 4643 2.2).
        if (capabilitiesStale) await LoadCapabilitiesAsync(op).ConfigureAwait(false);

        if (Server.UseHeaderCompression && HasCapability("COMPRESS", "DEFLATE"))
        {
            await TryEnableCompressionAsync(op).ConfigureAwait(false);
        }
    }

    private async Task<int> LoadCapabilitiesAsync(OperationScope op)
    {
        var r = await CommandAsync("CAPABILITIES", op, log: true).ConfigureAwait(false);
        if (r.Code == 101)
        {
            var labels = new HashSet<string>(StringComparer.Ordinal);
            var args = new Dictionary<string, string[]>(StringComparer.Ordinal);
            int lines = 0;
            await ReadLinesAsync(op, line =>
            {
                // A real capability line is short; a 4 MiB one would only be kept to waste memory.
                if (++lines > MaxCapabilityLines || line.Length > MaxCapabilityLineLength) return;
                var words = OverviewParser.DecodeText(line).ToUpperInvariant()
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0) return;
                labels.Add(words[0]);
                args[words[0]] = words[1..];
            }).ConfigureAwait(false);
            _capabilities = labels.ToFrozenSet(StringComparer.Ordinal);
            _capabilityArgs = args.ToFrozenDictionary(StringComparer.Ordinal);
            _capabilitiesSupported = true;
        }
        else if (r.Code == 400 || IsConnectionLimitReply(r))
        {
            throw Refused(r);
        }
        return r.Code;
    }

    private async Task AuthenticateAsync(OperationScope op, string? trigger)
    {
        if (!Server.HasCredentials)
        {
            string what = trigger is null ? "" : $" ({trigger})";
            throw new NntpAuthenticationException(
                $"{Server.Host} requires authentication{what}, but no username is configured.", 480);
        }
        string user = Server.Username!;
        string password = Server.GetPassword();
        if (user.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 || password.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new NntpAuthenticationException("The username or password contains line breaks or NUL characters.", 0);
        }

        _authenticating = true;
        try
        {
            var r = await CommandAsync("AUTHINFO USER " + user, op, log: true).ConfigureAwait(false);
            // RFC 4643 never answers AUTHINFO USER with 480, but a few servers do when they want the password.
            if (r.Code is 381 or 480)
            {
                _log.Debug(LogSource, "> AUTHINFO PASS ****");
                await WriteCommandAsync("AUTHINFO PASS " + password, op, sensitive: true).ConfigureAwait(false);
                r = await ReadStatusAsync(op).ConfigureAwait(false);
                _log.Debug(LogSource, "< " + r);
            }
            if (r.Code == 281)
            {
                _authenticated = true;
                _log.Info(LogSource, $"Authenticated to {Server.Host} as {user}.");
                return;
            }
            // Per-account connection limits are enforced here, when the account becomes known: back off, not "bad login".
            if (r.Code == 400 || IsConnectionLimitReply(r)) throw Refused(r);
            throw new NntpAuthenticationException($"{Server.Host} rejected the login: {r}", r.Code);
        }
        finally
        {
            _authenticating = false;
        }
    }

    private async Task TryEnableCompressionAsync(OperationScope op)
    {
        var r = await CommandAsync("COMPRESS DEFLATE", op, log: true).ConfigureAwait(false);
        if (r.Code != 206)
        {
            if (r.Code == 400) throw new NntpServiceUnavailableException($"{Server.Host}: {r}", r.Code);
            _log.Info(LogSource, $"{Server.Host}: compression not enabled ({r}).");
            return;
        }
        var inner = _stream ?? throw new NntpConnectionException("Not connected.");
        var reader = _reader ?? throw new NntpConnectionException("Not connected.");
        if (reader.Buffered > 0) throw new NntpProtocolException("The server sent unexpected data after COMPRESS.");
        var compressed = new DeflateDuplexStream(inner);
        _stream = compressed;
        reader.Reset(compressed);
        _compressed = true;
        _log.Info(LogSource, $"{Server.Host}: DEFLATE compression active.");
    }

    private async Task<NntpGroupInfo> GroupCoreAsync(OperationScope op, string group)
    {
        var r = await ExecuteAsync("GROUP " + group, op).ConfigureAwait(false);
        switch (r.Code)
        {
            case 211:
            {
                var info = ParseGroupResponse(r, group);
                _currentGroup = group;
                return info;
            }
            case 411:
                throw new NntpNoSuchGroupException($"No such newsgroup on {Server.Host}: {group}", 411);
            default:
                throw Unexpected("GROUP", r);
        }
    }

    private async Task<int> OverviewCoreAsync(OperationScope op, long low, long high, Action<ArticleHeader> onHeader)
    {
        string range = string.Create(CultureInfo.InvariantCulture, $"{low}-{high}");
        string verb = _xoverUnsupported ? "OVER" : "XOVER";
        var r = await ExecuteAsync(verb + " " + range, op).ConfigureAwait(false);
        if (r.Code == 500 && !_xoverUnsupported)
        {
            _xoverUnsupported = true;
            verb = "OVER";
            r = await ExecuteAsync("OVER " + range, op).ConfigureAwait(false);
        }
        switch (r.Code)
        {
            case 224:
                break;
            case 420 or 423:
                return 0;
            case 412:
                throw new NntpProtocolException("No newsgroup selected (GROUP must precede XOVER).", r.Code);
            default:
                throw Unexpected(verb, r);
        }

        int count = 0;
        await ReadLinesAsync(op, line =>
        {
            if (OverviewParser.TryParse(line, out var header))
            {
                count++;
                onHeader(header);
            }
        }).ConfigureAwait(false);
        return count;
    }

    private Task<int> FetchAsync(string verb, int expectedCode, string messageId, IBufferWriter<byte> output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!TryFormatMessageId(messageId, out var id))
        {
            return Task.FromException<int>(new NntpArticleNotFoundException(
                $"Invalid message-id \"{Preview(messageId ?? "")}\".", 430));
        }
        return RunAsync(static (c, op, a) => c.FetchCoreAsync(op, a.verb, a.expectedCode, a.id, a.output),
            (verb, expectedCode, id, output), ct);
    }

    private async Task<int> FetchCoreAsync(OperationScope op, string verb, int expectedCode, string id, IBufferWriter<byte> output)
    {
        var r = await ExecuteAsync(verb + " " + id, op, log: false).ConfigureAwait(false);
        if (r.Code == expectedCode)
        {
            return (int)await ReadDataBlockAsync(op, output, _maxArticleBytes).ConfigureAwait(false);
        }
        if (IsArticleUnavailable(r.Code)) throw new NntpArticleNotFoundException($"{verb} {id}: {r}", r.Code);
        throw Unexpected(verb, r);
    }

    private async Task<bool> StatCoreAsync(OperationScope op, string id)
    {
        var r = await ExecuteAsync("STAT " + id, op, log: false).ConfigureAwait(false);
        if (r.Code == 223) return true;
        if (IsArticleUnavailable(r.Code)) return false;
        throw Unexpected("STAT", r);
    }

    /// <summary>
    /// Replies to an article request that mean "not on this server": 430 (no such message-id), 423/420 (number
    /// lookups), and 411 / 451, which some servers send for removed or unavailable articles ("451 Article removed
    /// (DMCA)"). None of them says anything about the session, so the connection stays usable.
    /// </summary>
    private static bool IsArticleUnavailable(int code) => code is 430 or 423 or 420 or 411 or 451;

    private async Task<int> ListActiveCoreAsync(OperationScope op, string? wildmat, Action<NewsGroupInfo> onGroup)
    {
        var r = await ExecuteAsync(wildmat is null ? "LIST ACTIVE" : "LIST ACTIVE " + wildmat, op).ConfigureAwait(false);
        bool filterLocally = false;
        if (r.Code is 500 or 501 or 503)
        {
            r = await ExecuteAsync("LIST", op).ConfigureAwait(false);
            filterLocally = wildmat is not null;
        }
        if (r.Code != 215) throw Unexpected("LIST ACTIVE", r);

        int count = 0;
        await ReadLinesAsync(op, line =>
        {
            if (!TryParseActiveLine(line, out var info)) return;
            if (filterLocally && !Wildmat.IsMatch(wildmat!, info.Name)) return;
            count++;
            onGroup(info);
        }).ConfigureAwait(false);
        return count;
    }

    private async Task<int> ListNewsgroupsCoreAsync(OperationScope op, string? wildmat, Action<string, string> onDescription)
    {
        var r = await ExecuteAsync(wildmat is null ? "LIST NEWSGROUPS" : "LIST NEWSGROUPS " + wildmat, op)
            .ConfigureAwait(false);
        if (r.Code is >= 500 and <= 599) return 0;
        if (r.Code != 215) throw Unexpected("LIST NEWSGROUPS", r);

        int count = 0;
        await ReadLinesAsync(op, line =>
        {
            line = OverviewParser.Trim(line);
            int split = line.IndexOfAny((byte)' ', (byte)'\t');
            if (!TryDecodeGroupName(split < 0 ? line : line[..split], out string? name)) return;
            string description = split < 0 ? "" : OverviewParser.DecodeText(line[(split + 1)..], MaxGroupDescriptionLength);
            count++;
            onDescription(name, description);
        }).ConfigureAwait(false);
        return count;
    }

    private async Task<NntpResponse> SendCommandCoreAsync(OperationScope op, string command)
    {
        var r = await CommandAsync(command, op, log: true).ConfigureAwait(false);
        if (IsMultiLineResponse(command, r.Code))
        {
            await ReadDataBlockAsync(op, null, long.MaxValue).ConfigureAwait(false);
        }

        string verb = FirstWord(command).ToUpperInvariant();
        if (verb is "GROUP" or "LISTGROUP") _currentGroup = null;
        if (r.Code is 205 or 400 || (r.Code == 206 && verb == "COMPRESS") || (r.Code == 382 && verb == "STARTTLS"))
        {
            // The server closes the session or changes the transport in a way this raw call cannot follow.
            CloseTransport();
        }
        return r;
    }

    // ---- Command / response plumbing -----------------------------------------------------------------------

    /// <summary>Command with 480 handling (authenticate + one retry) and 400 mapping.</summary>
    private async ValueTask<NntpResponse> ExecuteAsync(string command, OperationScope op, bool log = true)
    {
        var r = await CommandAsync(command, op, log).ConfigureAwait(false);
        if (r.Code == 480 && !_authenticating)
        {
            await AuthenticateAsync(op, FirstWord(command)).ConfigureAwait(false);
            r = await CommandAsync(command, op, log).ConfigureAwait(false);
            if (r.Code == 480)
            {
                throw new NntpAuthenticationException($"{Server.Host} still requires authentication after login: {r}", r.Code);
            }
        }
        if (r.Code == 400)
        {
            throw new NntpServiceUnavailableException($"{Server.Host} is closing the connection: {r}", r.Code);
        }
        return r;
    }

    private async ValueTask<NntpResponse> CommandAsync(string command, OperationScope op, bool log)
    {
        string shown = MaskCommand(command);
        bool sensitive = !ReferenceEquals(shown, command);
        if (log) _log.Debug(LogSource, "> " + shown);
        await WriteCommandAsync(command, op, sensitive).ConfigureAwait(false);
        var r = await ReadStatusAsync(op).ConfigureAwait(false);
        if (log) _log.Debug(LogSource, "< " + r);
        return r;
    }

    private async ValueTask WriteCommandAsync(string command, OperationScope op, bool sensitive = false)
    {
        var stream = _stream;
        var reader = _reader;
        if (!_connected || stream is null || reader is null) throw new NntpConnectionException("Not connected.");
        if (reader.Buffered > 0) throw new NntpProtocolException("The server sent unexpected data.");

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(command.Length) + 2);
        try
        {
            int n = Encoding.UTF8.GetBytes(command, buffer);
            buffer[n++] = (byte)'\r';
            buffer[n++] = (byte)'\n';
            op.Arm();
            await stream.WriteAsync(buffer.AsMemory(0, n), op.Token).ConfigureAwait(false);
            await stream.FlushAsync(op.Token).ConfigureAwait(false);
            op.Disarm();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: sensitive);
        }
    }

    private async ValueTask<NntpResponse> ReadStatusAsync(OperationScope op)
    {
        var reader = _reader ?? throw new NntpConnectionException("Not connected.");
        NntpResponse response;
        while (!TryReadStatus(reader, out response))
        {
            op.Arm();
            await reader.FillAsync(op.Token).ConfigureAwait(false);
            op.Disarm();
        }
        Touch();
        return response;
    }

    private async ValueTask ReadLinesAsync(OperationScope op, LineVisitor visitor)
    {
        var reader = _reader ?? throw new NntpConnectionException("Not connected.");
        int skipped = 0;
        while (!reader.ReadBlockLines(visitor, MaxDataLineLength, ref skipped))
        {
            op.Arm();
            await reader.FillAsync(op.Token).ConfigureAwait(false);
            op.Disarm();
        }
        Touch();
        if (skipped > 0) _log.Warn(LogSource, $"{Server.Host}: skipped {skipped} over-long response line(s).");
    }

    private async ValueTask<long> ReadDataBlockAsync(OperationScope op, IBufferWriter<byte>? output, long maxBytes)
    {
        var reader = _reader ?? throw new NntpConnectionException("Not connected.");
        var state = new DataBlockState(maxBytes);
        while (!reader.ReadDataBlock(output, ref state))
        {
            op.Arm();
            await reader.FillAsync(op.Token).ConfigureAwait(false);
            op.Disarm();
        }
        Touch();
        return state.Written;
    }

    private static bool TryReadStatus(NntpLineReader reader, out NntpResponse response)
    {
        response = default;
        switch (reader.TryReadLine(MaxStatusLineLength, out var line))
        {
            case LineReadResult.NeedMore:
                return false;
            case LineReadResult.TooLong:
                throw new NntpProtocolException("The server sent an over-long response line.");
        }
        response = ParseStatusLine(line);
        return true;
    }

    /// <summary>Parses "ddd text". Throws <see cref="NntpProtocolException"/> for anything else.</summary>
    internal static NntpResponse ParseStatusLine(ReadOnlySpan<byte> line)
    {
        if (line.Length < 3 || !char.IsAsciiDigit((char)line[0]) || !char.IsAsciiDigit((char)line[1])
            || !char.IsAsciiDigit((char)line[2]) || (line.Length > 3 && line[3] != (byte)' ' && line[3] != (byte)'\t'))
        {
            throw new NntpProtocolException($"Malformed server response \"{Preview(line)}\".");
        }
        int code = (line[0] - '0') * 100 + (line[1] - '0') * 10 + (line[2] - '0');
        string text = line.Length > 4 ? OverviewParser.DecodeText(line[4..]) : "";
        return new NntpResponse(code, text);
    }

    /// <summary>
    /// Parses a LIST ACTIVE line "name high low status" (high before low). Malformed → false, and so is a name longer
    /// than <see cref="MaxGroupNameLength"/> characters.
    /// </summary>
    internal static bool TryParseActiveLine(ReadOnlySpan<byte> line, [NotNullWhen(true)] out NewsGroupInfo? info)
    {
        info = null;
        var name = NextWord(ref line);
        var high = NextWord(ref line);
        var low = NextWord(ref line);
        var status = NextWord(ref line);
        if (!TryParseWatermark(high, out long hi) || !TryParseWatermark(low, out long lo)) return false;
        if (!TryDecodeGroupName(name, out string? decoded)) return false;
        char flag = status.IsEmpty ? 'y' : (char)status[0];
        info = new NewsGroupInfo(decoded, low: lo, high: hi, status: flag);
        return true;
    }

    /// <summary>
    /// Decodes a group name from a LIST reply: false when it is empty, contains control characters or is longer than
    /// <see cref="MaxGroupNameLength"/> characters (only a bounded prefix of the raw bytes is ever decoded).
    /// </summary>
    private static bool TryDecodeGroupName(ReadOnlySpan<byte> raw, [NotNullWhen(true)] out string? name)
    {
        name = null;
        // A character takes at most 4 bytes, so a longer raw name cannot fit; it is not decoded at all.
        if (raw.IsEmpty || raw.Length > 4 * MaxGroupNameLength || raw.IndexOfAnyInRange((byte)0, (byte)0x1F) >= 0) return false;
        string decoded = OverviewParser.DecodeText(raw);
        if (decoded.Length == 0 || decoded.Length > MaxGroupNameLength) return false;
        name = decoded;
        return true;
    }

    private static NntpGroupInfo ParseGroupResponse(NntpResponse r, string requested)
    {
        var parts = r.Text.Split((char[]?)null, 5, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long count)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long low)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long high))
        {
            throw new NntpProtocolException($"Malformed GROUP response: {r}", r.Code);
        }
        string name = parts.Length >= 4 ? parts[3] : requested;
        return new NntpGroupInfo(name, count, low, high);
    }

    private static ReadOnlySpan<byte> NextWord(ref ReadOnlySpan<byte> rest)
    {
        int start = 0;
        while (start < rest.Length && (rest[start] == (byte)' ' || rest[start] == (byte)'\t')) start++;
        rest = rest[start..];
        int end = rest.IndexOfAny((byte)' ', (byte)'\t');
        if (end < 0) end = rest.Length;
        var word = rest[..end];
        rest = rest[end..];
        return word;
    }

    private static bool TryParseWatermark(ReadOnlySpan<byte> raw, out long value)
    {
        value = 0;
        if (raw.IsEmpty) return false;
        foreach (byte b in raw)
        {
            uint digit = (uint)(b - '0');
            if (digit > 9) return false;
            value = value > (long.MaxValue - digit) / 10 ? long.MaxValue : value * 10 + digit;
        }
        return true;
    }

    /// <summary>Adds angle brackets; rejects ids that cannot be valid (RFC 3977 3.6) or could inject commands.</summary>
    internal static bool TryFormatMessageId(string? messageId, [NotNullWhen(true)] out string? formatted)
    {
        formatted = null;
        if (messageId is null) return false;
        var s = messageId.AsSpan().Trim();
        if (s.Length > 0 && s[0] == '<') s = s[1..];
        if (s.Length > 0 && s[^1] == '>') s = s[..^1];
        if (s.IsEmpty || s.Length > OverviewParser.MaxMessageIdLength) return false;
        foreach (char c in s)
        {
            if (c <= ' ' || c == '\u007f' || c == '<' || c == '>') return false;
        }
        if (Encoding.UTF8.GetByteCount(s) > OverviewParser.MaxMessageIdLength) return false;
        formatted = string.Concat("<", s, ">");
        return true;
    }

    private static bool IsValidArgument(string value)
    {
        if (value.Length == 0 || value.Length > MaxArgumentLength) return false;
        foreach (char c in value)
        {
            if (c <= ' ' || c == '\u007f') return false;
        }
        return true;
    }

    private static string? NormalizeWildmat(string? wildmat)
    {
        if (string.IsNullOrWhiteSpace(wildmat)) return null;
        wildmat = wildmat.Trim();
        if (!IsValidArgument(wildmat))
        {
            throw new ArgumentException("A wildmat must not contain whitespace or control characters.", nameof(wildmat));
        }
        return wildmat;
    }

    private static bool IsMultiLineResponse(string command, int code) => code switch
    {
        100 or 101 or 215 or 220 or 221 or 222 or 224 or 225 or 230 or 231 or 282 => true,
        211 => FirstWord(command).Equals("LISTGROUP", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>The command verb: first word, ignoring leading whitespace (RFC 3977 3.1 separates words by SP or TAB).</summary>
    private static string FirstWord(string command)
    {
        var rest = command.AsSpan();
        var word = NextToken(ref rest);
        return word.Length == command.Length ? command : word.ToString();
    }

    private static ReadOnlySpan<char> NextToken(ref ReadOnlySpan<char> rest)
    {
        rest = rest.TrimStart();
        int end = 0;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end])) end++;
        var token = rest[..end];
        rest = rest[end..];
        return token;
    }

    /// <summary>
    /// The command as it may be logged: AUTHINFO arguments other than the user name are replaced by "****"
    /// ("AUTHINFO PASS ****"; an unknown variant becomes "AUTHINFO ****"). Words may be separated by any whitespace and
    /// preceded by some, as servers accept. Returns <paramref name="command"/> itself when nothing is secret.
    /// </summary>
    internal static string MaskCommand(string command)
    {
        var rest = command.AsSpan();
        if (!NextToken(ref rest).Equals("AUTHINFO", StringComparison.OrdinalIgnoreCase)) return command;
        var variant = NextToken(ref rest);
        if (variant.IsEmpty || variant.Equals("USER", StringComparison.OrdinalIgnoreCase)) return command;
        foreach (string known in SecretAuthInfoVariants)
        {
            if (variant.Equals(known, StringComparison.OrdinalIgnoreCase)) return "AUTHINFO " + known + " ****";
        }
        return "AUTHINFO ****";
    }

    /// <summary>
    /// True when a 481/482/502 reply reports a connection limit ("502 Too many connections", "481 Connection limit
    /// reached", ...) rather than rejected credentials or an account problem. These codes have no standard meaning for
    /// limits, so the text decides. A limit means: use fewer connections and retry later (the pool's back-off).
    /// </summary>
    internal static bool IsConnectionLimitReply(NntpResponse response)
    {
        if (response.Code is not (481 or 482 or 502) || string.IsNullOrEmpty(response.Text)) return false;
        var text = response.Text.AsSpan();
        foreach (string phrase in AccountProblemPhrases)
        {
            if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase)) return false;
        }
        foreach (string phrase in ConnectionLimitPhrases)
        {
            if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private NntpServiceUnavailableException Refused(NntpResponse r) =>
        new($"{Server.Host} refused the connection: {r}", r.Code);

    private Exception Unexpected(string command, NntpResponse r) => r.Code switch
    {
        502 => new NntpServiceUnavailableException($"{Server.Host} denied {command}: {r}", r.Code),
        481 or 482 when IsConnectionLimitReply(r) =>
            new NntpServiceUnavailableException($"{Server.Host} refused {command}: {r}", r.Code),
        480 or 481 or 482 => new NntpAuthenticationException($"{Server.Host} requires authentication for {command}: {r}", r.Code),
        _ => new NntpProtocolException($"Unexpected response to {command} from {Server.Host}: {r}", r.Code),
    };

    private static string Preview(ReadOnlySpan<byte> raw)
    {
        if (raw.Length > 64) raw = raw[..64];
        Span<char> chars = stackalloc char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            byte b = raw[i];
            chars[i] = b is >= 0x20 and < 0x7f ? (char)b : '?';
        }
        return new string(chars);
    }

    private static string Preview(string text)
    {
        var s = text.Length > 64 ? text[..64] : text;
        return string.Create(s.Length, s, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++) dst[i] = char.IsControl(src[i]) ? '?' : src[i];
        });
    }

    private static void ConfigureSocket(Socket socket)
    {
        socket.NoDelay = true;
        socket.ReceiveBufferSize = SocketBufferSize;
        try
        {
            // Detect dead idle connections in the pool well before the OS default of two hours.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 60);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        {
            // Best effort.
        }
    }

    private void Touch() => Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    private void ResetSessionState()
    {
        _greeting = null;
        _currentGroup = null;
        _capabilities = FrozenSet<string>.Empty;
        _capabilityArgs = FrozenDictionary<string, string[]>.Empty;
        _capabilitiesSupported = false;
        _authenticated = false;
        _authenticating = false;
        _xoverUnsupported = false;
        _compressed = false;
    }

    // ---- Operation lifetime, failures, teardown -----------------------------------------------------------

    private async Task<TResult> RunAsync<TArg, TResult>(Func<NntpClient, OperationScope, TArg, Task<TResult>> body, TArg arg,
        CancellationToken ct, bool requireConnection = true)
    {
        ct.ThrowIfCancellationRequested();
        BeginOperation();
        var op = new OperationScope(ct, _timeout);
        try
        {
            if (requireConnection && !_connected) throw new NntpConnectionException($"Not connected to {Server.Host}.");
            return await body(this, op, arg).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var mapped = HandleFailure(ex, op, ct);
            if (ReferenceEquals(mapped, ex)) throw;
            throw mapped;
        }
        finally
        {
            op.Dispose();
            EndOperation();
        }
    }

    /// <summary>Closes the connection unless the error leaves it usable, and maps the exception for the caller.</summary>
    private Exception HandleFailure(Exception ex, OperationScope op, CancellationToken ct)
    {
        if (ex is NntpArticleNotFoundException or NntpNoSuchGroupException) return ex;

        bool wasConnected = _connected;
        CloseTransport();
        _currentGroup = null;

        if (ct.IsCancellationRequested)
        {
            return ex is OperationCanceledException oce && oce.CancellationToken == ct
                ? ex
                : new OperationCanceledException("The NNTP operation was cancelled.", ex, ct);
        }

        // The caller sees every failure (the exception) and reports it at the level it judges right: a download worker
        // warns once per outage, the pool once per refusal episode. Logged here at Debug, so an outage does not leave
        // one warning per connection attempt.
        if (ex is NntpException)
        {
            if (wasConnected) _log.Debug(LogSource, $"{Server.Host}: {ex.Message}");
            return ex;
        }

        bool transportError = ex is OperationCanceledException or IOException or SocketException
            or ObjectDisposedException or InvalidDataException or AuthenticationException;
        if (!transportError) return ex;

        Exception mapped;
        if (op.TimedOut)
        {
            mapped = new NntpConnectionException(
                $"Timed out after {op.Timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s waiting for {Server.Host}.", ex);
        }
        else if (ex is AuthenticationException)
        {
            string hint = Server.AllowInvalidCertificate ? "" : " (enable 'Allow invalid certificate' for self-signed servers)";
            mapped = new NntpConnectionException($"TLS handshake with {Server.Host} failed: {ex.Message}{hint}", ex);
        }
        else if (ex is SocketException se)
        {
            mapped = new NntpConnectionException($"Cannot connect to {Server.Host}:{Server.Port}: {se.Message}", ex);
        }
        else
        {
            mapped = new NntpConnectionException($"Connection to {Server.Host} failed: {ex.Message}", ex);
        }
        _log.Debug(LogSource, mapped.Message);
        return mapped;
    }

    private void BeginOperation()
    {
        if (Interlocked.CompareExchange(ref _busy, BusyRunning, BusyIdle) != BusyIdle)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            throw new InvalidOperationException("NntpClient is not thread-safe: another operation is in progress.");
        }
        if (Volatile.Read(ref _disposed) != 0)
        {
            EndOperation();
            throw new ObjectDisposedException(nameof(NntpClient));
        }
    }

    private void EndOperation()
    {
        Volatile.Write(ref _busy, BusyIdle);
        // Dispose() may have run while the operation was in flight; whoever wins this exchange returns the buffers.
        if (Volatile.Read(ref _disposed) != 0 && Interlocked.CompareExchange(ref _busy, BusyReleased, BusyIdle) == BusyIdle)
        {
            ReleaseBuffers();
        }
    }

    private void ReleaseBuffers()
    {
        var reader = _reader;
        _reader = null;
        reader?.Dispose();
    }

    private void CloseTransport()
    {
        _connected = false;
        _compressed = false;
        var stream = Interlocked.Exchange(ref _stream, null);
        var socket = Interlocked.Exchange(ref _socket, null);
        try
        {
            stream?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or InvalidOperationException)
        {
            // Closing a broken stream may fail; the socket is disposed below anyway.
        }
        socket?.Dispose();
    }

    /// <summary>Per-operation cancellation: caller token + re-armable inactivity timeout.</summary>
    private sealed class OperationScope : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationToken _caller;

        public OperationScope(CancellationToken caller, TimeSpan timeout)
        {
            _caller = caller;
            Timeout = timeout;
            _cts = caller.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(caller) : new CancellationTokenSource();
        }

        public TimeSpan Timeout { get; }

        public CancellationToken Token => _cts.Token;

        public bool TimedOut => _cts.IsCancellationRequested && !_caller.IsCancellationRequested;

        /// <summary>Starts (or restarts) the timeout before a network wait.</summary>
        public void Arm() => _cts.CancelAfter(Timeout);

        /// <summary>Stops the timer after a network wait so local processing time is not counted.</summary>
        public void Disarm()
        {
            if (!_cts.IsCancellationRequested) _cts.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
        }

        public void Dispose() => _cts.Dispose();
    }
}
