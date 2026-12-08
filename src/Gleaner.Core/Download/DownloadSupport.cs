using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.Download;

/// <summary>Monotonic time in TimeSpan ticks (100 ns), independent of wall-clock changes.</summary>
internal static class MonotonicClock
{
    private static readonly double TicksPerTimestamp = (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;

    public static long Now() => (long)(Stopwatch.GetTimestamp() * TicksPerTimestamp);
}

/// <summary>
/// Timing knobs and hooks of the download manager. Production code uses the defaults; tests shorten delays and inject
/// a clock or the free-space function. Set them before <see cref="DownloadManager.Start"/>.
/// </summary>
internal sealed class DownloadTuning
{
    /// <summary>First back-off after a transient error; doubles per consecutive failure of the server.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A transient failure of a server (dropped connection, connect error) is a warning at most once per this interval
    /// per server, and only at the first failure after a good answer; the others are logged at Debug level. A server
    /// that drops connections between good answers would otherwise write a warning per drop.
    /// </summary>
    public TimeSpan TransientWarningInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a server rests after its login was rejected; it doubles with every further rejected attempt (one
    /// connection tries) up to <see cref="MaxAuthPause"/>.
    /// </summary>
    public TimeSpan AuthPause { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Longest rest of a server whose login keeps being rejected.</summary>
    public TimeSpan MaxAuthPause { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Periodic free-space check.</summary>
    public TimeSpan DiskCheckInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Before assigning work the free space is re-checked when the last check is older than this.</summary>
    public TimeSpan DiskCheckMaxAge { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Queue saves are debounced by this much (and throttled to at most one per this interval).</summary>
    public TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>StopAsync waits at most this long for in-flight work.</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Minimum interval between two QueueChanged events.</summary>
    public TimeSpan QueueChangedInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Upper bound for one BODY response of a download segment.</summary>
    public int MaxArticleBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>Free bytes on the volume of a folder (throws or returns a negative value when unknown).</summary>
    public Func<string, long> FreeSpace { get; set; } = DefaultFreeSpace;

    /// <summary>Monotonic clock in TimeSpan ticks.</summary>
    public Func<long> Clock { get; set; } = MonotonicClock.Now;

    /// <summary>Cancellable delay used by back-off and the speed limiter.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = static (delay, ct) => Task.Delay(delay, ct);

    /// <summary>
    /// Gleaner's program folder: a job whose folder is this one or a folder above it is not downloaded
    /// (<see cref="Common.ProgramFolder"/>). Tests use a folder of their own.
    /// </summary>
    public string ProgramFolder { get; set; } = AppContext.BaseDirectory;

    internal static long DefaultFreeSpace(string path)
    {
        string? root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root)) return -1;
        return new DriveInfo(root).AvailableFreeSpace;
    }
}

/// <summary>
/// Global speed limit as a token bucket: <see cref="BytesPerSecond"/> tokens per second, at most one second of burst.
/// Downloads are charged after each response (the balance may go negative); a worker waits until the balance is
/// positive again before its next request. Thread-safe.
/// </summary>
internal sealed class SpeedLimiter
{
    /// <summary>Longest single sleep, so a raised or removed limit takes effect quickly.</summary>
    private static readonly TimeSpan MaxSleep = TimeSpan.FromMilliseconds(500);

    private readonly object _lock = new();
    private readonly Func<long> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private long _rate;
    private double _tokens;
    private long _last;

    public SpeedLimiter(Func<long> clock, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _clock = clock;
        _delay = delay;
        _last = clock();
    }

    /// <summary>Current limit in bytes per second; 0 = unlimited.</summary>
    public long BytesPerSecond
    {
        get { lock (_lock) return _rate; }
    }

    public void SetRate(long bytesPerSecond)
    {
        bytesPerSecond = Math.Max(0, bytesPerSecond);
        lock (_lock)
        {
            Refill();
            if (_rate == 0 && bytesPerSecond > 0) _tokens = bytesPerSecond; // start with a full burst
            _rate = bytesPerSecond;
            if (_rate > 0) _tokens = Math.Min(_tokens, _rate);
        }
    }

    /// <summary>Records transferred bytes.</summary>
    public void Charge(long bytes)
    {
        if (bytes <= 0) return;
        lock (_lock)
        {
            if (_rate == 0) return;
            Refill();
            _tokens -= bytes;
        }
    }

    /// <summary>How long the next request has to wait (zero when unlimited or tokens are available).</summary>
    public TimeSpan GetWait()
    {
        lock (_lock)
        {
            if (_rate == 0) return TimeSpan.Zero;
            Refill();
            if (_tokens >= 0) return TimeSpan.Zero;
            double seconds = -_tokens / _rate;
            return TimeSpan.FromTicks((long)Math.Ceiling(seconds * TimeSpan.TicksPerSecond));
        }
    }

    public async Task WaitAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan wait = GetWait();
            if (wait <= TimeSpan.Zero) return;
            await _delay(wait < MaxSleep ? wait : MaxSleep, ct).ConfigureAwait(false);
        }
    }

    private void Refill()
    {
        long now = _clock();
        long elapsed = now - _last;
        _last = now;
        if (_rate == 0 || elapsed <= 0) return;
        _tokens = Math.Min(_rate, _tokens + (_rate * (elapsed / (double)TimeSpan.TicksPerSecond)));
    }
}

/// <summary>Moving average of the download speed over the last ~5 seconds (20 buckets of 250 ms). Thread-safe.</summary>
internal sealed class SpeedMeter
{
    private const int Buckets = 20;
    private static readonly long BucketTicks = TimeSpan.FromMilliseconds(250).Ticks;
    private static readonly long WindowTicks = BucketTicks * Buckets;

    private readonly object _lock = new();
    private readonly Func<long> _clock;
    private readonly long[] _bytes = new long[Buckets];
    private readonly long[] _slots = new long[Buckets];
    private long _firstSample = long.MinValue;

    public SpeedMeter(Func<long> clock)
    {
        _clock = clock;
        Array.Fill(_slots, long.MinValue);
    }

    public void Add(long bytes)
    {
        if (bytes <= 0) return;
        long now = _clock();
        long slot = now / BucketTicks;
        int index = (int)(((slot % Buckets) + Buckets) % Buckets);
        lock (_lock)
        {
            if (_slots[index] != slot)
            {
                _slots[index] = slot;
                _bytes[index] = 0;
            }
            _bytes[index] += bytes;
            if (_firstSample == long.MinValue) _firstSample = now;
        }
    }

    public double BytesPerSecond()
    {
        long now = _clock();
        long slot = now / BucketTicks;
        long sum = 0;
        long first;
        lock (_lock)
        {
            first = _firstSample;
            for (int i = 0; i < Buckets; i++)
            {
                long age = slot - _slots[i];
                if (_slots[i] != long.MinValue && age >= 0 && age < Buckets) sum += _bytes[i];
            }
        }
        if (sum == 0 || first == long.MinValue) return 0;
        // Right after the first sample the window is shorter than 5 s; never divide by less than one second.
        long window = Math.Clamp(now - first, TimeSpan.TicksPerSecond, WindowTicks);
        return sum * (double)TimeSpan.TicksPerSecond / window;
    }
}

/// <summary>
/// Crc32.Combine with the zero-shift operator cached for the last length: the parts of a file almost all have the
/// same size, so combining thousands of part CRCs costs one 32x32 bit-matrix product each. Not thread-safe.
/// </summary>
/// <remarks>
/// The matrix code is adapted from crc32_combine() in zlib 1.2.11 (crc32.c, Copyright (C) 1995-2006, 2010, 2011, 2012,
/// 2016 Mark Adler), under the zlib license: a C# translation, altered from the original (the operator is built once
/// per length and cached). See THIRD-PARTY-NOTICES.md.
/// </remarks>
internal sealed class CrcCombiner
{
    private const uint Polynomial = 0xEDB88320u;

    private readonly uint[] _operator = new uint[32];
    private long _length = -1;

    /// <summary>CRC of A ++ B from crcA, crcB and the length of B (same result as Crc32.Combine).</summary>
    public uint Combine(uint crcA, uint crcB, long lengthB)
    {
        if (lengthB <= 0) return crcA;
        if (lengthB != _length)
        {
            BuildOperator(lengthB, _operator);
            _length = lengthB;
        }
        return Times(_operator, crcA) ^ crcB;
    }

    /// <summary>Operator that appends <paramref name="bytes"/> zero bytes to a CRC register (zlib's crc32_combine matrices).</summary>
    private static void BuildOperator(long bytes, uint[] result)
    {
        Span<uint> odd = stackalloc uint[32];
        Span<uint> even = stackalloc uint[32];
        odd[0] = Polynomial; // one zero bit
        uint row = 1;
        for (int n = 1; n < 32; n++)
        {
            odd[n] = row;
            row <<= 1;
        }
        Square(even, odd); // two zero bits
        Square(odd, even); // four
        Square(even, odd); // eight: one zero byte

        Span<uint> power = stackalloc uint[32];
        Span<uint> scratch = stackalloc uint[32];
        even.CopyTo(power);
        for (int n = 0; n < 32; n++) result[n] = 1u << n; // identity

        while (true)
        {
            if ((bytes & 1) != 0)
            {
                Multiply(scratch, power, result);
                scratch.CopyTo(result);
            }
            bytes >>= 1;
            if (bytes == 0) break;
            Square(scratch, power);
            scratch.CopyTo(power);
        }
    }

    private static uint Times(ReadOnlySpan<uint> matrix, uint vector)
    {
        uint sum = 0;
        int i = 0;
        while (vector != 0)
        {
            if ((vector & 1) != 0) sum ^= matrix[i];
            vector >>= 1;
            i++;
        }
        return sum;
    }

    private static void Square(Span<uint> square, ReadOnlySpan<uint> matrix)
    {
        for (int n = 0; n < 32; n++) square[n] = Times(matrix, matrix[n]);
    }

    /// <summary>product = a ∘ b (column n of the product is a applied to column n of b).</summary>
    private static void Multiply(Span<uint> product, ReadOnlySpan<uint> a, ReadOnlySpan<uint> b)
    {
        for (int n = 0; n < 32; n++) product[n] = Times(a, b[n]);
    }
}

/// <summary>NTFS sparse files: holes cost no disk space and no synchronous zero-fill when writing far past the end.</summary>
internal static partial class SparseFiles
{
    private const uint FsctlSetSparse = 0x000900C4;

    /// <summary>Marks the file sparse; false when the volume (FAT32, exFAT, some shares) or the platform cannot.</summary>
    public static bool TryMarkSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows() || handle.IsInvalid || handle.IsClosed) return false;
        try
        {
            return DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or ObjectDisposedException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint controlCode, IntPtr inBuffer, uint inBufferSize,
        IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);
}
