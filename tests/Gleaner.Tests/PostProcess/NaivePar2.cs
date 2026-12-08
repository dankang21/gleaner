using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Gleaner.Tests.PostProcess;

/// <summary>
/// Deliberately simple PAR 2.0 reference written straight from the specification, sharing no code with the
/// implementation: shift-and-add GF(2^16) multiply, constants from the gcd rule, recovery data from the formula
/// R_e = Σ c_i^e · D_i, bitwise CRC-32, packets assembled field by field.
/// </summary>
internal static class NaivePar2
{
    public const int Polynomial = 0x1100B;

    public static ushort Mul(int a, int b)
    {
        int r = 0;
        while (b != 0)
        {
            if ((b & 1) != 0) r ^= a;
            b >>= 1;
            a <<= 1;
            if ((a & 0x10000) != 0) a ^= Polynomial;
        }
        return (ushort)r;
    }

    public static ushort Pow(int a, long n)
    {
        int result = 1;
        int x = a;
        while (n > 0)
        {
            if ((n & 1) != 0) result = Mul(result, x);
            x = Mul(x, x);
            n >>= 1;
        }
        return (ushort)result;
    }

    public static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    /// <summary>c_i = 2^n_i, n_i = the i-th n ≥ 0 with gcd(n, 65535) = 1 (n = 0 never qualifies).</summary>
    public static ushort[] Constants(int count)
    {
        var c = new ushort[count];
        int n = 0;
        for (int i = 0; i < count; n++)
        {
            if (Gcd(n, 65535) == 1) c[i++] = Pow(2, n);
        }
        return c;
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    public sealed class Source(string name, byte[] data)
    {
        public string Name { get; } = name;
        public byte[] Data { get; } = data;
        public byte[] Md5 => MD5.HashData(Data);
        public byte[] Md5First16K => MD5.HashData(Data.AsSpan(0, Math.Min(Data.Length, 16384)));

        public byte[] FileId
        {
            get
            {
                byte[] name = Encoding.UTF8.GetBytes(Name);
                var input = new byte[16 + 8 + name.Length];
                Md5First16K.CopyTo(input, 0);
                BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(16), (ulong)Data.Length);
                name.CopyTo(input, 24);
                return MD5.HashData(input);
            }
        }

        /// <summary>Slices of the file, the last one zero-padded.</summary>
        public List<byte[]> Slices(int sliceSize)
        {
            var slices = new List<byte[]>();
            for (int offset = 0; offset < Data.Length; offset += sliceSize)
            {
                var slice = new byte[sliceSize];
                Array.Copy(Data, offset, slice, 0, Math.Min(sliceSize, Data.Length - offset));
                slices.Add(slice);
            }
            return slices;
        }
    }

    /// <summary>PAR2 orders ids as 128-bit little-endian integers: the most significant byte (index 15) first.</summary>
    public static int CompareIds(byte[] a, byte[] b)
    {
        for (int i = 15; i >= 0; i--)
        {
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        }
        return 0;
    }

    public static List<Source> Sorted(IEnumerable<Source> files)
    {
        var list = files.ToList();
        list.Sort((x, y) => CompareIds(x.FileId, y.FileId));
        return list;
    }

    /// <summary>Recovery slice with exponent <paramref name="exponent"/> over the input slices (global numbering).</summary>
    public static byte[] RecoverySlice(IReadOnlyList<byte[]> inputs, int sliceSize, int exponent)
    {
        ushort[] constants = Constants(inputs.Count);
        var result = new byte[sliceSize];
        for (int i = 0; i < inputs.Count; i++)
        {
            ushort factor = Pow(constants[i], exponent);
            for (int w = 0; w < sliceSize; w += 2)
            {
                int word = inputs[i][w] | (inputs[i][w + 1] << 8);
                ushort r = Mul(factor, word);
                result[w] ^= (byte)r;
                result[w + 1] ^= (byte)(r >> 8);
            }
        }
        return result;
    }

    public static List<byte[]> InputSlices(IEnumerable<Source> sortedFiles, int sliceSize) =>
        sortedFiles.SelectMany(f => f.Slices(sliceSize)).ToList();

    public static byte[] Packet(byte[] setId, string type, byte[] body)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        if (typeBytes.Length != 16 || body.Length % 4 != 0) throw new ArgumentException("bad packet");
        var packet = new byte[64 + body.Length];
        Encoding.ASCII.GetBytes("PAR2\0PKT").CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), (ulong)packet.Length);
        setId.CopyTo(packet, 32);
        typeBytes.CopyTo(packet, 48);
        body.CopyTo(packet, 64);
        MD5.HashData(packet.AsSpan(32)).CopyTo(packet, 16);
        return packet;
    }

    public const string Main = "PAR 2.0\0Main\0\0\0\0";
    public const string FileDesc = "PAR 2.0\0FileDesc";
    public const string Ifsc = "PAR 2.0\0IFSC\0\0\0\0";
    public const string RecvSlic = "PAR 2.0\0RecvSlic";
    public const string Creator = "PAR 2.0\0Creator\0";

    public static byte[] MainBody(IReadOnlyList<Source> sorted, long sliceSize)
    {
        var body = new byte[12 + (16 * sorted.Count)];
        BinaryPrimitives.WriteUInt64LittleEndian(body, (ulong)sliceSize);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), (uint)sorted.Count);
        for (int i = 0; i < sorted.Count; i++) sorted[i].FileId.CopyTo(body, 12 + (16 * i));
        return body;
    }

    public static byte[] FileDescBody(Source f)
    {
        byte[] name = Encoding.UTF8.GetBytes(f.Name);
        var body = new byte[56 + ((name.Length + 3) / 4 * 4)];
        f.FileId.CopyTo(body, 0);
        f.Md5.CopyTo(body, 16);
        f.Md5First16K.CopyTo(body, 32);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), (ulong)f.Data.Length);
        name.CopyTo(body, 56);
        return body;
    }

    public static byte[] IfscBody(Source f, int sliceSize)
    {
        List<byte[]> slices = f.Slices(sliceSize);
        var body = new byte[16 + (20 * slices.Count)];
        f.FileId.CopyTo(body, 0);
        for (int i = 0; i < slices.Count; i++)
        {
            MD5.HashData(slices[i]).CopyTo(body, 16 + (20 * i));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16 + (20 * i) + 16), Crc32(slices[i]));
        }
        return body;
    }

    public static byte[] CreatorBody(string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        var body = new byte[(bytes.Length + 3) / 4 * 4];
        bytes.CopyTo(body, 0);
        return body;
    }

    public static byte[] SetId(IReadOnlyList<Source> sorted, long sliceSize) => MD5.HashData(MainBody(sorted, sliceSize));

    /// <summary>The expected index file: Main, (FileDesc, IFSC) per file in id order, Creator.</summary>
    public static byte[] IndexFile(IReadOnlyList<Source> sorted, int sliceSize, string creator)
    {
        byte[] setId = SetId(sorted, sliceSize);
        var output = new MemoryStream();
        output.Write(Packet(setId, Main, MainBody(sorted, sliceSize)));
        foreach (Source f in sorted)
        {
            output.Write(Packet(setId, FileDesc, FileDescBody(f)));
            output.Write(Packet(setId, Ifsc, IfscBody(f, sliceSize)));
        }
        output.Write(Packet(setId, Creator, CreatorBody(creator)));
        return output.ToArray();
    }

    public static byte[] RecoveryPacket(byte[] setId, int exponent, byte[] data)
    {
        var body = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)exponent);
        data.CopyTo(body, 4);
        return Packet(setId, RecvSlic, body);
    }

    /// <summary>The expected volume: its recovery packets in exponent order, then the same packets as the index file.</summary>
    public static byte[] VolumeFile(IReadOnlyList<Source> sorted, int sliceSize, string creator, int start, int count)
    {
        byte[] setId = SetId(sorted, sliceSize);
        List<byte[]> inputs = InputSlices(sorted, sliceSize);
        var output = new MemoryStream();
        for (int e = start; e < start + count; e++) output.Write(RecoveryPacket(setId, e, RecoverySlice(inputs, sliceSize, e)));
        output.Write(IndexFile(sorted, sliceSize, creator));
        return output.ToArray();
    }

    /// <summary>Walks the packets of a well-formed file: (offset, length, type).</summary>
    public static List<(int Offset, int Length, string Type)> Packets(byte[] file)
    {
        var list = new List<(int, int, string)>();
        int pos = 0;
        while (pos + 64 <= file.Length)
        {
            int length = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(pos + 8)));
            list.Add((pos, length, Encoding.ASCII.GetString(file, pos + 48, 16)));
            pos += length;
        }
        return list;
    }
}
