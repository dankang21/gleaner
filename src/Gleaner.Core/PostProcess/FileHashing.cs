using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.PostProcess;

/// <summary>Streaming file hashing and positioned-read helpers (pooled buffers, no whole-file loads).</summary>
internal static class FileHashing
{
    public const int First16K = 16 * 1024;
    public const int BufferSize = 1 << 20;

    /// <summary>Reads until <paramref name="buffer"/> is full or end of file; returns the bytes read.</summary>
    public static int ReadFully(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = RandomAccess.Read(handle, buffer[total..], offset + total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    public static SafeFileHandle OpenRead(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);

    /// <summary>MD5 of a whole file; every chunk read is added to <paramref name="tracker"/>.</summary>
    public static byte[] Md5(string path, ProgressTracker? tracker, CancellationToken ct)
    {
        using SafeFileHandle handle = OpenRead(path);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long offset = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(handle, buffer.AsSpan(0, BufferSize), offset);
                if (n <= 0) break;
                md5.AppendData(buffer, 0, n);
                offset += n;
                tracker?.Add(n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return md5.GetHashAndReset();
    }

    /// <summary>Like <see cref="Md5"/>, but null when the file cannot be read.</summary>
    public static byte[]? TryMd5(string path, ProgressTracker? tracker, CancellationToken ct)
    {
        try
        {
            return Md5(path, tracker, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>MD5 of the first 16 KiB (the whole file when shorter); null when the file cannot be read.</summary>
    public static byte[]? TryMd5First16K(string path)
    {
        try
        {
            using SafeFileHandle handle = OpenRead(path);
            Span<byte> buffer = stackalloc byte[First16K];
            int n = ReadFully(handle, buffer, 0);
            return MD5.HashData(buffer[..n]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Length of a file, or -1 when it does not exist or cannot be queried.</summary>
    public static long TryGetLength(string? path)
    {
        if (string.IsNullOrEmpty(path)) return -1;
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : -1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return -1;
        }
    }

    /// <summary>True when the file starts with the PAR2 packet magic (detects PAR2 files with obfuscated names).</summary>
    public static bool HasPar2Magic(string path)
    {
        try
        {
            using SafeFileHandle handle = OpenRead(path);
            Span<byte> head = stackalloc byte[8];
            return ReadFully(handle, head, 0) == 8 && head.SequenceEqual(Par2Format.Magic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Maps a 0..1 sub-range of an operation onto [from, to] of <paramref name="progress"/>.</summary>
    public static Action<double>? Range(IProgress<double>? progress, double from, double to) =>
        progress is null ? null : x => progress.Report(from + ((to - from) * Math.Clamp(x, 0, 1)));
}

/// <summary>Thread-safe byte counter that reports progress at most once per 0.1 %.</summary>
internal sealed class ProgressTracker
{
    private readonly Action<double>? _report;
    private readonly double _total;
    private long _done;
    private int _lastPermille = -1;

    public ProgressTracker(Action<double>? report, double total)
    {
        _report = report;
        _total = Math.Max(1.0, total);
    }

    public void Add(long amount)
    {
        if (_report is null) return;
        long done = Interlocked.Add(ref _done, amount);
        int permille = (int)Math.Min(1000.0, done * 1000.0 / _total);
        int last = Volatile.Read(ref _lastPermille);
        if (permille > last && Interlocked.CompareExchange(ref _lastPermille, permille, last) == last) _report(permille / 1000.0);
    }
}
