using System.Buffers;
using System.Globalization;
using System.Text;
using Gleaner.Core.Nntp;

namespace Gleaner.Tests.Nntp;

public sealed class NntpLineReaderTests
{
    /// <summary>Read sizes from single bytes (every split position) to "everything at once".</summary>
    private static readonly int[] ChunkSizes = { 1, 2, 3, 5, 7, 13, 64, 1000, 1 << 20 };

    private static readonly byte[] CrLf = "\r\n"u8.ToArray();

    private static byte[] Latin1(string s) => Encoding.Latin1.GetBytes(s);

    [Fact]
    public async Task Reads_crlf_and_bare_lf_lines_at_every_chunk_size()
    {
        var data = Latin1("200 hello\r\n201 bare lf\n\r\n\n211 a\rb\r\n223\r\n");
        foreach (int chunk in ChunkSizes)
        {
            using var reader = new NntpLineReader(new TrickleStream(data, chunk));
            var lines = await ReadLinesAsync(reader, 6, maxLength: 1000);
            Assert.Equal(new[] { "200 hello", "201 bare lf", "", "", "211 a\rb", "223" }, lines);
            Assert.Equal(0, reader.Buffered);
            await Assert.ThrowsAsync<EndOfStreamException>(async () => await reader.FillAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task Over_long_lines_are_reported_once_and_skipped()
    {
        var data = Latin1("short\r\n" + new string('x', 100) + "\r\nexactly10!\r\n" + new string('y', 11) + "\nafter\r\n");
        foreach (int chunk in ChunkSizes)
        {
            using var reader = new NntpLineReader(new TrickleStream(data, chunk));
            var lines = await ReadLinesAsync(reader, 5, maxLength: 10);
            Assert.Equal(new[] { "short", "<too long>", "exactly10!", "<too long>", "after" }, lines);
        }
    }

    [Fact]
    public async Task Endless_line_is_reported_before_its_end_arrives()
    {
        // 1 MB without any line end: the reader must give up after ~maxLength bytes, not buffer everything.
        var data = Latin1(new string('z', 1 << 20));
        using var reader = new NntpLineReader(new TrickleStream(data, 4096));
        int fills = 0;
        while (reader.TryReadLine(16 * 1024, out _) == LineReadResult.NeedMore)
        {
            await reader.FillAsync(CancellationToken.None);
            fills++;
        }
        Assert.InRange(fills, 1, 6);
    }

    [Fact]
    public async Task Long_lines_grow_the_buffer_temporarily()
    {
        var longLine = new string('z', 300_000);
        var data = Latin1("a\r\n" + longLine + "\r\nb\r\n" + new string('c', 100) + "\r\n");
        using var reader = new NntpLineReader(new TrickleStream(data, 4096), bufferSize: 1024);
        var lines = await ReadLinesAsync(reader, 4, maxLength: 1_000_000);
        Assert.Equal("a", lines[0]);
        Assert.Equal(longLine, lines[1]);
        Assert.Equal("b", lines[2]);
        Assert.Equal(new string('c', 100), lines[3]);
    }

    [Fact]
    public async Task Block_lines_are_dot_unstuffed_and_end_at_the_terminator()
    {
        var data = Latin1("first\r\n..dotted\r\n.unstuffed\r\n...\r\n\r\nbare\n" + new string('q', 50) +
                          "\r\nlast\r\n.\r\n223 next\r\n");
        foreach (int chunk in ChunkSizes)
        {
            using var reader = new NntpLineReader(new TrickleStream(data, chunk));
            var lines = new List<string>();
            int skipped = 0;
            while (!reader.ReadBlockLines(line => lines.Add(Encoding.Latin1.GetString(line)), 20, ref skipped))
            {
                await reader.FillAsync(CancellationToken.None);
            }
            Assert.Equal(new[] { "first", ".dotted", "unstuffed", "..", "", "bare", "last" }, lines);
            Assert.Equal(1, skipped);
            Assert.Equal(new[] { "223 next" }, await ReadLinesAsync(reader, 1, 100));
        }
    }

    [Fact]
    public async Task Bare_lf_terminator_ends_a_block()
    {
        using var reader = new NntpLineReader(new TrickleStream(Latin1("one\n.\nnext\n"), 1));
        var lines = new List<string>();
        int skipped = 0;
        while (!reader.ReadBlockLines(line => lines.Add(Encoding.Latin1.GetString(line)), 100, ref skipped))
        {
            await reader.FillAsync(CancellationToken.None);
        }
        Assert.Equal(new[] { "one" }, lines);
        Assert.Equal(new[] { "next" }, await ReadLinesAsync(reader, 1, 100));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Data_blocks_round_trip_random_bodies_at_every_chunk_size(bool bareLf)
    {
        var random = new Random(bareLf ? 7 : 3);
        byte[] alphabet = { (byte)'.', (byte)'.', (byte)'\r', (byte)'a', (byte)' ', 0, 0xFF, (byte)'=', (byte)'\t' };
        for (int round = 0; round < 40; round++)
        {
            var lines = new List<byte[]>();
            int count = random.Next(0, 30);
            for (int i = 0; i < count; i++)
            {
                var line = new byte[random.Next(0, 12)];
                for (int j = 0; j < line.Length; j++) line[j] = alphabet[random.Next(alphabet.Length)];
                // With bare LF endings a trailing CR would legitimately read as CRLF.
                if (bareLf && line.Length > 0 && line[^1] == (byte)'\r') line[^1] = (byte)'a';
                lines.Add(line);
            }
            var expected = lines.SelectMany(l => l.Concat(CrLf)).ToArray();
            var wire = Encode(lines, bareLf).Concat(Latin1("223 after\r\n")).ToArray();

            foreach (int chunk in ChunkSizes)
            {
                using var reader = new NntpLineReader(new TrickleStream(wire, chunk), bufferSize: 64);
                var output = new ArrayBufferWriter<byte>();
                long written = await ReadDataBlockAsync(reader, output, long.MaxValue);
                Assert.Equal(expected, output.WrittenSpan.ToArray());
                Assert.Equal(expected.Length, written);
                Assert.Equal(new[] { "223 after" }, await ReadLinesAsync(reader, 1, 100));
            }
        }
    }

    [Fact]
    public async Task Data_block_lines_may_be_longer_than_the_buffer()
    {
        var line = new byte[300_000];
        for (int i = 0; i < line.Length; i++)
        {
            byte b = (byte)(i % 256);
            line[i] = b is (byte)'\r' or (byte)'\n' ? (byte)'x' : b;
        }
        line[0] = (byte)'.';
        var wire = Encode(new[] { line, line }, bareLf: false);
        using var reader = new NntpLineReader(new TrickleStream(wire, 10_000), bufferSize: 4096);
        var output = new ArrayBufferWriter<byte>();
        await ReadDataBlockAsync(reader, output, long.MaxValue);
        Assert.Equal(line.Concat(CrLf).Concat(line).Concat(CrLf).ToArray(), output.WrittenSpan.ToArray());
    }

    [Fact]
    public async Task Data_block_size_limit_is_enforced()
    {
        var wire = Latin1(new string('a', 100) + "\r\n.\r\n");

        using (var exact = new NntpLineReader(new MemoryStream(wire)))
        {
            Assert.Equal(102, await ReadDataBlockAsync(exact, new ArrayBufferWriter<byte>(), 102));
        }

        using var reader = new NntpLineReader(new TrickleStream(wire, 7));
        await Assert.ThrowsAsync<NntpProtocolException>(() => ReadDataBlockAsync(reader, new ArrayBufferWriter<byte>(), 101));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Data_block_size_limit_message_uses_invariant_digit_grouping(bool bareLf)
    {
        // A line that ends in CRLF is copied with its line end; a bare LF is replaced by CRLF, which crosses the limit here.
        var wire = Latin1(bareLf ? new string('a', 1233) + "\n.\n" : new string('a', 2000) + "\r\n.\r\n");
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            using var reader = new NntpLineReader(new MemoryStream(wire));
            var ex = await Assert.ThrowsAsync<NntpProtocolException>(() =>
                ReadDataBlockAsync(reader, new ArrayBufferWriter<byte>(), 1234));
            Assert.Equal("The server response exceeds the limit of 1,234 bytes.", ex.Message);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Fact]
    public async Task Data_block_can_be_discarded()
    {
        using var reader = new NntpLineReader(new TrickleStream(Latin1("abc\r\n..d\n.\r\n205 bye\r\n"), 2));
        Assert.Equal(9, await ReadDataBlockAsync(reader, null, long.MaxValue)); // "abc\r\n" + ".d\r\n"
        Assert.Equal(new[] { "205 bye" }, await ReadLinesAsync(reader, 1, 100));
    }

    [Fact]
    public async Task End_of_stream_inside_a_block_throws()
    {
        using var reader = new NntpLineReader(new TrickleStream(Latin1("partial\r\nno terminator"), 3));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ReadDataBlockAsync(reader, new ArrayBufferWriter<byte>(), long.MaxValue));
    }

    [Fact]
    public async Task Reset_discards_buffered_data_and_dispose_is_final()
    {
        var reader = new NntpLineReader(new MemoryStream(Latin1("one\r\ntwo\r\n")));
        Assert.Equal(new[] { "one" }, await ReadLinesAsync(reader, 1, 100));
        Assert.True(reader.Buffered > 0);

        reader.Reset(new MemoryStream(Latin1("three\r\n")));
        Assert.Equal(0, reader.Buffered);
        Assert.Equal(new[] { "three" }, await ReadLinesAsync(reader, 1, 100));

        reader.Dispose();
        reader.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reader.TryReadLine(100, out _));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await reader.FillAsync(CancellationToken.None));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    /// <summary>Reads <paramref name="count"/> lines; dropped over-long lines appear as "&lt;too long&gt;".</summary>
    private static async Task<List<string>> ReadLinesAsync(NntpLineReader reader, int count, int maxLength)
    {
        var lines = new List<string>();
        while (lines.Count < count)
        {
            if (!TryTakeLine(reader, maxLength, lines)) await reader.FillAsync(CancellationToken.None);
        }
        return lines;
    }

    private static bool TryTakeLine(NntpLineReader reader, int maxLength, List<string> lines)
    {
        switch (reader.TryReadLine(maxLength, out var line))
        {
            case LineReadResult.Line:
                lines.Add(Encoding.Latin1.GetString(line));
                return true;
            case LineReadResult.TooLong:
                lines.Add("<too long>");
                return true;
            default:
                return false;
        }
    }

    private static async Task<long> ReadDataBlockAsync(NntpLineReader reader, IBufferWriter<byte>? output, long maxBytes)
    {
        var state = new DataBlockState(maxBytes);
        while (!reader.ReadDataBlock(output, ref state)) await reader.FillAsync(CancellationToken.None);
        return state.Written;
    }

    /// <summary>NNTP wire form: dot-stuffed lines with CRLF (or bare LF) endings plus the terminator.</summary>
    private static byte[] Encode(IEnumerable<byte[]> lines, bool bareLf)
    {
        var ms = new MemoryStream();
        foreach (var line in lines)
        {
            if (line.Length > 0 && line[0] == (byte)'.') ms.WriteByte((byte)'.');
            ms.Write(line);
            ms.Write(bareLf ? "\n"u8 : "\r\n"u8);
        }
        ms.Write(bareLf ? ".\n"u8 : ".\r\n"u8);
        return ms.ToArray();
    }
}
