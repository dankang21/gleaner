using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Gleaner.Core.Common;

namespace Gleaner.Tests.PostProcess;

/// <summary>A unique folder under %TEMP%\gleaner-tests, deleted on dispose.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Root = Path.Combine(Path.GetTempPath(), "gleaner-tests", "pp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string PathOf(string name) => Path.Combine(Root, name);

    public string Write(string name, byte[] data)
    {
        string path = PathOf(name);
        string? dir = Path.GetDirectoryName(path);
        if (dir is not null) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>File names directly inside the folder, sorted.</summary>
    public string[] Names() =>
        Directory.GetFiles(Root).Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public void Dispose()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}

/// <summary>Thread-safe in-memory log.</summary>
internal sealed class ListLog : ILog
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => _entries.ToArray();

    public void Write(LogLevel level, string source, string message) => _entries.Enqueue(new LogEntry(DateTime.UtcNow, level, source, message));

    public string Text => string.Join(Environment.NewLine, _entries.Select(e => e.ToString()));
}

/// <summary>Collects reported values synchronously (unlike System.Progress, which posts to a context).</summary>
internal sealed class Collect<T> : IProgress<T>
{
    private readonly ConcurrentQueue<T> _values = new();

    public IReadOnlyList<T> Values => _values.ToArray();

    public void Report(T value) => _values.Enqueue(value);
}

/// <summary>Runs an action synchronously on every report (to act at a precise moment of an operation).</summary>
internal sealed class OnReport<T>(Action<T> action) : IProgress<T>
{
    public void Report(T value) => action(value);
}

/// <summary>Random data files plus a PAR2 set protecting them.</summary>
internal static class Par2Fixture
{
    public static async Task<(List<string> Data, IReadOnlyList<string> Par2)> CreateAsync(TempDir dir, int[] sizes, int sliceSize, int recovery,
        int volumes = 1, string baseName = "set", int seed = 100)
    {
        var data = new List<string>();
        for (int i = 0; i < sizes.Length; i++) data.Add(dir.Write($"file{i}.bin", TestData.Random(sizes[i], seed + i)));
        IReadOnlyList<string> par2 = await Gleaner.Core.PostProcess.Par2Creator.CreateAsync(data, dir.PathOf(baseName), sliceSize, recovery, volumes);
        return (data, par2);
    }

    /// <summary>File name → content of every file in the folder (to prove nothing changed).</summary>
    public static Dictionary<string, byte[]> Snapshot(TempDir dir) =>
        Directory.GetFiles(dir.Root).ToDictionary(p => Path.GetFileName(p), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
}

internal static class TestData
{
    public static byte[] Random(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Inverts <paramref name="count"/> bytes at <paramref name="offset"/> (clipped to the file).</summary>
    public static void Corrupt(string path, long offset, int count = 5)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var buffer = new byte[count];
        stream.Position = offset;
        int n = stream.Read(buffer, 0, count);
        for (int i = 0; i < n; i++) buffer[i] ^= 0xA5;
        stream.Position = offset;
        stream.Write(buffer, 0, n);
    }

    public static byte[] Md5(string path) => MD5.HashData(File.ReadAllBytes(path));

    /// <summary>Creates a directory junction with mklink /J (unlike a symbolic link, it needs no privilege).</summary>
    public static void MakeJunction(string link, string target)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(argument);
        using Process process = Process.Start(psi)!;
        process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(30_000), "mklink did not finish");
        Assert.True(new DirectoryInfo(link).LinkTarget is not null, $"no junction at {link}");
    }

    public static void MakeZip(string path, params (string Name, byte[] Data)[] entries) => MakeZip(path, CompressionLevel.Optimal, entries);

    public static void MakeZip(string path, CompressionLevel level, params (string Name, byte[] Data)[] entries)
    {
        if (File.Exists(path)) File.Delete(path);
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name, level);
            using Stream s = entry.Open();
            s.Write(data);
        }
    }

    /// <summary>Applies <paramref name="patch"/> to every local (PK\3\4) and central (PK\1\2) header of a zip file.</summary>
    public static void PatchZipHeaders(string path, Action<byte[], int, bool> patch)
    {
        byte[] bytes = File.ReadAllBytes(path);
        for (int i = 0; i + 4 <= bytes.Length; i++)
        {
            if (bytes[i] != 0x50 || bytes[i + 1] != 0x4B) continue;
            if (bytes[i + 2] == 3 && bytes[i + 3] == 4) patch(bytes, i, true);
            else if (bytes[i + 2] == 1 && bytes[i + 3] == 2) patch(bytes, i, false);
        }
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>Marks every entry as encrypted (general purpose flag bit 0).</summary>
    public static void MarkZipEncrypted(string path) =>
        PatchZipHeaders(path, (b, at, local) => b[at + (local ? 6 : 8)] |= 1);

    /// <summary>Sets the compression method of every entry (e.g. 14 = LZMA, unsupported by System.IO.Compression).</summary>
    public static void SetZipMethod(string path, ushort method) =>
        PatchZipHeaders(path, (b, at, local) =>
        {
            int o = at + (local ? 8 : 10);
            b[o] = (byte)method;
            b[o + 1] = (byte)(method >> 8);
        });
}
