using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Gleaner.Core.Decoding;
using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.PostProcess;

/// <summary>
/// Creates PAR 2.0 recovery sets: "base.par2" (Main, File Description, IFSC and Creator packets) plus recovery volumes
/// "base.vol00+01.par2", "base.vol01+02.par2", "base.vol03+04.par2", ... (volSTART+COUNT; sizes 1, 2, 4, ... with the
/// last volume taking the rest), each repeating the critical packets. File ids, packet MD5s, IFSC checksums
/// (zero-padded last slice) and recovery data follow the specification, so par2cmdline/MultiPar/QuickPar accept the
/// output. Zero-length files are skipped (they carry no data), as par2cmdline does. Names are stored without folders.
/// </summary>
public static class Par2Creator
{
    /// <summary>Text of the Creator packet.</summary>
    public const string CreatorText = "Created by Gleaner";

    public static IReadOnlyList<string> Create(IReadOnlyList<string> files, string outputBasePath, long sliceSize, int recoveryBlocks, int volumes = 1) =>
        Task.Run(() => CreateCoreAsync(files, outputBasePath, sliceSize, recoveryBlocks, volumes, RsOptions.Default, CancellationToken.None))
            .GetAwaiter().GetResult();

    /// <summary>Asynchronous <see cref="Create"/>; returns the written paths (index file first).</summary>
    public static Task<IReadOnlyList<string>> CreateAsync(IReadOnlyList<string> files, string outputBasePath, long sliceSize, int recoveryBlocks,
        int volumes = 1, CancellationToken ct = default) =>
        CreateCoreAsync(files, outputBasePath, sliceSize, recoveryBlocks, volumes, RsOptions.Default, ct);

    internal static async Task<IReadOnlyList<string>> CreateCoreAsync(IReadOnlyList<string> files, string outputBasePath, long sliceSize,
        int recoveryBlocks, int volumes, RsOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputBasePath);
        ArgumentNullException.ThrowIfNull(options);
        if (sliceSize < 4 || (sliceSize & 3) != 0 || sliceSize > Par2Format.MaxSliceSize)
            throw new ArgumentOutOfRangeException(nameof(sliceSize), "Slice size must be a positive multiple of 4 (at most 1 GiB).");
        if (recoveryBlocks is < 0 or >= Gf16.Order) throw new ArgumentOutOfRangeException(nameof(recoveryBlocks));
        if (recoveryBlocks > 0 && volumes < 1) throw new ArgumentOutOfRangeException(nameof(volumes));

        string basePath = Path.GetFullPath(outputBasePath);
        if (basePath.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)) basePath = basePath[..^5];
        string? directory = Path.GetDirectoryName(basePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        List<SourceFile> sources = PrepareSources(files, sliceSize);
        Parallel.ForEach(sources, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Par2Verifier.HashParallelism },
            s => HashSource(s, sliceSize, ct));
        sources.Sort((a, b) => a.FileId.CompareTo(b.FileId));

        // Main packet: slice size, file count, file ids sorted as 128-bit little-endian integers. Set id = MD5(body).
        var mainBody = new byte[12 + (16 * sources.Count)];
        BinaryPrimitives.WriteUInt64LittleEndian(mainBody, (ulong)sliceSize);
        BinaryPrimitives.WriteUInt32LittleEndian(mainBody.AsSpan(8), (uint)sources.Count);
        for (int i = 0; i < sources.Count; i++) sources[i].FileId.Write(mainBody.AsSpan(12 + (16 * i)));
        Id16 setId = Id16.Read(MD5.HashData(mainBody));

        var critical = new List<byte[]> { Par2Format.BuildPacket(setId, Par2Format.TypeMain, mainBody) };
        foreach (SourceFile s in sources)
        {
            critical.Add(Par2Format.BuildPacket(setId, Par2Format.TypeFileDesc, FileDescriptionBody(s)));
            critical.Add(Par2Format.BuildPacket(setId, Par2Format.TypeIfsc, IfscBody(s)));
        }
        critical.Add(Par2Format.BuildPacket(setId, Par2Format.TypeCreator, Pad4(Encoding.ASCII.GetBytes(CreatorText))));
        long criticalBytes = critical.Sum(p => (long)p.Length);

        var written = new List<string>();
        var handles = new List<SafeFileHandle>();
        var hashes = new List<IncrementalHash>();
        bool success = false;
        try
        {
            string indexPath = basePath + ".par2";
            written.Add(indexPath);
            using (SafeFileHandle index = File.OpenHandle(indexPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                WritePackets(index, critical, 0);
            }

            IReadOnlyList<(int Start, int Count)> plan = PlanVolumes(recoveryBlocks, volumes);
            if (plan.Count > 0)
            {
                var volumeOf = new SafeFileHandle[recoveryBlocks];
                var headerOffset = new long[recoveryBlocks];
                int startDigits = Math.Max(2, plan.Max(p => p.Start).ToString(CultureInfo.InvariantCulture).Length);
                int countDigits = Math.Max(2, plan.Max(p => p.Count).ToString(CultureInfo.InvariantCulture).Length);
                long packetLength = Par2Format.HeaderSize + 4 + sliceSize;
                foreach ((int start, int count) in plan)
                {
                    string path = string.Create(CultureInfo.InvariantCulture,
                        $"{basePath}.vol{start.ToString("D" + startDigits, CultureInfo.InvariantCulture)}+{count.ToString("D" + countDigits, CultureInfo.InvariantCulture)}.par2");
                    written.Add(path);
                    SafeFileHandle h = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                    handles.Add(h);
                    RandomAccess.SetLength(h, (count * packetLength) + criticalBytes);
                    var header = new byte[Par2Format.HeaderSize + 4];
                    for (int e = start; e < start + count; e++)
                    {
                        long offset = (e - start) * packetLength;
                        Par2Format.Magic.CopyTo(header);
                        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), (ulong)packetLength);
                        header.AsSpan(16, 16).Clear(); // packet MD5, written once the data is known
                        setId.Write(header.AsSpan(32));
                        Par2Format.TypeRecovery.CopyTo(header.AsSpan(48));
                        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(Par2Format.HeaderSize), (uint)e);
                        RandomAccess.Write(h, header, offset);
                        volumeOf[e] = h;
                        headerOffset[e] = offset;
                        var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                        md5.AppendData(header, 32, header.Length - 32);
                        hashes.Add(md5);
                    }
                    WritePackets(h, critical, count * packetLength);
                }

                var inputs = new List<RsInput>();
                foreach (SourceFile s in sources)
                {
                    for (int b = 0; b < s.BlockCount; b++)
                    {
                        long offset = b * sliceSize;
                        inputs.Add(new RsInput(s.Path, offset, Math.Min(sliceSize, s.Length - offset)));
                    }
                }

                // Output j is the recovery slice with exponent j: Σ_i c_i^j · D_i.
                void Coefficients(int input, Span<ushort> coefs)
                {
                    for (int j = 0; j < coefs.Length; j++) coefs[j] = Gf16.SliceFactor(input, j);
                }

                void Sink(int exponent, long offset, ReadOnlySpan<byte> data)
                {
                    RandomAccess.Write(volumeOf[exponent], data, headerOffset[exponent] + Par2Format.HeaderSize + 4 + offset);
                    hashes[exponent].AppendData(data);
                }

                await RsEngine.ComputeAsync(inputs, recoveryBlocks, sliceSize, Coefficients, Sink, options, null, ct).ConfigureAwait(false);

                var digest = new byte[16];
                for (int e = 0; e < recoveryBlocks; e++)
                {
                    hashes[e].GetHashAndReset(digest);
                    RandomAccess.Write(volumeOf[e], digest, headerOffset[e] + 16);
                }
            }
            success = true;
            return written;
        }
        finally
        {
            foreach (SafeFileHandle h in handles) h.Dispose();
            foreach (IncrementalHash h in hashes) h.Dispose();
            if (!success)
            {
                foreach (string path in written) Par2Verifier.TryDelete(path);
            }
        }
    }

    /// <summary>Splits recovery slices into volumes of 1, 2, 4, ... slices; the last volume takes the rest.</summary>
    internal static IReadOnlyList<(int Start, int Count)> PlanVolumes(int recoveryBlocks, int volumes)
    {
        var plan = new List<(int Start, int Count)>();
        if (recoveryBlocks <= 0) return plan;
        volumes = Math.Clamp(volumes, 1, recoveryBlocks);
        int start = 0;
        int remaining = recoveryBlocks;
        for (int v = 0; v < volumes; v++)
        {
            int left = volumes - v;
            int count = left == 1 ? remaining : Math.Max(1, Math.Min(v < 30 ? 1 << v : int.MaxValue, remaining - (left - 1)));
            plan.Add((start, count));
            start += count;
            remaining -= count;
        }
        return plan;
    }

    private static List<SourceFile> PrepareSources(IReadOnlyList<string> files, long sliceSize)
    {
        var sources = new List<SourceFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBlocks = 0;
        foreach (string file in files)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(file, nameof(files));
            var info = new FileInfo(file);
            if (!info.Exists) throw new FileNotFoundException("File to protect not found.", file);
            if (info.Length == 0) continue;
            string name = info.Name;
            if (!names.Add(name)) throw new ArgumentException($"Duplicate file name in recovery set: {name}", nameof(files));
            long blocks = (info.Length / sliceSize) + (info.Length % sliceSize != 0 ? 1 : 0);
            totalBlocks += blocks;
            if (totalBlocks > Gf16.MaxInputSlices)
                throw new ArgumentException($"Too many slices (more than {Gf16.MaxInputSlices}); use a larger slice size.", nameof(sliceSize));
            sources.Add(new SourceFile(info.FullName, name, Encoding.UTF8.GetBytes(name), info.Length, (int)blocks));
        }
        if (sources.Count == 0) throw new ArgumentException("No non-empty files to protect.", nameof(files));
        return sources;
    }

    private static void HashSource(SourceFile source, long sliceSize, CancellationToken ct)
    {
        using SafeFileHandle handle = FileHashing.OpenRead(source.Path);
        if (RandomAccess.GetLength(handle) != source.Length) throw new IOException($"File changed while creating PAR2 data: {source.Path}");
        using var full = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var first = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var slice = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var blocks = new Par2BlockChecksum[source.BlockCount];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(FileHashing.BufferSize);
        try
        {
            long position = 0;
            long firstRemaining = FileHashing.First16K;
            for (int b = 0; b < source.BlockCount; b++)
            {
                long valid = Math.Min(sliceSize, source.Length - position);
                uint crc = 0;
                for (long left = valid; left > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = FileHashing.ReadFully(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, left)), position);
                    if (n <= 0) throw new EndOfStreamException($"File changed while creating PAR2 data: {source.Path}");
                    ReadOnlySpan<byte> data = buffer.AsSpan(0, n);
                    full.AppendData(data);
                    slice.AppendData(data);
                    crc = Crc32.Update(crc, data);
                    if (firstRemaining > 0)
                    {
                        int take = (int)Math.Min(firstRemaining, n);
                        first.AppendData(data[..take]);
                        firstRemaining -= take;
                    }
                    position += n;
                    left -= n;
                }
                // The last slice is hashed zero-padded to the slice size.
                long padding = sliceSize - valid;
                if (padding > 0)
                {
                    buffer.AsSpan(0, (int)Math.Min(buffer.Length, padding)).Clear();
                    while (padding > 0)
                    {
                        int n = (int)Math.Min(buffer.Length, padding);
                        slice.AppendData(buffer, 0, n);
                        crc = Crc32.Update(crc, buffer.AsSpan(0, n));
                        padding -= n;
                    }
                }
                blocks[b] = new Par2BlockChecksum(slice.GetHashAndReset(), crc);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        source.Md5 = full.GetHashAndReset();
        source.Md5First16K = first.GetHashAndReset();
        source.Blocks = blocks;
        // File id = MD5(MD5-16k, length, name) with the unpadded name.
        var idInput = new byte[16 + 8 + source.NameBytes.Length];
        source.Md5First16K.CopyTo(idInput, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(idInput.AsSpan(16), (ulong)source.Length);
        source.NameBytes.CopyTo(idInput, 24);
        source.FileId = Id16.Read(MD5.HashData(idInput));
    }

    private static byte[] FileDescriptionBody(SourceFile s)
    {
        var body = new byte[56 + ((s.NameBytes.Length + 3) & ~3)];
        s.FileId.Write(body);
        s.Md5.CopyTo(body, 16);
        s.Md5First16K.CopyTo(body, 32);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), (ulong)s.Length);
        s.NameBytes.CopyTo(body, 56);
        return body;
    }

    private static byte[] IfscBody(SourceFile s)
    {
        var body = new byte[16 + (20 * s.Blocks.Length)];
        s.FileId.Write(body);
        for (int i = 0; i < s.Blocks.Length; i++)
        {
            s.Blocks[i].Md5.CopyTo(body, 16 + (20 * i));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16 + (20 * i) + 16), s.Blocks[i].Crc32);
        }
        return body;
    }

    private static byte[] Pad4(byte[] data)
    {
        var padded = new byte[(data.Length + 3) & ~3];
        data.CopyTo(padded, 0);
        return padded;
    }

    private static void WritePackets(SafeFileHandle handle, List<byte[]> packets, long offset)
    {
        foreach (byte[] packet in packets)
        {
            RandomAccess.Write(handle, packet, offset);
            offset += packet.Length;
        }
    }

    private sealed class SourceFile(string path, string name, byte[] nameBytes, long length, int blockCount)
    {
        public string Path { get; } = path;
        public string Name { get; } = name;
        public byte[] NameBytes { get; } = nameBytes;
        public long Length { get; } = length;
        public int BlockCount { get; } = blockCount;
        public byte[] Md5 { get; set; } = Array.Empty<byte>();
        public byte[] Md5First16K { get; set; } = Array.Empty<byte>();
        public Par2BlockChecksum[] Blocks { get; set; } = Array.Empty<Par2BlockChecksum>();
        public Id16 FileId { get; set; }
    }
}
