using System.Globalization;
using System.Text;

namespace Gleaner.Core.Common;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

public sealed record LogEntry(DateTime Time, LogLevel Level, string Source, string Message)
{
    public override string ToString() =>
        $"{Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {LevelTag(Level)} [{Source}] {Message}";

    private static string LevelTag(LogLevel level) => level switch
    {
        LogLevel.Debug => "DBG",
        LogLevel.Info => "INF",
        LogLevel.Warning => "WRN",
        _ => "ERR",
    };
}

/// <summary>Minimal logging abstraction used by every core component. Implementations must be thread-safe.</summary>
public interface ILog
{
    void Write(LogLevel level, string source, string message);
}

public static class LogExtensions
{
    public static void Debug(this ILog log, string source, string message) => log.Write(LogLevel.Debug, source, message);
    public static void Info(this ILog log, string source, string message) => log.Write(LogLevel.Info, source, message);
    public static void Warn(this ILog log, string source, string message) => log.Write(LogLevel.Warning, source, message);
    public static void Error(this ILog log, string source, string message) => log.Write(LogLevel.Error, source, message);

    public static void Error(this ILog log, string source, string message, Exception ex) =>
        log.Write(LogLevel.Error, source, $"{message}: {ex.GetType().Name}: {ex.Message}");
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Write(LogLevel level, string source, string message) { }
}

/// <summary>
/// Application log: keeps the most recent entries in memory (for the Log tab), optionally appends
/// to a file, and raises <see cref="EntryAdded"/> on the writing thread (UI must marshal).
/// </summary>
public sealed class AppLog : ILog, IDisposable
{
    private const int MaxRecent = 5000;
    private const long MaxFileBytes = 5 * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Queue<LogEntry> _recent = new();
    private readonly string? _filePath;
    private StreamWriter? _writer;

    public AppLog(string? filePath = null)
    {
        _filePath = filePath;
        if (filePath is not null) OpenFile();
    }

    /// <summary>Entries below this level are dropped.</summary>
    public LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    /// <summary>Raised for every accepted entry, on the thread that wrote it.</summary>
    public event Action<LogEntry>? EntryAdded;

    public IReadOnlyList<LogEntry> GetRecent()
    {
        lock (_lock) return _recent.ToArray();
    }

    public void Write(LogLevel level, string source, string message)
    {
        if (level < MinimumLevel) return;
        var entry = new LogEntry(DateTime.Now, level, source, message);
        lock (_lock)
        {
            _recent.Enqueue(entry);
            while (_recent.Count > MaxRecent) _recent.Dequeue();
            try
            {
                if (_writer is not null)
                {
                    _writer.WriteLine(entry.ToString());
                    if (_writer.BaseStream.Length > MaxFileBytes) RotateFile();
                }
            }
            catch (IOException)
            {
                // Logging must never take the application down.
            }
        }
        EntryAdded?.Invoke(entry);
    }

    private void OpenFile()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath!)!);
            var fs = new FileStream(_filePath!, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _writer = null;
        }
    }

    private void RotateFile()
    {
        _writer?.Dispose();
        _writer = null;
        try
        {
            var old = _filePath + ".1";
            File.Move(_filePath!, old, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        OpenFile();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
