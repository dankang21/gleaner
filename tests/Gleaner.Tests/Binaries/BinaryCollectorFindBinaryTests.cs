using Gleaner.Core.Binaries;

namespace Gleaner.Tests.Binaries;

/// <summary>BinaryCollector.FindBinary: the binary item a header of a given subject and poster belongs to.</summary>
public sealed class BinaryCollectorFindBinaryTests
{
    private const string Poster = "poster <p@example.com>";

    private static string Part(int part) => $"Title - \"file.bin\" yEnc ({part}/3)";

    [Fact]
    public void A_header_of_any_part_of_a_binary_post_finds_the_post()
    {
        var collector = new BinaryCollector();
        var post = collector.Add(BinaryCollectorTests.H(1, Part(1), Poster));
        collector.Add(BinaryCollectorTests.H(2, Part(2), Poster));

        Assert.Same(post, collector.FindBinary(Part(1), Poster)); // a fill of part 1
        Assert.Same(post, collector.FindBinary(Part(3), Poster)); // a part not seen yet
        Assert.Equal(2, post.Segments.Count);
        Assert.Equal(1, collector.Count);
    }

    [Fact]
    public void Another_poster_another_file_text_and_a_descriptive_part_0_find_nothing()
    {
        var collector = new BinaryCollector();
        collector.Add(BinaryCollectorTests.H(1, Part(1), Poster));
        collector.Add(BinaryCollectorTests.H(2, "Just a text post", Poster));
        collector.Add(BinaryCollectorTests.H(3, "pic.jpg (00/12)", Poster));

        Assert.Null(collector.FindBinary(Part(1), "other <o@example.com>"));
        Assert.Null(collector.FindBinary("Title - \"other.bin\" yEnc (1/3)", Poster));
        Assert.Null(collector.FindBinary("Just a text post", Poster));
        Assert.Null(collector.FindBinary("pic.jpg (00/12)", Poster));
        Assert.Null(collector.FindBinary(null, null));
    }

    [Fact]
    public void A_post_whose_parts_were_all_removed_is_not_found()
    {
        var collector = new BinaryCollector();
        collector.Add(BinaryCollectorTests.H(1, Part(1), Poster));
        collector.Add(BinaryCollectorTests.H(2, Part(2), Poster));

        collector.RemoveArticles(n => n <= 2);

        Assert.Null(collector.FindBinary(Part(1), Poster));
    }

    [Fact]
    public void A_long_key_is_found_too()
    {
        string subject = new string('x', 5_000) + " - \"long.bin\" yEnc (1/2)";
        var collector = new BinaryCollector();
        var post = collector.Add(BinaryCollectorTests.H(1, subject, Poster));

        Assert.Same(post, collector.FindBinary(subject.Replace("(1/2)", "(2/2)", StringComparison.Ordinal), Poster));
    }
}
