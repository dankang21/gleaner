using System.Buffers;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

public sealed class BodyDecoderTests
{
    [Fact]
    public void YEncBody_IsDecoded()
    {
        var data = TestData.Random(10_000, seed: 1);
        var part = BodyDecoder.Decode(YEnc.Encode(data, "y.bin", data.Length, 1, 1, 0), out byte[] decoded);
        Assert.NotNull(part);
        Assert.Equal(BodyEncoding.YEnc, part.Encoding);
        Assert.Equal(data, decoded);
    }

    [Fact]
    public void UUBody_IsDecoded()
    {
        var data = TestData.Random(10_000, seed: 2);
        var part = BodyDecoder.Decode(UUEncoding.Encode(data, "u.bin"), out byte[] decoded);
        Assert.NotNull(part);
        Assert.Equal(BodyEncoding.UUEncode, part.Encoding);
        Assert.Equal("u.bin", part.FileName);
        Assert.Equal(data, decoded);
    }

    [Fact]
    public void YEncWins_WhenBothArePresent()
    {
        var uu = UUEncoding.Encode(TestData.Random(100, seed: 3), "u.bin");
        var yData = TestData.Random(100, seed: 4);
        var body = TestData.Concat(uu, YEnc.Encode(yData, "y.bin", yData.Length, 1, 1, 0));

        var part = BodyDecoder.Decode(body, out byte[] decoded);

        Assert.Equal(BodyEncoding.YEnc, part!.Encoding);
        Assert.Equal(yData, decoded);
    }

    [Fact]
    public void HeaderlessUU_OnlyWhenAllowed()
    {
        var data = TestData.Random(45 * 20, seed: 5);
        var lines = TestData.Lines(UUEncoding.Encode(data, "x"));
        var body = TestData.Bytes(string.Concat(lines.Skip(1).Take(20).Select(l => l + "\r\n")));

        Assert.Null(BodyDecoder.Decode(body, out byte[] none));
        Assert.Empty(none);

        var part = BodyDecoder.Decode(body, out byte[] decoded, allowHeaderlessUU: true);
        Assert.Equal(BodyEncoding.UUEncode, part!.Encoding);
        Assert.Equal(data, decoded);
    }

    [Fact]
    public void PlainText_ReturnsNull_AndWritesNothing()
    {
        var writer = new ArrayBufferWriter<byte>();
        var text = "Hello,\r\nno binaries in here.\r\n=y is not yEnc\r\nbegin with a word\r\n"u8;
        Assert.Null(BodyDecoder.Decode(text, writer, allowHeaderlessUU: true));
        Assert.Equal(0, writer.WrittenCount);
        Assert.Null(BodyDecoder.Decode(ReadOnlySpan<byte>.Empty, out byte[] data, allowHeaderlessUU: true));
        Assert.Empty(data);
    }

    [Fact]
    public void Decode_IntoCallerWriter_AppendsAfterExistingData()
    {
        var writer = new ArrayBufferWriter<byte>();
        writer.Write("prefix"u8);
        var part = BodyDecoder.Decode(YEnc.Encode("abc"u8, "a", 3, 1, 1, 0), writer);
        Assert.Equal(3, part!.DataLength);
        Assert.Equal("prefixabc"u8.ToArray(), writer.WrittenSpan.ToArray());
    }
}
