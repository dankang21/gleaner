using Gleaner.Core.Nntp;

namespace Gleaner.Tests.Nntp;

public sealed class NntpDateTests
{
    [Theory]
    [InlineData("Sat, 04 Dec 2026 12:34:56 +0000", "2026-12-04T12:34:56")]
    [InlineData("4 Dec 2026 12:34:56 GMT", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 26 12:34 EST", "2026-12-04T17:34:00")]
    [InlineData("Saturday, 04-Dec-26 12:34:56 GMT", "2026-12-04T12:34:56")]
    [InlineData("Sat Dec  4 12:34:56 2026", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 -0800 (PST)", "2026-12-04T20:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 +0000 (UTC)", "2026-12-04T12:34:56")]
    [InlineData("04 Dec 2026 12:34:56 +0530", "2026-12-04T07:04:56")]
    [InlineData("Sat, 4 Dec 2026 12:34:56 UT", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 UTC", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 Z", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 PDT", "2026-12-04T19:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 CDT", "2026-12-04T17:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 MST", "2026-12-04T19:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 EDT", "2026-12-04T16:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 CST", "2026-12-04T18:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 MDT", "2026-12-04T18:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 PST", "2026-12-04T20:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 CET", "2026-12-04T11:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56", "2026-12-04T12:34:56")]
    [InlineData("04 Dec 2026 12:34", "2026-12-04T12:34:00")]
    [InlineData("Sat,04 Dec 2026 12:34:56 GMT", "2026-12-04T12:34:56")]
    [InlineData("  Sat, 04 Dec 1999 12:34:56 GMT  ", "1999-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 99 12:34:56 GMT", "1999-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 49 12:34:56 GMT", "2049-12-04T12:34:56")]
    [InlineData("Sat, 04 December 2026 12:34:56 GMT", "2026-12-04T12:34:56")]
    [InlineData("sat, 04 dec 2026 12:34:56 gmt", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:60 GMT", "2026-12-04T12:34:59")]
    [InlineData("Thu, 31 Dec 2026 23:30:00 -0100", "2027-01-01T00:30:00")]
    [InlineData("Sat, 01 Jan 2000 00:30:00 +0100", "1999-12-31T23:30:00")]
    [InlineData("Tue, 29 Feb 2028 10:00:00 GMT", "2028-02-29T10:00:00")]
    [InlineData("2026-12-04T12:34:56Z", "2026-12-04T12:34:56")]
    [InlineData("2026-12-04T12:34:56+05:30", "2026-12-04T07:04:56")]
    [InlineData("2026-12-04 12:34:56.789", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 GMT+0100", "2026-12-04T11:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 +9999", "2026-12-04T12:34:56")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 XYZ", "2026-12-04T12:34:56")]
    [InlineData("Dec 4, 2026 1:05 PM", "2026-12-04T13:05:00")]
    [InlineData("Dec 4, 2026 12:05 AM", "2026-12-04T00:05:00")]
    [InlineData("Sat, 04 Dec 2026 12:34:56 +0000 (Coordinated (nested) Universal Time)", "2026-12-04T12:34:56")]
    [InlineData("4 Dec 2026", "2026-12-04T00:00:00")]
    public void Parses_valid_dates_to_utc(string text, string expectedUtc)
    {
        Assert.True(NntpDate.TryParse(text, out var utc), text);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
        Assert.Equal(DateTime.Parse(expectedUtc, System.Globalization.CultureInfo.InvariantCulture), new DateTime(utc.Ticks));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    [InlineData("hello world foo bar")]
    [InlineData("12:34:56")]
    [InlineData("Sat, 99 Foo 2026 12:00:00")]
    [InlineData("Mon, 29 Feb 2027 10:00:00 GMT")]
    [InlineData("Sat, 31 Nov 2026 10:00:00 GMT")]
    [InlineData("Sat, 04 Dec 2026 25:00:00 GMT")]
    [InlineData("Sat, 04 Dec 2026 12:61:00 GMT")]
    [InlineData("Sat, 04 Dec 2026 12:")]
    [InlineData("Sat, 00 Dec 2026 12:00:00")]
    [InlineData("Sat, 04 Dec 202600 12:00:00")]
    [InlineData("Dec 2026")]
    [InlineData("(only a comment)")]
    [InlineData("((((((((((")]
    [InlineData("-0000")]
    [InlineData("ÿþ äöü")]
    public void Rejects_garbage_without_throwing(string text)
    {
        Assert.False(NntpDate.TryParse(text, out var utc));
        Assert.Equal(DateTime.MinValue, utc);
    }

    [Fact]
    public void Survives_huge_and_pathological_inputs()
    {
        const string alphabet = "0123456789:+-() ,ADEGJMNOSTUZadegjmnostuz\t.T/";
        var random = new Random(1234);
        for (int i = 0; i < 5000; i++)
        {
            var chars = new char[random.Next(0, 80)];
            for (int j = 0; j < chars.Length; j++) chars[j] = alphabet[random.Next(alphabet.Length)];
            if (NntpDate.TryParse(chars, out var utc)) Assert.Equal(DateTimeKind.Utc, utc.Kind); // must not throw
        }

        Assert.False(NntpDate.TryParse("\0\0\0ÿþ", out _));
        Assert.False(NntpDate.TryParse(new string('9', 100_000), out _));
        Assert.False(NntpDate.TryParse(new string('(', 100_000), out _));
        Assert.True(NntpDate.TryParse("Sat, 04 Dec 2026 12:34:56 GMT" + new string(' ', 100_000), out _));
        Assert.False(NntpDate.TryParse("Fri, 31 Dec 9999 23:59:59 -2359", out _)); // beyond DateTime.MaxValue
        Assert.False(NntpDate.TryParse("Mon, 01 Jan 0001 00:00:00 +2359", out _)); // before DateTime.MinValue
    }
}
