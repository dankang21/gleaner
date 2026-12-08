using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class GaloisTests
{
    /// <summary>c_i = 2^n_i for n = 1, 2, 4, 7, 8, 11, 13, 14, 16, 19, 22, 23, 26, 28, 29, 31 (computed by hand, poly 0x1100B).</summary>
    private static readonly ushort[] FirstConstants = [2, 4, 16, 128, 256, 2048, 8192, 16384, 4107, 32856, 17132, 34264, 28396, 43963, 18301, 3583];

    [Fact]
    public void FirstInputConstants_MatchHardCodedValues()
    {
        int[] logs = [1, 2, 4, 7, 8, 11, 13, 14, 16, 19, 22, 23, 26, 28, 29, 31];
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(FirstConstants[i], Gf16.InputSliceConstant(i));
            Assert.Equal(logs[i], Gf16.InputSliceLog(i));
        }
        Assert.Equal(FirstConstants, NaivePar2.Constants(16));
    }

    [Fact]
    public void InputConstants_CoverExactlyTheExponentsCoprimeWith65535()
    {
        int previous = 0;
        for (int i = 0; i < Gf16.MaxInputSlices; i++)
        {
            int n = Gf16.InputSliceLog(i);
            Assert.True(n > previous);
            Assert.Equal(1, NaivePar2.Gcd(n, 65535));
            previous = n;
        }
        Assert.True(previous < 65535);
        Assert.Equal(Gf16.MaxInputSlices, Enumerable.Range(1, 65534).Count(n => NaivePar2.Gcd(n, 65535) == 1));

        ushort[] naive = NaivePar2.Constants(Gf16.MaxInputSlices);
        foreach (int i in new[] { 16, 100, 1000, 20000, 32767 }) Assert.Equal(naive[i], Gf16.InputSliceConstant(i));
        foreach (int i in new[] { 0, 1, 15, 4000, 32767 })
        {
            foreach (int e in new[] { 0, 1, 2, 100, 65534 }) Assert.Equal(NaivePar2.Pow(naive[i], e), Gf16.SliceFactor(i, e));
        }
    }

    [Fact]
    public void Multiply_MatchesBitwiseReference()
    {
        ushort[] edge = [0, 1, 2, 3, 0x8000, 0xFFFF, 0x100B, 0x1234];
        foreach (ushort a in edge)
        {
            foreach (ushort b in edge) Assert.Equal(NaivePar2.Mul(a, b), Gf16.Multiply(a, b));
        }
        var random = new Random(1);
        int mismatches = 0;
        for (int i = 0; i < 200_000; i++)
        {
            ushort a = (ushort)random.Next(65536);
            ushort b = (ushort)random.Next(65536);
            if (NaivePar2.Mul(a, b) != Gf16.Multiply(a, b)) mismatches++;
        }
        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void InverseAndDivide_AreConsistentForEveryElement()
    {
        var random = new Random(2);
        for (int a = 1; a < 65536; a++)
        {
            ushort inverse = Gf16.Inverse((ushort)a);
            Assert.Equal(1, NaivePar2.Mul(a, inverse));
            ushort b = (ushort)random.Next(1, 65536);
            Assert.Equal((ushort)a, Gf16.Divide(Gf16.Multiply((ushort)a, b), b));
        }
        Assert.Equal(0, Gf16.Divide(0, 7));
        Assert.Throws<DivideByZeroException>(() => Gf16.Inverse(0));
        Assert.Throws<DivideByZeroException>(() => Gf16.Divide(5, 0));
    }

    [Fact]
    public void LogAndExp_AreInverse()
    {
        for (int a = 1; a < 65536; a++) Assert.Equal(a, Gf16.Exp(Gf16.Log((ushort)a)));
        for (int n = 0; n < 65535; n++) Assert.Equal(n, Gf16.Log(Gf16.Exp(n)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Gf16.Log(0));
    }

    [Fact]
    public void Generator_HasOrder65535()
    {
        var seen = new HashSet<ushort>();
        for (int n = 0; n < 65535; n++) Assert.True(seen.Add(Gf16.Exp(n)), $"2^{n} repeats an earlier power");
        Assert.DoesNotContain((ushort)0, seen);
        Assert.Equal(1, Gf16.Exp(65535));
        Assert.Equal(1, NaivePar2.Pow(2, 65535));
        foreach (int p in new[] { 3, 5, 17, 257 }) Assert.NotEqual(1, NaivePar2.Pow(2, 65535 / p));

        Assert.Equal(NaivePar2.Pow(0x1234, 777), Gf16.Power(0x1234, 777));
        Assert.Equal(1, Gf16.Power(0, 0));
        Assert.Equal(0, Gf16.Power(0, 5));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MulAddKernels_MatchReference(int kernelIndex)
    {
        var kernel = (Gf16Kernel)kernelIndex;
        if (!Gf16.IsSupported(kernel)) return; // instruction set not available on this machine
        var random = new Random(10 + kernelIndex);
        int[] lengths = [0, 2, 14, 30, 32, 62, 64, 66, 126, 128, 130, 1000, 2046, 2048, 2050, 4098, 65536 + 34];
        ushort[] factors = [0, 1, 2, 3, 0x8000, 0xFFFF, 0x100B, (ushort)random.Next(65536), (ushort)random.Next(65536)];
        var table = new byte[Gf16.TableBytes];
        foreach (int length in lengths)
        {
            foreach (ushort factor in factors)
            {
                byte[] source = TestData.Random(length, random.Next());
                byte[] destination = TestData.Random(length, random.Next());
                byte[] expected = Reference(destination, source, factor);
                Gf16.BuildTable(factor, table);
                Gf16.MulAdd(destination, source, table, kernel);
                Assert.Equal(expected, destination);
            }
        }
    }

    [Fact]
    public void ConvenienceOverloads_MatchReference()
    {
        var random = new Random(20);
        foreach (int length in new[] { 0, 2, 64, 126, 128, 1024, 3000 })
        {
            foreach (ushort factor in new ushort[] { 0, 1, 7, 0xFFFF })
            {
                byte[] source = TestData.Random(length, random.Next());
                byte[] destination = TestData.Random(length, random.Next());
                byte[] expected = Reference(destination, source, factor);
                byte[] a = (byte[])destination.Clone();
                Gf16.MulAdd(a, source, factor);
                Assert.Equal(expected, a);
                byte[] b = (byte[])destination.Clone();
                Gf16.MulAddDirect(b, source, factor);
                Assert.Equal(expected, b);
            }
            byte[] x = TestData.Random(length, 1);
            byte[] y = TestData.Random(length, 2);
            byte[] xor = x.Zip(y, (p, q) => (byte)(p ^ q)).ToArray();
            Gf16.Xor(x, y);
            Assert.Equal(xor, x);
        }

        Assert.Throws<ArgumentException>(() => Gf16.MulAdd(new byte[4], new byte[6], 3));
        Assert.Throws<ArgumentException>(() => Gf16.MulAdd(new byte[3], new byte[3], 3));
        ushort[] values = [0, 1, 2, 0xFFFF];
        Gf16.Scale(values, 3);
        Assert.Equal(new ushort[] { 0, 3, NaivePar2.Mul(2, 3), NaivePar2.Mul(0xFFFF, 3) }, values);
    }

    [Fact]
    public void Invert_ReturnsTheInverse_OrNullWhenSingular()
    {
        var random = new Random(30);
        foreach (int n in new[] { 1, 2, 5, 17, 100 })
        {
            // The repair matrix A[j][k] = c_k^e_j with consecutive exponents is a Vandermonde matrix: always invertible.
            int firstExponent = random.Next(0, 1000);
            int[] columns = Enumerable.Range(0, 2000).OrderBy(_ => random.Next()).Take(n).ToArray();
            var matrix = new ushort[n][];
            for (int j = 0; j < n; j++)
            {
                matrix[j] = new ushort[n];
                for (int k = 0; k < n; k++) matrix[j][k] = Gf16.SliceFactor(columns[k], firstExponent + j);
            }
            ushort[][]? inverse = Gf16.Invert(matrix);
            Assert.NotNull(inverse);
            for (int r = 0; r < n; r++)
            {
                for (int c = 0; c < n; c++)
                {
                    int sum = 0;
                    for (int k = 0; k < n; k++) sum ^= NaivePar2.Mul(matrix[r][k], inverse[k][c]);
                    Assert.Equal(r == c ? 1 : 0, sum);
                }
            }
        }

        Assert.Null(Gf16.Invert([[1, 2, 3], [4, 5, 6], [1, 2, 3]]));
        Assert.Null(Gf16.Invert([[0]]));
        Assert.Throws<ArgumentException>(() => Gf16.Invert([[1, 2], [3]]));
    }

    private static byte[] Reference(byte[] destination, byte[] source, ushort factor)
    {
        byte[] result = (byte[])destination.Clone();
        for (int i = 0; i < source.Length; i += 2)
        {
            ushort p = NaivePar2.Mul(factor, source[i] | (source[i + 1] << 8));
            result[i] ^= (byte)p;
            result[i + 1] ^= (byte)(p >> 8);
        }
        return result;
    }
}
