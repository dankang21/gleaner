using System.Buffers;
using System.Globalization;
using Gleaner.Core.Decoding;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.Storage;

/// <summary>
/// In-process locks keyed by full file path (case-insensitive). Striped, so memory stays bounded however many files
/// are touched; two paths sharing a stripe merely serialize. Callers never nest these locks.
/// </summary>
internal static class PathLocks
{
    private static readonly object[] Locks = CreateLocks(256);

    public static object For(string fullPath) =>
        Locks[(int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(fullPath) % (uint)Locks.Length)];

    private static object[] CreateLocks(int count)
    {
        var locks = new object[count];
        for (int i = 0; i < locks.Length; i++) locks[i] = new object();
        return locks;
    }
}

/// <summary>File helpers shared by the stores: transient-error retries, atomic replace, quarantine of corrupt files.</summary>
internal static class StorageFile
{
    private const int MaxAttempts = 5;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    /// <summary>
    /// Runs <paramref name="action"/>, retrying a few times (about 300 ms in total) on sharing/lock violations and
    /// access-denied errors, which are usually caused by virus scanners or indexers holding a file for a moment.
    /// </summary>
    public static T Retry<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex))
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    public static void Retry(Action action) => Retry(() =>
    {
        action();
        return true;
    });

    private static bool IsTransient(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException or PathTooLongException or DriveNotFoundException => false,
        UnauthorizedAccessException => true,
        IOException io => (io.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation or ErrorAccessDenied,
        _ => false,
    };

    /// <summary>
    /// Writes "path.tmp" through <paramref name="write"/>, flushes it to disk and renames it over <paramref name="path"/>,
    /// so readers see either the old or the new file, never a partial one. The temporary file is removed on failure.
    /// </summary>
    public static void WriteAtomic(string path, Action<FileStream> write)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        try
        {
            using (var fs = Retry(() => new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16)))
            {
                write(fs);
                fs.Flush(flushToDisk: true);
            }
            Retry(() => File.Move(tmp, path, overwrite: true));
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>Opens an existing file for reading (others may read, write or delete meanwhile); null when it does not exist.</summary>
    public static FileStream? TryOpenRead(string path, int bufferSize = 1 << 16, FileOptions options = FileOptions.SequentialScan)
    {
        try
        {
            return Retry(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize, options));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens an existing file for positional reads (<see cref="RandomAccess"/>; others may read, write or delete meanwhile);
    /// null when it does not exist.
    /// </summary>
    public static SafeFileHandle? TryOpenReadHandle(string path, FileOptions options = FileOptions.SequentialScan)
    {
        try
        {
            return Retry(() => File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves a corrupt file aside as "path.corrupt-yyyyMMddHHmmss" (local time; "-1", "-2"... appended when taken) so it is
    /// kept for inspection and the next save starts fresh. Returns the new path, or null when it could not be moved.
    /// </summary>
    public static string? QuarantineCorrupt(string path)
    {
        string stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        string target = path + ".corrupt-" + stamp;
        for (int i = 1; i < 1000 && (File.Exists(target) || Directory.Exists(target)); i++)
        {
            target = path + ".corrupt-" + stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
        }
        try
        {
            Retry(() => File.Move(path, target));
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Deletes a file (retrying transient errors); a missing file or folder is not an error.</summary>
    public static void Delete(string path)
    {
        try
        {
            Retry(() => File.Delete(path));
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Write-only, growable in-memory stream backed by <see cref="ArrayPool{T}"/> (no LOH churn for big blocks).</summary>
internal sealed class PooledBufferStream : Stream
{
    private byte[] _buffer;
    private int _length;

    public PooledBufferStream(int initialCapacity) => _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(256, initialCapacity));

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    public void Reset() => _length = 0;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _length;

    public override long Position
    {
        get => _length;
        set => throw new NotSupportedException();
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureCapacity((long)_length + buffer.Length);
        buffer.CopyTo(_buffer.AsSpan(_length));
        _length += buffer.Length;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void WriteByte(byte value)
    {
        EnsureCapacity(_length + 1L);
        _buffer[_length++] = value;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private void EnsureCapacity(long needed)
    {
        if (needed <= _buffer.Length) return;
        if (needed > Array.MaxLength) throw new IOException("In-memory buffer limit exceeded.");
        int size = (int)Math.Min(Math.Max(needed, (long)_buffer.Length * 2), Array.MaxLength);
        byte[] bigger = ArrayPool<byte>.Shared.Rent(size);
        _buffer.AsSpan(0, _length).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = bigger;
    }

    protected override void Dispose(bool disposing)
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
            _length = 0;
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Reads '\n'-terminated lines as UTF-8 byte spans without allocating per line. "\r\n" is accepted. Lines longer than the
/// configured maximum are skipped (counted in <see cref="SkippedLines"/>) instead of growing memory without bound.
/// Optionally computes the CRC-32 and length of everything read (used to check gzip trailers).
/// </summary>
internal sealed class Utf8LineReader : IDisposable
{
    private readonly Stream _stream;
    private readonly int _maxLineLength;
    private readonly bool _computeCrc;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private bool _eof;

    public Utf8LineReader(Stream stream, int maxLineLength, bool computeCrc)
    {
        _stream = stream;
        _maxLineLength = Math.Max(1024, maxLineLength);
        _computeCrc = computeCrc;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(64 * 1024, _maxLineLength));
    }

    public uint Crc { get; private set; }
    public long BytesRead { get; private set; }
    public int SkippedLines { get; private set; }

    /// <summary>Next line without its terminator; the span stays valid until the next call. False at the end of the stream.</summary>
    public bool TryReadLine(out ReadOnlySpan<byte> line)
    {
        bool skipping = false;
        while (true)
        {
            int newline = _buffer.AsSpan(_start, _end - _start).IndexOf((byte)'\n');
            if (newline >= 0)
            {
                int lineStart = _start;
                _start += newline + 1;
                if (skipping)
                {
                    skipping = false;
                    SkippedLines++;
                    continue;
                }
                line = TrimCr(_buffer.AsSpan(lineStart, newline));
                return true;
            }

            if (_eof)
            {
                bool hasRest = _end > _start;
                int restStart = _start;
                _start = _end;
                if (hasRest && !skipping)
                {
                    line = TrimCr(_buffer.AsSpan(restStart, _end - restStart));
                    return true;
                }
                if (skipping) SkippedLines++;
                line = default;
                return false;
            }

            if (skipping)
            {
                _start = _end = 0;
            }
            else if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length)
            {
                if (_buffer.Length >= _maxLineLength)
                {
                    skipping = true;
                    _start = _end = 0;
                }
                else
                {
                    byte[] bigger = ArrayPool<byte>.Shared.Rent(Math.Min(_buffer.Length * 2, _maxLineLength));
                    _buffer.AsSpan(0, _end).CopyTo(bigger);
                    ArrayPool<byte>.Shared.Return(_buffer);
                    _buffer = bigger;
                }
            }
            Fill();
        }
    }

    /// <summary>Reads (and checksums) the rest of the stream without splitting it into lines; nothing is returned afterwards.</summary>
    public void ReadToEnd()
    {
        while (!_eof)
        {
            _start = _end = 0;
            Fill();
        }
        _start = _end;
    }

    private void Fill()
    {
        int n = _stream.Read(_buffer, _end, _buffer.Length - _end);
        if (n == 0)
        {
            _eof = true;
            return;
        }
        if (_computeCrc) Crc = Crc32.Update(Crc, _buffer.AsSpan(_end, n));
        BytesRead += n;
        _end += n;
    }

    private static ReadOnlySpan<byte> TrimCr(ReadOnlySpan<byte> line) =>
        line.Length > 0 && line[^1] == (byte)'\r' ? line[..^1] : line;

    public void Dispose()
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }
}
