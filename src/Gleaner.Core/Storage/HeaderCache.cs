using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.Storage;

/// <summary>
/// On-disk overview cache, one file per (server, group) — see <see cref="AppPaths.GetHeaderFile"/>.
/// Format (little-endian): "GLHC" + int32 version (1), then a sequence of independently compressed blocks; every
/// <see cref="Append"/> writes one block (very large lists are split into blocks of at most 50,000 records):
/// [uint32 magic 0x47484231][int32 compressedLength][int32 recordCount][uint32 CRC-32 of the compressed bytes]
/// [ZLib (CompressionLevel.Fastest) compressed records].
/// Record: zigzag varint (Number - previous Number), then Subject, From, MessageId as varint byte length + UTF-8
/// (each cut to 16,384 UTF-16 chars), zigzag varint (DateUtc seconds - previous seconds), varint sub-second ticks,
/// zigzag varint Bytes, zigzag varint Lines ("previous" starts at 0 in every block). Dates come back with Kind Utc.
/// Damage: a block counts only when its header is plausible and its payload CRC matches. After a damaged block (bit rot
/// in its header or payload) the reader resynchronizes on the next block magic whose block verifies, so damage costs only
/// the damaged block and never hides the intact blocks after it. Load delivers whole, verified blocks only. A torn or
/// garbage tail (crash while writing) is ignored on load and cut off by the next append, which always continues after the
/// last intact block of the file and never cuts an intact block.
/// Designed for millions of headers: streaming load, pooled buffers, compression outside the file lock.
/// Thread-safe per file (appends from parallel header workers are serialized), also across HeaderCache instances.
/// </summary>
public sealed class HeaderCache
{
    internal const int FormatVersion = 1;
    internal const int FileHeaderSize = 8;
    internal const uint BlockMagic = 0x47484231;
    internal const int BlockHeaderSize = 16;
    internal const int MaxRecordsPerBlock = 50_000;
    internal const int MaxStringLength = 16 * 1024;

    /// <summary>A block is closed once its uncompressed records exceed this size.</summary>
    private const int TargetRawBlockBytes = 16 << 20;

    /// <summary>Sanity limit for compressed and uncompressed block sizes on load (larger means corruption).</summary>
    private const int MaxReadBlockBytes = 64 << 20;

    /// <summary>Worst case for one encoded record: 3 strings (length varint + 3 UTF-8 bytes per char) and 6 varints.</summary>
    private const int MaxRecordBytes = (3 * (5 + (3 * MaxStringLength))) + (6 * 10);

    private const int StagingBytes = 256 * 1024;

    private static readonly ConcurrentDictionary<string, FileState> Files = new(StringComparer.OrdinalIgnoreCase);

    private readonly AppPaths _paths;

    public HeaderCache(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    private static ReadOnlySpan<byte> FileMagic => "GLHC"u8;

    /// <summary><see cref="BlockMagic"/> as it appears in the file (little-endian).</summary>
    private static ReadOnlySpan<byte> BlockMagicBytes => [0x31, 0x42, 0x48, 0x47];

    /// <summary>
    /// Appends <paramref name="headers"/> (null entries are ignored) and flushes them to disk. A torn or garbage tail left
    /// by an earlier crash is cut off first (intact blocks are never cut); a file that is not a header cache is replaced.
    /// Compression runs before the file lock is taken, so parallel workers only serialize on the write. Throws
    /// IOException/UnauthorizedAccessException when the file cannot be written; no partial block is left behind then.
    /// </summary>
    public void Append(Guid serverId, string group, IReadOnlyList<ArticleHeader> headers)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(headers);
        if (headers.Count == 0) return;

        string path = _paths.GetHeaderFile(serverId, group);
        using var encoded = new PooledBufferStream(64 * 1024);
        if (EncodeBlocks(headers, encoded) == 0) return;

        var state = GetState(path);
        lock (state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var fs = StorageFile.Retry(() =>
                new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0));

            long length = fs.Length;
            long end = state.Length == length ? state.AppendPosition : -1;
            state.Forget();
            if (end < 0) end = FindAppendPosition(fs.SafeFileHandle, length);
            if (end < FileHeaderSize)
            {
                fs.SetLength(0);
                fs.Position = 0;
                WriteFileHeader(fs);
                end = FileHeaderSize;
            }

            try
            {
                if (fs.Length != end) fs.SetLength(end);
                fs.Position = end;
                fs.Write(encoded.WrittenSpan);
                fs.Flush(flushToDisk: true);
            }
            catch
            {
                try
                {
                    fs.SetLength(end);
                }
                catch (IOException)
                {
                    // The next append finds and cuts the torn tail anyway.
                }
                throw;
            }
            long newLength = end + encoded.Length;
            state.Remember(newLength, newLength);
        }
    }

    /// <summary>
    /// Streams every cached header to <paramref name="onHeader"/>; returns the count. Missing file → 0. Damaged blocks
    /// are skipped (the blocks after them are still read), a torn tail is ignored. The file is locked meanwhile, so
    /// <paramref name="onHeader"/> must not wait for other operations on the same group. Throws
    /// OperationCanceledException when cancelled, IOException when the file exists but cannot be read.
    /// </summary>
    public int Load(Guid serverId, string group, Action<ArticleHeader> onHeader, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(onHeader);
        ct.ThrowIfCancellationRequested();

        string path = _paths.GetHeaderFile(serverId, group);
        var state = GetState(path);
        lock (state)
        {
            // Only a complete pass may steer the next append; an exception (callback, cancellation) leaves it unknown.
            state.Forget();
            using var file = StorageFile.TryOpenReadHandle(path);
            if (file is null) return 0;

            long length = RandomAccess.GetLength(file);
            using var scanner = new BlockScanner(file, length);
            if (!scanner.HasFileHeader())
            {
                state.Remember(length, 0);
                return 0;
            }

            using var decoder = new BlockDecoder();
            long position = FileHeaderSize, end = FileHeaderSize;
            int count = 0;
            while (scanner.TryReadNext(ref position, ct, out int recordCount))
            {
                end = position;
                count += decoder.Decode(scanner.PayloadBuffer, scanner.PayloadLength, recordCount, onHeader, ct);
            }
            state.Remember(length, end);
            return count;
        }
    }

    /// <summary>Atomically replaces the cache with <paramref name="headers"/> (used for expiry/purge).</summary>
    public void Rewrite(Guid serverId, string group, IEnumerable<ArticleHeader> headers)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(headers);

        string path = _paths.GetHeaderFile(serverId, group);
        var state = GetState(path);
        lock (state)
        {
            state.Forget();
            long length = 0;
            StorageFile.WriteAtomic(path, fs =>
            {
                WriteFileHeader(fs);
                EncodeBlocks(headers, fs);
                length = fs.Position;
            });
            state.Remember(length, length);
        }
    }

    public void Delete(Guid serverId, string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        string path = _paths.GetHeaderFile(serverId, group);
        var state = GetState(path);
        lock (state)
        {
            state.Forget();
            StorageFile.Delete(path);
            StorageFile.TryDelete(path + ".tmp");
        }
    }

    /// <summary>File size in bytes (0 when missing).</summary>
    public long GetSize(Guid serverId, string group)
    {
        ArgumentNullException.ThrowIfNull(group);
        try
        {
            var info = new FileInfo(_paths.GetHeaderFile(serverId, group));
            return info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static FileState GetState(string path) => Files.GetOrAdd(path, static _ => new FileState());

    private static void WriteFileHeader(Stream stream)
    {
        Span<byte> header = stackalloc byte[FileHeaderSize];
        FileMagic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], FormatVersion);
        stream.Write(header);
    }

    private static bool IsFileHeader(ReadOnlySpan<byte> header) =>
        header.Length >= FileHeaderSize
        && header[..4].SequenceEqual(FileMagic)
        && BinaryPrimitives.ReadInt32LittleEndian(header[4..]) == FormatVersion;

    private static bool TryParseBlockHeader(ReadOnlySpan<byte> header, long available, out int compressedLength,
        out int recordCount, out uint crc)
    {
        compressedLength = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        recordCount = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        crc = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        return BinaryPrimitives.ReadUInt32LittleEndian(header) == BlockMagic
            && compressedLength > 0
            && compressedLength <= MaxReadBlockBytes
            && compressedLength <= available
            && recordCount >= 0;
    }

    /// <summary>RFC 1950 header: deflate, window up to 32 KB, no preset dictionary, valid check bits.</summary>
    private static bool IsZlibHeader(ReadOnlySpan<byte> header) =>
        (header[0] & 0x0F) == 8 && header[0] >> 4 <= 7 && (header[1] & 0x20) == 0 && ((header[0] << 8) | header[1]) % 31 == 0;

    private static int EncodeBlocks(IEnumerable<ArticleHeader> headers, Stream output)
    {
        using var encoder = new BlockEncoder();
        using var source = headers.GetEnumerator();
        bool pending = source.MoveNext();
        int total = 0;
        while (pending) total += encoder.WriteBlock(source, ref pending, output);
        return total;
    }

    /// <summary>
    /// Where the next block goes: the end of the file when it ends with an intact block (cheap: block headers plus the last
    /// payload), otherwise the end of the last intact block anywhere in the file (full scan, only needed after damage).
    /// 0 when the file is not a header cache at all.
    /// </summary>
    private static long FindAppendPosition(SafeFileHandle file, long length)
    {
        using var scanner = new BlockScanner(file, length);
        if (!scanner.HasFileHeader()) return 0;
        if (scanner.EndsWithIntactBlock()) return length;

        long position = FileHeaderSize, end = FileHeaderSize;
        while (scanner.TryReadNext(ref position, CancellationToken.None, out _)) end = position;
        return end;
    }

    /// <summary>
    /// What the last operation in this process learned about the file: while it is still <see cref="Length"/> bytes long,
    /// the next block goes to <see cref="AppendPosition"/> (0: not a header cache, replace it; below Length: cut the torn
    /// tail first). Spares appends from scanning the file again.
    /// </summary>
    private sealed class FileState
    {
        public long Length = -1;
        public long AppendPosition;

        public void Remember(long length, long appendPosition)
        {
            Length = length;
            AppendPosition = appendPosition;
        }

        public void Forget() => Length = -1;
    }

    /// <summary>
    /// Positional block reader for one cache file. A block is intact when its header is plausible and the CRC-32 of its
    /// payload matches. <see cref="TryReadNext"/> resynchronizes after damage by searching for the next block magic whose
    /// block is intact, so one damaged block never hides the intact blocks after it.
    /// </summary>
    private sealed class BlockScanner : IDisposable
    {
        private const int ScanChunkBytes = 64 * 1024;

        private readonly SafeFileHandle _file;
        private readonly long _length;
        private byte[] _payload = ArrayPool<byte>.Shared.Rent(1 << 20);
        private byte[]? _scan;
        private long _scanStart;
        private int _scanCount;

        public BlockScanner(SafeFileHandle file, long length)
        {
            _file = file;
            _length = length;
        }

        /// <summary>Compressed records of the block found by the last successful <see cref="TryReadNext"/>.</summary>
        public byte[] PayloadBuffer => _payload;

        public int PayloadLength { get; private set; }

        public bool HasFileHeader()
        {
            Span<byte> header = stackalloc byte[FileHeaderSize];
            return _length >= FileHeaderSize && ReadAt(0, header) == FileHeaderSize && IsFileHeader(header);
        }

        /// <summary>
        /// True when the block headers chain exactly to the end of the file and the last block is intact — the normal
        /// state of a file written by this class. Reads only the block headers and the last payload.
        /// </summary>
        public bool EndsWithIntactBlock()
        {
            Span<byte> header = stackalloc byte[BlockHeaderSize];
            long position = FileHeaderSize, last = -1;
            while (_length - position >= BlockHeaderSize)
            {
                if (ReadAt(position, header) < BlockHeaderSize
                    || !TryParseBlockHeader(header, _length - position - BlockHeaderSize, out int compressedLength, out _, out _))
                {
                    return false;
                }
                last = position;
                position += BlockHeaderSize + compressedLength;
            }
            return position == _length && (last < 0 || TryReadBlock(last, resync: false, out _));
        }

        /// <summary>
        /// Reads the block at <paramref name="position"/> or, when that one is damaged, the next intact block after it.
        /// On success <paramref name="position"/> is the end of that block and <see cref="PayloadBuffer"/> holds its payload;
        /// false when no intact block follows (the rest is a torn or garbage tail).
        /// </summary>
        public bool TryReadNext(ref long position, CancellationToken ct, out int recordCount)
        {
            ct.ThrowIfCancellationRequested();
            long start = position;
            if (!TryReadBlock(start, resync: false, out recordCount))
            {
                start++;
                while (true)
                {
                    if (!TryFindMagic(ref start, ct))
                    {
                        position = _length;
                        recordCount = 0;
                        return false;
                    }
                    if (TryReadBlock(start, resync: true, out recordCount)) break;
                    start++;
                }
            }
            position = start + BlockHeaderSize + PayloadLength;
            return true;
        }

        /// <summary>
        /// Reads and verifies the block at <paramref name="offset"/>. Candidates found by resynchronizing must also look
        /// like blocks this class writes (1..50,000 records, zlib payload) before their payload is read and checksummed.
        /// </summary>
        private bool TryReadBlock(long offset, bool resync, out int recordCount)
        {
            Span<byte> header = stackalloc byte[BlockHeaderSize + 2];
            int headerBytes = resync ? BlockHeaderSize + 2 : BlockHeaderSize;
            if (_length - offset < headerBytes || ReadAt(offset, header[..headerBytes]) < headerBytes
                || !TryParseBlockHeader(header, _length - offset - BlockHeaderSize, out int compressedLength, out recordCount,
                    out uint crc))
            {
                recordCount = 0;
                return false;
            }
            if (resync && (recordCount is < 1 or > MaxRecordsPerBlock || compressedLength < 2 || !IsZlibHeader(header[BlockHeaderSize..])))
            {
                recordCount = 0;
                return false;
            }

            if (_payload.Length < compressedLength)
            {
                ArrayPool<byte>.Shared.Return(_payload);
                PayloadLength = 0;
                _payload = ArrayPool<byte>.Shared.Rent(compressedLength);
            }
            var payload = _payload.AsSpan(0, compressedLength);
            if (ReadAt(offset + BlockHeaderSize, payload) < compressedLength || Crc32.Compute(payload) != crc)
            {
                recordCount = 0;
                return false;
            }
            PayloadLength = compressedLength;
            return true;
        }

        /// <summary>
        /// Moves <paramref name="offset"/> to the next occurrence of the block magic that leaves room for a block; false when
        /// there is none. Reads the file in chunks (a chunk is reused while the search stays inside it).
        /// </summary>
        private bool TryFindMagic(ref long offset, CancellationToken ct)
        {
            ReadOnlySpan<byte> magic = BlockMagicBytes;
            _scan ??= ArrayPool<byte>.Shared.Rent(ScanChunkBytes);
            while (_length - offset > BlockHeaderSize)
            {
                if (offset < _scanStart || offset + magic.Length > _scanStart + _scanCount)
                {
                    ct.ThrowIfCancellationRequested();
                    _scanStart = offset;
                    _scanCount = ReadAt(offset, _scan.AsSpan(0, (int)Math.Min(_scan.Length, _length - offset)));
                    if (_scanCount < magic.Length) return false;
                }
                int skip = (int)(offset - _scanStart);
                int index = _scan.AsSpan(skip, _scanCount - skip).IndexOf(magic);
                if (index >= 0)
                {
                    offset += index;
                    return true;
                }
                // Continue after this chunk; the overlap finds a magic that straddles the boundary.
                offset = _scanStart + _scanCount - (magic.Length - 1);
            }
            return false;
        }

        /// <summary>Reads up to <paramref name="buffer"/>.Length bytes at <paramref name="offset"/>; fewer only at the end of the file.</summary>
        private int ReadAt(long offset, Span<byte> buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int n = RandomAccess.Read(_file, buffer[total..], offset + total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        public void Dispose()
        {
            if (_payload.Length > 0) ArrayPool<byte>.Shared.Return(_payload);
            if (_scan is not null) ArrayPool<byte>.Shared.Return(_scan);
            _payload = [];
            _scan = null;
            PayloadLength = 0;
        }
    }

    /// <summary>Encodes records into compressed blocks; buffers are reused for every block of one operation.</summary>
    private sealed class BlockEncoder : IDisposable
    {
        private readonly byte[] _staging = ArrayPool<byte>.Shared.Rent(StagingBytes);
        private readonly PooledBufferStream _payload = new(256 * 1024);

        /// <summary>
        /// Encodes records from <paramref name="source"/> (positioned on a pending record) into one block appended to
        /// <paramref name="output"/>. Returns the number of records written (0 when only null entries remained).
        /// </summary>
        public int WriteBlock(IEnumerator<ArticleHeader> source, ref bool pending, Stream output)
        {
            _payload.Reset();
            int records = 0;
            long raw = 0;
            long previousNumber = 0, previousSeconds = 0;
            using (var zlib = new ZLibStream(_payload, CompressionLevel.Fastest, leaveOpen: true))
            {
                int used = 0;
                while (pending && records < MaxRecordsPerBlock && raw + used < TargetRawBlockBytes)
                {
                    var article = source.Current;
                    pending = source.MoveNext();
                    if (article is null) continue;
                    if (_staging.Length - used < MaxRecordBytes)
                    {
                        zlib.Write(_staging, 0, used);
                        raw += used;
                        used = 0;
                    }
                    used += RecordCodec.Encode(article, _staging.AsSpan(used), ref previousNumber, ref previousSeconds);
                    records++;
                }
                if (used > 0) zlib.Write(_staging, 0, used);
            }
            if (records == 0) return 0;

            ReadOnlySpan<byte> payload = _payload.WrittenSpan;
            Span<byte> header = stackalloc byte[BlockHeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(header, BlockMagic);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], records);
            BinaryPrimitives.WriteUInt32LittleEndian(header[12..], Crc32.Compute(payload));
            output.Write(header);
            output.Write(payload);
            return records;
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(_staging);
            _payload.Dispose();
        }
    }

    /// <summary>Inflates, validates and decodes the payloads of intact blocks with reused buffers.</summary>
    private sealed class BlockDecoder : IDisposable
    {
        private readonly Utf8StringCache _posters = new();
        private byte[] _raw = ArrayPool<byte>.Shared.Rent(4 << 20);

        /// <summary>Delivers the records of one block; 0 when its content is invalid (the block is skipped as a whole).</summary>
        public int Decode(byte[] payload, int payloadLength, int recordCount, Action<ArticleHeader> onHeader, CancellationToken ct)
        {
            int rawLength = Inflate(payload, payloadLength);
            if (rawLength < 0 || !RecordCodec.Validate(_raw.AsSpan(0, rawLength), recordCount)) return 0;
            return RecordCodec.Decode(_raw.AsSpan(0, rawLength), recordCount, onHeader, _posters, ct);
        }

        /// <summary>Decompresses a payload into <see cref="_raw"/>; -1 when corrupt or implausibly large.</summary>
        private int Inflate(byte[] payload, int payloadLength)
        {
            try
            {
                using var input = new MemoryStream(payload, 0, payloadLength, writable: false);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                int total = 0;
                while (true)
                {
                    if (total == _raw.Length)
                    {
                        if (_raw.Length >= MaxReadBlockBytes) return -1;
                        byte[] bigger = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)_raw.Length * 2, MaxReadBlockBytes));
                        _raw.AsSpan(0, total).CopyTo(bigger);
                        ArrayPool<byte>.Shared.Return(_raw);
                        _raw = bigger;
                    }
                    int n = zlib.Read(_raw, total, _raw.Length - total);
                    if (n == 0) return total;
                    total += n;
                }
            }
            catch (InvalidDataException)
            {
                return -1;
            }
        }

        public void Dispose()
        {
            if (_raw.Length > 0) ArrayPool<byte>.Shared.Return(_raw);
            _raw = [];
        }
    }

    private static class RecordCodec
    {
        private const long MaxSeconds = 315_537_897_599; // DateTime.MaxValue.Ticks / TimeSpan.TicksPerSecond

        /// <summary>Encodes one record; <paramref name="destination"/> must have room for <see cref="MaxRecordBytes"/>.</summary>
        public static int Encode(ArticleHeader header, Span<byte> destination, ref long previousNumber, ref long previousSeconds)
        {
            int pos = 0;
            Varint.Write(destination, ref pos, Varint.ZigZag(unchecked(header.Number - previousNumber)));
            previousNumber = header.Number;
            WriteString(destination, ref pos, header.Subject);
            WriteString(destination, ref pos, header.From);
            WriteString(destination, ref pos, header.MessageId);
            long ticks = header.DateUtc.Ticks;
            long seconds = ticks / TimeSpan.TicksPerSecond;
            Varint.Write(destination, ref pos, Varint.ZigZag(seconds - previousSeconds));
            previousSeconds = seconds;
            Varint.Write(destination, ref pos, (ulong)(ticks - (seconds * TimeSpan.TicksPerSecond)));
            Varint.Write(destination, ref pos, Varint.ZigZag32(header.Bytes));
            Varint.Write(destination, ref pos, Varint.ZigZag32(header.Lines));
            return pos;
        }

        private static void WriteString(Span<byte> destination, ref int pos, string? value)
        {
            ReadOnlySpan<char> chars = value;
            if (chars.Length > MaxStringLength)
            {
                int cut = MaxStringLength;
                if (char.IsHighSurrogate(chars[cut - 1])) cut--;
                chars = chars[..cut];
            }
            Varint.Write(destination, ref pos, (uint)Encoding.UTF8.GetByteCount(chars));
            pos += Encoding.UTF8.GetBytes(chars, destination[pos..]);
        }

        /// <summary>Checks that exactly <paramref name="recordCount"/> well-formed records fill <paramref name="data"/>.</summary>
        public static bool Validate(ReadOnlySpan<byte> data, int recordCount)
        {
            int pos = 0;
            long seconds = 0;
            for (int i = 0; i < recordCount; i++)
            {
                if (!Varint.TryRead(data, ref pos, out _)) return false;
                for (int s = 0; s < 3; s++)
                {
                    if (!Varint.TryRead(data, ref pos, out ulong length) || length > (ulong)(data.Length - pos)) return false;
                    pos += (int)length;
                }
                if (!Varint.TryRead(data, ref pos, out ulong delta)) return false;
                seconds = unchecked(seconds + Varint.UnZigZag(delta));
                if ((ulong)seconds > MaxSeconds) return false;
                if (!Varint.TryRead(data, ref pos, out ulong subTicks) || subTicks >= TimeSpan.TicksPerSecond) return false;
                if (!Varint.TryRead(data, ref pos, out ulong bytes) || bytes > uint.MaxValue) return false;
                if (!Varint.TryRead(data, ref pos, out ulong lines) || lines > uint.MaxValue) return false;
            }
            return pos == data.Length;
        }

        /// <summary>Decodes records that passed <see cref="Validate"/>.</summary>
        public static int Decode(ReadOnlySpan<byte> data, int recordCount, Action<ArticleHeader> onHeader,
            Utf8StringCache posters, CancellationToken ct)
        {
            int pos = 0;
            long number = 0, seconds = 0;
            for (int i = 0; i < recordCount; i++)
            {
                if ((i & 0xFFF) == 0xFFF) ct.ThrowIfCancellationRequested();
                number = unchecked(number + Varint.UnZigZag(Varint.Read(data, ref pos)));
                string subject = Encoding.UTF8.GetString(ReadBytes(data, ref pos));
                string from = posters.Get(ReadBytes(data, ref pos));
                string messageId = Encoding.UTF8.GetString(ReadBytes(data, ref pos));
                seconds += Varint.UnZigZag(Varint.Read(data, ref pos));
                long subTicks = (long)Varint.Read(data, ref pos);
                int bytes = Varint.UnZigZag32((uint)Varint.Read(data, ref pos));
                int lines = Varint.UnZigZag32((uint)Varint.Read(data, ref pos));
                onHeader(new ArticleHeader
                {
                    Number = number,
                    Subject = subject,
                    From = from,
                    MessageId = messageId,
                    DateUtc = new DateTime((seconds * TimeSpan.TicksPerSecond) + subTicks, DateTimeKind.Utc),
                    Bytes = bytes,
                    Lines = lines,
                });
            }
            return recordCount;
        }

        private static ReadOnlySpan<byte> ReadBytes(ReadOnlySpan<byte> data, ref int pos)
        {
            int length = (int)Varint.Read(data, ref pos);
            var bytes = data.Slice(pos, length);
            pos += length;
            return bytes;
        }
    }

    /// <summary>LEB128 varints and zigzag mapping of signed values.</summary>
    private static class Varint
    {
        public static void Write(Span<byte> destination, ref int pos, ulong value)
        {
            while (value >= 0x80)
            {
                destination[pos++] = (byte)(value | 0x80);
                value >>= 7;
            }
            destination[pos++] = (byte)value;
        }

        public static bool TryRead(ReadOnlySpan<byte> source, ref int pos, out ulong value)
        {
            ulong result = 0;
            for (int shift = 0; shift < 64 && (uint)pos < (uint)source.Length; shift += 7)
            {
                byte b = source[pos++];
                if (shift == 63 && b > 1) break;
                result |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                {
                    value = result;
                    return true;
                }
            }
            value = 0;
            return false;
        }

        public static ulong Read(ReadOnlySpan<byte> source, ref int pos)
        {
            TryRead(source, ref pos, out ulong value);
            return value;
        }

        public static ulong ZigZag(long value) => unchecked((ulong)((value << 1) ^ (value >> 63)));
        public static long UnZigZag(ulong value) => unchecked((long)(value >> 1) ^ -(long)(value & 1));
        public static uint ZigZag32(int value) => unchecked((uint)((value << 1) ^ (value >> 31)));
        public static int UnZigZag32(uint value) => unchecked((int)(value >> 1) ^ -(int)(value & 1));
    }

    /// <summary>
    /// Re-uses string instances for repeated short UTF-8 values. Posters repeat constantly, so with millions of headers
    /// this saves a lot of memory for whoever keeps the strings.
    /// </summary>
    private sealed class Utf8StringCache
    {
        private const int Slots = 1024;
        private const int MaxCachedBytes = 256;
        private readonly byte[]?[] _keys = new byte[]?[Slots];
        private readonly string?[] _values = new string?[Slots];

        public string Get(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty) return "";
            if (utf8.Length > MaxCachedBytes) return Encoding.UTF8.GetString(utf8);

            uint hash = 2166136261;
            foreach (byte b in utf8) hash = (hash ^ b) * 16777619;
            int slot = (int)((hash ^ (hash >> 16)) & (Slots - 1));

            byte[]? key = _keys[slot];
            if (key is not null && utf8.SequenceEqual(key)) return _values[slot]!;

            string value = Encoding.UTF8.GetString(utf8);
            if (key is null || key.Length != utf8.Length) _keys[slot] = key = new byte[utf8.Length];
            utf8.CopyTo(key);
            _values[slot] = value;
            return value;
        }
    }
}
