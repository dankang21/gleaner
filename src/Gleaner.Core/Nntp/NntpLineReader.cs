using System.Buffers;
using System.Globalization;

namespace Gleaner.Core.Nntp;

internal enum LineReadResult : byte
{
    /// <summary>A complete line was returned.</summary>
    Line,
    /// <summary>No complete line is buffered; call <see cref="NntpLineReader.FillAsync"/>.</summary>
    NeedMore,
    /// <summary>A line longer than the limit was consumed and dropped.</summary>
    TooLong,
}

/// <summary>Receives one line of a multi-line block (dot-unstuffed, without line terminator).</summary>
internal delegate void LineVisitor(ReadOnlySpan<byte> line);

/// <summary>Progress of a streamed multi-line data block (see <see cref="NntpLineReader.ReadDataBlock"/>).</summary>
internal struct DataBlockState
{
    public DataBlockState(long maxBytes) => MaxBytes = maxBytes;

    /// <summary>The previous chunk ended inside a line (no line start pending).</summary>
    public bool MidLine;

    /// <summary>Bytes written to the output so far.</summary>
    public long Written;

    public long MaxBytes;
}

/// <summary>
/// Buffered, strictly byte-oriented line reader for NNTP over any <see cref="Stream"/>.
/// The buffer is rented from <see cref="ArrayPool{T}"/> and grows for long lines. Lines are returned as slices of
/// that buffer without CRLF/LF; a slice is only valid until the next call on the reader. Bare LF line endings are
/// accepted everywhere. Multi-line blocks (RFC 3977 3.1.1) are dot-unstuffed: the line "." terminates the block and
/// one leading "." is removed from every other line that starts with a dot. Not thread-safe.
/// </summary>
internal sealed class NntpLineReader : IDisposable
{
    public const int DefaultBufferSize = 64 * 1024;

    private static ReadOnlySpan<byte> CrLf => "\r\n"u8;

    private Stream _stream;
    private byte[]? _buffer;
    private readonly int _initialSize;
    private int _start;
    private int _end;
    private int _scanned;
    private bool _discarding;

    public NntpLineReader(Stream stream, int bufferSize = DefaultBufferSize)
    {
        _stream = stream;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(bufferSize, 64));
        _initialSize = _buffer.Length;
    }

    /// <summary>Number of received bytes not consumed yet.</summary>
    public int Buffered => _end - _start;

    /// <summary>Switches to another stream (reconnect, compression layer). Buffered data is discarded.</summary>
    public void Reset(Stream stream)
    {
        _stream = stream;
        _start = _end = _scanned = 0;
        _discarding = false;
    }

    /// <summary>
    /// Reads more data from the stream into the buffer (compacting / growing it as needed).
    /// Throws <see cref="EndOfStreamException"/> when the peer closed the connection.
    /// </summary>
    public async ValueTask FillAsync(CancellationToken ct)
    {
        PrepareForRead();
        var buffer = _buffer!;
        int n = await _stream.ReadAsync(buffer.AsMemory(_end), ct).ConfigureAwait(false);
        if (n <= 0) throw new EndOfStreamException("The server closed the connection.");
        _end += n;
    }

    /// <summary>
    /// Returns the next complete line (without its CRLF/LF) when one is buffered. A line longer than
    /// <paramref name="maxLength"/> is reported once as <see cref="LineReadResult.TooLong"/> (as soon as the limit is
    /// exceeded, even before its end arrived) and the rest of it is skipped by the following calls, so a hostile peer
    /// can never make the buffer grow beyond roughly that size.
    /// </summary>
    public LineReadResult TryReadLine(int maxLength, out ReadOnlySpan<byte> line)
    {
        line = default;
        var buffer = _buffer ?? throw new ObjectDisposedException(nameof(NntpLineReader));

        if (_discarding)
        {
            // Skipping the remainder of an over-long line that was already reported.
            int lfPos = buffer.AsSpan(_start, _end - _start).IndexOf((byte)'\n');
            if (lfPos < 0)
            {
                _start = _end;
                return LineReadResult.NeedMore;
            }
            _start += lfPos + 1;
            _scanned = 0;
            _discarding = false;
        }

        var data = buffer.AsSpan(_start, _end - _start);
        int rel = data[_scanned..].IndexOf((byte)'\n');
        if (rel < 0)
        {
            if (data.Length - 1 > maxLength)
            {
                // Over-long line (even a trailing CR cannot make it fit): drop it and skip to the next LF.
                _start = _end;
                _scanned = 0;
                _discarding = true;
                return LineReadResult.TooLong;
            }
            _scanned = data.Length;
            return LineReadResult.NeedMore;
        }

        int lf = _scanned + rel;
        _scanned = 0;
        int len = lf > 0 && data[lf - 1] == (byte)'\r' ? lf - 1 : lf;
        _start += lf + 1;
        if (len > maxLength) return LineReadResult.TooLong;
        line = data[..len];
        return LineReadResult.Line;
    }

    /// <summary>
    /// Consumes the buffered lines of a multi-line block, passing each (dot-unstuffed, without terminator) to
    /// <paramref name="visitor"/>. Over-long lines are skipped and counted in <paramref name="skipped"/>.
    /// Returns true once the terminating "." line has been consumed, false when more input is needed.
    /// </summary>
    public bool ReadBlockLines(LineVisitor visitor, int maxLength, ref int skipped)
    {
        while (true)
        {
            var result = TryReadLine(maxLength, out var line);
            if (result == LineReadResult.NeedMore) return false;
            if (result == LineReadResult.TooLong)
            {
                skipped++;
                continue;
            }
            if (line.Length > 0 && line[0] == (byte)'.')
            {
                if (line.Length == 1) return true;
                line = line[1..];
            }
            visitor(line);
        }
    }

    /// <summary>
    /// Streams the buffered part of a multi-line data block into <paramref name="output"/> (null = discard):
    /// dot-unstuffed, every line terminated by CRLF (bare LF is normalized), terminator line excluded. Lines of any
    /// length are supported because partial lines are passed through immediately. Long runs of ordinary lines are
    /// copied in one piece. Returns true once the terminator has been consumed, false when more input is needed.
    /// Throws <see cref="NntpProtocolException"/> when more than <see cref="DataBlockState.MaxBytes"/> would be written.
    /// </summary>
    public bool ReadDataBlock(IBufferWriter<byte>? output, ref DataBlockState state)
    {
        var buf = _buffer ?? throw new ObjectDisposedException(nameof(NntpLineReader));
        int pos = _start;
        int end = _end;
        int runStart = pos;
        bool done = false;

        while (pos < end)
        {
            if (!state.MidLine)
            {
                if (buf[pos] == (byte)'.')
                {
                    if (end - pos < 2) break;
                    byte next = buf[pos + 1];
                    if (next == (byte)'\n' || (next == (byte)'\r' && end - pos >= 3 && buf[pos + 2] == (byte)'\n'))
                    {
                        Emit(output, buf, runStart, pos, ref state);
                        pos += next == (byte)'\n' ? 2 : 3;
                        runStart = pos;
                        done = true;
                        break;
                    }
                    if (next == (byte)'\r' && end - pos < 3) break;

                    // Dot-stuffed line: drop exactly one leading dot.
                    Emit(output, buf, runStart, pos, ref state);
                    pos++;
                    runStart = pos;
                }
                state.MidLine = true;
                if (pos == end) break;
            }

            int rel = buf.AsSpan(pos, end - pos).IndexOf((byte)'\n');
            if (rel < 0)
            {
                // Partial line: pass it through, except a trailing CR that may be the first half of CRLF.
                pos = buf[end - 1] == (byte)'\r' ? end - 1 : end;
                break;
            }

            int lf = pos + rel;
            if (rel > 0 && buf[lf - 1] == (byte)'\r')
            {
                pos = lf + 1;
            }
            else
            {
                Emit(output, buf, runStart, lf, ref state);
                EmitCrLf(output, ref state);
                pos = lf + 1;
                runStart = pos;
            }
            state.MidLine = false;
        }

        Emit(output, buf, runStart, pos, ref state);
        _start = pos;
        _scanned = 0;
        return done;
    }

    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = null;
        _start = _end = _scanned = 0;
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
    }

    private static void Emit(IBufferWriter<byte>? output, byte[] buf, int from, int to, ref DataBlockState state)
    {
        int count = to - from;
        if (count <= 0) return;
        state.Written += count;
        if (state.Written > state.MaxBytes)
        {
            throw new NntpProtocolException(string.Create(CultureInfo.InvariantCulture,
                $"The server response exceeds the limit of {state.MaxBytes:N0} bytes."));
        }
        output?.Write(new ReadOnlySpan<byte>(buf, from, count));
    }

    private static void EmitCrLf(IBufferWriter<byte>? output, ref DataBlockState state)
    {
        state.Written += 2;
        if (state.Written > state.MaxBytes)
        {
            throw new NntpProtocolException(string.Create(CultureInfo.InvariantCulture,
                $"The server response exceeds the limit of {state.MaxBytes:N0} bytes."));
        }
        output?.Write(CrLf);
    }

    private void PrepareForRead()
    {
        var buffer = _buffer ?? throw new ObjectDisposedException(nameof(NntpLineReader));
        int count = _end - _start;

        if (buffer.Length > _initialSize && count <= _initialSize / 2)
        {
            // A long line made the buffer grow; go back to the normal size.
            var small = ArrayPool<byte>.Shared.Rent(_initialSize);
            buffer.AsSpan(_start, count).CopyTo(small);
            ArrayPool<byte>.Shared.Return(buffer);
            _buffer = small;
            _start = 0;
            _end = count;
            return;
        }

        if (_start > 0)
        {
            if (count > 0) Buffer.BlockCopy(buffer, _start, buffer, 0, count);
            _start = 0;
            _end = count;
        }

        if (_end == buffer.Length)
        {
            int newSize = buffer.Length >= Array.MaxLength / 2 ? Array.MaxLength : buffer.Length * 2;
            if (newSize <= buffer.Length) throw new NntpProtocolException("Server line too long.");
            var bigger = ArrayPool<byte>.Shared.Rent(newSize);
            Buffer.BlockCopy(buffer, 0, bigger, 0, _end);
            ArrayPool<byte>.Shared.Return(buffer);
            _buffer = bigger;
        }
    }
}
