using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Header cache and group state of the AppSession facade, next to <see cref="AppSessionCrossModuleTests"/>: interrupted
/// fetches across a restart, renumbered and lagging servers, headers cached with an old fallback charset, removing one
/// of several servers, and a downloaded file of a finished set picked again.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionCacheConsistencyTests
{
    private const string PosterA = "Poster A <a@example.com>";

    static AppSessionCacheConsistencyTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    // ---- Interrupted fetches ---------------------------------------------------------------------------------------

    [Fact]
    public async Task The_gap_of_an_interrupted_New_fetch_is_still_fetched_after_a_restart()
    {
        const string name = "alt.test.gap";
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup(name, 100));
        static void Configure(AppSettings s)
        {
            s.HeaderChunkSize = 10;
            s.HeaderConnections = 1;
            s.DefaultHeaderCount = 20;
        }
        var session = env.CreateSession(Configure);
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.SaveSettings();
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(20, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders); // 81..100

        for (int i = 101; i <= 200; i++) demo.AddArticle(name, Text($"t{i}.{name}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture)));
        using (var cts = new CancellationTokenSource())
        {
            var interrupted = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0,
                new SyncProgress<HeaderProgress>(p => { if (p.Done >= 10) cts.Cancel(); }), cts.Token);
            Assert.True(interrupted.Cancelled);
        }
        Assert.Equal(101, group.State.PendingNewFrom); // 191..200 came in, 101..190 did not
        await env.CloseSessionAsync(session); // saves the group state

        var restarted = env.CreateSession(Configure);
        var stored = Assert.Single(restarted.Settings.Servers);
        var probe = await restarted.ProbeGroupAsync(stored, name);
        Assert.Equal(90, probe.NewSinceCached);

        group = await restarted.OpenGroupAsync(stored, name);
        Assert.Equal(90, GroupProbe.FromState(group.State).NewSinceCached); // what the group tree shows after a restart
        var again = await restarted.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(90, again.NewHeaders);
        Assert.Equal(120, group.Count);
        Assert.Null(group.State.PendingNewFrom);
        Assert.Equal(0, (await restarted.ProbeGroupAsync(stored, name)).NewSinceCached);
    }

    [Fact]
    public async Task An_interrupted_All_fetch_leaves_only_the_newest_articles_to_the_next_New_fetch()
    {
        const string name = "alt.test.all";
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup(name, 100));
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 10;
            s.HeaderConnections = 1;
            s.DefaultHeaderCount = 20;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        using (var cts = new CancellationTokenSource())
        {
            var interrupted = await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0,
                new SyncProgress<HeaderProgress>(p => { if (p.Done >= 10) cts.Cancel(); }), cts.Token);
            Assert.True(interrupted.Cancelled);
        }
        Assert.Equal(10, group.Count); // 91..100

        // "New" on an empty cache means the newest DefaultHeaderCount (81..100): only 81..90 of that is missing. The older
        // articles the All fetch did not get are left to All / Last, not turned into "new" ones.
        var probe = await session.ProbeGroupAsync(server, name);
        Assert.Equal((10L, 90L), (probe.NewSinceCached, probe.Uncached));
        var again = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(10, again.NewHeaders);
        Assert.Equal(20, group.Count);
        Assert.Null(group.State.PendingNewFrom);
    }

    [Fact]
    public void A_stored_state_gives_the_probe_counts_of_its_last_GROUP()
    {
        var state = new GroupState { Group = "alt.test.state", ServerLow = 1, ServerHigh = 100, ServerCount = 100 };
        state.Fetched.AddRange(71, 100);
        Assert.Equal(new GroupProbe(1, 100, 100, 0, 70), GroupProbe.FromState(state));

        // An interrupted fetch left 50..70 pending: they count as new until a "New" fetch gets them.
        state.PendingNewFrom = 50;
        Assert.Equal(new GroupProbe(1, 100, 100, 21, 70), GroupProbe.FromState(state));

        // Nothing cached: everything the server has is new.
        Assert.Equal(new GroupProbe(1, 100, 100, 100, 100),
            GroupProbe.FromState(new GroupState { Group = "x", ServerLow = 1, ServerHigh = 100, ServerCount = 100 }));
    }

    // ---- Renumbered groups -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Other_articles_at_cached_numbers_drop_the_old_numbering_with_its_read_marks()
    {
        const string name = "alt.test.renumbered";
        await using var env = new SessionTestEnv();
        var original = env.StartServer(Numbered(name, "old", "Old numbering", 5));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, original.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [FindSubject(group, "Old numbering 2")], read: true);

        // GROUP says 1..3 while 1..5 are cached, and 1..3 are other articles now.
        var renumbered = env.StartServer(Numbered(name, "new", "New numbering", 3));
        await original.StopAsync();
        server.Port = renumbered.Port;
        var fetch = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.Equal(3, fetch.NewHeaders);
        Assert.Equal(new[] { "New numbering 1", "New numbering 2", "New numbering 3" }, Subjects(group));
        Assert.True(group.State.Read.IsEmpty);
        Assert.Contains(session.Log.GetRecent(), e => e.Message.Contains("renumbered the group", StringComparison.Ordinal));

        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(new[] { "New numbering 1", "New numbering 2", "New numbering 3" }, Subjects(group));
    }

    [Fact]
    public async Task A_server_lagging_behind_the_cache_with_the_same_articles_keeps_the_cache()
    {
        const string name = "alt.test.lagging";
        await using var env = new SessionTestEnv();
        var ahead = env.StartServer(Numbered(name, "same", "Article", 5));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, ahead.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(5, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        session.MarkRead(group, [FindSubject(group, "Article 4")], read: true);

        // A load-balanced backend that has not seen articles 4 and 5 yet.
        var behind = env.StartServer(Numbered(name, "same", "Article", 3));
        await ahead.StopAsync();
        server.Port = behind.Port;
        var fetch = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.Equal(0, fetch.NewHeaders);
        Assert.False(fetch.Cancelled);
        Assert.Equal(5, group.Count);
        Assert.True(group.State.Read.Contains(4));
        Assert.DoesNotContain(session.Log.GetRecent(), e => e.Message.Contains("renumbered", StringComparison.Ordinal));
        Assert.Equal(0, (await session.ProbeGroupAsync(server, name)).NewSinceCached);
    }

    // ---- Fallback charset ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Headers_cached_with_the_old_fallback_charset_are_read_again_and_join_the_parts_fetched_after_the_change()
    {
        const string name = "alt.binaries.korean";
        await using var env = new SessionTestEnv();
        var cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        byte[] Line(int part) => OverviewLine(part,
            cp949.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\"한글영화.part01.rar\" yEnc ({part}/2)")),
            "poster@example.com", BaseDate, $"k{part}@test");
        var raw = new RangeOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(1, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        var garbled = Assert.Single(group.GetPostsSnapshot());
        Assert.DoesNotContain('한', garbled.Subject);
        session.MarkRead(group, [garbled], read: true);
        Assert.Equal("windows-1252", group.State.HeaderCharset);

        // The right fallback charset is set; the upload goes on with part 2.
        raw.Set(2, Line(2));
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        int mark = raw.Commands.Count;
        var fetch = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.Equal(1, fetch.NewHeaders); // part 2; part 1 was read again, it is not new
        Assert.Contains("XOVER 1-1", raw.Commands.Skip(mark));
        var post = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal("\"한글영화.part01.rar\" yEnc (1/2)", post.Subject);
        Assert.Equal((2, 2), (post.PresentParts, post.TotalParts));
        Assert.True(post.IsRead); // the read mark goes by article number
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);

        // The next fetch reads nothing again; the cache holds the new decoding.
        mark = raw.Commands.Count;
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.DoesNotContain(raw.Commands.Skip(mark), c => c.StartsWith("XOVER", StringComparison.OrdinalIgnoreCase));
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        post = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal("\"한글영화.part01.rar\" yEnc (1/2)", post.Subject);
        Assert.Equal(2, post.PresentParts);
        Assert.True(post.IsRead);
    }

    // ---- Servers ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Removing_one_server_deletes_only_its_data_and_closes_its_groups()
    {
        await using var env = new SessionTestEnv();
        var demoA = env.StartServer(TextGroup("alt.test.removed", 10));
        var demoB = env.StartServer(TextGroup("alt.test.kept", 10));
        var session = env.CreateSession();
        var a = SessionTestEnv.AddServer(session, demoA.Port);
        var b = SessionTestEnv.AddServer(session, demoB.Port);
        var groupA = await session.OpenGroupAsync(a, "alt.test.removed");
        var groupB = await session.OpenGroupAsync(b, "alt.test.kept");
        await session.FetchHeadersAsync(groupA, HeaderFetchMode.All, 0);
        await session.FetchHeadersAsync(groupB, HeaderFetchMode.All, 0);

        // Applying unchanged servers deletes nothing.
        session.ApplySettings();
        Assert.True(File.Exists(env.Paths.GetHeaderFile(a.Id, "alt.test.removed")));
        Assert.False(groupA.IsClosed);

        session.Settings.Servers.Remove(a);
        session.ApplySettings();

        Assert.False(Directory.Exists(env.Paths.GetServerCacheDir(a.Id)));
        Assert.True(groupA.IsClosed);
        Assert.False(groupB.IsClosed);
        Assert.Equal(10, groupB.Count);
        Assert.True(File.Exists(env.Paths.GetHeaderFile(b.Id, "alt.test.kept")));
        session.CloseGroup(groupB);
        Assert.Equal(10, (await session.OpenGroupAsync(b, "alt.test.kept")).Count);
    }

    // ---- Downloads -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Picking_a_downloaded_file_of_a_finished_set_again_queues_nothing()
    {
        await using var env = new SessionTestEnv();
        var content = new DemoGroup("alt.binaries.done");
        content.Articles.AddRange(Binary("setd.file1.bin", Bytes(3000, 21), 2, PosterA, "d1", "SetD [1/2] - "));
        content.Articles.AddRange(Binary("setd.file2.bin", Bytes(3000, 22), 2, PosterA, "d2", "SetD [2/2] - "));
        var demo = env.StartServer(content);
        var session = env.CreateSession(s => s.AutoAddPar2ForSets = false);
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.Start();
        session.Downloads.Resume();
        var group = await session.OpenGroupAsync(server, content.Name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var file1 = FindFile(group, "setd.file1.bin");
        var job = Assert.Single(session.QueueDownload(group, [file1]));
        await WaitUntilAsync(() => session.Downloads.GetSnapshot().Single(j => j.Id == job.Id).Status == JobStatus.Completed, "the download");
        await WaitUntilAsync(() => file1.HasFlag(PostFlags.Downloaded), "the Downloaded mark");

        Assert.Empty(session.QueueDownload(group, [file1]));

        var snapshot = Assert.Single(session.Downloads.GetSnapshot());
        Assert.Equal(JobStatus.Completed, snapshot.Status);
        Assert.Contains(session.Log.GetRecent(), e => e.Message.Contains("in the queue already", StringComparison.Ordinal));
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    /// <summary>Text articles 1..<paramref name="count"/> with message-ids "{prefix}{i}@test" and subjects "{subject} {i}".</summary>
    private static DemoGroup Numbered(string name, string prefix, string subject, int count)
    {
        var group = new DemoGroup(name);
        for (int i = 1; i <= count; i++)
        {
            string n = i.ToString(CultureInfo.InvariantCulture);
            group.Articles.Add(Text($"{prefix}{n}@test", $"{subject} {n}", number: i));
        }
        return group;
    }

    private static string[] Subjects(GroupData group) =>
        group.GetPostsSnapshot().Select(p => p.Subject).OrderBy(s => s, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Minimal NNTP server whose overview lines are raw bytes per article number (the demo server only writes UTF-8):
    /// GROUP reports the numbers it has, XOVER/OVER "low-high" returns the lines in that range.
    /// </summary>
    private sealed class RangeOverviewServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<Task> _sessions = new();
        private readonly SortedDictionary<long, byte[]> _lines = new();
        private readonly List<string> _commands = new();
        private readonly string _group;
        private readonly Task _acceptLoop;

        public RangeOverviewServer(string group)
        {
            _group = group;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        /// <summary>The commands received so far (all connections, in arrival order).</summary>
        public List<string> Commands
        {
            get
            {
                lock (_commands) return _commands.ToList();
            }
        }

        public void Set(long number, byte[] overviewLine)
        {
            lock (_lines) _lines[number] = overviewLine;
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
                    await WriteAsync(stream, "200 Range test server ready\r\n");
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
                            long count, low, high;
                            lock (_lines)
                            {
                                count = _lines.Count;
                                low = count == 0 ? 1 : _lines.Keys.First();
                                high = count == 0 ? 0 : _lines.Keys.Last();
                            }
                            await WriteAsync(stream, string.Create(CultureInfo.InvariantCulture, $"211 {count} {low} {high} {_group}\r\n"));
                        }
                        else if (upper.StartsWith("XOVER ", StringComparison.Ordinal) || upper.StartsWith("OVER ", StringComparison.Ordinal))
                        {
                            string[] range = line[(line.IndexOf(' ', StringComparison.Ordinal) + 1)..].Split('-');
                            long from = long.Parse(range[0], CultureInfo.InvariantCulture);
                            long to = range.Length > 1 && range[1].Length > 0 ? long.Parse(range[1], CultureInfo.InvariantCulture) : long.MaxValue;
                            List<byte[]> lines;
                            lock (_lines) lines = _lines.Where(e => e.Key >= from && e.Key <= to).Select(e => e.Value).ToList();
                            await WriteAsync(stream, "224 Overview information follows\r\n");
                            foreach (byte[] overview in lines)
                            {
                                await stream.WriteAsync(overview, _cts.Token);
                                await WriteAsync(stream, "\r\n");
                            }
                            await WriteAsync(stream, ".\r\n");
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
}
