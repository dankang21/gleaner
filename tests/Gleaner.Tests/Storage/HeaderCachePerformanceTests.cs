using System.Diagnostics;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Storage;
using Xunit.Abstractions;

namespace Gleaner.Tests.Storage;

[Collection(StoragePerformanceCollection.Name)]
public sealed class HeaderCachePerformanceTests(ITestOutputHelper output)
{
    private static readonly Guid Server = Guid.NewGuid();

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void MillionHeaders_In20kBlocks_AppendAndLoadQuickly_AndCompressWell()
    {
        const int Total = 1_000_000, Chunk = 20_000;
        using var dir = new TestDirectory();
        var cache = new HeaderCache(dir.CreatePaths());

        // Warm up JIT and pools outside the measurement.
        cache.Append(Server, "warmup", HeaderCacheTests.CreateHeaders(1, 2000, 1));
        cache.Load(Server, "warmup", _ => { });

        long rawBytes = 0, expectedSum = 0;
        var appendTime = TimeSpan.Zero;
        for (int first = 1; first <= Total; first += Chunk)
        {
            var chunk = HeaderCacheTests.CreateHeaders(first, Chunk, first);
            foreach (var h in chunk)
            {
                rawBytes += 8 + 8 + 4 + 4 + Encoding.UTF8.GetByteCount(h.Subject) + Encoding.UTF8.GetByteCount(h.From)
                    + Encoding.UTF8.GetByteCount(h.MessageId);
                expectedSum += h.Number ^ h.Bytes;
            }
            var sw = Stopwatch.StartNew();
            cache.Append(Server, "alt.binaries.big", chunk);
            appendTime += sw.Elapsed;
        }

        long sum = 0;
        int lastSubjectLength = 0;
        var load = Stopwatch.StartNew();
        int count = cache.Load(Server, "alt.binaries.big", h =>
        {
            sum += h.Number ^ h.Bytes;
            lastSubjectLength = h.Subject.Length;
        });
        load.Stop();

        long fileSize = cache.GetSize(Server, "alt.binaries.big");
        output.WriteLine($"append {appendTime.TotalMilliseconds:F0} ms, load {load.Elapsed.TotalMilliseconds:F0} ms, " +
            $"file {fileSize:N0} bytes, raw {rawBytes:N0} bytes, ratio {(double)rawBytes / fileSize:F1}x");

        Assert.Equal(Total, count);
        Assert.Equal(expectedSum, sum);
        Assert.True(lastSubjectLength > 50);
        Assert.True(fileSize * 4 < rawBytes, $"file {fileSize} bytes is not much smaller than raw {rawBytes} bytes");
        Assert.True(appendTime + load.Elapsed < TestTiming.Limit(15_000), $"append {appendTime}, load {load.Elapsed}");
    }
}
