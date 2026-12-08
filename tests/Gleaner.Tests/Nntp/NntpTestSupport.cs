using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Nntp;

internal static class NntpTestData
{
    public const string BinGroup = "alt.binaries.test";
    public const string TextGroup = "comp.lang.csharp";
    public const string EmptyGroup = "alt.test.empty";
    public const string MiscGroup = "misc.test";
    public const string SpecialId = "special.body@gleaner";
    public const string Password = "s3cret pass";

    public static readonly DateTime BaseDate = new(2026, 12, 4, 12, 34, 56, DateTimeKind.Utc);

    /// <summary>Body with dot lines, empty lines and every byte value except NUL, CR and LF.</summary>
    public static byte[] SpecialBody()
    {
        var ms = new MemoryStream();
        void Line(byte[] bytes)
        {
            ms.Write(bytes);
            ms.Write("\r\n"u8);
        }

        Line("."u8.ToArray());
        Line(".."u8.ToArray());
        Line("..."u8.ToArray());
        Line(".hidden line"u8.ToArray());
        Line(Array.Empty<byte>());
        Line("normal"u8.ToArray());
        var all = Enumerable.Range(1, 255).Where(b => b != 10 && b != 13).Select(b => (byte)b).ToArray();
        for (int i = 0; i < all.Length; i += 61) Line(all.Skip(i).Take(61).ToArray());
        Line(all);
        Line(".".Concat(all.Select(b => (char)b)).Select(c => (byte)c).ToArray());
        Line("=ybegin part=1 line=128 size=10 name=x.bin"u8.ToArray());
        Line(" . "u8.ToArray());
        Line("."u8.ToArray());
        return ms.ToArray();
    }

    public static List<DemoGroup> CreateGroups(int binaryArticles = 30)
    {
        var bin = new DemoGroup(BinGroup, "Binary test group");
        for (int i = 1; i <= binaryArticles; i++)
        {
            bin.Articles.Add(new DemoArticle
            {
                MessageId = $"part{i}.test@gleaner",
                Subject = $"\"file.bin\" yEnc ({i}/{binaryArticles})",
                From = "Poster <poster@example.com>",
                DateUtc = BaseDate.AddMinutes(i),
                Body = Encoding.ASCII.GetBytes($"line one of {i}\r\n.dot line\r\n..two dots\r\nlast line\r\n"),
            });
        }

        var text = new DemoGroup(TextGroup, "C# discussion, ünïcödé");
        var special = new DemoArticle
        {
            MessageId = SpecialId,
            Subject = "Ünïcödé subject ☃",
            From = "Jörg <j@example.com>",
            DateUtc = BaseDate,
            Body = SpecialBody(),
        };
        special.ExtraHeaders["References"] = "<parent@gleaner>";
        special.ExtraHeaders["X-Test"] = "yes";
        text.Articles.Add(special);
        text.Articles.Add(new DemoArticle
        {
            MessageId = "lf.only@gleaner",
            Subject = "bare LF body",
            From = "lf@example.com",
            DateUtc = BaseDate,
            Body = "first\nsecond\n.third\nno newline at end"u8.ToArray(),
        });

        return new List<DemoGroup>
        {
            bin,
            text,
            new(EmptyGroup, "Nothing here"),
            new(MiscGroup, "Miscellaneous"),
            new("alt.test.other", "Other alt group"),
        };
    }

    public static DemoNntpServer StartServer(DemoServerOptions? options = null, int binaryArticles = 30)
    {
        var server = new DemoNntpServer(CreateGroups(binaryArticles), options);
        server.Start();
        return server;
    }

    public static ServerConfig ConfigFor(int port, string? user = null, string? password = null, int connections = 4,
        int timeoutSeconds = 10)
    {
        var config = new ServerConfig
        {
            Name = "test",
            Host = "127.0.0.1",
            Port = port,
            UseSsl = false,
            Connections = connections,
            TimeoutSeconds = timeoutSeconds,
            Username = user,
        };
        if (password is not null) config.SetPassword(password);
        return config;
    }

    public static async Task<NntpClient> ConnectAsync(DemoNntpServer server, ILog? log = null, string? user = null,
        string? password = null)
    {
        var client = new NntpClient(ConfigFor(server.Port, user, password), log);
        await client.ConnectAsync();
        return client;
    }

    /// <summary>Wire form of a CRLF body: lines starting with "." get one more "." (terminator not included).</summary>
    public static byte[] DotStuff(byte[] crlfBody)
    {
        var ms = new MemoryStream();
        bool lineStart = true;
        foreach (byte b in crlfBody)
        {
            if (lineStart && b == (byte)'.') ms.WriteByte((byte)'.');
            ms.WriteByte(b);
            lineStart = b == (byte)'\n';
        }
        return ms.ToArray();
    }

    /// <summary>Splits a CRLF body into its lines (without line ends).</summary>
    public static List<byte[]> SplitCrLfLines(byte[] crlfBody)
    {
        var lines = new List<byte[]>();
        int pos = 0;
        while (pos < crlfBody.Length)
        {
            int lf = Array.IndexOf(crlfBody, (byte)'\n', pos);
            if (lf < 0) lf = crlfBody.Length;
            int end = lf > pos && crlfBody[lf - 1] == (byte)'\r' ? lf - 1 : lf;
            lines.Add(crlfBody[pos..end]);
            pos = lf + 1;
        }
        return lines;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition not reached in time.");
            await Task.Delay(10);
        }
    }
}

internal sealed class CapturingLog : ILog
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    public void Write(LogLevel level, string source, string message) =>
        Entries.Enqueue(new LogEntry(DateTime.Now, level, source, message));

    public string AllText => string.Join("\n", Entries.Select(e => e.Message));
}

/// <summary>A connection accepted by <see cref="ScriptedNntpServer"/>.</summary>
internal sealed class ScriptedSession
{
    private readonly NetworkStream _stream;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _end;

    public ScriptedSession(Socket socket, int index)
    {
        Socket = socket;
        Index = index;
        _stream = new NetworkStream(socket, ownsSocket: true);
    }

    public Socket Socket { get; }

    /// <summary>0-based connection number.</summary>
    public int Index { get; }

    public bool Closed { get; private set; }

    /// <summary>Free-form per-connection state for scripts.</summary>
    public Dictionary<string, int> Counters { get; } = new();

    public int Next(string key)
    {
        Counters.TryGetValue(key, out int n);
        Counters[key] = n + 1;
        return n + 1;
    }

    /// <summary>Sends text; every char must be 0..255 (Latin-1), so raw bytes can be embedded.</summary>
    public Task SendAsync(string text) => SendAsync(Encoding.Latin1.GetBytes(text));

    public async Task SendAsync(byte[] data)
    {
        if (Closed) return;
        await _stream.WriteAsync(data);
        await _stream.FlushAsync();
    }

    public void Close()
    {
        Closed = true;
        try
        {
            Socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
        _stream.Dispose();
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        while (true)
        {
            int lf = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (lf >= 0)
            {
                int len = lf - _start;
                if (len > 0 && _buffer[lf - 1] == '\r') len--;
                var line = Encoding.UTF8.GetString(_buffer, _start, len);
                _start = lf + 1;
                return line;
            }
            if (_start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buffer.Length) return null;
            int n;
            try
            {
                n = await _stream.ReadAsync(_buffer.AsMemory(_end), ct);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                return null;
            }
            if (n == 0) return null;
            _end += n;
        }
    }
}

/// <summary>
/// Minimal fake NNTP server for hostile/edge-case tests: a script decides the raw bytes sent for every command.
/// Default greeting "200 scripted"; CAPABILITIES/MODE READER/QUIT get simple default answers unless the script
/// handles them (return true from the handler when the command was handled).
/// </summary>
internal sealed class ScriptedNntpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<ScriptedSession, string, Task<bool>> _onCommand;
    private readonly Func<ScriptedSession, Task> _onConnect;
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly List<Task> _sessions = new();
    private readonly Task _acceptLoop;
    private int _connections;

    public ScriptedNntpServer(Func<ScriptedSession, string, Task<bool>> onCommand, Func<ScriptedSession, Task>? onConnect = null)
    {
        _onCommand = onCommand;
        _onConnect = onConnect ?? (s => s.SendAsync("200 scripted server ready\r\n"));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public int Connections => Volatile.Read(ref _connections);

    public IReadOnlyList<string> Commands => _commands.ToArray();

    public ServerConfig Config(string? user = null, string? password = null, int timeoutSeconds = 5) =>
        NntpTestData.ConfigFor(Port, user, password, timeoutSeconds: timeoutSeconds);

    public async Task<NntpClient> ConnectAsync(string? user = null, string? password = null, ILog? log = null)
    {
        var client = new NntpClient(Config(user, password), log);
        await client.ConnectAsync();
        return client;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
            int index = Interlocked.Increment(ref _connections) - 1;
            var session = new ScriptedSession(socket, index);
            lock (_sessions) _sessions.Add(Task.Run(() => RunAsync(session)));
        }
    }

    private async Task RunAsync(ScriptedSession session)
    {
        try
        {
            await _onConnect(session);
            while (!session.Closed)
            {
                var line = await session.ReadLineAsync(_cts.Token);
                if (line is null) break;
                _commands.Enqueue(line);
                if (await _onCommand(session, line)) continue;
                await DefaultAsync(session, line);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            session.Close();
        }
    }

    private static Task DefaultAsync(ScriptedSession s, string line)
    {
        string verb = line.Split(' ')[0].ToUpperInvariant();
        switch (verb)
        {
            case "CAPABILITIES":
                return s.SendAsync("101 caps\r\nVERSION 2\r\nREADER\r\nOVER\r\n.\r\n");
            case "MODE":
                return s.SendAsync("201 reader\r\n");
            case "QUIT":
                return SendAndClose(s, "205 bye\r\n");
            default:
                return s.SendAsync("500 what?\r\n");
        }
    }

    private static async Task SendAndClose(ScriptedSession s, string text)
    {
        await s.SendAsync(text);
        s.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        Task[] sessions;
        lock (_sessions) sessions = _sessions.ToArray();
        try
        {
            await Task.WhenAll(sessions.Append(_acceptLoop)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }
        _cts.Dispose();
    }
}

/// <summary>Stream returning at most <c>chunk</c> bytes per read (exercises every buffer boundary).</summary>
internal sealed class TrickleStream : Stream
{
    private readonly byte[] _data;
    private readonly int _chunk;
    private int _pos;

    public TrickleStream(byte[] data, int chunk = 1)
    {
        _data = data;
        _chunk = chunk;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _data.Length;

    public override long Position
    {
        get => _pos;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = Math.Min(Math.Min(_chunk, buffer.Length), _data.Length - _pos);
        _data.AsSpan(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Byte-level NNTP client for checking exactly what a server puts on the wire.</summary>
internal sealed class RawNntpConnection : IAsyncDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly byte[] _buffer = new byte[1024 * 1024];
    private int _start;
    private int _end;

    private RawNntpConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public static async Task<RawNntpConnection> OpenAsync(int port)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
        return new RawNntpConnection(tcp);
    }

    public Task SendAsync(string line) => SendRawAsync(Encoding.UTF8.GetBytes(line + "\r\n"));

    public async Task SendRawAsync(byte[] data)
    {
        await _stream.WriteAsync(data);
        await _stream.FlushAsync();
    }

    /// <summary>Next line without its line end (raw bytes); null when the server closed the connection.</summary>
    public async Task<byte[]?> ReadLineBytesAsync()
    {
        using var timeout = new CancellationTokenSource(ReadTimeout);
        while (true)
        {
            int lf = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (lf >= 0)
            {
                int len = lf - _start;
                if (len > 0 && _buffer[lf - 1] == (byte)'\r') len--;
                var line = _buffer.AsSpan(_start, len).ToArray();
                _start = lf + 1;
                return line;
            }
            if (_start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buffer.Length) throw new InvalidDataException("Line too long.");
            int n;
            try
            {
                n = await _stream.ReadAsync(_buffer.AsMemory(_end), timeout.Token);
            }
            catch (IOException)
            {
                return null; // reset by the server
            }
            if (n == 0) return null;
            _end += n;
        }
    }

    /// <summary>Next line decoded as UTF-8; null when the server closed the connection.</summary>
    public async Task<string?> ReadLineAsync()
    {
        var bytes = await ReadLineBytesAsync();
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Sends a command line and returns the status line.</summary>
    public async Task<string> CommandAsync(string line)
    {
        await SendAsync(line);
        return await ReadLineAsync() ?? throw new EndOfStreamException("The server closed the connection.");
    }

    /// <summary>Lines of a multi-line block exactly as sent (still dot-stuffed), terminator excluded.</summary>
    public async Task<List<byte[]>> ReadBlockAsync()
    {
        var lines = new List<byte[]>();
        while (true)
        {
            var line = await ReadLineBytesAsync() ?? throw new EndOfStreamException("Connection closed inside a block.");
            if (line is [(byte)'.']) return lines;
            lines.Add(line);
        }
    }

    public async Task<List<string>> ReadTextBlockAsync() =>
        (await ReadBlockAsync()).Select(l => Encoding.UTF8.GetString(l)).ToList();

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}
