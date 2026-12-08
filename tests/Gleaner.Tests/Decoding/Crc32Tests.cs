using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

public sealed class Crc32Tests
{
    [Fact]
    public void Compute_CheckValue()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));
    }

    [Fact]
    public void Compute_Empty_IsZero()
    {
        Assert.Equal(0u, Crc32.Compute(ReadOnlySpan<byte>.Empty));
        Assert.Equal(0u, Crc32.Update(0, ReadOnlySpan<byte>.Empty));
    }

    [Theory]
    [InlineData("a", 0xE8B7BE43u)]
    [InlineData("abc", 0x352441C2u)]
    [InlineData("The quick brown fox jumps over the lazy dog", 0x414FA339u)]
    public void Compute_KnownVectors(string text, uint expected)
    {
        Assert.Equal(expected, Crc32.Compute(Encoding.ASCII.GetBytes(text)));
    }

    [Fact]
    public void Compute_MatchesBitwiseReference_ForAllSmallLengthsAndAlignments()
    {
        var data = TestData.Random(300, seed: 1);
        for (int start = 0; start < 9; start++)
        {
            for (int len = 0; len <= 70; len++)
            {
                var slice = data.AsSpan(start, len);
                Assert.Equal(ReferenceCrc(slice), Crc32.Compute(slice));
            }
        }
    }

    [Fact]
    public void Update_IsIncremental()
    {
        var data = TestData.Random(10_000, seed: 2);
        uint whole = Crc32.Compute(data);
        var rng = new Random(3);
        for (int i = 0; i < 200; i++)
        {
            int a = rng.Next(0, data.Length + 1);
            int b = rng.Next(a, data.Length + 1);
            uint crc = Crc32.Update(0, data.AsSpan(0, a));
            crc = Crc32.Update(crc, data.AsSpan(a, b - a));
            crc = Crc32.Update(crc, data.AsSpan(b));
            Assert.Equal(whole, crc);
        }
    }

    [Fact]
    public void Combine_MatchesDirectComputation_ForRandomSplits()
    {
        var data = TestData.Random(100_000, seed: 4);
        uint whole = Crc32.Compute(data);
        var rng = new Random(5);
        var splits = new List<int> { 0, 1, 7, 8, 9, data.Length - 1, data.Length };
        for (int i = 0; i < 100; i++) splits.Add(rng.Next(0, data.Length + 1));
        foreach (int split in splits)
        {
            uint a = Crc32.Compute(data.AsSpan(0, split));
            uint b = Crc32.Compute(data.AsSpan(split));
            Assert.Equal(whole, Crc32.Combine(a, b, data.Length - split));
        }
    }

    [Fact]
    public void Combine_ManyParts_InOrder_EqualsWholeFileCrc()
    {
        var data = TestData.Random(1_000_003, seed: 6);
        uint combined = 0;
        int offset = 0;
        var rng = new Random(7);
        while (offset < data.Length)
        {
            int len = Math.Min(rng.Next(1, 200_000), data.Length - offset);
            combined = Crc32.Combine(combined, Crc32.Compute(data.AsSpan(offset, len)), len);
            offset += len;
        }
        Assert.Equal(Crc32.Compute(data), combined);
    }

    [Fact]
    public void Combine_WithEmptySecondPart_ReturnsFirst()
    {
        uint a = Crc32.Compute("abc"u8);
        Assert.Equal(a, Crc32.Combine(a, 0, 0));
        Assert.Equal(Crc32.Compute("abc"u8), Crc32.Combine(0, a, 3));
    }

    private static uint ReferenceCrc(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        return ~c;
    }
}
