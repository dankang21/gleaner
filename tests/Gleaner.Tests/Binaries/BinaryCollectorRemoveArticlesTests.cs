using Gleaner.Core.Binaries;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Binaries;

/// <summary>
/// <see cref="BinaryCollector.RemoveArticles"/>: the parts of posts whose headers are replaced (read again with another
/// fallback charset) leave their posts, which keep their place for the copies added back.
/// </summary>
public sealed class BinaryCollectorRemoveArticlesTests
{
    private static readonly DateTime T0 = new(2024, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private static ArticleHeader H(long number, string subject, int bytes = 100) => new()
    {
        Number = number,
        Subject = subject,
        From = "poster <p@example.com>",
        Bytes = bytes,
        Lines = 10,
        DateUtc = T0.AddMinutes(number),
        MessageId = $"part{number}@news.example.com",
    };

    private static string Part(int part, int total = 5) => $"Title [01/03] - \"file.part01.rar\" yEnc ({part}/{total})";

    [Fact]
    public void RemoveArticles_TakesTheChosenPartsOutDropsEmptyPostsAndKeepsTheOthersForPartsAddedBack()
    {
        var c = new BinaryCollector();
        for (int p = 1; p <= 5; p++) c.Add(H(100 + p, Part(p)));                     // 101..105
        c.Add(H(50, "Re: some text"));                                                 // 50
        for (int p = 1; p <= 2; p++) c.Add(H(10 + p, $"\"other.bin\" yEnc ({p}/2)"));  // 11..12
        Assert.Equal(3, c.Count);
        var binary = c.Items[0];
        var other = c.Items[2];

        int removed = c.RemoveArticles(n => n is 102 or 104 or 50 or 11 or 12);

        Assert.Equal(2, removed);
        Assert.Same(binary, Assert.Single(c.Items));
        Assert.Equal(new[] { 1, 3, 5 }, binary.Segments.Select(s => s.Part));
        Assert.Equal(new long[] { 101, 103, 105 }, binary.Segments.Select(s => s.ArticleNumber));
        Assert.Equal(300, binary.TotalBytes);
        Assert.Equal(5, binary.TotalParts);
        Assert.False(binary.IsComplete);
        Assert.Equal(Part(1), binary.Subject);

        // The copies read again join the post they left; a post that was removed comes back as a new one.
        Assert.Same(binary, c.Add(H(102, Part(2))));
        Assert.Same(binary, c.Add(H(104, Part(4))));
        Assert.True(binary.IsComplete);
        Assert.Equal(500, binary.TotalBytes);
        var back = c.Add(H(11, "\"other.bin\" yEnc (1/2)"));
        Assert.NotSame(other, back);
        Assert.Equal(2, c.Count);

        Assert.Equal(0, c.RemoveArticles(_ => false));
        Assert.Equal(2, c.Count);
        Assert.Equal(2, c.RemoveArticles(_ => true));
        Assert.Equal(0, c.Count);
    }

    [Fact]
    public void RemoveArticles_FromInsideAnAddRangeEnumeration_AlsoRemovesPendingParts()
    {
        var c = new BinaryCollector();
        IEnumerable<ArticleHeader> Headers()
        {
            yield return H(105, Part(5));
            yield return H(104, Part(4)); // out of order: pending until the batch ends
            yield return H(103, Part(3));
            Assert.Equal(0, c.RemoveArticles(n => n == 104));
            yield return H(102, Part(2));
        }

        c.AddRange(Headers());

        var item = Assert.Single(c.Items);
        Assert.Equal(new[] { 2, 3, 5 }, item.Segments.Select(s => s.Part));
        Assert.Equal(300, item.TotalBytes);
    }
}
