using System.Text;
using Gleaner.Core.Nntp;

namespace Gleaner.Tests.Nntp;

public sealed class OverviewParserTests
{
    private static byte[] Bytes(string latin1) => Encoding.Latin1.GetBytes(latin1);

    [Fact]
    public void Parses_complete_line()
    {
        var line = Encoding.UTF8.GetBytes(
            "12345\t\"file.rar\" yEnc (1/50)\tPoster <p@example.com>\tSat, 04 Dec 2026 12:34:56 +0000\t<part1of50.abc@example.com>\t<ref@x>\t765432\t5890\tXref: news.example alt.binaries.test:12345");

        Assert.True(OverviewParser.TryParse(line, out var h));
        Assert.Equal(12345, h.Number);
        Assert.Equal("\"file.rar\" yEnc (1/50)", h.Subject);
        Assert.Equal("Poster <p@example.com>", h.From);
        Assert.Equal(new DateTime(2026, 12, 4, 12, 34, 56, DateTimeKind.Utc), h.DateUtc);
        Assert.Equal(DateTimeKind.Utc, h.DateUtc.Kind);
        Assert.Equal("part1of50.abc@example.com", h.MessageId);
        Assert.Equal(765432, h.Bytes);
        Assert.Equal(5890, h.Lines);
    }

    [Fact]
    public void Decodes_utf8_subjects_when_valid()
    {
        var line = Encoding.UTF8.GetBytes("1\tÜnïcödé ☃ 日本語\tJörg <j@x>\t\t<a@b>\t\t10\t1");
        Assert.True(OverviewParser.TryParse(line, out var h));
        Assert.Equal("Ünïcödé ☃ 日本語", h.Subject);
        Assert.Equal("Jörg <j@x>", h.From);
    }

    [Fact]
    public void Falls_back_to_latin1_for_invalid_utf8()
    {
        // "Café Müller" in ISO-8859-1: é = E9, ü = FC (invalid as UTF-8).
        var line = Bytes("2\tCafé Müller\tJörg <j@x>\t\t<b@c>\t\t1\t1");
        Assert.True(OverviewParser.TryParse(line, out var h));
        Assert.Equal("Café Müller", h.Subject);
        Assert.Equal("Jörg <j@x>", h.From);
    }

    [Fact]
    public void Default_fallback_is_windows_1252()
    {
        // 0x93/0x94 are curly quotes and 0x80 is the euro sign in Windows-1252 (invisible C1 controls in ISO-8859-1).
        byte[] line = [(byte)'1', (byte)'\t', 0x93, (byte)'Q', 0x94, (byte)' ', 0x80, (byte)' ', 0xE9, (byte)'\t', (byte)'x'];
        Assert.True(OverviewParser.TryParse(line, out var h));
        Assert.Equal("“Q” € é", h.Subject);
        Assert.Equal("x", h.From);
    }

    [Fact]
    public void Tolerates_missing_trailing_fields_and_empty_fields()
    {
        Assert.True(OverviewParser.TryParse("77"u8, out var onlyNumber));
        Assert.Equal(77, onlyNumber.Number);
        Assert.Equal("", onlyNumber.Subject);
        Assert.Equal("", onlyNumber.MessageId);
        Assert.Equal(DateTime.MinValue, onlyNumber.DateUtc);
        Assert.Equal(0, onlyNumber.Bytes);

        Assert.True(OverviewParser.TryParse("78\tsubject only"u8, out var subjectOnly));
        Assert.Equal("subject only", subjectOnly.Subject);
        Assert.Equal("", subjectOnly.From);

        Assert.True(OverviewParser.TryParse("79\t\t\t\t\t\t\t"u8, out var empty));
        Assert.Equal(79, empty.Number);
        Assert.Equal(0, empty.Bytes);
        Assert.Equal(0, empty.Lines);

        Assert.True(OverviewParser.TryParse("80\ts\tf\tgarbage date\t<id@x>\t\t\t"u8, out var badDate));
        Assert.Equal(DateTime.MinValue, badDate.DateUtc);
        Assert.Equal("id@x", badDate.MessageId);
    }

    [Fact]
    public void Ignores_extra_fields()
    {
        Assert.True(OverviewParser.TryParse("5\ts\tf\t4 Dec 2026 10:00 GMT\t<x@y>\t\t100\t2\tXref: a b:5\tX-Extra: 1\t\t"u8, out var h));
        Assert.Equal(100, h.Bytes);
        Assert.Equal(2, h.Lines);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\t")]
    [InlineData("abc\tsubject")]
    [InlineData("-5\tsubject")]
    [InlineData("12a\tsubject")]
    [InlineData("99999999999999999999999\tsubject")]
    [InlineData(" \tsubject")]
    public void Rejects_lines_without_valid_number(string line)
    {
        Assert.False(OverviewParser.TryParse(Encoding.UTF8.GetBytes(line), out var h));
        Assert.Null(h);
    }

    [Fact]
    public void Clamps_and_defaults_sizes()
    {
        Assert.True(OverviewParser.TryParse("1\ts\tf\td\t<m>\t\t99999999999999\t-3"u8, out var h));
        Assert.Equal(int.MaxValue, h.Bytes);
        Assert.Equal(0, h.Lines);

        Assert.True(OverviewParser.TryParse("2\ts\tf\td\t<m>\t\tBytes: 1234\t Lines: 12 "u8, out var named));
        Assert.Equal(1234, named.Bytes);
        Assert.Equal(12, named.Lines);

        Assert.True(OverviewParser.TryParse("3\ts\tf\td\t<m>\t\tabc\t12abc"u8, out var junk));
        Assert.Equal(0, junk.Bytes);
        Assert.Equal(12, junk.Lines);
    }

    [Fact]
    public void Accepts_large_article_numbers_and_whitespace_around_fields()
    {
        Assert.True(OverviewParser.TryParse(" 9223372036854775807 \t  Subject with spaces  \t from \t\t  <id@host>  "u8, out var h));
        Assert.Equal(long.MaxValue, h.Number);
        Assert.Equal("Subject with spaces", h.Subject);
        Assert.Equal("from", h.From);
        Assert.Equal("id@host", h.MessageId);
    }

    [Fact]
    public void Strips_only_outer_angle_brackets_and_handles_missing_ones()
    {
        Assert.True(OverviewParser.TryParse("1\ts\tf\td\tno-brackets@x"u8, out var a));
        Assert.Equal("no-brackets@x", a.MessageId);
        Assert.True(OverviewParser.TryParse("1\ts\tf\td\t<only-open@x"u8, out var b));
        Assert.Equal("only-open@x", b.MessageId);
        Assert.True(OverviewParser.TryParse("1\ts\tf\td\t<>"u8, out var c));
        Assert.Equal("", c.MessageId);
    }

    [Fact]
    public void Replaces_control_characters_in_text_fields()
    {
        var line = Bytes("1\tA\u0000B\u0001C\u001fD\tx\u0007y\t\t<m@x>\t\t1\t1");
        Assert.True(OverviewParser.TryParse(line, out var h));
        Assert.Equal("A B C D", h.Subject);
        Assert.Equal("x y", h.From);
    }

    [Fact]
    public void Survives_random_garbage()
    {
        var random = new Random(42);
        var buffer = new byte[300];
        for (int i = 0; i < 5000; i++)
        {
            int len = random.Next(buffer.Length);
            random.NextBytes(buffer.AsSpan(0, len));
            if (i % 2 == 0 && len > 0) buffer[0] = (byte)'1';
            for (int j = 0; j < len; j++) if (random.Next(8) == 0) buffer[j] = (byte)'\t';
            if (OverviewParser.TryParse(buffer.AsSpan(0, len), out var h)) Assert.NotNull(h.Subject);
        }
    }

    [Fact]
    public void Very_long_date_field_is_handled()
    {
        var line = Encoding.ASCII.GetBytes("1\ts\tf\t" + new string('x', 100_000) + "\t<m@x>\t\t1\t1");
        Assert.True(OverviewParser.TryParse(line, out var h));
        Assert.Equal(DateTime.MinValue, h.DateUtc);
        Assert.Equal("m@x", h.MessageId);
    }

    [Fact]
    public void Long_subject_and_from_are_cut_and_an_over_long_message_id_is_dropped()
    {
        // Overview lines may be up to 4 MiB: nothing downstream should keep megabytes per article.
        string subject = "\"x.bin\" yEnc (1/2) " + new string('S', 100_000);
        string from = new string('F', 100_000) + "@example.com";
        var line = Encoding.ASCII.GetBytes($"1\t{subject}\t{from}\t\t<{new string('i', 100_000)}@x>\t\t1000\t10");

        Assert.True(OverviewParser.TryParse(line, out var h));
        Assert.Equal(subject[..OverviewParser.MaxFieldChars], h.Subject);
        Assert.Equal(from[..OverviewParser.MaxFieldChars], h.From);
        Assert.Equal("", h.MessageId); // could never be requested anyway
        Assert.Equal(1000, h.Bytes);
        Assert.Equal(10, h.Lines);
    }

    [Fact]
    public void Message_ids_of_up_to_250_octets_with_brackets_are_kept()
    {
        string id = new string('i', 246) + "@x"; // 248 octets without the brackets
        Assert.True(OverviewParser.TryParse(Encoding.ASCII.GetBytes($"1\ts\tf\t\t<{id}>\t\t1\t1"), out var h));
        Assert.Equal(id, h.MessageId);
        Assert.True(NntpClient.TryFormatMessageId(h.MessageId, out _));

        Assert.True(OverviewParser.TryParse(Encoding.ASCII.GetBytes($"1\ts\tf\t\t<{id}y>\t\t1\t1"), out var tooLong));
        Assert.Equal("", tooLong.MessageId);
    }

    [Fact]
    public void Cut_keeps_utf8_valid_and_never_splits_a_surrogate_pair()
    {
        // U+1F600 is 4 bytes in UTF-8 and a surrogate pair in UTF-16; the byte cut lands inside one of them.
        string subject = "a" + string.Concat(Enumerable.Repeat("\U0001F600", 20_000));
        Assert.True(OverviewParser.TryParse(Encoding.UTF8.GetBytes("1\t" + subject + "\tf"), out var h));
        Assert.Equal(subject[..(OverviewParser.MaxFieldChars - 1)], h.Subject); // the cut pair is dropped whole
        Assert.False(char.IsHighSurrogate(h.Subject[^1]));
        Assert.Equal("f", h.From);
    }

    [Fact]
    public void Short_fields_are_unchanged_by_the_bounds()
    {
        string subject = new('s', OverviewParser.MaxFieldChars);
        Assert.True(OverviewParser.TryParse(Encoding.ASCII.GetBytes($"1\t  {subject}  \tf\t\t<m@x>"), out var h));
        Assert.Equal(subject, h.Subject);
    }
}

/// <summary>Tests that change process-wide static state run alone (never in parallel with other test classes).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NntpStaticStateCollection
{
    public const string Name = "Nntp static state";
}

[Collection(NntpStaticStateCollection.Name)]
public sealed class OverviewParserFallbackTests
{
    [Fact]
    public void Uses_configured_fallback_encoding()
    {
        var previous = OverviewParser.FallbackEncoding;
        try
        {
            // ASCII with a "?" replacement makes the fallback path visible.
            OverviewParser.FallbackEncoding = Encoding.GetEncoding("us-ascii", EncoderFallback.ReplacementFallback,
                new DecoderReplacementFallback("?"));
            Assert.True(OverviewParser.TryParse(Encoding.Latin1.GetBytes("3\tAéB\tx\t\t<c@d>\t\t1\t1"), out var h));
            Assert.Equal("A?B", h.Subject);

            // Valid UTF-8 never uses the fallback.
            Assert.True(OverviewParser.TryParse(Encoding.UTF8.GetBytes("4\tAéB\tx\t\t<c@d>\t\t1\t1"), out var utf8));
            Assert.Equal("AéB", utf8.Subject);
        }
        finally
        {
            OverviewParser.FallbackEncoding = previous;
        }
    }

    [Fact]
    public void Control_characters_produced_by_the_fallback_encoding_are_replaced()
    {
        var previous = OverviewParser.FallbackEncoding;
        try
        {
            // IBM EBCDIC (code page 37): 0x25 is a line feed although it is not a C0 byte value.
            OverviewParser.FallbackEncoding = CodePagesEncodingProvider.Instance.GetEncoding(37)!;
            byte[] line = [(byte)'7', (byte)'\t', 0xC1, 0x25, 0xC2, 0xFF];
            Assert.True(OverviewParser.TryParse(line, out var h));
            Assert.DoesNotContain(h.Subject, c => c < ' ');
            Assert.StartsWith("A B", h.Subject, StringComparison.Ordinal);
        }
        finally
        {
            OverviewParser.FallbackEncoding = previous;
        }
    }

    [Fact]
    public void Fallback_encoding_cannot_be_null()
    {
        var previous = OverviewParser.FallbackEncoding;
        Assert.Throws<ArgumentNullException>(() => OverviewParser.FallbackEncoding = null!);
        Assert.Same(previous, OverviewParser.FallbackEncoding);
    }
}
