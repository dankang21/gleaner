using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Integration;

/// <summary>
/// The world of one end-to-end test: a temp root holding data folders, demo NNTP servers built from the real demo
/// content and AppSessions configured the way "--demo" configures the app (DemoMode.Configure). Disposing closes the
/// sessions, stops the servers, restores the process-wide fallback encodings and deletes the folder.
/// </summary>
internal sealed class E2eWorld : IAsyncDisposable
{
    /// <summary>Upper bound for one job (download + post-processing) on loopback; normally a few seconds.</summary>
    public static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(120);

    public static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(30);

    public static IReadOnlyList<string> DemoGroups { get; } = [DemoContent.BinariesGroup, DemoContent.BulkGroup, DemoContent.TextGroup];

    private readonly Encoding _headerFallback = HeaderDecoder.FallbackEncoding;
    private readonly Encoding _overviewFallback = OverviewParser.FallbackEncoding;
    private readonly List<AppSession> _sessions = new();
    private readonly List<DemoNntpServer> _servers = new();

    public E2eWorld()
    {
        Root = Path.Combine(Path.GetTempPath(), "gleaner-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Now = DateTime.UtcNow;
    }

    public string Root { get; }

    /// <summary>"Now" of the demo content of this test.</summary>
    public DateTime Now { get; }

    /// <summary>A data folder below <see cref="Root"/> (the same name gives the same folder).</summary>
    public AppPaths Paths(string name = "data") => new(Path.Combine(Root, name));

    /// <summary>A demo server with the demo content (<see cref="DemoContent.CreateOptions"/> unless given) on a free loopback port.</summary>
    public DemoNntpServer StartDemoServer(int bulkPosts = 0, DemoServerOptions? options = null)
    {
        var server = new DemoNntpServer(DemoContent.CreateGroups(Now, bulkPosts), options ?? DemoContent.CreateOptions());
        _servers.Add(server);
        server.Start(0);
        return server;
    }

    /// <summary>A new session on <paramref name="paths"/> (not started; settings as stored there).</summary>
    public AppSession OpenSession(AppPaths paths)
    {
        var session = new AppSession(paths);
        _sessions.Add(session);
        return session;
    }

    /// <summary>
    /// What the app does with "--demo": a session on a fresh data folder, the "Demo server" added and subscribed to the
    /// three demo groups, downloads below the data folder, settings applied, then Start.
    /// </summary>
    public (AppSession Session, ServerConfig Server) StartDemoSession(DemoNntpServer demo, string dataName = "data",
        Action<AppSettings>? configure = null, int connections = 8)
    {
        var session = OpenSession(Paths(dataName));
        var server = AddDemoServer(session, demo.Port, "Demo server", connections);
        configure?.Invoke(session.Settings);
        session.ApplySettings();
        session.Start();
        return (session, server);
    }

    /// <summary>Adds a plain-text loopback server like DemoMode.Configure does and subscribes the demo groups on it.</summary>
    public static ServerConfig AddDemoServer(AppSession session, int port, string name, int connections = 8, int priority = 0,
        bool subscribe = true)
    {
        var server = new ServerConfig
        {
            Name = name,
            Host = "127.0.0.1",
            Port = port,
            UseSsl = false,
            Connections = connections,
            Priority = priority,
        };
        session.Settings.Servers.Add(server);
        if (subscribe)
        {
            foreach (string group in DemoGroups) session.Subscribe(server, group);
        }
        session.Settings.DownloadFolder = Path.Combine(session.Paths.DataDir, "Downloads");
        session.ApplySettings();
        return server;
    }

    /// <summary>Opens the group and fetches its headers like the UI does (probe, then "Get New" when under the threshold).</summary>
    public static async Task<GroupData> OpenAndFetchAsync(AppSession session, ServerConfig server, string group)
    {
        var data = await session.OpenGroupAsync(server, group);
        var probe = await session.ProbeGroupAsync(server, group);
        Assert.True(probe.NewSinceCached <= session.Settings.HeaderPromptThreshold, "The demo group needs no prompt.");
        var result = await session.FetchHeadersAsync(data, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled, "The header fetch was cancelled.");
        return data;
    }

    /// <summary>Closes a session (the way the main window does on exit) and forgets it.</summary>
    public async Task CloseSessionAsync(AppSession session)
    {
        _sessions.Remove(session);
        await session.DisposeAsync();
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
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100); // a background cleanup may still hold a handle for a moment
            }
        }
    }
}

/// <summary>The original files behind the demo articles, decoded from the encoded bodies of every part (including the
/// parts the server hides or never posted), each checked against its whole-file CRC.</summary>
internal static class DemoOriginals
{
    private static readonly Lazy<Dictionary<string, byte[]>> s_files = new(DecodeAll, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The decoded original of the demo file <paramref name="name"/>.</summary>
    public static byte[] Data(string name) => s_files.Value[name];

    /// <summary>Number of articles the file was posted in.</summary>
    public static int Parts(string name) => AllFiles().Single(f => f.Name == name).Parts;

    /// <summary>Whole-file CRC-32 of the original.</summary>
    public static uint Crc(string name) => AllFiles().Single(f => f.Name == name).Crc;

    public static string ZipName => DemoAssets.ZipName;

    /// <summary>The PAR2 index followed by the recovery volumes, in Par2Creator's order.</summary>
    public static IReadOnlyList<string> Par2Names => DemoAssets.Shared.Par2Files.Select(f => f.Name).ToList();

    /// <summary>The PAR2 index file name (the first file Par2Creator writes).</summary>
    public static string Par2IndexName => DemoAssets.Shared.Par2Files[0].Name;

    public static IReadOnlyList<string> SunsetNames => DemoAssets.Shared.Sunsets.Select(f => f.Name).ToList();

    private static List<EncodedFile> AllFiles()
    {
        var a = DemoAssets.Shared;
        var files = new List<EncodedFile> { a.Zip, a.Video, a.OldSchool, a.RandomData, a.Korean };
        files.AddRange(a.Par2Files);
        files.AddRange(a.Sunsets);
        return files;
    }

    private static Dictionary<string, byte[]> DecodeAll()
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in AllFiles()) result.Add(file.Name, Decode(file));
        return result;
    }

    private static byte[] Decode(EncodedFile file)
    {
        var data = new byte[file.Size];
        long position = 0;
        for (int p = 1; p <= file.Parts; p++)
        {
            var part = BodyDecoder.Decode(file.CopyBody(p), out byte[] bytes)
                       ?? throw new InvalidDataException($"Part {p} of {file.Name} does not decode.");
            long offset = part.Encoding == BodyEncoding.YEnc && part.Offset >= 0 ? part.Offset : position;
            bytes.CopyTo(data, offset);
            position = offset + bytes.Length;
        }
        if (Crc32.Compute(data) != file.Crc) throw new InvalidDataException($"{file.Name} does not match its CRC.");
        return data;
    }
}

/// <summary>Records every JobFinished of a download manager; waits for the n-th finish of a job.</summary>
internal sealed class JobWatcher : IDisposable
{
    private readonly DownloadManager _downloads;
    private readonly ConcurrentQueue<DownloadJobSnapshot> _finished = new();
    private readonly SemaphoreSlim _signal = new(0);

    public JobWatcher(DownloadManager downloads)
    {
        _downloads = downloads;
        downloads.JobFinished += OnFinished;
    }

    public int CountFor(Guid jobId) => _finished.Count(s => s.Id == jobId);

    public IReadOnlyList<DownloadJobSnapshot> All => _finished.ToArray();

    /// <summary>The <paramref name="occurrence"/>-th JobFinished snapshot of the job (1 = the first).</summary>
    public async Task<DownloadJobSnapshot> WaitAsync(Guid jobId, int occurrence = 1, TimeSpan? timeout = null, AppSession? session = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? E2eWorld.JobTimeout);
        while (true)
        {
            var matches = _finished.Where(s => s.Id == jobId).ToList();
            if (matches.Count >= occurrence) return matches[occurrence - 1];
            try
            {
                await _signal.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                var job = _downloads.GetSnapshot().FirstOrDefault(j => j.Id == jobId);
                throw new TimeoutException($"Job {jobId} did not finish (#{occurrence}) in time. State: {Describe(job)}"
                                           + (session is null ? "" : Environment.NewLine + E2e.LogTail(session)));
            }
        }
    }

    public static string Describe(DownloadJobSnapshot? job)
    {
        if (job is null) return "(not in the queue)";
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{job.Status} \"{job.Message}\" {job.DoneBytes}/{job.TotalBytes} bytes");
        foreach (var f in job.Files)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"{Environment.NewLine}  {f.FileName}: {f.Status}{(f.Paused ? " (paused)" : "")} {f.SegmentsDone}/{f.Segments} done, {f.SegmentsMissing} missing {f.Error}");
        }
        return sb.ToString();
    }

    private void OnFinished(object? sender, DownloadJobSnapshot snapshot)
    {
        _finished.Enqueue(snapshot);
        _signal.Release();
    }

    public void Dispose() => _downloads.JobFinished -= OnFinished;
}

/// <summary>Small helpers shared by the end-to-end tests.</summary>
internal static class E2e
{
    /// <summary>Waits (event-driven, bounded) until <paramref name="condition"/> holds; checked again on every group change.</summary>
    public static async Task WaitForGroupAsync(GroupData group, Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        using var signal = new SemaphoreSlim(0);
        EventHandler handler = (_, _) => signal.Release();
        group.Changed += handler;
        try
        {
            using var cts = new CancellationTokenSource(timeout ?? E2eWorld.EventTimeout);
            while (!condition())
            {
                try
                {
                    await signal.WaitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("Timed out waiting for " + what + ".");
                }
            }
        }
        finally
        {
            group.Changed -= handler;
        }
    }

    /// <summary>Waits (event-driven, bounded) until the queue snapshot satisfies <paramref name="condition"/>.</summary>
    public static async Task<IReadOnlyList<DownloadJobSnapshot>> WaitForQueueAsync(DownloadManager downloads,
        Func<IReadOnlyList<DownloadJobSnapshot>, bool> condition, string what, TimeSpan? timeout = null)
    {
        using var signal = new SemaphoreSlim(0);
        EventHandler handler = (_, _) => signal.Release();
        downloads.QueueChanged += handler;
        try
        {
            using var cts = new CancellationTokenSource(timeout ?? E2eWorld.JobTimeout);
            while (true)
            {
                var snapshot = downloads.GetSnapshot();
                if (condition(snapshot)) return snapshot;
                try
                {
                    await signal.WaitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("Timed out waiting for " + what + ": "
                                               + string.Join(Environment.NewLine, snapshot.Select(JobWatcher.Describe)));
                }
            }
        }
        finally
        {
            downloads.QueueChanged -= handler;
        }
    }

    /// <summary>Message-ids (without brackets) of the BODY commands in the server's log, from index <paramref name="from"/> on.</summary>
    public static List<string> BodyRequests(DemoNntpServer server, int from = 0)
    {
        var log = server.GetCommandLog();
        var result = new List<string>();
        for (int i = from; i < log.Count; i++)
        {
            string line = log[i];
            if (!line.StartsWith("BODY ", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(line[5..].Trim().TrimStart('<').TrimEnd('>'));
        }
        return result;
    }

    public static int LogCount(DemoNntpServer server) => server.GetCommandLog().Count;

    /// <summary>Message-ids of a post's segments, in part order (read under the group lock).</summary>
    public static List<string> MessageIds(GroupData group, PostItem post)
    {
        lock (group.SyncRoot) return post.Segments.Select(s => s.MessageId).ToList();
    }

    /// <summary>Message-id of the post's segment for <paramref name="part"/> (read under the group lock).</summary>
    public static string PartId(GroupData group, PostItem post, int part)
    {
        lock (group.SyncRoot) return post.Segments.Single(s => s.Part == part).MessageId;
    }

    /// <summary>Makes the running server answer 430 for the article (or serve it again).</summary>
    public static void SetArticleMissing(DemoNntpServer server, string messageId, bool missing)
    {
        var set = server.Options.MissingMessageIds;
        lock (set)
        {
            if (missing) set.Add(messageId);
            else set.Remove(messageId);
        }
    }

    /// <summary>
    /// The output has the original's length and holds every part of <paramref name="name"/> (fixed
    /// <paramref name="partSize"/>, numbered from 1) except <paramref name="skipped"/> at its yEnc offset.
    /// </summary>
    public static void AssertPartsIntact(string? outputPath, string name, int partSize, IReadOnlyCollection<int> skipped)
    {
        Assert.False(string.IsNullOrEmpty(outputPath), name + " has no output file.");
        Assert.True(System.IO.File.Exists(outputPath), outputPath + " is gone.");
        byte[] actual = System.IO.File.ReadAllBytes(outputPath!);
        byte[] original = DemoOriginals.Data(name);
        Assert.Equal(original.Length, actual.Length);
        int parts = (original.Length + partSize - 1) / partSize;
        for (int part = 1; part <= parts; part++)
        {
            if (skipped.Contains(part)) continue;
            int offset = (part - 1) * partSize;
            int length = Math.Min(partSize, original.Length - offset);
            Assert.True(actual.AsSpan(offset, length).SequenceEqual(original.AsSpan(offset, length)), $"Part {part} of {name} is not in the output.");
        }
    }

    /// <summary>The post with this file name (exactly one).</summary>
    public static PostItem File(GroupData group, string fileName)
    {
        var matches = group.GetPostsSnapshot().Where(p => p.FileName == fileName).ToList();
        Assert.True(matches.Count == 1, $"Expected one post of \"{fileName}\", found {matches.Count}.");
        return matches[0];
    }

    /// <summary>The post with this subject (exactly one).</summary>
    public static PostItem Subject(GroupData group, string subject)
    {
        var matches = group.GetPostsSnapshot().Where(p => p.Subject == subject).ToList();
        Assert.True(matches.Count == 1, $"Expected one post with the subject \"{subject}\", found {matches.Count}.");
        return matches[0];
    }

    /// <summary>The six posts of the "Gleaner Demo Pack" set (zip, PAR2 index, four volumes).</summary>
    public static List<PostItem> PackPosts(GroupData group)
    {
        var names = new HashSet<string>([DemoOriginals.ZipName, .. DemoOriginals.Par2Names], StringComparer.Ordinal);
        return group.GetPostsSnapshot().Where(p => p.FileName is { } n && names.Contains(n) && p.From == DemoBinariesGroup.DemoPoster)
            .OrderBy(p => p.FileIndex).ToList();
    }

    /// <summary>The last lines of the session log (for failure messages).</summary>
    public static string LogTail(AppSession session, int lines = 40)
    {
        var recent = session.Log.GetRecent();
        return "Log:" + Environment.NewLine + string.Join(Environment.NewLine, recent.Skip(Math.Max(0, recent.Count - lines)));
    }

    /// <summary>The finished file of a job snapshot by name.</summary>
    public static DownloadFileSnapshot JobFile(DownloadJobSnapshot job, string fileName)
    {
        var file = job.Files.SingleOrDefault(f => f.FileName == fileName);
        Assert.True(file is not null, $"\"{fileName}\" is not in the job: {JobWatcher.Describe(job)}");
        return file!;
    }

    public static bool HasHangul(string? text) => text is not null && text.Any(c => c is >= '가' and <= '힣');
}
