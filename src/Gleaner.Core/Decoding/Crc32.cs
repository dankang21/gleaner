using System.Buffers.Binary;

namespace Gleaner.Core.Decoding;

/// <summary>
/// CRC-32 (IEEE 802.3, reflected polynomial 0xEDB88320, init/xorout 0xFFFFFFFF) as used by yEnc, zip and PAR2.
/// Compute(data) == Update(0, data); Update(Update(0, a), b) == Compute(a ++ b). Slice-by-8.
/// </summary>
public static class Crc32
{
    private const uint Polynomial = 0xEDB88320u;
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data) => Update(0, data);

    /// <summary>Continues a CRC: pass the previous final CRC value (0 for empty).</summary>
    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = ~crc;
        var t = Table;
        while (data.Length >= 8)
        {
            uint one = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ c;
            uint two = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4));
            c = t[(7 * 256) + (one & 0xFF)]
                ^ t[(6 * 256) + ((one >> 8) & 0xFF)]
                ^ t[(5 * 256) + ((one >> 16) & 0xFF)]
                ^ t[(4 * 256) + (one >> 24)]
                ^ t[(3 * 256) + (two & 0xFF)]
                ^ t[(2 * 256) + ((two >> 8) & 0xFF)]
                ^ t[(1 * 256) + ((two >> 16) & 0xFF)]
                ^ t[two >> 24];
            data = data.Slice(8);
        }
        foreach (byte b in data)
        {
            c = t[(c ^ b) & 0xFF] ^ (c >> 8);
        }
        return ~c;
    }

    /// <summary>CRC of the concatenation A ++ B from crcA, crcB and the length of B.</summary>
    /// <remarks>
    /// Adapted from crc32_combine() in zlib 1.2.11 (crc32.c, Copyright (C) 1995-2006, 2010, 2011, 2012, 2016 Mark Adler),
    /// under the zlib license: a C# translation, altered from the original (also <see cref="MatrixTimes"/> and
    /// <see cref="MatrixSquare"/>). See THIRD-PARTY-NOTICES.md.
    /// </remarks>
    public static uint Combine(uint crcA, uint crcB, long lengthB)
    {
        if (lengthB <= 0) return crcA;

        Span<uint> even = stackalloc uint[32];
        Span<uint> odd = stackalloc uint[32];

        // Operator for one zero bit.
        odd[0] = Polynomial;
        uint row = 1;
        for (int n = 1; n < 32; n++)
        {
            odd[n] = row;
            row <<= 1;
        }

        MatrixSquare(even, odd); // two zero bits
        MatrixSquare(odd, even); // four zero bits

        do
        {
            MatrixSquare(even, odd);
            if ((lengthB & 1) != 0) crcA = MatrixTimes(even, crcA);
            lengthB >>= 1;
            if (lengthB == 0) break;

            MatrixSquare(odd, even);
            if ((lengthB & 1) != 0) crcA = MatrixTimes(odd, crcA);
            lengthB >>= 1;
        } while (lengthB != 0);

        return crcA ^ crcB;
    }

    private static uint MatrixTimes(ReadOnlySpan<uint> mat, uint vec)
    {
        uint sum = 0;
        int i = 0;
        while (vec != 0)
        {
            if ((vec & 1) != 0) sum ^= mat[i];
            vec >>= 1;
            i++;
        }
        return sum;
    }

    private static void MatrixSquare(Span<uint> square, ReadOnlySpan<uint> mat)
    {
        for (int n = 0; n < 32; n++) square[n] = MatrixTimes(mat, mat[n]);
    }

    private static uint[] BuildTable()
    {
        var t = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? Polynomial ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        for (int i = 0; i < 256; i++)
        {
            uint c = t[i];
            for (int s = 1; s < 8; s++)
            {
                c = t[c & 0xFF] ^ (c >> 8);
                t[(s * 256) + i] = c;
            }
        }
        return t;
    }
}
