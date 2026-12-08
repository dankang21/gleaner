using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Gleaner.Core.Model;
using Microsoft.Win32;

namespace Gleaner.Core.PostProcess;

/// <summary>The outcome of running an external program: its exit code and output; Aborted when the caller stopped it.</summary>
internal readonly record struct ToolRun(int ExitCode, string Output, bool Aborted);

/// <summary>Locates and runs external helper programs (7-Zip, UnRAR). Never uses a shell.</summary>
public static class ExternalTools
{
    /// <summary>
    /// The configured program when the setting is the full path of the program or of a folder that holds 7z.exe; else
    /// the full 7-Zip found automatically (7z.exe on the PATH, in the 7-Zip folder of the Program Files folders, or in
    /// the install folder recorded in the registry); else the standalone 7za.exe on the PATH, which cannot read RAR.
    /// </summary>
    public static string? FindSevenZip(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Configured(settings.SevenZipPath, "7z.exe")
            ?? FindOnPath("7z.exe")
            ?? FindInProgramFiles(Path.Combine("7-Zip", "7z.exe"))
            ?? FromRegistry(@"SOFTWARE\7-Zip", "Path64", "7z.exe")
            ?? FromRegistry(@"SOFTWARE\7-Zip", "Path", "7z.exe")
            ?? FindOnPath("7za.exe");
    }

    /// <summary>
    /// The configured program when the setting is the full path of the program or of a folder that holds UnRAR.exe;
    /// else UnRAR.exe on the PATH or in the WinRAR folder of the Program Files folders.
    /// </summary>
    public static string? FindUnrar(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Configured(settings.UnrarPath, "UnRAR.exe")
            ?? FindOnPath("UnRAR.exe")
            ?? FindInProgramFiles(Path.Combine("WinRAR", "UnRAR.exe"));
    }

    /// <summary>
    /// Runs <paramref name="exe"/> with an argument list (ProcessStartInfo.ArgumentList — no shell, no quoting bugs),
    /// hidden window, capturing stdout+stderr decoded with the OEM code page (console programs such as 7-Zip and UnRAR
    /// write redirected output in the code page of their console, which starts as the OEM one). Killed (whole process
    /// tree) on cancellation.
    /// Standard input is closed right away, so a tool that unexpectedly prompts reads end-of-file instead of hanging.
    /// The captured output keeps the first 64 KB and the last 192 KB. Batch files are refused: Windows would run them
    /// through cmd.exe, which re-parses the arguments (file names from the network could inject commands).
    /// </summary>
    /// <exception cref="InvalidOperationException">The program is a batch file.</exception>
    public static async Task<(int ExitCode, string Output)> RunAsync(string exe, IEnumerable<string> arguments, string workingDirectory,
        CancellationToken ct = default)
    {
        ToolRun run = await RunAsync(exe, arguments, workingDirectory, null, ct).ConfigureAwait(false);
        return (run.ExitCode, run.Output);
    }

    /// <summary>How often <c>abort</c> is asked while a program runs.</summary>
    internal static readonly TimeSpan AbortPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Like <see cref="RunAsync(string, IEnumerable{string}, string, CancellationToken)"/>; while the program runs,
    /// <paramref name="abort"/> is asked every <see cref="AbortPollInterval"/> and when it says so the program (its whole
    /// process tree) is stopped: the result is then Aborted (exit code -1 unless it had exited). A program that had ended
    /// by itself by then (its output was still being read) was not stopped: its exit code counts.
    /// </summary>
    internal static async Task<ToolRun> RunAsync(string exe, IEnumerable<string> arguments, string workingDirectory, Func<bool>? abort,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exe);
        ArgumentNullException.ThrowIfNull(arguments);
        string extension = Path.GetExtension(exe.Trim().TrimEnd('.', ' '));
        if (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Batch files cannot be run safely: {exe}. Configure the program itself (.exe).");
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Charsets.ConsoleOutput,
            StandardErrorEncoding = Charsets.ConsoleOutput,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? "" : workingDirectory,
        };
        foreach (string argument in arguments) psi.ArgumentList.Add(argument ?? "");

        var output = new OutputBuffer();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => output.Add(e.Data);
        process.ErrorDataReceived += (_, e) => output.Add(e.Data);
        process.Start();
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The tool already exited.
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Also waits until the redirected streams reached end-of-file.
        Task exited = process.WaitForExitAsync(ct);
        bool aborted = false;
        try
        {
            while (abort is not null && !exited.IsCompleted)
            {
                await Task.WhenAny(exited, Task.Delay(AbortPollInterval, ct)).ConfigureAwait(false);
                if (exited.IsCompleted) break;
                ct.ThrowIfCancellationRequested();
                if (!abort()) continue;
                // A program that had ended by itself (its output still being read) was not stopped: its exit code counts.
                aborted = Kill(process);
                break;
            }
            if (!aborted) await exited.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelled (or abort failed): never leave the program running.
            Kill(process);
            throw;
        }
        if (!aborted) return new ToolRun(process.ExitCode, output.ToString(), false);

        try
        {
            // Let the output readers finish, so nothing is left running against the disposed process (bounded).
            await exited.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            // Stopped anyway.
        }
        return new ToolRun(SafeExitCode(process), output.ToString(), true);
    }

    private static int SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : -1;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return -1;
        }
    }

    /// <summary>Stops the program (its whole process tree); false when it had ended by itself.</summary>
    private static bool Kill(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            process.Kill(entireProcessTree: true);
            // Let it go away, so its open files are released before the caller cleans up (bounded).
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Exited meanwhile or not ours to kill.
        }
        return true;
    }

    /// <summary>
    /// The configured program (or <paramref name="defaultExe"/> in the configured folder) when it exists. Only a full path
    /// counts: a relative one would be looked for in the current folder (that of an .nzb file Gleaner was opened with, a
    /// download folder), so it is ignored like a relative PATH entry, and the program is found automatically.
    /// </summary>
    private static string? Configured(string? configured, string defaultExe)
    {
        if (string.IsNullOrWhiteSpace(configured)) return null;
        try
        {
            string path = Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(path)) return null;
            if (File.Exists(path)) return Path.GetFullPath(path);
            if (Directory.Exists(path))
            {
                string inside = Path.Combine(path, defaultExe);
                if (File.Exists(inside)) return Path.GetFullPath(inside);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            // Unusable configured value: fall back to auto-detection.
        }
        return null;
    }

    /// <summary>
    /// The configured tool path, trimmed, when it is set but is not a full path (environment variables expanded): the
    /// program is then looked for as if none were set (<see cref="Configured"/>). Null when it is empty or a full path.
    /// </summary>
    internal static string? IgnoredPath(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return null;
        string path = Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"'));
        return string.IsNullOrWhiteSpace(path) || Path.IsPathFullyQualified(path) ? null : configured.Trim();
    }

    /// <summary>Searches the absolute directories of PATH (relative entries are ignored: they would resolve against the current folder).</summary>
    private static string? FindOnPath(params string[] names)
    {
        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVariable)) return null;
        foreach (string entry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = entry.Trim('"');
            try
            {
                if (!Path.IsPathFullyQualified(dir)) continue;
                foreach (string name in names)
                {
                    string candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Malformed PATH entry.
            }
        }
        return null;
    }

    private static string? FindInProgramFiles(string relative)
    {
        var roots = new[]
        {
            Environment.GetEnvironmentVariable("ProgramW6432"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };
        foreach (string? root in roots)
        {
            if (string.IsNullOrEmpty(root)) continue;
            string candidate = Path.Combine(root, relative);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? FromRegistry(string keyPath, string valueName, string exe)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath);
            if (key?.GetValue(valueName) is not string dir || string.IsNullOrWhiteSpace(dir)) return null;
            string candidate = Path.Combine(dir, exe);
            return File.Exists(candidate) ? candidate : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Thread-safe output capture bounded to a head and a rolling tail.</summary>
    private sealed class OutputBuffer
    {
        private const int HeadLimit = 64 * 1024;
        private const int TailLimit = 192 * 1024;
        private readonly StringBuilder _head = new();
        private readonly Queue<string> _tail = new();
        private readonly object _lock = new();
        private int _tailLength;
        private bool _dropped;

        public void Add(string? line)
        {
            if (line is null) return;
            lock (_lock)
            {
                if (_head.Length + line.Length + 2 <= HeadLimit && _tail.Count == 0)
                {
                    _head.AppendLine(line);
                    return;
                }
                if (line.Length > TailLimit) line = line[..TailLimit];
                _tail.Enqueue(line);
                _tailLength += line.Length + 2;
                while (_tailLength > TailLimit && _tail.Count > 0)
                {
                    _tailLength -= _tail.Dequeue().Length + 2;
                    _dropped = true;
                }
            }
        }

        public override string ToString()
        {
            lock (_lock)
            {
                var sb = new StringBuilder(_head.Length + _tailLength + 32);
                sb.Append(_head);
                if (_dropped) sb.AppendLine("[...]");
                foreach (string line in _tail) sb.AppendLine(line);
                return sb.ToString();
            }
        }
    }
}
