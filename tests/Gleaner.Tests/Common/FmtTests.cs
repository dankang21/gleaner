using System.Globalization;
using Gleaner.Core.Common;

namespace Gleaner.Tests.Common;

public sealed class FmtTests
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(1L, "1 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1.00 KB")]
    [InlineData(1536L, "1.50 KB")]
    [InlineData(10L * 1024, "10.0 KB")]
    [InlineData(100L * 1024, "100 KB")]
    [InlineData(1024L * 1024, "1.00 MB")]
    [InlineData(1_500_000_000L, "1.40 GB")]
    [InlineData(5L << 30, "5.00 GB")]
    [InlineData(1L << 40, "1.00 TB")]
    [InlineData(1L << 50, "1.00 PB")]
    [InlineData(long.MaxValue, "8192 PB")]
    [InlineData(-5L, "0 B")]
    public void Bytes(long value, string expected)
    {
        Assert.Equal(expected, Fmt.Bytes(value));
    }

    [Fact]
    public void Formatting_IsCultureInvariant()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("1.50 KB", Fmt.Bytes(1536));
            Assert.Equal("1,234,567", Fmt.Count(1_234_567));
            Assert.Equal("1:02:03", Fmt.Duration(new TimeSpan(1, 2, 3)));
            Assert.Equal("2y", Fmt.Age(Now.AddDays(-900), Now));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Theory]
    [InlineData(0.0, "0 B/s")]
    [InlineData(1536.0, "1.50 KB/s")]
    [InlineData(-100.0, "0 B/s")]
    [InlineData(double.NaN, "0 B/s")]
    [InlineData(2.5 * 1024 * 1024, "2.50 MB/s")]
    public void Speed(double bytesPerSecond, string expected)
    {
        Assert.Equal(expected, Fmt.Speed(bytesPerSecond));
    }

    [Theory]
    [InlineData(0, "0m")]
    [InlineData(45, "45m")]
    [InlineData(59, "59m")]
    [InlineData(60, "1h")]
    [InlineData(7 * 60 + 59, "7h")]
    [InlineData(24 * 60 - 1, "23h")]
    [InlineData(24 * 60, "1d")]
    [InlineData(12 * 24 * 60, "12d")]
    [InlineData(729 * 24 * 60, "729d")]
    [InlineData(-30, "0m")]
    public void Age_InMinutes(int minutesAgo, string expected)
    {
        Assert.Equal(expected, Fmt.Age(Now.AddMinutes(-minutesAgo), Now));
    }

    [Fact]
    public void Age_YearsAndUnknownDate()
    {
        Assert.Equal("", Fmt.Age(default, Now));
        Assert.Equal("3y", Fmt.Age(Now.AddDays(-3 * 365.25), Now));
        Assert.Equal("10y", Fmt.Age(Now.AddDays(-3653), Now));
    }

    [Fact]
    public void Age_TwoYearsIsNotShownAsOneYear()
    {
        Assert.Equal("2y", Fmt.Age(Now.AddDays(-730), Now));
    }

    [Fact]
    public void Age_SwitchesToYearsAtTwoYears()
    {
        var now = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal("729d", Fmt.Age(now.AddDays(-729.9), now));
        Assert.Equal("2y", Fmt.Age(now.AddDays(-730), now));
        Assert.Equal("2y", Fmt.Age(now.AddDays(-730.4), now));
        Assert.Equal("3y", Fmt.Age(now.AddDays(-1096), now));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(-5, "0:00")]
    [InlineData(5, "0:05")]
    [InlineData(65, "1:05")]
    [InlineData(59 * 60 + 59, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(3723, "1:02:03")]
    [InlineData(23 * 3600 + 59 * 60 + 59, "23:59:59")]
    [InlineData(25 * 3600, "1d 1h")]
    [InlineData(3 * 86400 + 4 * 3600 + 59, "3d 4h")]
    public void Duration(int seconds, string expected)
    {
        Assert.Equal(expected, Fmt.Duration(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(0L, "0")]
    [InlineData(999L, "999")]
    [InlineData(1_234_567L, "1,234,567")]
    [InlineData(-1234L, "-1,234")]
    public void Count(long value, string expected)
    {
        Assert.Equal(expected, Fmt.Count(value));
    }

    [Fact]
    public void Date_ShowsLocalTime()
    {
        Assert.Equal("", Fmt.Date(default));
        var utc = new DateTime(2026, 3, 14, 15, 9, 26, DateTimeKind.Utc);
        Assert.Equal(utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Fmt.Date(utc));
    }
}
