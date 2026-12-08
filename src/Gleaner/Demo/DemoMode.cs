using System.Globalization;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Gleaner.Shell;

namespace Gleaner.Demo;

/// <summary>
/// "--demo": a throw-away data folder, the in-process demo NNTP server and a "Demo server" entry subscribed to the
/// three demo groups.
/// </summary>
internal static class DemoMode
{
    public const string ServerName = "Demo server";

    public static IReadOnlyList<string> Groups { get; } = [DemoContent.BinariesGroup, DemoContent.BulkGroup, DemoContent.TextGroup];

    /// <summary>
    /// %TEMP%\Gleaner-Demo, emptied first so every demo run starts fresh, and locked (<paramref name="folderLock"/>, held
    /// until exit) so that no other Gleaner empties it while this one runs. A folder that another Gleaner uses (it holds
    /// the lock, or writes the log: also a Gleaner that runs on the folder without holding the lock, for example
    /// because its lock attempt failed) or that cannot be emptied is left alone and a suffixed folder is used instead;
    /// <paramref name="note"/> receives the reason. <paramref name="folderLock"/> is null only when not even the last
    /// resort, a new uniquely named folder, can be locked.
    /// </summary>
    public static string PrepareDataFolder(Action<string>? note, out DataFolderLock? folderLock)
    {
        string root = Path.Combine(Path.GetTempPath(), "Gleaner-Demo");
        string pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        string? rootProblem = null;
        for (int attempt = -1; attempt < 10; attempt++)
        {
            string candidate = attempt < 0 ? root : attempt == 0 ? $"{root}-{pid}" : $"{root}-{pid}-{attempt}";
            if (TryClaim(candidate, out folderLock, out string? problem))
            {
                if (rootProblem is not null) note?.Invoke($"The demo folder \"{root}\" {rootProblem}; using \"{candidate}\".");
                return candidate;
            }
            rootProblem ??= problem;
        }

        // A folder nobody else knows: nothing to empty, nobody to wait for.
        string unique = $"{root}-{Guid.NewGuid():N}";
        Directory.CreateDirectory(unique);
        DataFolderLock.TryAcquire(unique, out folderLock, out _);
        note?.Invoke($"The demo folder \"{root}\" {rootProblem}; using \"{unique}\".");
        return unique;
    }

    /// <summary>
    /// Locks <paramref name="folder"/> (created if needed) and empties it but for the lock file. False, with the reason
    /// in <paramref name="problem"/>, when another Gleaner uses it or it cannot be locked or emptied.
    /// </summary>
    private static bool TryClaim(string folder, out DataFolderLock? folderLock, out string? problem)
    {
        folderLock = null;
        try
        {
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            {
                problem = "is a link to another folder";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = $"could not be created ({ex.Message})";
            return false;
        }

        switch (DataFolderLock.TryAcquire(folder, out var claimed, out string? error))
        {
            case FolderLockStatus.InUse:
                problem = "is in use by another Gleaner";
                return false;
            case FolderLockStatus.Unavailable:
                problem = $"could not be locked ({error})";
                return false;
        }

        // Locked: no Gleaner with the lock can be using the folder. One that runs on it without the lock (its lock
        // attempt failed, for example) is recognised by its open log.
        if (IsLogWritten(new AppPaths(folder).LogFile))
        {
            claimed!.Dispose();
            problem = "is in use by another Gleaner";
            return false;
        }
        try
        {
            // Materialized first: the folder changes while it is emptied.
            foreach (var entry in new DirectoryInfo(folder).GetFileSystemInfos())
            {
                if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
                else if (!string.Equals(entry.Name, DataFolderLock.FileName, StringComparison.OrdinalIgnoreCase)) entry.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            claimed!.Dispose();
            problem = $"could not be emptied ({ex.Message})";
            return false;
        }
        folderLock = claimed;
        problem = null;
        return true;
    }

    /// <summary>True when another process has <paramref name="file"/> open for writing (readers do not count).</summary>
    private static bool IsLogWritten(string file)
    {
        try
        {
            using var probe = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);
            return false;
        }
        catch (IOException ex) when (DataFolderLock.IsSharingViolation(ex))
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // missing (a new folder) or unreadable: no sign of a writer
        }
    }

    /// <summary>Creates the demo content and starts the server on a free loopback port (the caller disposes it).</summary>
    public static DemoNntpServer StartServer() => DemoContent.StartServer(DateTime.UtcNow);

    /// <summary>
    /// Adds the "Demo server" on <paramref name="port"/>, subscribes it to the demo groups, sets the download folder
    /// below the data folder and applies the settings. Demo mode always starts in a new or freshly emptied data folder
    /// (<see cref="PrepareDataFolder"/>), so the settings hold no "Demo server" yet.
    /// </summary>
    public static ServerConfig Configure(AppSession session, int port)
    {
        ArgumentNullException.ThrowIfNull(session);
        var settings = session.Settings;
        var server = new ServerConfig
        {
            Name = ServerName,
            Host = "127.0.0.1",
            Port = port,
            UseSsl = false,
            Connections = 8,
        };
        settings.Servers.Add(server);
        foreach (string group in Groups) session.Subscribe(server, group);
        settings.DownloadFolder = Path.Combine(session.Paths.DataDir, "Downloads");
        session.ApplySettings();
        return server;
    }
}
