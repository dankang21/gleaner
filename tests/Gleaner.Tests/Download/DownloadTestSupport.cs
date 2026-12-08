using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

/// <summary>Tests that measure time or depend on scheduling latency run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DownloadTimingCollection
{
    public const string Name = "Download timing";
}

/// <summary>A unique folder under the system temp folder, deleted on dispose.</summary>
internal sealed class TempFolder : IDisposable
{
    private static readonly string Parent = Path.Combine(Path.GetTempPath(), "gleaner-download-tests");

    /// <summary>
    /// Creating a folder and deleting the shared parent once it is empty (<see cref="Dispose"/>) exclude each other in
    /// this process: a parent deleted by a test running in parallel after Directory.CreateDirectory found it, but before
    /// it created the folder in it, would fail the new folder (DirectoryNotFoundException). Another test process can
    /// still delete the parent in between; the constructor then tries again.
    /// </summary>
    private static readonly object ParentLock = new();

    public TempFolder()
    {
        Root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        lock (ParentLock)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Root);
                    break;
                }
                catch (DirectoryNotFoundException) when (attempt < 5)
                {
                    // Another test process deleted the empty parent in between; the next attempt creates it again.
                }
            }
        }
    }

    public string Root { get; }

    public string Combine(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    public void Dispose()
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50); // a background cleanup may still hold a handle for a moment
            }
        }
        lock (ParentLock)
        {
            try
            {
                if (Directory.Exists(Parent) && !Directory.EnumerateFileSystemEntries(Parent).Any()) Directory.Delete(Parent);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another test still uses it.
            }
        }
    }
}

internal readonly record struct CapturedLog(LogLevel Level, string Source, string Message);

/// <summary>Thread-safe log that keeps everything for assertions.</summary>
internal sealed class CaptureLog : ILog
{
    private readonly ConcurrentQueue<CapturedLog> _entries = new();

    public void Write(LogLevel level, string source, string message) => _entries.Enqueue(new CapturedLog(level, source, message));

    public IReadOnlyList<CapturedLog> Entries => _entries.ToArray();

    public int Count(LogLevel level, string text) =>
        _entries.Count(e => e.Level == level && e.Message.Contains(text, StringComparison.OrdinalIgnoreCase));

    public bool Has(string text) => _entries.Any(e => e.Message.Contains(text, StringComparison.OrdinalIgnoreCase));

    public override string ToString() => string.Join(Environment.NewLine, _entries.Select(e => $"{e.Level} {e.Source}: {e.Message}"));
}

internal sealed class PostedPart
{
    public required string MessageId { get; init; }
    public required byte[] Body { get; set; }
    public long Offset { get; init; }
    public int Length { get; init; }
}

/// <summary>A file as posted: its data and the article bodies of its parts.</summary>
internal sealed class PostedFile
{
    public required string SubjectName { get; init; }
    public required string EncodedName { get; init; }
    public required byte[] Data { get; init; }
    public required List<PostedPart> Parts { get; init; }

    public IEnumerable<string> MessageIds => Parts.Select(p => p.MessageId);

    /// <summary>The queue entry a header view or NZB import would create (subject-based name, encoded sizes).</summary>
    public DownloadFile ToDownloadFile() => new()
    {
        Subject = $"\"{SubjectName}\" yEnc (1/{Parts.Count})",
        Poster = "poster@example.invalid",
        Groups = new List<string> { TestServer.GroupName },
        FileName = SubjectName,
        Segments = Parts.Select((p, i) => new DownloadSegment { Number = i + 1, Bytes = p.Body.Length, MessageId = p.MessageId }).ToList(),
    };
}

/// <summary>Builds deterministic posts.</summary>
internal static class Posts
{
    private static int _counter;

    public static byte[] RandomData(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string NewPrefix(string id) => $"{id}.{Interlocked.Increment(ref _counter)}.{Guid.NewGuid():N}";

    /// <summary>yEnc post in <paramref name="parts"/> parts (offsets, pcrc32, and the whole-file crc32 on every part).</summary>
    public static PostedFile YEncFile(string id, string subjectName, string encodedName, byte[] data, int parts, bool fileCrcOnParts = true)
    {
        if (parts < 1 || data.Length < parts) throw new ArgumentOutOfRangeException(nameof(parts));
        string prefix = NewPrefix(id);
        uint crc = Crc32.Compute(data);
        var list = new List<PostedPart>(parts);
        for (int p = 0; p < parts; p++)
        {
            long start = (long)data.Length * p / parts;
            long end = (long)data.Length * (p + 1) / parts;
            int length = (int)(end - start);
            byte[] body = parts == 1
                ? YEnc.Encode(data, encodedName, data.Length, 1, 1, 0)
                : YEnc.Encode(data.AsSpan((int)start, length), encodedName, data.Length, p + 1, parts, start, 128,
                    fileCrcOnParts ? crc : null);
            list.Add(new PostedPart { MessageId = $"{prefix}.p{p + 1}@test.invalid", Body = body, Offset = start, Length = length });
        }
        return new PostedFile { SubjectName = subjectName, EncodedName = encodedName, Data = data, Parts = list };
    }

    /// <summary>UU post split at line boundaries: the first part has "begin", the last "end", none has both.</summary>
    public static PostedFile UUFile(string id, string subjectName, string encodedName, byte[] data, int parts)
    {
        byte[] full = UUEncoding.Encode(data, encodedName);
        var lines = SplitLines(full);
        // lines: "begin ...", data lines, "`", "end"
        int dataLines = lines.Count - 3;
        if (dataLines < parts * 8) throw new ArgumentOutOfRangeException(nameof(data), "Too little data for that many parts.");
        string prefix = NewPrefix(id);
        var list = new List<PostedPart>(parts);
        for (int p = 0; p < parts; p++)
        {
            int from = 1 + (dataLines * p / parts);
            int to = 1 + (dataLines * (p + 1) / parts);
            if (p == 0) from = 0;
            if (p == parts - 1) to = lines.Count;
            byte[] body = lines.Skip(from).Take(to - from).SelectMany(l => l).ToArray();
            list.Add(new PostedPart { MessageId = $"{prefix}.uu{p + 1}@test.invalid", Body = body, Offset = -1, Length = 0 });
        }
        return new PostedFile { SubjectName = subjectName, EncodedName = encodedName, Data = data, Parts = list };
    }

    private static List<byte[]> SplitLines(byte[] text)
    {
        var lines = new List<byte[]>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != (byte)'\n') continue;
            lines.Add(text[start..(i + 1)]);
            start = i + 1;
        }
        if (start < text.Length) lines.Add(text[start..]);
        return lines;
    }

    /// <summary>
    /// Changes one encoded data character of a yEnc body so the decoded bytes (and so the part CRC) are wrong while the
    /// size stays the same.
    /// </summary>
    public static byte[] CorruptYEnc(byte[] body)
    {
        var copy = (byte[])body.Clone();
        int pos = 0;
        // Skip the header lines ("=ybegin", "=ypart").
        while (pos < copy.Length && copy[pos] == (byte)'=' && pos + 1 < copy.Length && copy[pos + 1] == (byte)'y')
        {
            pos = Array.IndexOf(copy, (byte)'\n', pos) + 1;
        }
        for (int i = pos + 10; i < copy.Length - 1; i++)
        {
            byte c = copy[i];
            if (c is (byte)'=' or (byte)'\r' or (byte)'\n' or (byte)'.' || copy[i - 1] == (byte)'=') continue;
            byte replacement = c == (byte)'a' ? (byte)'b' : (byte)'a';
            copy[i] = replacement;
            return copy;
        }
        throw new InvalidOperationException("No data character to corrupt.");
    }
}

/// <summary>A DemoNntpServer on 127.0.0.1 (port 0) with one group.</summary>
internal sealed class TestServer : IAsyncDisposable
{
    public const string GroupName = "alt.binaries.gleaner.test";

    public TestServer(DemoServerOptions? options = null)
    {
        Server = new DemoNntpServer(new[] { new DemoGroup(GroupName) }, options);
        Server.Start();
    }

    public DemoNntpServer Server { get; }

    public DemoServerOptions Options => Server.Options;

    public int Port => Server.Port;

    public void Add(PostedFile file, Func<PostedPart, bool>? filter = null)
    {
        foreach (var part in file.Parts)
        {
            if (filter is null || filter(part)) AddArticle(part.MessageId, part.Body, file.SubjectName);
        }
    }

    public void AddArticle(string messageId, byte[] body, string subject = "test")
    {
        Server.AddArticle(GroupName, new DemoArticle
        {
            MessageId = messageId,
            Subject = subject,
            From = "poster@example.invalid",
            DateUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Body = body,
        });
    }

    public void SetMissing(IEnumerable<string> messageIds)
    {
        var set = Options.MissingMessageIds;
        lock (set)
        {
            foreach (string id in messageIds) set.Add(id);
        }
    }

    public void ClearMissing()
    {
        var set = Options.MissingMessageIds;
        lock (set) set.Clear();
    }

    public ServerConfig Config(string name, int connections = 4, int priority = 0) => new()
    {
        Name = name,
        Host = "127.0.0.1",
        Port = Port,
        UseSsl = false,
        Connections = connections,
        Priority = priority,
        TimeoutSeconds = 10,
    };

    public int LogCount => Server.GetCommandLog().Count;

    /// <summary>Message-ids of the BODY commands received (in order), from log position <paramref name="from"/> on.</summary>
    public List<string> BodyRequests(int from = 0)
    {
        var result = new List<string>();
        var log = Server.GetCommandLog();
        for (int i = from; i < log.Count; i++)
        {
            string line = log[i];
            if (!line.StartsWith("BODY ", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(line[5..].Trim().Trim('<', '>'));
        }
        return result;
    }

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}

/// <summary>Post-processor stand-in: records requests and answers with a scripted result.</summary>
internal sealed class FakePostProcessor : IPostProcessor
{
    private readonly Func<PostProcessRequest, int, PostProcessResult> _respond;
    private readonly List<PostProcessRequest> _requests = new();
    private int _running;
    private int _maxConcurrent;

    public FakePostProcessor(Func<PostProcessRequest, int, PostProcessResult> respond) => _respond = respond;

    public TimeSpan Delay { get; set; }

    public IReadOnlyList<PostProcessRequest> Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

    public async Task<PostProcessResult> ProcessAsync(PostProcessRequest request, IProgress<string>? status, CancellationToken ct)
    {
        int call;
        lock (_requests)
        {
            _requests.Add(request);
            call = _requests.Count;
        }
        int running = Interlocked.Increment(ref _running);
        int max;
        while (running > (max = Volatile.Read(ref _maxConcurrent)) && Interlocked.CompareExchange(ref _maxConcurrent, running, max) != max)
        {
        }
        try
        {
            status?.Report("Verifying PAR2 files");
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            status?.Report("Repairing 1 block");
            return _respond(request, call);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}

/// <summary>Manager + settings + pools for one test, with short delays and a large fake free space.</summary>
internal sealed class Harness : IAsyncDisposable
{
    public Harness(TempFolder temp, IEnumerable<ServerConfig> servers, bool withStore = false, IPostProcessor? postProcessor = null,
        Action<AppSettings>? configure = null, Action<DownloadTuning>? tune = null, string? historyFile = null)
    {
        Temp = temp;
        Settings = new AppSettings
        {
            DownloadFolder = temp.Combine("downloads"),
            SubfolderPerJob = true,
            SegmentRetries = 3,
            MinFreeDiskMB = 500,
            DownloadPar2VolumesOnDemand = true,
        };
        Settings.Servers.AddRange(servers);
        configure?.Invoke(Settings);
        Log = new CaptureLog();
        Pools = new ServerPoolRegistry(Log);
        Paths = new AppPaths(temp.Combine("data"));
        Store = withStore ? new QueueStore(Paths) : null;
        PostProcessor = postProcessor;
        Manager = Create(historyFile);
        tune?.Invoke(Manager.Tuning);
    }

    public TempFolder Temp { get; }
    public AppSettings Settings { get; }
    public CaptureLog Log { get; }
    public ServerPoolRegistry Pools { get; private set; }
    public AppPaths Paths { get; }
    public QueueStore? Store { get; }
    public IPostProcessor? PostProcessor { get; }
    public DownloadManager Manager { get; private set; }

    public static void ApplyTestTuning(DownloadTuning t)
    {
        t.RetryBaseDelay = TimeSpan.FromMilliseconds(20);
        t.MaxRetryDelay = TimeSpan.FromMilliseconds(200);
        t.AuthPause = TimeSpan.FromMilliseconds(300);
        t.DiskCheckInterval = TimeSpan.FromMilliseconds(100);
        t.DiskCheckMaxAge = TimeSpan.FromMilliseconds(100);
        t.SaveDelay = TimeSpan.FromMilliseconds(100);
        t.StopTimeout = TimeSpan.FromSeconds(5);
        t.FreeSpace = static _ => 1L << 40;
    }

    private DownloadManager Create(string? historyFile)
    {
        var manager = new DownloadManager(Settings, Pools, Store, PostProcessor, Log, historyFile);
        ApplyTestTuning(manager.Tuning);
        return manager;
    }

    /// <summary>Disposes the manager and the pools and creates new ones on the same settings and store (an app restart).</summary>
    public async Task RestartAsync(Action<DownloadTuning>? tune = null)
    {
        await Manager.DisposeAsync();
        await Pools.DisposeAsync();
        Pools = new ServerPoolRegistry(Log);
        Manager = Create(null);
        tune?.Invoke(Manager.Tuning);
    }

    public string JobFolder(string name) => Temp.Combine("jobs", name);

    public DownloadJob Enqueue(string name, params PostedFile[] files) =>
        Manager.Enqueue(name, files.Select(f => f.ToDownloadFile()).ToList(), JobFolder(name));

    public DownloadJobSnapshot? Job(Guid id) => Manager.GetSnapshot().FirstOrDefault(j => j.Id == id);

    public async Task<DownloadJobSnapshot> WaitJobAsync(Guid id, Func<DownloadJobSnapshot, bool> condition, int timeoutMs = 30_000,
        string what = "condition")
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var job = Job(id);
            if (job is not null && condition(job)) return job;
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"Timed out waiting for {what}. Job: {Describe(job)}{Environment.NewLine}Log:{Environment.NewLine}{Log}");
            }
            await Task.Delay(10);
        }
    }

    public Task<DownloadJobSnapshot> WaitFinishedAsync(Guid id, int timeoutMs = 30_000) =>
        WaitJobAsync(id, j => j.IsFinished, timeoutMs, "the job to finish");

    public async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 30_000, string what = "condition")
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"Timed out waiting for {what}.{Environment.NewLine}Log:{Environment.NewLine}{Log}");
            }
            await Task.Delay(10);
        }
    }

    public static string Describe(DownloadJobSnapshot? job)
    {
        if (job is null) return "(not in queue)";
        var sb = new StringBuilder();
        sb.Append($"{job.Name}: {job.Status} {job.DoneBytes}/{job.TotalBytes} missing={job.SegmentsMissing} msg={job.Message}");
        foreach (var f in job.Files)
        {
            sb.Append($"{Environment.NewLine}  {f.FileName}: {f.Status} paused={f.Paused} {f.SegmentsDone}/{f.Segments} missing={f.SegmentsMissing} out={f.OutputPath} err={f.Error}");
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await Manager.DisposeAsync();
        await Pools.DisposeAsync();
    }
}

internal static class FileAssert
{
    public static void Content(byte[] expected, string? path)
    {
        Assert.NotNull(path);
        Assert.True(File.Exists(path), $"Missing output {path}");
        byte[] actual = File.ReadAllBytes(path);
        Assert.Equal(expected.Length, actual.Length);
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"Content of {path} differs");
    }
}
