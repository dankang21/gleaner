using Gleaner.Core.Nntp;

namespace Gleaner.Tests.Nntp;

public sealed class WildmatTests
{
    [Theory]
    [InlineData("*", "alt.binaries.test", true)]
    [InlineData("alt.*", "alt.binaries.test", true)]
    [InlineData("alt.*", "comp.lang.c", false)]
    [InlineData("alt.binaries.?est", "alt.binaries.test", true)]
    [InlineData("alt.binaries.?est", "alt.binaries.tst", false)]
    [InlineData("*.test", "misc.test", true)]
    [InlineData("a*b*c", "aXXbYYc", true)]
    [InlineData("a*b*c", "aXXbYY", false)]
    [InlineData("alt.*,!alt.test.*", "alt.test.empty", false)]
    [InlineData("alt.*,!alt.test.*", "alt.binaries.test", true)]
    [InlineData("!alt.*,alt.binaries.*", "alt.binaries.test", true)]
    [InlineData("comp.*,misc.*", "misc.test", true)]
    [InlineData("comp.*,misc.*", "alt.test", false)]
    [InlineData("", "", true)]
    [InlineData("", "x", false)]
    [InlineData("exact.name", "exact.name", true)]
    [InlineData("exact.name", "Exact.Name", false)]
    [InlineData("***", "anything", true)]
    public void Matches_rfc3977_wildmats(string wildmat, string text, bool expected) =>
        Assert.Equal(expected, Wildmat.IsMatch(wildmat, text));

    [Fact]
    public void Optional_case_insensitive_matching()
    {
        Assert.True(Wildmat.IsMatch("ALT.*", "alt.binaries", ignoreCase: true));
        Assert.False(Wildmat.IsMatch("ALT.*", "alt.binaries"));
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void Pathological_patterns_finish_quickly()
    {
        var text = new string('a', 5000);
        var pattern = string.Concat(Enumerable.Repeat("*a", 200)) + "b";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(Wildmat.IsMatch(pattern, text));
        Assert.True(sw.ElapsedMilliseconds < TestTiming.Ms(2_000), $"took {sw.ElapsedMilliseconds} ms");
    }
}
