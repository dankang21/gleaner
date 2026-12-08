using System.Globalization;
using System.Security;
using Gleaner.Core.Common;

namespace Gleaner.Util;

/// <summary>
/// Error reporting of last resort: the session log while it is open, else a crash file in %TEMP%
/// ("Gleaner-crash-&lt;time&gt;-&lt;pid&gt;.log").
/// </summary>
internal static class CrashLog
{
    private static readonly object Lock = new();
    private static string? s_path;
    private static ILog? s_sessionLog;

    /// <summary>The session log while the session is open; null before it exists and once it is being closed.</summary>
    public static ILog? SessionLog
    {
        get => Volatile.Read(ref s_sessionLog);
        set => Volatile.Write(ref s_sessionLog, value);
    }

    /// <summary>
    /// Writes an error to the session log when it is open, else (or also, with <paramref name="alsoToFile"/>) to the
    /// crash file. Returns the crash file path when the file was written. Never throws.
    /// </summary>
    public static string? Report(string source, string text, bool alsoToFile = false)
    {
        bool logged = false;
        if (SessionLog is { } log)
        {
            try
            {
                log.Error(source, text);
                logged = true;
            }
#pragma warning disable CA1031 // Reporting an error must not fail, whatever the log's listeners throw.
            catch (Exception)
#pragma warning restore CA1031
            {
                logged = false;
            }
        }
        return !logged || alsoToFile ? Write(source, text) : null;
    }

    /// <summary>Appends a line to the crash file; returns its path, or null when it could not be written.</summary>
    public static string? Write(string source, string text)
    {
        try
        {
            lock (Lock)
            {
                s_path ??= Path.Combine(Path.GetTempPath(),
                    $"Gleaner-crash-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Environment.ProcessId}.log");
                File.AppendAllText(s_path,
                    $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} [{source}] {text}{Environment.NewLine}");
                return s_path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }
}
