using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Gleaner.Core.Common;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.PostProcess;

/// <summary>A 16-byte PAR2 identifier (recovery set id, file id, MD5) usable as a dictionary key.</summary>
internal readonly record struct Id16(ulong Lo, ulong Hi) : IComparable<Id16>
{
    public static Id16 Read(ReadOnlySpan<byte> bytes) =>
        new(BinaryPrimitives.ReadUInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8)));

    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(destination, Lo);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8), Hi);
    }

    public byte[] ToArray()
    {
        var bytes = new byte[16];
        Write(bytes);
        return bytes;
    }

    /// <summary>PAR2 sorts ids as 128-bit little-endian unsigned integers (par2cmdline compares byte 15 first).</summary>
    public int CompareTo(Id16 other) => Hi != other.Hi ? Hi.CompareTo(other.Hi) : Lo.CompareTo(other.Lo);
}

/// <summary>PAR 2.0 packet layout constants and helpers shared by reader, verifier, repairer and creator.</summary>
internal static class Par2Format
{
    public const int HeaderSize = 64;

    /// <summary>Largest slice size accepted (bounds memory and the work a hostile set can cause).</summary>
    public const long MaxSliceSize = 1L << 30;

    /// <summary>par2cmdline's limits: 32768 file ids in a Main packet, 100000-byte names.</summary>
    public const int MaxMainFiles = 32768;
    public const int MaxNameBytes = 100_000;

    public static ReadOnlySpan<byte> Magic => "PAR2\0PKT"u8;
    public static ReadOnlySpan<byte> TypeMain => "PAR 2.0\0Main\0\0\0\0"u8;
    public static ReadOnlySpan<byte> TypeFileDesc => "PAR 2.0\0FileDesc"u8;
    public static ReadOnlySpan<byte> TypeIfsc => "PAR 2.0\0IFSC\0\0\0\0"u8;
    public static ReadOnlySpan<byte> TypeRecovery => "PAR 2.0\0RecvSlic"u8;
    public static ReadOnlySpan<byte> TypeCreator => "PAR 2.0\0Creator\0"u8;

    /// <summary>Optional Unicode Filename packet (spec appendix A): file id + UTF-16LE name; overrides the FileDesc name.</summary>
    public static ReadOnlySpan<byte> TypeUnicodeName => "PAR 2.0\0UniFileN"u8;

    public static bool IsPar2FileName(string path) => path.EndsWith(".par2", StringComparison.OrdinalIgnoreCase);

    /// <summary>Builds a complete packet: header (magic, length, MD5 of set id..end, set id, type) + body.</summary>
    public static byte[] BuildPacket(Id16 setId, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        if ((body.Length & 3) != 0) throw new ArgumentException("Packet body length must be a multiple of 4.", nameof(body));
        var packet = new byte[HeaderSize + body.Length];
        Magic.CopyTo(packet);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), (ulong)packet.Length);
        setId.Write(packet.AsSpan(32));
        type.CopyTo(packet.AsSpan(48));
        body.CopyTo(packet.AsSpan(HeaderSize));
        MD5.HashData(packet.AsSpan(32), packet.AsSpan(16, 16));
        return packet;
    }

    /// <summary>
    /// Local file names for the files of a set: sanitized last path component of the PAR2 name ("a/b.rar" → "b.rar");
    /// collisions (case-insensitive) get the flattened path or a " (n)" suffix. Deterministic for a given file list.
    /// </summary>
    public static string[] TargetNames(IReadOnlyList<Par2FileDescription> files)
    {
        var names = new string[files.Count];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < files.Count; i++)
        {
            string raw = files[i].Name ?? "";
            string name = FileNames.Sanitize(raw);
            if (!used.Add(name))
            {
                string flat = FileNames.Sanitize(raw.Replace('/', '_').Replace('\\', '_'));
                if (used.Add(flat))
                {
                    name = flat;
                }
                else
                {
                    string ext = Path.GetExtension(name);
                    if (ext.Length > 20) ext = "";
                    string stem = name[..^ext.Length];
                    if (stem.Length > 150) stem = stem[..150];
                    string candidate;
                    int n = 1;
                    do
                    {
                        candidate = n < 100_000 ? FileNames.Sanitize($"{stem} ({n}){ext}") : $"file-{Guid.NewGuid():N}{ext}";
                        n++;
                    }
                    while (!used.Add(candidate));
                    name = candidate;
                }
            }
            names[i] = name;
        }
        return names;
    }

    /// <summary>Full target paths inside <paramref name="root"/> (an absolute, normalized folder).</summary>
    public static string[] TargetPaths(IReadOnlyList<Par2FileDescription> files, string root)
    {
        string[] names = TargetNames(files);
        var paths = new string[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            string path = Path.Combine(root, names[i]);
            if (!FileNames.IsInside(root, path)) throw new InvalidDataException("PAR2 file name escapes the target folder.");
            paths[i] = path;
        }
        return paths;
    }

    public static string? TryGetFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static bool PathEquals(string? a, string? b)
    {
        string? fa = TryGetFullPath(a);
        string? fb = TryGetFullPath(b);
        return fa is not null && fb is not null && string.Equals(fa, fb, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Scans .par2 files for packets. Robust against garbage, truncation and bogus length fields: every packet is checked
/// against its MD5 before use (also recovery packets, by streaming), and after a bad packet the scan resynchronizes on
/// the next magic sequence instead of trusting the length.
/// </summary>
internal static class Par2PacketReader
{
    private const int SmallPacketLimit = 1 << 20;
    private const int SearchWindow = 64 * 1024;

    public static void ReadFile(string path, Par2PacketCollector collector)
    {
        using SafeFileHandle handle = FileHashing.OpenRead(path);
        long fileLength = RandomAccess.GetLength(handle);
        // Bytes hashed for packets that turn out invalid. A damaged file stays far below; a file packed with fake headers
        // that each claim the rest of the file would otherwise cost quadratic hashing work.
        long failureBudget = (2 * fileLength) + (64L << 20);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SmallPacketLimit);
        try
        {
            Span<byte> header = stackalloc byte[Par2Format.HeaderSize];
            long pos = 0;
            while (fileLength - pos >= Par2Format.HeaderSize)
            {
                if (FileHashing.ReadFully(handle, header, pos) < Par2Format.HeaderSize) break;
                long start = pos;
                if (!header.StartsWith(Par2Format.Magic))
                {
                    start = FindMagic(handle, pos + 1, fileLength, buffer);
                    if (start < 0 || fileLength - start < Par2Format.HeaderSize) break;
                    if (FileHashing.ReadFully(handle, header, start) < Par2Format.HeaderSize) break;
                }

                ulong length = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(8));
                if (length < Par2Format.HeaderSize || (length & 3) != 0 || length > (ulong)(fileLength - start))
                {
                    pos = start + 8;
                    continue;
                }

                bool valid = length <= SmallPacketLimit
                    ? ReadSmallPacket(handle, start, (int)length, buffer, path, collector)
                    : ReadLargePacket(handle, start, (long)length, header, buffer, path, collector);
                if (valid)
                {
                    pos = start + (long)length;
                }
                else
                {
                    failureBudget -= (long)length;
                    if (failureBudget < 0) break;
                    pos = start + 8;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool ReadSmallPacket(SafeFileHandle handle, long start, int length, byte[] buffer, string path, Par2PacketCollector collector)
    {
        Span<byte> packet = buffer.AsSpan(0, length);
        if (FileHashing.ReadFully(handle, packet, start) < length) return false;
        Span<byte> hash = stackalloc byte[16];
        MD5.HashData(packet.Slice(32), hash);
        if (!hash.SequenceEqual(packet.Slice(16, 16))) return false;
        collector.Add(path, packet[..Par2Format.HeaderSize], packet[Par2Format.HeaderSize..], start + Par2Format.HeaderSize);
        return true;
    }

    private static bool ReadLargePacket(SafeFileHandle handle, long start, long length, ReadOnlySpan<byte> header, byte[] buffer, string path,
        Par2PacketCollector collector)
    {
        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            long pos = start + 32;
            long end = start + length;
            while (pos < end)
            {
                int n = FileHashing.ReadFully(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - pos)), pos);
                if (n <= 0) return false;
                md5.AppendData(buffer, 0, n);
                pos += n;
            }
            Span<byte> hash = stackalloc byte[16];
            md5.GetHashAndReset(hash);
            if (!hash.SequenceEqual(header.Slice(16, 16))) return false;
        }

        // Only recovery slices are expected to be this large; other big packet types are skipped.
        if (header.Slice(48, 16).SequenceEqual(Par2Format.TypeRecovery))
        {
            Span<byte> exponent = stackalloc byte[4];
            if (FileHashing.ReadFully(handle, exponent, start + Par2Format.HeaderSize) < 4) return false;
            collector.AddRecovery(path, Id16.Read(header.Slice(32, 16)), BinaryPrimitives.ReadUInt32LittleEndian(exponent),
                start + Par2Format.HeaderSize + 4, length - Par2Format.HeaderSize - 4);
        }
        return true;
    }

    private static long FindMagic(SafeFileHandle handle, long from, long fileLength, byte[] buffer)
    {
        while (fileLength - from >= 8)
        {
            int want = (int)Math.Min(Math.Min(SearchWindow, buffer.Length), fileLength - from);
            int n = FileHashing.ReadFully(handle, buffer.AsSpan(0, want), from);
            if (n < 8) return -1;
            int index = buffer.AsSpan(0, n).IndexOf(Par2Format.Magic);
            if (index >= 0) return from + index;
            from += n - 7;
        }
        return -1;
    }
}

/// <summary>
/// Collects MD5-valid packets from any number of files, grouped by recovery set id, and builds the sets. File names are
/// decoded as strict UTF-8, then with the fallback encoding, then as Windows-1252 (<see cref="Charsets.DecodeName"/>); a
/// Unicode Filename packet overrides that name.
/// </summary>
internal sealed class Par2PacketCollector
{
    private readonly Dictionary<Id16, SetPackets> _sets = new();
    private readonly List<Id16> _order = new();
    private readonly Encoding _nameFallback;

    /// <param name="nameFallback">Charset of names that are not valid UTF-8; null = the system ANSI code page.</param>
    public Par2PacketCollector(Encoding? nameFallback = null) => _nameFallback = Charsets.Strict(nameFallback);

    public void Add(string path, ReadOnlySpan<byte> header, ReadOnlySpan<byte> body, long bodyOffset)
    {
        Id16 setId = Id16.Read(header.Slice(32, 16));
        ReadOnlySpan<byte> type = header.Slice(48, 16);
        SetPackets set = Get(setId);
        bool used;
        if (type.SequenceEqual(Par2Format.TypeMain)) used = set.TryAddMain(setId, body);
        else if (type.SequenceEqual(Par2Format.TypeFileDesc)) used = set.TryAddFileDescription(body);
        else if (type.SequenceEqual(Par2Format.TypeIfsc)) used = set.TryAddIfsc(body);
        else if (type.SequenceEqual(Par2Format.TypeRecovery))
            used = body.Length >= 4 && set.TryAddRecovery(path, BinaryPrimitives.ReadUInt32LittleEndian(body), bodyOffset + 4, body.Length - 4);
        else if (type.SequenceEqual(Par2Format.TypeCreator)) used = set.TryAddCreator(body);
        else if (type.SequenceEqual(Par2Format.TypeUnicodeName)) used = set.TryAddUnicodeName(body);
        else used = false;
        if (used) set.AddSource(path);
    }

    public void AddRecovery(string path, Id16 setId, uint exponent, long dataOffset, long dataLength)
    {
        SetPackets set = Get(setId);
        if (set.TryAddRecovery(path, exponent, dataOffset, dataLength)) set.AddSource(path);
    }

    /// <summary>All usable sets, best first: most recoverable files, then most recovery slices, then first seen.</summary>
    public IReadOnlyList<Par2Set> BuildSets()
    {
        var sets = new List<Par2Set>();
        foreach (Id16 id in _order)
        {
            Par2Set? set = _sets[id].Build(id);
            if (set is not null) sets.Add(set);
        }
        return sets.OrderByDescending(s => s.Files.Count).ThenByDescending(s => s.RecoverySlices.Count).ToList();
    }

    private SetPackets Get(Id16 setId)
    {
        if (!_sets.TryGetValue(setId, out SetPackets? set))
        {
            set = new SetPackets(_nameFallback);
            _sets[setId] = set;
            _order.Add(setId);
        }
        return set;
    }

    private sealed record MainInfo(long SliceSize, Id16[] Recoverable, Id16[] NonRecoverable);

    private sealed record FileInfoPacket(Id16 FileId, byte[] Md5, byte[] Md5First16K, long Length, string Name);

    private sealed record RecoveryInfo(string Path, int Exponent, long DataOffset, long DataLength);

    private sealed class SetPackets(Encoding nameFallback)
    {
        private static readonly UnicodeEncoding StrictUtf16 = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

        private readonly Dictionary<Id16, FileInfoPacket> _descriptions = new();
        private readonly Dictionary<Id16, string> _unicodeNames = new();
        private readonly Dictionary<Id16, List<Par2BlockChecksum[]>> _checksums = new();
        private readonly List<RecoveryInfo> _recovery = new();
        private readonly List<string> _sources = new();
        private readonly HashSet<string> _sourceSet = new(StringComparer.OrdinalIgnoreCase);
        private MainInfo? _main;
        private string? _creator;

        public void AddSource(string path)
        {
            if (_sourceSet.Add(path)) _sources.Add(path);
        }

        public bool TryAddMain(Id16 setId, ReadOnlySpan<byte> body)
        {
            if (body.Length < 12 || (body.Length - 12) % 16 != 0) return false;
            int total = (body.Length - 12) / 16;
            uint recoverable = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8));
            if (total > Par2Format.MaxMainFiles || recoverable > (uint)total) return false;

            // The recovery set id is defined as the MD5 of the Main packet body.
            Span<byte> hash = stackalloc byte[16];
            MD5.HashData(body, hash);
            if (Id16.Read(hash) != setId) return false;
            if (_main is not null) return true;

            ulong sliceSize = BinaryPrimitives.ReadUInt64LittleEndian(body);
            var ids = new Id16[total];
            var unique = new HashSet<Id16>();
            for (int i = 0; i < total; i++)
            {
                ids[i] = Id16.Read(body.Slice(12 + (16 * i), 16));
                if (!unique.Add(ids[i])) return false;
            }
            _main = new MainInfo(sliceSize > long.MaxValue ? -1 : (long)sliceSize, ids[..(int)recoverable], ids[(int)recoverable..]);
            return true;
        }

        public bool TryAddFileDescription(ReadOnlySpan<byte> body)
        {
            if (body.Length <= 56 || body.Length - 56 > Par2Format.MaxNameBytes + 3) return false;
            Id16 fileId = Id16.Read(body);
            ReadOnlySpan<byte> md5 = body.Slice(16, 16);
            ReadOnlySpan<byte> md5First16K = body.Slice(32, 16);
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(48));
            ReadOnlySpan<byte> name = body.Slice(56);
            int nul = name.IndexOf((byte)0);
            if (nul >= 0) name = name[..nul];
            if (name.IsEmpty || length > long.MaxValue) return false;
            // As par2cmdline: for files of at most 16 KiB both hashes cover the same bytes.
            if (length <= FileHashing.First16K && !md5.SequenceEqual(md5First16K)) return false;
            string decoded = Charsets.DecodeName(name, nameFallback);
            if (_descriptions.ContainsKey(fileId)) return true;
            _descriptions[fileId] = new FileInfoPacket(fileId, md5.ToArray(), md5First16K.ToArray(), (long)length, decoded);
            return true;
        }

        /// <summary>File id + the name in UTF-16LE, zero-padded to a multiple of 4 bytes (as QuickPar and ParPar write it).</summary>
        public bool TryAddUnicodeName(ReadOnlySpan<byte> body)
        {
            if (body.Length <= 16 || body.Length - 16 > 2 * (Par2Format.MaxNameBytes + 3)) return false;
            Id16 fileId = Id16.Read(body);
            ReadOnlySpan<byte> bytes = body.Slice(16);
            int end = 0;
            while (end + 1 < bytes.Length && (bytes[end] | bytes[end + 1]) != 0) end += 2;
            if (end == 0) return false;
            string name;
            try
            {
                name = StrictUtf16.GetString(bytes[..end]);
            }
            catch (DecoderFallbackException)
            {
                // Unpaired surrogates: not a usable name.
                return false;
            }
            _unicodeNames.TryAdd(fileId, name);
            return true;
        }

        public bool TryAddIfsc(ReadOnlySpan<byte> body)
        {
            if (body.Length < 16 || (body.Length - 16) % 20 != 0) return false;
            int count = (body.Length - 16) / 20;
            if (count > Gf16.MaxInputSlices) return false;
            Id16 fileId = Id16.Read(body);
            if (!_checksums.TryGetValue(fileId, out List<Par2BlockChecksum[]>? list))
            {
                list = new List<Par2BlockChecksum[]>(1);
                _checksums[fileId] = list;
            }
            if (list.Any(l => l.Length == count)) return true; // a repeated copy
            var entries = new Par2BlockChecksum[count];
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> e = body.Slice(16 + (20 * i), 20);
                entries[i] = new Par2BlockChecksum(e[..16].ToArray(), BinaryPrimitives.ReadUInt32LittleEndian(e.Slice(16)));
            }
            list.Add(entries);
            return true;
        }

        public bool TryAddRecovery(string path, uint exponent, long dataOffset, long dataLength)
        {
            if (exponent >= Gf16.Order || dataLength <= 0) return false;
            _recovery.Add(new RecoveryInfo(path, (int)exponent, dataOffset, dataLength));
            return true;
        }

        public bool TryAddCreator(ReadOnlySpan<byte> body)
        {
            int nul = body.IndexOf((byte)0);
            ReadOnlySpan<byte> text = nul >= 0 ? body[..nul] : body;
            if (text.Length > 256) text = text[..256];
            _creator ??= new string(Encoding.Latin1.GetString(text).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
            return true;
        }

        public Par2Set? Build(Id16 setId)
        {
            if (_main is null) return null;
            long sliceSize = _main.SliceSize;
            if (sliceSize < 4 || (sliceSize & 3) != 0 || sliceSize > Par2Format.MaxSliceSize) return null;

            var files = new List<Par2FileDescription>(_main.Recoverable.Length);
            bool complete = true;
            long totalBlocks = 0;
            foreach (Id16 id in _main.Recoverable)
            {
                if (!_descriptions.TryGetValue(id, out FileInfoPacket? d))
                {
                    complete = false;
                    continue;
                }
                long blocks = BlockCount(d.Length, sliceSize);
                totalBlocks += blocks;
                if (blocks > Gf16.MaxInputSlices || totalBlocks > Gf16.MaxInputSlices) return null; // not a valid PAR2 set
                files.Add(Describe(d, (int)blocks));
            }
            if (files.Count == 0) return null;

            var nonRecoverable = new List<Par2FileDescription>();
            foreach (Id16 id in _main.NonRecoverable)
            {
                if (_descriptions.TryGetValue(id, out FileInfoPacket? d))
                {
                    nonRecoverable.Add(Describe(d, (int)Math.Min(BlockCount(d.Length, sliceSize), int.MaxValue)));
                }
            }

            var slices = new List<Par2RecoverySlice>();
            var exponents = new HashSet<int>();
            foreach (RecoveryInfo r in _recovery)
            {
                if (r.DataLength == sliceSize && exponents.Add(r.Exponent)) slices.Add(new Par2RecoverySlice(r.Path, r.DataOffset, r.Exponent));
            }
            slices.Sort((a, b) => a.Exponent.CompareTo(b.Exponent));

            return new Par2Set
            {
                RecoverySetId = setId.ToArray(),
                SliceSize = sliceSize,
                Files = files,
                NonRecoverableFiles = nonRecoverable,
                RecoverySlices = slices,
                Par2Files = _sources.ToArray(),
                Creator = string.IsNullOrEmpty(_creator) ? null : _creator,
                IsComplete = complete,
            };
        }

        private Par2FileDescription Describe(FileInfoPacket d, int blocks)
        {
            Par2BlockChecksum[]? checksums = null;
            if (_checksums.TryGetValue(d.FileId, out List<Par2BlockChecksum[]>? list))
            {
                checksums = list.FirstOrDefault(l => l.Length == blocks);
            }
            return new Par2FileDescription
            {
                FileId = d.FileId.ToArray(),
                Md5 = d.Md5,
                Md5First16K = d.Md5First16K,
                Length = d.Length,
                Name = _unicodeNames.TryGetValue(d.FileId, out string? unicode) ? unicode : d.Name,
                BlockCount = blocks,
                Blocks = checksums,
            };
        }

        private static long BlockCount(long length, long sliceSize) => (length / sliceSize) + (length % sliceSize != 0 ? 1 : 0);
    }
}
