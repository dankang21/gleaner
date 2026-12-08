using System.Buffers;

namespace Gleaner.Core.Nzb;

/// <summary>Read-only stream that first replays bytes already read from <c>inner</c> (format sniffing), then continues
/// with <c>inner</c>. Counts the bytes it returns (<see cref="BytesRead"/>). Does not own <c>inner</c>.</summary>
internal sealed class PrefixedReadStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _prefix;
    private int _prefixPos;
    private readonly int _prefixLength;

    public PrefixedReadStream(byte[] prefix, int prefixLength, Stream inner)
    {
        _prefix = prefix;
        _prefixLength = prefixLength;
        _inner = inner;
    }

    /// <summary>Bytes returned so far (prefix included).</summary>
    public long BytesRead { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        int n;
        if (_prefixPos < _prefixLength)
        {
            n = Math.Min(buffer.Length, _prefixLength - _prefixPos);
            _prefix.AsSpan(_prefixPos, n).CopyTo(buffer);
            _prefixPos += n;
        }
        else
        {
            n = _inner.Read(buffer);
        }
        if (n > 0) BytesRead += n;
        return n;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// The XML input of the NZB reader. Shields XmlReader from hostile input before it parses anything:
/// <list type="bullet">
/// <item>a size limit (huge files, gzip bombs) and, for gzip input, a limit on the expansion ratio once the output
/// is larger than <see cref="NzbReaderLimits.CompressionCheckBytes"/>;</item>
/// <item>a token limit (<see cref="XmlTokenGuard"/>): XmlReader keeps a whole start tag, CDATA section or text value in
/// memory, so none may be longer than <see cref="NzbReaderLimits.MaxTokenChars"/> code units;</item>
/// <item>for byte-oriented encodings (UTF-8, Latin-1, windows-125x, ...): C0 control bytes that XML 1.0 forbids
/// (everything below 0x20 except TAB, LF, CR) become spaces, so sloppy generators that copy raw header junk into
/// subjects still load.</item>
/// </list>
/// UTF-16/UTF-32 input (detected from the BOM or the zero bytes of the first character) is passed through untouched;
/// the token limit then counts 2- or 4-byte code units. Does not own <c>inner</c>.
/// </summary>
internal sealed class NzbXmlInputStream : Stream
{
    private readonly Stream _inner;
    private readonly long _maxBytes;
    private readonly PrefixedReadStream? _compressedSource;
    private readonly long _compressionCheckBytes;
    private readonly int _maxCompressionRatio;
    private readonly XmlTokenGuard _guard;
    private long _total;

    // Code units: 0 = not sniffed yet, 1 = byte-oriented encoding, 2 = UTF-16, 4 = UTF-32.
    private int _unitSize;
    private bool _bigEndian;
    private int _unitFill;
    private uint _unit;

    public NzbXmlInputStream(Stream inner, long maxBytes)
        : this(inner, NzbReaderLimits.Default with { MaxDocumentBytes = maxBytes }, compressedSource: null)
    {
    }

    /// <param name="inner">The (decompressed) document bytes.</param>
    /// <param name="limits">Size, token and compression limits.</param>
    /// <param name="compressedSource">For gzip input: the compressed source, whose <see cref="PrefixedReadStream.BytesRead"/>
    /// gives the expansion ratio; null for plain input.</param>
    public NzbXmlInputStream(Stream inner, NzbReaderLimits limits, PrefixedReadStream? compressedSource)
    {
        _inner = inner;
        _maxBytes = limits.MaxDocumentBytes;
        _compressedSource = compressedSource;
        _compressionCheckBytes = limits.CompressionCheckBytes;
        _maxCompressionRatio = Math.Max(1, limits.MaxCompressionRatio);
        _guard = new XmlTokenGuard(limits.MaxTokenChars);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>
    /// Code unit size found by the first read: 1 for byte-oriented encodings (UTF-8, legacy code pages), 2 for UTF-16,
    /// 4 for UTF-32; 0 before anything was read.
    /// </summary>
    internal int UnitSize => _unitSize;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = _inner.Read(buffer);
        if (n <= 0) return 0;
        if (_unitSize == 0)
        {
            // The encoding sniff needs four bytes; a short first read (e.g. from a decompressor) must not decide it.
            while (n < 4 && n < buffer.Length)
            {
                int more = _inner.Read(buffer[n..]);
                if (more <= 0) break;
                n += more;
            }
            (_unitSize, _bigEndian) = SniffCodeUnits(buffer[..n]);
        }

        _total += n;
        if (_total > _maxBytes)
            throw new InvalidDataException($"The NZB document is larger than {_maxBytes / (1024 * 1024)} MB.");
        if (_compressedSource is not null && _total > _compressionCheckBytes
            && _total / _maxCompressionRatio > _compressedSource.BytesRead)
        {
            throw new InvalidDataException(
                $"The compressed NZB expands more than {_maxCompressionRatio}:1; that is not a normal NZB file.");
        }

        var data = buffer[..n];
        if (_unitSize == 1)
        {
            ReplaceControlBytes(data);
            _guard.Feed(data);
        }
        else
        {
            FeedWideUnits(data);
        }
        return n;
    }

    /// <summary>Code unit size and byte order from the first bytes: a BOM, or the zero bytes of a BOM-less '&lt;'.</summary>
    internal static (int UnitSize, bool BigEndian) SniffCodeUnits(ReadOnlySpan<byte> start)
    {
        if (start.Length < 2) return (1, false);
        byte b0 = start[0], b1 = start[1];
        bool zeroPair = start.Length >= 4 && start[2] == 0 && start[3] == 0;
        if (b0 == 0xFF && b1 == 0xFE) return zeroPair ? (4, false) : (2, false);   // UTF-32 LE / UTF-16 LE BOM
        if (b0 == 0xFE && b1 == 0xFF) return (2, true);                             // UTF-16 BE BOM
        if (b0 == 0 && b1 == 0) return (4, true);                                   // UTF-32 BE (BOM or '<')
        if (b0 == 0) return (2, true);                                              // UTF-16 BE '<'
        if (b1 == 0) return zeroPair ? (4, false) : (2, false);                     // UTF-32 LE / UTF-16 LE '<'
        return (1, false);
    }

    private void FeedWideUnits(ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            _unit = _bigEndian ? (_unit << 8) | b : _unit | ((uint)b << (8 * _unitFill));
            if (++_unitFill == _unitSize)
            {
                _guard.Step(_unit);
                _unit = 0;
                _unitFill = 0;
            }
        }
    }

    private static void ReplaceControlBytes(Span<byte> data)
    {
        int i;
        while ((i = data.IndexOfAny(ForbiddenBytes)) >= 0)
        {
            data[i] = 0x20;
            data = data[(i + 1)..];
        }
    }

    private static readonly SearchValues<byte> ForbiddenBytes = SearchValues.Create(
        [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x0B, 0x0C, 0x0E, 0x0F,
         0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F]);

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
