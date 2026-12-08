using System.Text;
using Gleaner.Core.Binaries;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Model;

/// <summary>PostItem keeps the text that is shown, sorted and searched in NFC, whatever form the poster's system used.</summary>
public sealed class PostItemTextTests
{
    private static string Nfd(string text) => text.Normalize(NormalizationForm.FormD);

    [Fact]
    public void DecomposedText_IsStoredPrecomposed()
    {
        var item = new PostItem
        {
            Subject = Nfd("\"드라마 01화.mkv\" yEnc (1/1)"),
            From = Nfd("Amélie <a@example.com>"),
            FileName = Nfd("드라마 01화.mkv"),
        };
        Assert.Equal("\"드라마 01화.mkv\" yEnc (1/1)", item.Subject);
        Assert.Equal("Amélie <a@example.com>", item.From);
        Assert.Equal("드라마 01화.mkv", item.FileName);
        Assert.True(item.Subject.IsNormalized(NormalizationForm.FormC));
        Assert.Equal("\"드라마 01화.mkv\" yEnc (1/1)", item.ToString());
    }

    [Fact]
    public void PrecomposedText_IsKeptAsTheSameInstance_AndNullStaysNull()
    {
        string ascii = "My.Show.S01E01.1080p - \"show.part01.rar\" yEnc (1/100)";
        string korean = "[한글] 드라마 01화 「완결」 – 1080p…";
        string emoji = "Photos 😀 yEnc (1/1)";
        var item = new PostItem { Subject = ascii, From = korean, FileName = emoji };
        Assert.Same(ascii, item.Subject);
        Assert.Same(korean, item.From);
        Assert.Same(emoji, item.FileName);

        item.FileName = null;
        Assert.Null(item.FileName);
        Assert.Equal("", new PostItem().Subject);
        Assert.Equal("", new PostItem().From);
    }

    [Fact]
    public void TextThatCannotBeNormalized_IsKeptAsItIs()
    {
        string lone = "broken \uD800 surrogate" + Nfd("é");
        var item = new PostItem { Subject = lone, FileName = "\uDC00" };
        Assert.Same(lone, item.Subject);
        Assert.Equal("\uDC00", item.FileName);
    }

    [Fact]
    public void InternalKeys_AreNotNormalized()
    {
        string key = Nfd("김철수\n드라마");
        var item = new PostItem { GroupingKey = key, SetKey = key };
        Assert.Same(key, item.GroupingKey);
        Assert.Same(key, item.SetKey);
    }

    [Fact]
    public void CollectedParts_OfADecomposedPost_FormOnePrecomposedPost()
    {
        var collector = new BinaryCollector();
        string from = Nfd("맥 사용자 <mac@example.com>");
        for (int part = 1; part <= 3; part++)
        {
            collector.Add(new ArticleHeader
            {
                Number = part,
                Subject = Nfd($"\"드라마 01화.mkv\" yEnc ({part}/3)"),
                From = from,
                MessageId = $"p{part}@nfd.test",
                Bytes = 1000,
                DateUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            });
        }

        var post = Assert.Single(collector.Items);
        Assert.Equal(3, post.PresentParts);
        Assert.True(post.IsComplete);
        Assert.Equal("드라마 01화.mkv", post.FileName);
        Assert.Equal("맥 사용자 <mac@example.com>", post.From);
        Assert.Contains("드라마 01화.mkv", post.Subject, StringComparison.Ordinal);
    }
}
