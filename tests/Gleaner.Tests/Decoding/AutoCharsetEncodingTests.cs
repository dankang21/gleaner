using System.Buffers;
using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

/// <summary>
/// The encoding that <see cref="HeaderDecoder.GetEncoding"/> returns for "us-ascii" and similar labels: UTF-8 up to the
/// first invalid sequence, the fallback from there on. One-shot and streamed decoding must agree for any chunking.
/// </summary>
public sealed class AutoCharsetEncodingTests
{
    static AutoCharsetEncodingTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static Encoding Korean => Encoding.GetEncoding(949);

    private static Encoding Auto(Encoding fallback) => HeaderDecoder.GetEncoding("us-ascii", fallback);

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    public static TheoryData<string> InputNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in Inputs().Keys) data.Add(name);
        return data;
    }

    private static Dictionary<string, byte[]> Inputs() => new()
    {
        ["empty"] = [],
        ["ascii"] = "plain text, nothing special"u8.ToArray(),
        ["utf-8"] = Utf8("한글 본문 ✓ naïve 😀 end"),
        ["cp949"] = Korean.GetBytes("한국어 텍스트입니다. 똠방각하"),
        ["utf-8 then cp949"] = [.. Utf8("é 한 "), .. Korean.GetBytes("한국 텍스트")],
        ["cp949 then utf-8"] = [.. Korean.GetBytes("한국"), .. Utf8(" é 한")],
        ["truncated utf-8"] = Utf8("ab한")[..^1],
        ["truncated 4-byte"] = Utf8("x😀")[..^2],
        ["invalid leads"] = [0x41, 0xC0, 0x80, 0xF5, 0xFF, 0x42],
        ["encoded surrogate"] = [0x61, 0xED, 0xA0, 0x80, 0x62],
        ["overlong"] = [0xE0, 0x80, 0x80, 0x41],
        ["lone continuation"] = [0x80, 0x41, 0x42],
        ["4-byte then broken 4-byte"] = [.. Utf8("😀"), 0xF0, 0x9F, 0x41, 0x42],
        ["latin-1 that starts like utf-8"] = [0xC3, 0xA9, 0x20, 0xE9, 0x74, 0xE9],
    };

    private static IEnumerable<Encoding> Fallbacks() => [Korean, Encoding.Latin1, Encoding.GetEncoding(1252)];

    [Theory]
    [MemberData(nameof(InputNames))]
    public void OneShot_CountsAndCharsAgree(string name)
    {
        var bytes = Inputs()[name];
        foreach (var fallback in Fallbacks())
        {
            var encoding = Auto(fallback);
            string expected = encoding.GetString(bytes);
            Assert.Equal(expected.Length, encoding.GetCharCount(bytes));
            Assert.Equal(expected.Length, encoding.GetCharCount(bytes.AsSpan()));
            var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
            Assert.Equal(expected, new string(chars, 0, encoding.GetChars(bytes, 0, bytes.Length, chars, 0)));
            Assert.Equal(expected, encoding.GetString(bytes.AsSpan()));
        }
    }

    [Fact]
    public void Semantics_Utf8ThenFallbackFromTheFirstInvalidSequence()
    {
        var encoding = Auto(Korean);
        Assert.Equal("한글 본문 ✓ naïve 😀 end", encoding.GetString(Inputs()["utf-8"]));
        Assert.Equal("한국어 텍스트입니다. 똠방각하", encoding.GetString(Inputs()["cp949"]));
        Assert.Equal("é 한 한국 텍스트", encoding.GetString(Inputs()["utf-8 then cp949"]));
        // C3 A9 is valid UTF-8 ("é"); the switch happens at the first invalid sequence, E9 74.
        Assert.Equal("é été", Auto(Encoding.Latin1).GetString(Inputs()["latin-1 that starts like utf-8"]));
        Assert.Equal("abí\u0095", Auto(Encoding.Latin1).GetString(Inputs()["truncated utf-8"]));
    }

    [Theory]
    [MemberData(nameof(InputNames))]
    public void Decoder_AnyTwoChunkSplit_MatchesGetString(string name)
    {
        var bytes = Inputs()[name];
        foreach (var fallback in Fallbacks())
        {
            var encoding = Auto(fallback);
            string expected = encoding.GetString(bytes);
            for (int split = 0; split <= bytes.Length; split++)
            {
                var decoder = encoding.GetDecoder();
                var sb = new StringBuilder();
                Decode(encoding, decoder, bytes.AsSpan(0, split), flush: false, sb);
                Decode(encoding, decoder, bytes.AsSpan(split), flush: true, sb);
                Assert.True(expected == sb.ToString(), $"{name}, fallback {fallback.WebName}, split at {split}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(InputNames))]
    public void Decoder_ByteByByte_MatchesGetString(string name)
    {
        var bytes = Inputs()[name];
        foreach (var fallback in Fallbacks())
        {
            var encoding = Auto(fallback);
            var decoder = encoding.GetDecoder();
            var sb = new StringBuilder();
            for (int i = 0; i < bytes.Length; i++) Decode(encoding, decoder, bytes.AsSpan(i, 1), flush: false, sb);
            Decode(encoding, decoder, ReadOnlySpan<byte>.Empty, flush: true, sb);
            Assert.Equal(encoding.GetString(bytes), sb.ToString());
        }
    }

    /// <summary>Checks that GetCharCount predicts GetChars without changing the state, and the GetMaxCharCount bound.</summary>
    private static void Decode(Encoding encoding, Decoder decoder, ReadOnlySpan<byte> chunk, bool flush, StringBuilder sb)
    {
        int predicted = decoder.GetCharCount(chunk, flush);
        Assert.Equal(predicted, decoder.GetCharCount(chunk, flush));
        var chars = new char[encoding.GetMaxCharCount(chunk.Length)]; // GetChars throws when the bound is too small
        int n = decoder.GetChars(chunk, chars, flush);
        Assert.Equal(predicted, n);
        sb.Append(chars, 0, n);
    }

    [Theory]
    [MemberData(nameof(InputNames))]
    public void StreamReader_SmallBuffers_MatchGetString(string name)
    {
        foreach (var fallback in Fallbacks())
        {
            var encoding = Auto(fallback);
            for (int shift = 0; shift < 4; shift++)
            {
                // Repeated so that chunk boundaries fall at every offset of the input; the shift moves them further.
                var bytes = TestData.Concat(new byte[shift].Select(_ => (byte)'x').ToArray(),
                    Enumerable.Repeat(Inputs()[name], 300).SelectMany(b => b).ToArray());
                using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 128);
                Assert.Equal(encoding.GetString(bytes), reader.ReadToEnd());
            }
        }
    }

    [Theory]
    [MemberData(nameof(InputNames))]
    public void MultiSegmentSequence_MatchesGetString(string name)
    {
        var bytes = Inputs()[name];
        foreach (var fallback in Fallbacks())
        {
            var encoding = Auto(fallback);
            for (int split = 1; split < bytes.Length; split++)
            {
                var sequence = Segment.Create(bytes.AsMemory(0, split), bytes.AsMemory(split));
                Assert.Equal(encoding.GetString(bytes), encoding.GetString(sequence));
            }
        }
    }

    [Theory]
    [MemberData(nameof(InputNames))]
    public void Convert_SmallOutputBuffer_MatchesGetString(string name)
    {
        var bytes = Inputs()[name];
        foreach (var fallback in Fallbacks())
        {
            var encoding = Auto(fallback);
            var decoder = encoding.GetDecoder();
            var chars = new char[8];
            var sb = new StringBuilder();
            int offset = 0;
            while (offset < bytes.Length)
            {
                decoder.Convert(bytes, offset, bytes.Length - offset, chars, 0, chars.Length, flush: false, out int used, out int written, out _);
                Assert.True(used > 0);
                sb.Append(chars, 0, written);
                offset += used;
            }
            decoder.Convert(Array.Empty<byte>(), 0, 0, chars, 0, chars.Length, flush: true, out int none, out int last, out bool completed);
            sb.Append(chars, 0, last);

            Assert.Equal(0, none);
            Assert.True(completed);
            Assert.Equal(encoding.GetString(bytes), sb.ToString());
        }
    }

    [Fact]
    public void Convert_ReportsIncompleteState()
    {
        var decoder = Auto(Encoding.Latin1).GetDecoder();
        var chars = new char[8];
        byte[] han = Utf8("한");

        decoder.Convert(han, 0, 2, chars, 0, chars.Length, flush: false, out int used, out int written, out bool completed);
        Assert.Equal((2, 0, false), (used, written, completed)); // a carried, incomplete sequence

        decoder.Convert(han, 2, 1, chars, 0, chars.Length, flush: false, out used, out written, out completed);
        Assert.Equal((1, 1, true), (used, written, completed));
        Assert.Equal('한', chars[0]);

        Assert.Throws<ArgumentException>(() =>
            decoder.Convert("A"u8.ToArray(), 0, 1, chars, 0, 0, flush: true, out _, out _, out _)); // no room for anything
    }

    [Fact]
    public void Decoder_CountingDoesNotChangeState_AndResetClearsIt()
    {
        var encoding = Auto(Encoding.Latin1);
        var decoder = encoding.GetDecoder();
        byte[] han = Utf8("한");
        var chars = new char[16];

        Assert.Equal(0, decoder.GetChars(han, 0, 1, chars, 0, flush: false));
        Assert.Equal(2, decoder.GetCharCount([0x41], 0, 1, flush: true));  // the carried byte is invalid with "A": fallback
        Assert.Equal(1, decoder.GetCharCount(han, 1, 2, flush: true));
        Assert.Equal(1, decoder.GetChars(han, 1, 2, chars, 0, flush: true));
        Assert.Equal('한', chars[0]);

        Assert.Equal(1, decoder.GetChars([0xFF], 0, 1, chars, 0, flush: false)); // switched to the fallback
        Assert.Equal(3, decoder.GetChars(han, 0, 3, chars, 0, flush: true));     // Latin-1 from now on
        decoder.Reset();
        Assert.Equal(1, decoder.GetChars(han, 0, 3, chars, 0, flush: true));     // UTF-8 again
        Assert.Equal('한', chars[0]);

        Assert.Equal(0, decoder.GetChars(han, 0, 2, chars, 0, flush: false));
        decoder.Reset();
        Assert.Equal(1, decoder.GetChars([0x41], 0, 1, chars, 0, flush: true));  // the carried bytes are gone
        Assert.Equal('A', chars[0]);
    }

    [Fact]
    public void Decoder_OutputTooSmall_ThrowsWithoutChangingState()
    {
        var decoder = Auto(Encoding.Latin1).GetDecoder();
        byte[] text = Utf8("abc한");
        Assert.Throws<ArgumentException>(() => decoder.GetChars(text, 0, text.Length, new char[2], 0, flush: true));
        var chars = new char[8];
        Assert.Equal(4, decoder.GetChars(text, 0, text.Length, chars, 0, flush: true));
        Assert.Equal("abc한", new string(chars, 0, 4));
    }

    [Fact]
    public void Encoder_IsUtf8_AndCarriesSplitSurrogatePairs()
    {
        var encoding = Auto(Korean);
        const string text = "a😀b 한";
        Assert.Equal(Utf8(text), encoding.GetBytes(text));
        Assert.Equal(Utf8(text).Length, encoding.GetByteCount(text));

        var encoder = encoding.GetEncoder();
        var bytes = new byte[32];
        int n = encoder.GetBytes(text.AsSpan(0, 2), bytes, flush: false); // "a" + the high surrogate
        n += encoder.GetBytes(text.AsSpan(2), bytes.AsSpan(n), flush: true);
        Assert.Equal(Utf8(text), bytes[..n]);
    }

    [Fact]
    public void NestedAutoFallback_IsNotWrappedAgain()
    {
        var auto = Auto(Korean);
        Assert.Same(auto, Auto(auto));
        Assert.Same(auto, HeaderDecoder.GetEncoding("unknown-8bit", auto));
        Assert.Equal("한국", Auto(auto).GetString(Korean.GetBytes("한국")));
        Assert.Equal(auto, HeaderDecoder.GetEncoding("ascii", Korean));
        Assert.NotEqual(auto, Auto(Encoding.Latin1));
    }

    [Fact]
    public void HeaderWords_KeepTheWholeTextRule()
    {
        // Encoded words and article text labelled us-ascii use DecodeRaw: one encoding for the whole text.
        byte[] mixed = [.. Utf8("é"), 0xE9];
        string word = "=?us-ascii?B?" + System.Convert.ToBase64String(mixed) + "?=";
        Assert.Equal(HeaderDecoder.DecodeRaw(mixed), HeaderDecoder.DecodeEncodedWords(word));
    }

    [Fact]
    public void GetMaxCharCount_RejectsNegativeAndCoversCarriedBytes()
    {
        var encoding = Auto(Encoding.Latin1);
        Assert.Throws<ArgumentOutOfRangeException>(() => encoding.GetMaxCharCount(-1));
        Assert.True(encoding.GetMaxCharCount(0) >= 3);
        Assert.True(encoding.GetMaxCharCount(100) >= 103);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        private Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public static ReadOnlySequence<byte> Create(ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second)
        {
            var head = new Segment(first, 0);
            var tail = new Segment(second, first.Length);
            head.Next = tail;
            return new ReadOnlySequence<byte>(head, 0, tail, second.Length);
        }
    }
}
