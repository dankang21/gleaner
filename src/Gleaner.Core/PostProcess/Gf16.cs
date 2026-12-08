using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Gleaner.Core.PostProcess;

/// <summary>Bulk multiply-accumulate implementation (all produce identical results; tests force each one).</summary>
internal enum Gf16Kernel
{
    Scalar,
    /// <summary>Portable 128-bit SIMD (SSSE3 on x64, NEON on ARM64) using 16-entry nibble table lookups.</summary>
    Vector128,
    /// <summary>AVX2 with per-lane nibble table lookups (vpshufb).</summary>
    Avx2,
}

/// <summary>
/// Arithmetic in GF(2^16) with the PAR 2.0 generator polynomial x^16 + x^12 + x^3 + x + 1 (0x1100B, 2 is primitive),
/// the PAR2 input-slice constants, bulk multiply-accumulate over buffers of 16-bit little-endian words, and matrix
/// inversion. Buffers are byte spans whose length is a multiple of 2.
/// </summary>
internal static class Gf16
{
    public const int Polynomial = 0x1100B;

    /// <summary>Order of the multiplicative group (2^16 - 1).</summary>
    public const int Order = 65535;

    /// <summary>Number of usable input-slice constants (exponents n with gcd(n, 65535) = 1), i.e. the PAR2 slice limit.</summary>
    public const int MaxInputSlices = 32768;

    /// <summary>Bytes of lookup tables per constant (see <see cref="BuildTable"/>).</summary>
    public const int TableBytes = 128;

    private const int ScalarWideThreshold = 2048;

    private static readonly ushort[] s_log = new ushort[65536];
    private static readonly ushort[] s_exp = new ushort[2 * Order];
    private static readonly ushort[] s_inputLog = new ushort[MaxInputSlices];

    static Gf16()
    {
        int b = 1;
        for (int l = 0; l < Order; l++)
        {
            s_exp[l] = (ushort)b;
            s_exp[l + Order] = (ushort)b;
            s_log[b] = (ushort)l;
            b <<= 1;
            if ((b & 0x10000) != 0) b ^= Polynomial;
        }

        // par2cmdline: logbase starts at 0 and skips values with gcd(65535, logbase) != 1; 65535 = 3 * 5 * 17 * 257.
        int count = 0;
        for (int n = 1; count < MaxInputSlices; n++)
        {
            if (n % 3 != 0 && n % 5 != 0 && n % 17 != 0 && n % 257 != 0) s_inputLog[count++] = (ushort)n;
        }
    }

    /// <summary>Fastest kernel supported by this machine.</summary>
    public static Gf16Kernel BestKernel { get; } =
        Avx2.IsSupported ? Gf16Kernel.Avx2 : Vector128.IsHardwareAccelerated ? Gf16Kernel.Vector128 : Gf16Kernel.Scalar;

    public static bool IsSupported(Gf16Kernel kernel) => kernel switch
    {
        Gf16Kernel.Avx2 => Avx2.IsSupported,
        Gf16Kernel.Vector128 => Vector128.IsHardwareAccelerated,
        _ => true,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Multiply(ushort a, ushort b) => a == 0 || b == 0 ? (ushort)0 : s_exp[s_log[a] + s_log[b]];

    public static ushort Divide(ushort a, ushort b)
    {
        if (b == 0) throw new DivideByZeroException();
        return a == 0 ? (ushort)0 : s_exp[s_log[a] + Order - s_log[b]];
    }

    public static ushort Inverse(ushort a)
    {
        if (a == 0) throw new DivideByZeroException();
        return s_exp[Order - s_log[a]];
    }

    public static ushort Power(ushort a, long exponent)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(exponent);
        if (exponent == 0) return 1;
        if (a == 0) return 0;
        return s_exp[(int)(s_log[a] * (exponent % Order) % Order)];
    }

    /// <summary>2^n.</summary>
    public static ushort Exp(int n)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(n);
        return s_exp[n % Order];
    }

    /// <summary>Discrete logarithm base 2 (0..65534).</summary>
    public static int Log(ushort a)
    {
        if (a == 0) throw new ArgumentOutOfRangeException(nameof(a), "log(0) is undefined.");
        return s_log[a];
    }

    /// <summary>log2 of the constant of input slice <paramref name="index"/>: the index-th n ≥ 1 with gcd(n, 65535) = 1.</summary>
    public static int InputSliceLog(int index) => s_inputLog[index];

    /// <summary>Constant c_index = 2^n_index of input slice <paramref name="index"/>.</summary>
    public static ushort InputSliceConstant(int index) => s_exp[s_inputLog[index]];

    /// <summary>c_index ^ exponent: the factor of input slice <paramref name="index"/> in the recovery slice with that exponent.</summary>
    public static ushort SliceFactor(int index, int exponent) =>
        s_exp[(int)((long)s_inputLog[index] * exponent % Order)];

    /// <summary>
    /// Builds the nibble tables for <paramref name="factor"/>: bytes [16p + v] = low byte and [64 + 16p + v] = high byte of
    /// factor·(v &lt;&lt; 4p) for nibble position p = 0..3 and nibble value v = 0..15.
    /// </summary>
    public static void BuildTable(ushort factor, Span<byte> table)
    {
        if (table.Length < TableBytes) throw new ArgumentException("Table buffer too small.", nameof(table));
        if (factor == 0)
        {
            table[..TableBytes].Clear();
            return;
        }
        int lf = s_log[factor];
        for (int p = 0; p < 4; p++)
        {
            table[16 * p] = 0;
            table[64 + (16 * p)] = 0;
            for (int v = 1; v < 16; v++)
            {
                ushort r = s_exp[s_log[v << (4 * p)] + lf];
                table[(16 * p) + v] = (byte)r;
                table[64 + (16 * p) + v] = (byte)(r >> 8);
            }
        }
    }

    /// <summary>destination ^= factor · source.</summary>
    public static void MulAdd(Span<byte> destination, ReadOnlySpan<byte> source, ushort factor)
    {
        CheckLengths(destination, source);
        if (factor == 0) return;
        if (factor == 1)
        {
            Xor(destination, source);
            return;
        }
        if (source.Length < 128)
        {
            MulAddDirect(destination, source, factor);
            return;
        }
        Span<byte> table = stackalloc byte[TableBytes];
        BuildTable(factor, table);
        MulAdd(destination, source, table, BestKernel);
    }

    /// <summary>destination ^= factor · source with a table from <see cref="BuildTable"/>.</summary>
    public static void MulAdd(Span<byte> destination, ReadOnlySpan<byte> source, ReadOnlySpan<byte> table, Gf16Kernel kernel)
    {
        CheckLengths(destination, source);
        if (table.Length < TableBytes) throw new ArgumentException("Table too small.", nameof(table));
        int done = kernel switch
        {
            Gf16Kernel.Avx2 when Avx2.IsSupported => MulAddAvx2(destination, source, table),
            Gf16Kernel.Vector128 when Vector128.IsHardwareAccelerated => MulAddVector128(destination, source, table),
            _ => 0,
        };
        if (done < source.Length) MulAddScalar(destination[done..], source[done..], table);
    }

    /// <summary>destination ^= factor · source using the log/antilog tables (no table set-up; for short buffers).</summary>
    public static void MulAddDirect(Span<byte> destination, ReadOnlySpan<byte> source, ushort factor)
    {
        CheckLengths(destination, source);
        if (factor == 0) return;
        int lf = s_log[factor];
        ushort[] exp = s_exp;
        ushort[] log = s_log;
        for (int i = 0; i < source.Length; i += 2)
        {
            int w = source[i] | (source[i + 1] << 8);
            if (w == 0) continue;
            int r = exp[log[w] + lf];
            destination[i] ^= (byte)r;
            destination[i + 1] ^= (byte)(r >> 8);
        }
    }

    public static void Xor(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        if (destination.Length != source.Length) throw new ArgumentException("Length mismatch.", nameof(source));
        ref byte d = ref MemoryMarshal.GetReference(destination);
        ref byte s = ref MemoryMarshal.GetReference(source);
        nuint n = (nuint)source.Length;
        nuint i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 32 <= n; i += 32)
            {
                (Vector256.LoadUnsafe(ref d, i) ^ Vector256.LoadUnsafe(ref s, i)).StoreUnsafe(ref d, i);
            }
        }
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + 16 <= n; i += 16)
            {
                (Vector128.LoadUnsafe(ref d, i) ^ Vector128.LoadUnsafe(ref s, i)).StoreUnsafe(ref d, i);
            }
        }
        for (; i < n; i++) Unsafe.Add(ref d, i) ^= Unsafe.Add(ref s, i);
    }

    /// <summary>values *= factor (element-wise).</summary>
    public static void Scale(Span<ushort> values, ushort factor)
    {
        if (factor == 1) return;
        if (factor == 0)
        {
            values.Clear();
            return;
        }
        int lf = s_log[factor];
        for (int i = 0; i < values.Length; i++)
        {
            ushort v = values[i];
            if (v != 0) values[i] = s_exp[s_log[v] + lf];
        }
    }

    /// <summary>Inverts a square matrix by Gauss-Jordan elimination; null when it is singular.</summary>
    public static ushort[][]? Invert(ushort[][] matrix, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        int n = matrix.Length;
        var rows = new ushort[n][];
        for (int i = 0; i < n; i++)
        {
            if (matrix[i] is null || matrix[i].Length != n) throw new ArgumentException("Matrix must be square.", nameof(matrix));
            var row = new ushort[2 * n];
            matrix[i].CopyTo(row, 0);
            row[n + i] = 1;
            rows[i] = row;
        }

        var options = new ParallelOptions { CancellationToken = ct };
        for (int col = 0; col < n; col++)
        {
            ct.ThrowIfCancellationRequested();
            int pivot = col;
            while (pivot < n && rows[pivot][col] == 0) pivot++;
            if (pivot == n) return null;
            (rows[col], rows[pivot]) = (rows[pivot], rows[col]);
            ushort[] pivotRow = rows[col];
            Scale(pivotRow.AsSpan(col), Inverse(pivotRow[col]));

            int c = col;
            if (n >= 96)
            {
                Parallel.For(0, n, options, r => Eliminate(rows[r], pivotRow, c));
            }
            else
            {
                for (int r = 0; r < n; r++) Eliminate(rows[r], pivotRow, c);
            }
        }

        var inverse = new ushort[n][];
        for (int i = 0; i < n; i++) inverse[i] = rows[i].AsSpan(n).ToArray();
        return inverse;
    }

    private static void Eliminate(ushort[] row, ushort[] pivotRow, int col)
    {
        if (ReferenceEquals(row, pivotRow)) return;
        ushort f = row[col];
        if (f == 0) return;
        MulAdd(MemoryMarshal.AsBytes(row.AsSpan(col)), MemoryMarshal.AsBytes(new ReadOnlySpan<ushort>(pivotRow, col, pivotRow.Length - col)), f);
    }

    private static void CheckLengths(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        if (destination.Length != source.Length) throw new ArgumentException("Length mismatch.", nameof(source));
        if ((source.Length & 1) != 0) throw new ArgumentException("Length must be a multiple of 2.", nameof(source));
    }

    // ---- kernels -------------------------------------------------------------------------------------------------
    // Each 16-bit word w = n3 n2 n1 n0 (nibbles): factor·w = T0[n0] ^ T1[n1] ^ T2[n2] ^ T3[n3]; the SIMD kernels split
    // the words into a low-byte and a high-byte vector, look the nibbles up with byte shuffles (low and high result byte
    // separately) and interleave the result bytes back into words.

    private static int MulAddAvx2(Span<byte> destination, ReadOnlySpan<byte> source, ReadOnlySpan<byte> table)
    {
        int n = source.Length & ~63;
        if (n == 0) return 0;
        ref byte t = ref MemoryMarshal.GetReference(table);
        Vector256<byte> tl0 = Broadcast(ref t, 0), tl1 = Broadcast(ref t, 16), tl2 = Broadcast(ref t, 32), tl3 = Broadcast(ref t, 48);
        Vector256<byte> th0 = Broadcast(ref t, 64), th1 = Broadcast(ref t, 80), th2 = Broadcast(ref t, 96), th3 = Broadcast(ref t, 112);
        Vector256<short> lowBytes = Vector256.Create((short)0x00FF);
        Vector256<byte> nibble = Vector256.Create((byte)0x0F);
        ref byte s = ref MemoryMarshal.GetReference(source);
        ref byte d = ref MemoryMarshal.GetReference(destination);
        for (nuint i = 0; i < (nuint)n; i += 64)
        {
            Vector256<short> a = Vector256.LoadUnsafe(ref s, i).AsInt16();
            Vector256<short> b = Vector256.LoadUnsafe(ref s, i + 32).AsInt16();
            // Per 128-bit lane: [low bytes of a-lane words, low bytes of b-lane words]; undone by UnpackLow/High below.
            Vector256<byte> lo = Avx2.PackUnsignedSaturate(Avx2.And(a, lowBytes), Avx2.And(b, lowBytes));
            Vector256<byte> hi = Avx2.PackUnsignedSaturate(Avx2.ShiftRightLogical(a, 8), Avx2.ShiftRightLogical(b, 8));
            Vector256<byte> n0 = Avx2.And(lo, nibble);
            Vector256<byte> n1 = Avx2.And(Avx2.ShiftRightLogical(lo.AsInt16(), 4).AsByte(), nibble);
            Vector256<byte> n2 = Avx2.And(hi, nibble);
            Vector256<byte> n3 = Avx2.And(Avx2.ShiftRightLogical(hi.AsInt16(), 4).AsByte(), nibble);
            Vector256<byte> rl = Avx2.Xor(
                Avx2.Xor(Avx2.Shuffle(tl0, n0), Avx2.Shuffle(tl1, n1)),
                Avx2.Xor(Avx2.Shuffle(tl2, n2), Avx2.Shuffle(tl3, n3)));
            Vector256<byte> rh = Avx2.Xor(
                Avx2.Xor(Avx2.Shuffle(th0, n0), Avx2.Shuffle(th1, n1)),
                Avx2.Xor(Avx2.Shuffle(th2, n2), Avx2.Shuffle(th3, n3)));
            Avx2.Xor(Vector256.LoadUnsafe(ref d, i), Avx2.UnpackLow(rl, rh)).StoreUnsafe(ref d, i);
            Avx2.Xor(Vector256.LoadUnsafe(ref d, i + 32), Avx2.UnpackHigh(rl, rh)).StoreUnsafe(ref d, i + 32);
        }
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Broadcast(ref byte table, nuint offset)
    {
        Vector128<byte> v = Vector128.LoadUnsafe(ref table, offset);
        return Vector256.Create(v, v);
    }

    private static int MulAddVector128(Span<byte> destination, ReadOnlySpan<byte> source, ReadOnlySpan<byte> table)
    {
        int n = source.Length & ~31;
        if (n == 0) return 0;
        ref byte t = ref MemoryMarshal.GetReference(table);
        Vector128<byte> tl0 = Vector128.LoadUnsafe(ref t, 0), tl1 = Vector128.LoadUnsafe(ref t, 16);
        Vector128<byte> tl2 = Vector128.LoadUnsafe(ref t, 32), tl3 = Vector128.LoadUnsafe(ref t, 48);
        Vector128<byte> th0 = Vector128.LoadUnsafe(ref t, 64), th1 = Vector128.LoadUnsafe(ref t, 80);
        Vector128<byte> th2 = Vector128.LoadUnsafe(ref t, 96), th3 = Vector128.LoadUnsafe(ref t, 112);
        Vector128<ushort> lowBytes = Vector128.Create((ushort)0x00FF);
        Vector128<byte> nibble = Vector128.Create((byte)0x0F);
        ref byte s = ref MemoryMarshal.GetReference(source);
        ref byte d = ref MemoryMarshal.GetReference(destination);
        for (nuint i = 0; i < (nuint)n; i += 32)
        {
            Vector128<ushort> a = Vector128.LoadUnsafe(ref s, i).AsUInt16();
            Vector128<ushort> b = Vector128.LoadUnsafe(ref s, i + 16).AsUInt16();
            Vector128<byte> lo = Vector128.Narrow(a & lowBytes, b & lowBytes);
            Vector128<byte> hi = Vector128.Narrow(Vector128.ShiftRightLogical(a, 8), Vector128.ShiftRightLogical(b, 8));
            Vector128<byte> n0 = lo & nibble;
            Vector128<byte> n1 = Vector128.ShiftRightLogical(lo, 4) & nibble;
            Vector128<byte> n2 = hi & nibble;
            Vector128<byte> n3 = Vector128.ShiftRightLogical(hi, 4) & nibble;
            Vector128<byte> rl = Vector128.ShuffleNative(tl0, n0) ^ Vector128.ShuffleNative(tl1, n1)
                ^ Vector128.ShuffleNative(tl2, n2) ^ Vector128.ShuffleNative(tl3, n3);
            Vector128<byte> rh = Vector128.ShuffleNative(th0, n0) ^ Vector128.ShuffleNative(th1, n1)
                ^ Vector128.ShuffleNative(th2, n2) ^ Vector128.ShuffleNative(th3, n3);
            Vector128<ushort> w0 = Vector128.WidenLower(rl) | Vector128.ShiftLeft(Vector128.WidenLower(rh), 8);
            Vector128<ushort> w1 = Vector128.WidenUpper(rl) | Vector128.ShiftLeft(Vector128.WidenUpper(rh), 8);
            (Vector128.LoadUnsafe(ref d, i) ^ w0.AsByte()).StoreUnsafe(ref d, i);
            (Vector128.LoadUnsafe(ref d, i + 16) ^ w1.AsByte()).StoreUnsafe(ref d, i + 16);
        }
        return n;
    }

    private static void MulAddScalar(Span<byte> destination, ReadOnlySpan<byte> source, ReadOnlySpan<byte> table)
    {
        Span<ushort> nib = stackalloc ushort[64];
        for (int i = 0; i < 64; i++) nib[i] = (ushort)(table[i] | (table[64 + i] << 8));

        int done = 0;
        if (source.Length >= ScalarWideThreshold)
        {
            // Two 256-entry tables (low byte, high byte of the word) and four words per 64-bit load.
            Span<ushort> lo = stackalloc ushort[256];
            Span<ushort> hi = stackalloc ushort[256];
            for (int b = 0; b < 256; b++)
            {
                lo[b] = (ushort)(nib[b & 15] ^ nib[16 + (b >> 4)]);
                hi[b] = (ushort)(nib[32 + (b & 15)] ^ nib[48 + (b >> 4)]);
            }
            done = source.Length & ~7;
            for (int i = 0; i < done; i += 8)
            {
                ulong x = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(i));
                ulong r0 = (ushort)(lo[(int)(x & 0xFF)] ^ hi[(int)((x >> 8) & 0xFF)]);
                ulong r1 = (ushort)(lo[(int)((x >> 16) & 0xFF)] ^ hi[(int)((x >> 24) & 0xFF)]);
                ulong r2 = (ushort)(lo[(int)((x >> 32) & 0xFF)] ^ hi[(int)((x >> 40) & 0xFF)]);
                ulong r3 = (ushort)(lo[(int)((x >> 48) & 0xFF)] ^ hi[(int)(x >> 56)]);
                Span<byte> dst = destination.Slice(i);
                BinaryPrimitives.WriteUInt64LittleEndian(dst, BinaryPrimitives.ReadUInt64LittleEndian(dst) ^ r0 ^ (r1 << 16) ^ (r2 << 32) ^ (r3 << 48));
            }
        }
        for (int i = done; i < source.Length; i += 2)
        {
            int w = source[i] | (source[i + 1] << 8);
            int r = nib[w & 15] ^ nib[16 + ((w >> 4) & 15)] ^ nib[32 + ((w >> 8) & 15)] ^ nib[48 + (w >> 12)];
            destination[i] ^= (byte)r;
            destination[i + 1] ^= (byte)(r >> 8);
        }
    }
}
