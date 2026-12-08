using System.Buffers;
using System.Diagnostics;
using Gleaner.Core.Decoding;
using Xunit.Abstractions;

namespace Gleaner.Tests.Decoding;

public sealed class YEncThroughputTests
{
    private readonly ITestOutputHelper _output;

    public YEncThroughputTests(ITestOutputHelper output) => _output = output;

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void Decode50MB_IsFast()
    {
        const int size = 50 * 1024 * 1024;
        var data = TestData.Random(size, seed: 50);
        var body = YEnc.Encode(data, "big.bin", size, 1, 1, 0);

        // Warm-up (JIT) on a small body.
        Assert.NotNull(YEnc.TryDecode(YEnc.Encode(data.AsSpan(0, 100_000), "w", 100_000, 1, 1, 0), new ArrayBufferWriter<byte>()));

        var writer = new ArrayBufferWriter<byte>(size + 4096);
        var sw = Stopwatch.StartNew();
        var part = YEnc.TryDecode(body, writer);
        sw.Stop();

        Assert.NotNull(part);
        Assert.Equal(size, part.DataLength);
        Assert.False(part.CrcMismatch);
        Assert.True(writer.WrittenSpan.SequenceEqual(data));

        double mbPerSecond = size / 1048576.0 / Math.Max(sw.Elapsed.TotalSeconds, 1e-9);
        _output.WriteLine($"yEnc decode of {size / 1048576} MB ({body.Length / 1048576.0:F1} MB encoded) incl. CRC32: " +
                          $"{sw.Elapsed.TotalMilliseconds:F0} ms = {mbPerSecond:F0} MB/s");
        Assert.True(sw.Elapsed < TestTiming.Limit(5_000), $"Decoding took {sw.Elapsed}.");
    }
}
