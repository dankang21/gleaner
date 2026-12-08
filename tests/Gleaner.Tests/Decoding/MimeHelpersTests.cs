using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Tests.Decoding;

public sealed class TransferDecodingTests
{
    [Theory]
    [InlineData("SGVsbG8gV29ybGQ=", "Hello World")]
    [InlineData("SGVsbG8gV29ybGQ", "Hello World")]
    [InlineData("SGVs\r\nbG8g\r\n V29y bGQ=\r\n", "Hello World")]
    [InlineData("SGVs*bG8g!V29y~bGQ=", "Hello World")]
    [InlineData("SGk=SGk=", "HiHi")]
    [InlineData("", "")]
    [InlineData("====", "")]
    [InlineData("Q", "")]
    public void Base64_IsTolerant(string input, string expected)
    {
        Assert.Equal(expected, Encoding.ASCII.GetString(TransferDecoding.DecodeBase64(TestData.Bytes(input))));
    }

    [Fact]
    public void Base64_RandomRoundtrip()
    {
        var rng = new Random(1);
        for (int i = 0; i < 200; i++)
        {
            var data = TestData.Random(rng.Next(0, 3000), seed: i);
            var text = Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks);
            Assert.Equal(data, TransferDecoding.DecodeBase64(TestData.Bytes(text)));
        }
    }

    [Theory]
    [InlineData("plain text", "plain text")]
    [InlineData("caf=E9", "café")]
    [InlineData("caf=e9", "café")]
    [InlineData("soft=\r\nbreak", "softbreak")]
    [InlineData("soft=\nbreak", "softbreak")]
    [InlineData("soft= \t\r\nbreak", "softbreak")]
    [InlineData("soft=\r\r\nbreak", "softbreak")]
    [InlineData("hard\r\nbreak", "hard\r\nbreak")]
    [InlineData("bad=ZZ and =4", "bad=ZZ and =4")]
    [InlineData("end=", "end")]
    [InlineData("a=3D=3Db", "a==b")]
    [InlineData("under_score", "under_score")]
    public void QuotedPrintable(string input, string expected)
    {
        Assert.Equal(expected, TestData.Text(TransferDecoding.DecodeQuotedPrintable(TestData.Bytes(input))));
    }

    [Theory]
    [InlineData("a_b", "a b")]
    [InlineData("caf=E9_au_lait", "café au lait")]
    [InlineData("x=\r\ny", "x=\r\ny")]
    public void QEncoding(string input, string expected)
    {
        Assert.Equal(expected, TestData.Text(TransferDecoding.DecodeQuotedPrintable(TestData.Bytes(input), qEncoding: true)));
    }

    [Fact]
    public void Percent()
    {
        using var buffer = new PooledBufferWriter();
        TransferDecoding.DecodePercent("%ED%95%9C %zz %4", buffer);
        Assert.Equal("한 %zz %4", Encoding.UTF8.GetString(buffer.WrittenSpan));
    }
}

public sealed class MimeHeaderValueTests
{
    [Fact]
    public void ContentType_WithQuotedAndUnquotedParameters()
    {
        var v = MimeHeaderValue.Parse("Text/Plain; Charset=\"UTF-8\"; format=flowed ; name=\"a \\\"quoted\\\" name.txt\"");
        Assert.Equal("text/plain", v.Value);
        Assert.Equal("UTF-8", v.Get("charset"));
        Assert.Equal("flowed", v.Get("FORMAT"));
        Assert.Equal("a \"quoted\" name.txt", v.Get("name"));
        Assert.Null(v.Get("missing"));
    }

    [Fact]
    public void MainValue_CommentsAndWhitespace()
    {
        Assert.Equal("attachment", MimeHeaderValue.Parse("  Attachment (comment) ").Value);
        Assert.Equal("text/plain", MimeHeaderValue.Parse("text / plain").Value);
        Assert.Equal("", MimeHeaderValue.Parse(null).Value);
        Assert.Equal("", MimeHeaderValue.Parse("   ").Value);
    }

    [Fact]
    public void Rfc2231_ContinuationsAndExtendedValues()
    {
        var v = MimeHeaderValue.Parse("attachment; filename*0*=utf-8'ko'%ED%95%9C; filename*1=\"plain part \"; filename*2*=%EA%B5%AD.txt");
        Assert.Equal("한plain part 국.txt", v.Get("filename"));

        v = MimeHeaderValue.Parse("attachment; filename=\"fallback.txt\"; filename*=UTF-8''%E2%82%AC%20rates.txt");
        Assert.Equal("€ rates.txt", v.Get("filename"));

        v = MimeHeaderValue.Parse("attachment; filename*0=\"a\"; filename*2=\"c\"");
        Assert.Equal("a", v.Get("filename")); // section 1 missing: stop at the gap

        v = MimeHeaderValue.Parse("attachment; filename*=no-quotes-%41");
        Assert.Equal("no-quotes-A", v.Get("filename"));
    }

    [Fact]
    public void HostileParameters_DoNotThrow()
    {
        foreach (var s in new[] { ";", "=", "\"", "a;b;c", "x; =y", "x; y=", "x; y=\"unterminated", "x; *=1", "x; a*99999999999=1", "x; a*0*=''", "x; a*=%", new string(';', 10_000) })
        {
            var v = MimeHeaderValue.Parse(s);
            Assert.NotNull(v.Value);
        }
        var many = string.Join("; ", Enumerable.Range(0, 5000).Select(i => $"p{i}={i}"));
        Assert.True(MimeHeaderValue.Parse("x; " + many).Parameters.Count <= 256);
    }
}

public sealed class HtmlTextTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("<p>a</p><p>b</p>", "a\r\n\r\nb")]
    [InlineData("a<br>b<br/><br />c", "a\r\nb\r\n\r\nc")]
    [InlineData("  lots   of \r\n  space  ", "lots of space")]
    [InlineData("&lt;tag&gt; &amp; &quot;q&quot; &#233; &#x41;", "<tag> & \"q\" é A")]
    [InlineData("<table><tr><td>a</td><td>b</td></tr><tr><td>c</td></tr></table>", "a b\r\nc")]
    [InlineData("1 < 2 and 3 > 2", "1 < 2 and 3 > 2")]
    [InlineData("<head><title>t</title></head>body", "body")]
    [InlineData("<head>no end<p>visible", "no end\r\n\r\nvisible")]
    [InlineData("<script>never closed", "")]
    [InlineData("a <!-- never closed", "a")]
    [InlineData("", "")]
    public void ToPlainText(string html, string expected)
    {
        Assert.Equal(expected, HtmlText.ToPlainText(html));
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void HostileHtml_IsLinear()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        HtmlText.ToPlainText(new string('<', 200_000));
        HtmlText.ToPlainText(string.Concat(Enumerable.Repeat("<head>", 50_000)));
        HtmlText.ToPlainText(string.Concat(Enumerable.Repeat("<script>x</script>", 50_000)));
        Assert.True(sw.Elapsed < TestTiming.Limit(5_000), sw.Elapsed.ToString());
    }
}
