using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Services;

/// <summary>
/// Every test that constructs an AppSession (which sets the process-wide fallback encodings) runs in this collection,
/// alone and one after another.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppSessionCollection
{
    public const string Name = "Services.AppSession (process-wide state)";
}

/// <summary>
/// Temporary data folder, demo servers and sessions of one test. Disposing closes the sessions, stops the servers,
/// restores HeaderDecoder/OverviewParser.FallbackEncoding and deletes the folder.
/// </summary>
internal sealed class SessionTestEnv : IAsyncDisposable
{
    private readonly Encoding _headerFallback = HeaderDecoder.FallbackEncoding;
    private readonly Encoding _overviewFallback = OverviewParser.FallbackEncoding;
    private readonly List<AppSession> _sessions = new();
    private readonly List<IAsyncDisposable> _servers = new();

    public SessionTestEnv()
    {
        Root = Path.Combine(Path.GetTempPath(), "gleaner-services-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Paths = new AppPaths(Path.Combine(Root, "data"));
        DownloadFolder = Path.Combine(Root, "downloads");
    }

    public string Root { get; }
    public AppPaths Paths { get; }
    public string DownloadFolder { get; }

    /// <summary>A session on <see cref="Paths"/>; downloads are paused, the download folder is inside <see cref="Root"/>.</summary>
    public AppSession CreateSession(Action<AppSettings>? configure = null)
    {
        var session = new AppSession(Paths);
        _sessions.Add(session);
        session.Downloads.Pause();
        session.Settings.DownloadFolder = DownloadFolder;
        configure?.Invoke(session.Settings);
        return session;
    }

    public async Task CloseSessionAsync(AppSession session)
    {
        _sessions.Remove(session);
        await session.DisposeAsync();
    }

    public DemoNntpServer StartServer(params DemoGroup[] groups) => StartServer(null, groups);

    public DemoNntpServer StartServer(DemoServerOptions? options, params DemoGroup[] groups)
    {
        var server = new DemoNntpServer(groups, options);
        _servers.Add(server);
        server.Start(0);
        return server;
    }

    public void Track(IAsyncDisposable server) => _servers.Add(server);

    /// <summary>Adds a plain-text loopback server to the session's settings.</summary>
    public static ServerConfig AddServer(AppSession session, int port, int connections = 4)
    {
        var server = new ServerConfig
        {
            Name = "Test server",
            Host = "127.0.0.1",
            Port = port,
            UseSsl = false,
            Connections = connections,
            TimeoutSeconds = 15,
        };
        session.Settings.Servers.Add(server);
        return server;
    }

    public string NewFolder(string name)
    {
        string path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.ToArray())
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Cleanup only.
            }
        }
        foreach (var server in _servers)
        {
            try
            {
                await server.DisposeAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Cleanup only.
            }
        }
        HeaderDecoder.FallbackEncoding = _headerFallback;
        OverviewParser.FallbackEncoding = _overviewFallback;
        for (int attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100);
            }
        }
    }
}

/// <summary>IProgress that runs the handler synchronously on the reporting thread.</summary>
internal sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;

    public SyncProgress(Action<T> handler) => _handler = handler;

    public void Report(T value) => _handler(value);
}

/// <summary>Records the JobFinished events of a download manager.</summary>
internal sealed class FinishedJobs : IDisposable
{
    private readonly DownloadManager _downloads;
    private readonly List<DownloadJobSnapshot> _finished = new();

    public FinishedJobs(DownloadManager downloads)
    {
        _downloads = downloads;
        downloads.JobFinished += OnFinished;
    }

    /// <summary>The <paramref name="occurrence"/>-th JobFinished of the job (1 = the first).</summary>
    public async Task<DownloadJobSnapshot> WaitAsync(Guid jobId, int occurrence = 1, int timeoutMs = 60_000)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_finished)
            {
                var matches = _finished.Where(j => j.Id == jobId).ToList();
                if (matches.Count >= occurrence) return matches[occurrence - 1];
            }
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                var job = _downloads.GetSnapshot().FirstOrDefault(j => j.Id == jobId);
                string files = job is null ? "" : string.Join(", ", job.Files.Select(f => $"{f.FileName}={f.Status}"));
                throw new TimeoutException($"Job {jobId} did not finish (#{occurrence}): {job?.Status.ToString() ?? "not in the queue"} "
                                           + $"{job?.Message} {files}");
            }
            await Task.Delay(25);
        }
    }

    public void Dispose() => _downloads.JobFinished -= OnFinished;

    private void OnFinished(object? sender, DownloadJobSnapshot job)
    {
        lock (_finished) _finished.Add(job);
    }
}

/// <summary>A log that keeps every message (thread-safe).</summary>
internal sealed class MessageLog : ILog
{
    private readonly List<string> _messages = new();

    public void Write(LogLevel level, string source, string message)
    {
        lock (_messages) _messages.Add(message);
    }

    /// <summary>How many messages contain <paramref name="fragment"/>.</summary>
    public int Count(string fragment)
    {
        lock (_messages) return _messages.Count(m => m.Contains(fragment, StringComparison.Ordinal));
    }
}

/// <summary>Builders for demo server content.</summary>
internal static class TestContent
{
    public static readonly DateTime BaseDate = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, 0, 0, 0,
        DateTimeKind.Utc).AddDays(-2);

    public static DemoArticle Text(string messageId, string subject, string from = "Poster <poster@example.com>", string body = "Hello.",
        DateTime? date = null, long number = 0) => new()
    {
        Number = number,
        MessageId = messageId,
        Subject = subject,
        From = from,
        DateUtc = date ?? BaseDate,
        Body = Encoding.UTF8.GetBytes(body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n"),
    };

    /// <summary>A group of <paramref name="count"/> text articles numbered 1..count ("Subject 1"...).</summary>
    public static DemoGroup TextGroup(string name, int count, string idPrefix = "t", Func<int, DateTime>? date = null)
    {
        var group = new DemoGroup(name, "Test group " + name);
        for (int i = 1; i <= count; i++)
        {
            group.Articles.Add(Text($"{idPrefix}{i}.{name}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture),
                date: date?.Invoke(i)));
        }
        return group;
    }

    /// <summary>Deterministic pseudo-random bytes.</summary>
    public static byte[] Bytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>The yEnc articles of one file: subject '{prefix}"name" yEnc (p/n)', one article per part.</summary>
    public static List<DemoArticle> Binary(string fileName, byte[] data, int parts, string from, string idPrefix, string subjectPrefix = "",
        DateTime? date = null)
    {
        var result = new List<DemoArticle>(parts);
        int partSize = Math.Max(1, (data.Length + parts - 1) / parts);
        uint crc = Crc32.Compute(data);
        for (int p = 1; p <= parts; p++)
        {
            int offset = Math.Min(data.Length, (p - 1) * partSize);
            int length = Math.Min(partSize, data.Length - offset);
            byte[] body = parts == 1
                ? YEnc.Encode(data, fileName, data.Length, 1, 1, 0)
                : YEnc.Encode(data.AsSpan(offset, length), fileName, data.Length, p, parts, offset, fullFileCrc: p == parts ? crc : null);
            result.Add(new DemoArticle
            {
                MessageId = $"{idPrefix}.part{p}@test",
                Subject = string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}\"{fileName}\" yEnc ({p}/{parts})"),
                From = from,
                DateUtc = date ?? BaseDate,
                Body = body,
            });
        }
        return result;
    }

    /// <summary>"n\tsubject\tfrom\tdate\t&lt;id&gt;\t\tbytes\tlines" with the subject as raw bytes.</summary>
    public static byte[] OverviewLine(long number, byte[] rawSubject, string from, DateTime date, string messageId)
    {
        string dateText = date.ToString("ddd, dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " +0000";
        var bytes = new List<byte>();
        bytes.AddRange(Encoding.ASCII.GetBytes(number.ToString(CultureInfo.InvariantCulture) + "\t"));
        bytes.AddRange(rawSubject);
        bytes.AddRange(Encoding.ASCII.GetBytes($"\t{from}\t{dateText}\t<{messageId}>\t\t1234\t12"));
        return bytes.ToArray();
    }

    /// <summary>
    /// Writes <paramref name="posts"/> yEnc posts of <paramref name="parts"/> parts each straight into the header cache
    /// (no group state: nothing is recorded as fetched). Post k is "file{k:D6}.bin" at articles k*parts+1 .. (k+1)*parts.
    /// </summary>
    public static void WriteCachedPosts(SessionTestEnv env, ServerConfig server, string group, int posts, int parts,
        string from = "Poster <poster@example.com>")
    {
        var headers = new List<ArticleHeader>(posts * parts);
        for (int k = 0; k < posts; k++)
        {
            for (int p = 1; p <= parts; p++)
            {
                headers.Add(new ArticleHeader
                {
                    Number = (long)k * parts + p,
                    Subject = string.Create(CultureInfo.InvariantCulture, $"\"file{k:D6}.bin\" yEnc ({p}/{parts})"),
                    From = from,
                    DateUtc = BaseDate.AddSeconds(k),
                    MessageId = string.Create(CultureInfo.InvariantCulture, $"file{k}.p{p}@cached.test"),
                    Bytes = 4_000,
                    Lines = 30,
                });
            }
        }
        new HeaderCache(env.Paths).Append(server.Id, group, headers);
    }

    public static PostItem Find(GroupData group, Func<PostItem, bool> predicate) =>
        group.GetPostsSnapshot().FirstOrDefault(predicate) ?? throw new InvalidOperationException("Post not found.");

    public static PostItem FindFile(GroupData group, string fileName) => Find(group, p => p.FileName == fileName);

    public static PostItem FindSubject(GroupData group, string subject) => Find(group, p => p.Subject == subject);

    /// <summary>XOVER commands of the log (from index <paramref name="from"/> on) as (low, high).</summary>
    public static List<(long Low, long High)> XoverRanges(DemoNntpServer server, int from = 0)
    {
        var result = new List<(long, long)>();
        var log = server.GetCommandLog();
        for (int i = from; i < log.Count; i++)
        {
            string line = log[i];
            if (!line.StartsWith("XOVER ", StringComparison.OrdinalIgnoreCase)) continue;
            string[] range = line[6..].Split('-');
            result.Add((long.Parse(range[0], CultureInfo.InvariantCulture), long.Parse(range[1], CultureInfo.InvariantCulture)));
        }
        return result;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 15_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(25);
        }
    }

    /// <summary>A port nobody listens on.</summary>
    public static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>
/// Minimal NNTP server whose articles a test sets, removes or makes on request between fetches: overview lines are raw
/// bytes per article number (the demo server only writes UTF-8) or made on request for 1..high, GROUP reports the
/// numbers it has unless <see cref="GroupReply"/> says otherwise, XOVER/OVER "low-high" returns the lines in that
/// range (or the same fixed lines for every range), and every command is recorded. Enough for NntpClient: greeting,
/// CAPABILITIES, MODE READER, GROUP, XOVER/OVER, DATE, QUIT.
/// </summary>
internal sealed class MutableOverviewServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _sessions = new();
    private readonly SortedDictionary<long, byte[]> _lines = new();
    private readonly List<string> _commands = new();
    private readonly string _group;
    private readonly byte[]? _fixedOverview;
    private readonly Task _acceptLoop;
    private Func<long, byte[]>? _generator;
    private long _generatedHigh;
    private string? _groupReply;
    private int _overviewCommands;

    /// <param name="group">The newsgroup named in the computed GROUP reply.</param>
    /// <param name="fixedOverview">Overview lines, joined by CRLF, for every XOVER/OVER whatever its range. GROUP does
    /// not count them: pass a <paramref name="groupReply"/> too, or the group looks empty to the client.</param>
    /// <param name="groupReply">The first <see cref="GroupReply"/>.</param>
    public MutableOverviewServer(string group, byte[]? fixedOverview = null, string? groupReply = null)
    {
        _group = group;
        _fixedOverview = fixedOverview;
        _groupReply = groupReply;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }

    public List<string> Commands
    {
        get
        {
            lock (_commands) return _commands.ToList();
        }
    }

    /// <summary>How many XOVER/OVER commands the server answered.</summary>
    public int OverviewCommands => Volatile.Read(ref _overviewCommands);

    /// <summary>The whole GROUP reply line (without CRLF) to send instead of the computed one; null: computed.</summary>
    public string? GroupReply
    {
        get
        {
            lock (_lines) return _groupReply;
        }
        set
        {
            lock (_lines) _groupReply = value;
        }
    }

    public void Set(long number, byte[] overviewLine)
    {
        lock (_lines) _lines[number] = overviewLine;
    }

    public void Remove(long number)
    {
        lock (_lines) _lines.Remove(number);
    }

    /// <summary>Forgets every article (also a generator).</summary>
    public void Clear()
    {
        lock (_lines)
        {
            _lines.Clear();
            _generator = null;
            _generatedHigh = 0;
        }
    }

    /// <summary>Articles 1..<paramref name="high"/> whose overview lines are made on request (instead of <see cref="Set"/>).</summary>
    public void Generate(long high, Func<long, byte[]> line)
    {
        lock (_lines)
        {
            _generator = line;
            _generatedHigh = high;
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
            lock (_sessions) _sessions.Add(ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                await WriteAsync(stream, "200 Overview test server ready\r\n");
                while (true)
                {
                    string? line = await ReadLineAsync(stream);
                    if (line is null) return;
                    lock (_commands) _commands.Add(line);
                    string upper = line.ToUpperInvariant();
                    if (upper.StartsWith("CAPABILITIES", StringComparison.Ordinal))
                    {
                        await WriteAsync(stream, "101 Capability list:\r\nVERSION 2\r\nREADER\r\nOVER\r\n.\r\n");
                    }
                    else if (upper.StartsWith("MODE READER", StringComparison.Ordinal))
                    {
                        await WriteAsync(stream, "200 Reader mode\r\n");
                    }
                    else if (upper.StartsWith("GROUP ", StringComparison.Ordinal))
                    {
                        string? reply;
                        long count, low, high;
                        lock (_lines)
                        {
                            reply = _groupReply;
                            if (_generator is not null)
                            {
                                count = _generatedHigh;
                                low = 1;
                                high = _generatedHigh;
                            }
                            else
                            {
                                count = _lines.Count;
                                low = count == 0 ? 1 : _lines.Keys.First();
                                high = count == 0 ? 0 : _lines.Keys.Last();
                            }
                        }
                        reply ??= string.Create(CultureInfo.InvariantCulture, $"211 {count} {low} {high} {_group}");
                        await WriteAsync(stream, reply + "\r\n");
                    }
                    else if (upper.StartsWith("XOVER ", StringComparison.Ordinal) || upper.StartsWith("OVER ", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _overviewCommands);
                        List<byte[]> lines = _fixedOverview is null ? ArticleLines(line) : _fixedOverview.Length == 0 ? [] : [_fixedOverview];
                        using var response = new MemoryStream();
                        response.Write("224 Overview information follows\r\n"u8);
                        foreach (byte[] overview in lines)
                        {
                            response.Write(overview);
                            response.Write("\r\n"u8);
                        }
                        response.Write(".\r\n"u8);
                        await stream.WriteAsync(response.GetBuffer().AsMemory(0, (int)response.Length), _cts.Token);
                    }
                    else if (upper.StartsWith("DATE", StringComparison.Ordinal))
                    {
                        await WriteAsync(stream, "111 20260101000000\r\n");
                    }
                    else if (upper.StartsWith("QUIT", StringComparison.Ordinal))
                    {
                        await WriteAsync(stream, "205 Bye\r\n");
                        return;
                    }
                    else
                    {
                        await WriteAsync(stream, "500 Unknown command\r\n");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Connection closed.
            }
        }
    }

    /// <summary>The lines of the articles in the range of an XOVER/OVER command: "low-high" or "low-".</summary>
    private List<byte[]> ArticleLines(string command)
    {
        string[] range = command[(command.IndexOf(' ', StringComparison.Ordinal) + 1)..].Split('-');
        long from = long.Parse(range[0], CultureInfo.InvariantCulture);
        long to = range.Length > 1 && range[1].Length > 0
            ? long.Parse(range[1], CultureInfo.InvariantCulture)
            : long.MaxValue;
        lock (_lines)
        {
            if (_generator is { } generate)
            {
                var lines = new List<byte[]>();
                for (long n = Math.Max(1, from); n <= Math.Min(to, _generatedHigh); n++) lines.Add(generate(n));
                return lines;
            }
            return _lines.Where(e => e.Key >= from && e.Key <= to).Select(e => e.Value).ToList();
        }
    }

    private async Task WriteAsync(NetworkStream stream, string text) =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), _cts.Token);

    private async Task<string?> ReadLineAsync(NetworkStream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one, _cts.Token);
            if (n == 0 || bytes.Count > 4096) return null;
            if (one[0] == (byte)'\n') return Encoding.ASCII.GetString(bytes.ToArray());
            if (one[0] != (byte)'\r') bytes.Add(one[0]);
        }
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
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or SocketException)
        {
            // Best effort.
        }
        _cts.Dispose();
    }
}
