using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Util;

namespace Gleaner.Shell;

/// <summary>
/// One running instance per data folder and Windows session: a named mutex "Local\Gleaner-&lt;hash&gt;" plus a named pipe
/// of the same name ("Gleaner-&lt;hash&gt;"; the "Local\" prefix is the kernel-object namespace, pipes have their own)
/// through which later launches hand over their .nzb arguments. The hash (<see cref="GetName"/>) covers the data folder
/// path and a random key kept in the folder, so other users cannot work the pipe name out and create it first (the pipe
/// namespace is machine-wide). Other sessions, computers and paths to the folder are kept out by
/// <see cref="DataFolderLock"/>.
/// Protocol: UTF-8 lines, one full path per line; a single line "activate" (or nothing) just brings the window up.
/// The mutex is owned by the thread that called <see cref="Acquire"/>; dispose on that thread.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    public const string ActivateCommand = "activate";

    /// <summary>The data folder's key file (see <see cref="GetName"/>).</summary>
    public const string KeyFileName = "instance.key";

    private const int MaxLines = 1000;
    private const int MaxRetryDelayMs = 60_000;
    private Mutex? _mutex;

    private SingleInstance(string name, Mutex mutex, bool owned)
    {
        Name = name;
        _mutex = mutex;
        IsFirst = owned;
    }

    /// <summary>"Gleaner-&lt;16 hex chars&gt;": the pipe name (the mutex is "Local\" + Name).</summary>
    public string Name { get; }

    /// <summary>True when this process owns the mutex (no other instance of this session uses the data folder).</summary>
    public bool IsFirst { get; }

    /// <summary>
    /// "Gleaner-" + the first 16 hex chars of SHA-256 over the lower-cased full data folder path and the folder's key
    /// (<see cref="KeyFileName"/>: 256 random bits, created on first use). Without a key (the folder cannot be read or
    /// written) the path alone counts, as it did before the key.
    /// </summary>
    public static string GetName(string dataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
        string key = ReadOrCreateKey(full);
        string identity = key.Length == 0 ? full.ToLowerInvariant() : full.ToLowerInvariant() + "\n" + key;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return "Gleaner-" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>The key of <paramref name="dataDir"/>, created when missing; "" when it can be neither read nor created.</summary>
    private static string ReadOrCreateKey(string dataDir)
    {
        string path = Path.Combine(dataDir, KeyFileName);
        try
        {
            if (TryReadKey(path) is { } existing) return existing;
            string temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
                File.Move(temp, path, overwrite: false); // a rename: readers see no key or the whole key
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another launch created it at the same moment: its key counts.
            }
            finally
            {
                File.Delete(temp);
            }
            return TryReadKey(path) ?? "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static string? TryReadKey(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path, Encoding.UTF8).Trim();
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (IOException ex) when (attempt < 5 && DataFolderLock.IsSharingViolation(ex))
            {
                Thread.Sleep(20); // another launch is creating it at this moment
            }
        }
    }

    public static SingleInstance Acquire(string dataDir)
    {
        string name = GetName(dataDir);
        var mutex = new Mutex(initiallyOwned: true, @"Local\" + name, out bool createdNew);
        bool owned = createdNew;
        if (!owned)
        {
            try
            {
                owned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // The previous owner died without releasing it; the mutex now belongs to us.
                owned = true;
            }
        }
        return new SingleInstance(name, mutex, owned);
    }

    /// <summary>
    /// Second instance: lets the first one take the foreground, connects to its pipe (3 s) and sends the NZB paths
    /// (or "activate"). Returns false when the running instance did not answer. Blocking; call before the UI starts.
    /// </summary>
    public bool Forward(IReadOnlyList<string> nzbFiles, int timeoutMs = 3000)
    {
        NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
        try
        {
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeoutMs);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { NewLine = "\n" };
            if (nzbFiles.Count == 0)
            {
                writer.WriteLine(ActivateCommand);
            }
            else
            {
                foreach (var file in nzbFiles) writer.WriteLine(file);
            }
            writer.Flush();
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// First instance: accepts one client at a time until <paramref name="ct"/> is cancelled and passes the received
    /// lines to <paramref name="onMessage"/> (called on a thread-pool thread; the caller marshals to the UI). Failures are
    /// retried after growing pauses (<see cref="RetryDelay"/>); of a series only the first is logged, and the recovery.
    /// </summary>
    public async Task RunServerAsync(Action<IReadOnlyList<string>> onMessage, ILog log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onMessage);
        ArgumentNullException.ThrowIfNull(log);
        int createFailures = 0, clientFailures = 0; // in a row
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Typically the name is taken: another process created a pipe of that name first.
                if (++createFailures == 1)
                {
                    log.Warn("App", $"Instance pipe \"{Name}\" cannot be created: {ex.Message.TrimEnd('.', ' ')}. Until it can, starting "
                                    + $"{UiUtil.AppName} again (e.g. by opening an NZB file) does not reach this window; retrying.");
                }
                if (!await PauseAsync(createFailures, ct).ConfigureAwait(false)) break;
                continue;
            }
            if (createFailures > 0)
            {
                log.Info("App", $"Instance pipe \"{Name}\" created; new launches reach this window again.");
                createFailures = 0;
            }

            try
            {
                await using (server.ConfigureAwait(false))
                {
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var lines = await ReadLinesAsync(server, ct).ConfigureAwait(false);
                    clientFailures = 0;
                    onMessage(lines);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException
                                           or TimeoutException or ObjectDisposedException)
            {
                // A client that broke off or did not finish in time.
                if (++clientFailures == 1) log.Warn("App", $"Instance pipe: {ex.Message}");
                if (!await PauseAsync(clientFailures, ct).ConfigureAwait(false)) break;
            }
        }
    }

    /// <summary>Pause after the <paramref name="failures"/>-th failure in a row: 0.5 s, doubling up to 60 s.</summary>
    internal static TimeSpan RetryDelay(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(MaxRetryDelayMs, 500L << Math.Clamp(failures - 1, 0, 7)));

    /// <summary>False when <paramref name="ct"/> was cancelled during the pause.</summary>
    private static async Task<bool> PauseAsync(int failures, CancellationToken ct)
    {
        try
        {
            await Task.Delay(RetryDelay(failures), ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<List<string>> ReadLinesAsync(Stream stream, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: true);
        var lines = new List<string>();
        while (lines.Count < MaxLines && await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
        {
            line = line.Trim();
            if (line.Length > 0 && line.Length <= 32767) lines.Add(line);
        }
        return lines;
    }

    public void Dispose()
    {
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null) return;
        if (IsFirst)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not called on the owning thread; the OS releases it when the process ends.
            }
        }
        mutex.Dispose();
    }
}
