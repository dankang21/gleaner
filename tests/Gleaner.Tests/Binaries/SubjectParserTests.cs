using System.Diagnostics;
using System.Text;
using Gleaner.Core.Binaries;
using Xunit.Abstractions;

namespace Gleaner.Tests.Binaries;

public sealed class SubjectParserTests
{
    private readonly ITestOutputHelper _output;

    public SubjectParserTests(ITestOutputHelper output) => _output = output;

    /// <summary>subject, file name, part, total, file index, file count, looks binary, binary rule, yEnc.</summary>
    public static TheoryData<string, string?, int, int, int, int, bool, bool, bool> RealWorldSubjects() => new()
    {
        { "Title [01/15] - \"file.part01.rar\" yEnc (1/137)", "file.part01.rar", 1, 137, 1, 15, true, true, true },
        { "\"file.part01.rar\" yEnc (001/137)", "file.part01.rar", 1, 137, 0, 0, true, true, true },
        { "[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E01.720p ]-[01/40] - \"show.s01e01.720p.r00\" yEnc (1/50)", "show.s01e01.720p.r00", 1, 50, 1, 40, true, true, true },
        { "file.rar (1/10)", "file.rar", 1, 10, 0, 0, true, true, false },
        { "file.rar [1/10]", "file.rar", 1, 10, 0, 0, true, true, false },
        { "Some.Release.Name.mkv yEnc (12/100)", "Some.Release.Name.mkv", 12, 100, 0, 0, true, true, true },
        { "(????) [01/12] - \"x.par2\" yEnc (1/1)", "x.par2", 1, 1, 1, 12, true, true, true },
        { "Re: question about (1/2) things", null, 1, 2, 0, 0, true, false, false },
        { "Holiday pics - IMG_0001.JPG (1/1)", "IMG_0001.JPG", 1, 1, 0, 0, true, true, false },
        { "obfuscated: \"a8f7d6e5c4b3a2f1e0d9c8b7a6f5e4d3\" yEnc (3/87)", "a8f7d6e5c4b3a2f1e0d9c8b7a6f5e4d3", 3, 87, 0, 0, true, true, true },
        { "\"file.nfo\" yEnc", "file.nfo", 1, 1, 0, 0, true, true, true },
        { "Title [00/12] - \"file.nfo\" yEnc (1/1)", "file.nfo", 1, 1, 0, 12, true, true, true },
        { "Just a discussion about nothing", null, 0, 0, 0, 0, false, false, false },
        { "[123]-[FULL]-[#a.b.x@ExampleNet]-[ file.mkv ]-[01/50] - \"file.mkv\" yEnc (1/80)", "file.mkv", 1, 80, 1, 50, true, true, true },
        { "My.Release.2023.1080p.WEB-DL - [05/32] - \"My.Release.2023.1080p.WEB-DL.part04.rar\" yEnc (45/120)", "My.Release.2023.1080p.WEB-DL.part04.rar", 45, 120, 5, 32, true, true, true },
        { "Release - File 01 of 15 - \"release.part01.rar\" yEnc (1/50)", "release.part01.rar", 1, 50, 1, 15, true, true, true },
        { "[1/3] - \"Release.nfo\" yEnc (1/1)", "Release.nfo", 1, 1, 1, 3, true, true, true },
        { "Release (01/15) \"release.part01.rar\" yEnc (1/50)", "release.part01.rar", 1, 50, 1, 15, true, true, true },
        { "\"release.vol00+01.par2\" yEnc (1/3)", "release.vol00+01.par2", 1, 3, 0, 0, true, true, true },
        { "\"release.7z.001\" yEnc (1/100)", "release.7z.001", 1, 100, 0, 0, true, true, true },
        { "\"Release Name With Spaces.mkv\" yEnc (1/1000)", "Release Name With Spaces.mkv", 1, 1000, 0, 0, true, true, true },
        { "Release.Name.S02E03.1080p.mkv (03/99)", "Release.Name.S02E03.1080p.mkv", 3, 99, 0, 0, true, true, false },
        { "Re: pic.jpg (1/2)", null, 1, 2, 0, 0, true, false, false },
        { "Re: \"file.rar\" yEnc (1/2)", "file.rar", 1, 2, 0, 0, true, true, true },
        { "File with \"unbalanced quote.rar yEnc (1/5)", "quote.rar", 1, 5, 0, 0, true, true, true },
        { "some \"title\" and \"file.zip\" yEnc (2/2)", "file.zip", 2, 2, 0, 0, true, true, true },
        { "\"file (1).jpg\" yEnc (1/1)", "file (1).jpg", 1, 1, 0, 0, true, true, true },
        { "\"file (1/2).jpg\" yEnc (1/1)", "file (1/2).jpg", 1, 1, 0, 0, true, true, true },
        { "Picture.JPEG yEnc", "Picture.JPEG", 1, 1, 0, 0, true, true, true },
        { "Mp3 album - [03/12] - \"03 - Artist - Track.mp3\" yEnc (1/9)", "03 - Artist - Track.mp3", 1, 9, 3, 12, true, true, true },
        { "ISO image - \"disc.iso\" yEnc (999/1000)", "disc.iso", 999, 1000, 0, 0, true, true, true },
        { "Big file \"movie.mkv\" yEnc (00001/99999)", "movie.mkv", 1, 99999, 0, 0, true, true, true },
        { "Report (2024/12) \"file.pdf\" yEnc (1/3)", "file.pdf", 1, 3, 0, 0, true, true, true },
        { "\"file.rar\" yEnc (5/3)", "file.rar", 1, 1, 0, 0, true, true, true },
        { "yEncoded discussion (1/2)", null, 1, 2, 0, 0, true, false, false },
        { "Vacation Video.avi - part (1/5)", "Video.avi", 1, 5, 0, 0, true, true, false },
        { "Linux.Distro.x64.iso.001 yEnc (1/200)", "Linux.Distro.x64.iso.001", 1, 200, 0, 0, true, true, true },
        { "\"\" yEnc (1/1)", null, 1, 1, 0, 0, true, true, true },
        { "[01/10] - \"file01.r05\" yEnc (1/50)", "file01.r05", 1, 50, 1, 10, true, true, true },
        { "\"file.s01\" yEnc (1/2)", "file.s01", 1, 2, 0, 0, true, true, true },
        { "(1/2) Title \"file.rar\" yEnc (1/5)", "file.rar", 1, 5, 1, 2, true, true, true },
        { "Title - \"file.rar\" - 123.45 MB - yEnc (1/50)", "file.rar", 1, 50, 0, 0, true, true, true },
        { "Title [1 of 5] - \"file.rar\" yEnc (1/50)", "file.rar", 1, 50, 1, 5, true, true, true },
        { "Title (1 of 5) \"file.rar\" yEnc (1/50)", "file.rar", 1, 50, 1, 5, true, true, true },
        { "FILE.RAR (1/10)", "FILE.RAR", 1, 10, 0, 0, true, true, false },
        { "\"file.rar\"yEnc(1/10)", "file.rar", 1, 10, 0, 0, true, true, true },
        { "Some Title yEnc (1/10)", null, 1, 10, 0, 0, true, true, true },
        { "Holiday pics (1/1)", null, 1, 1, 0, 0, true, false, false },
        { "Title [1/10]", null, 0, 0, 0, 0, false, false, false },
        { "\"Ünïcödé file.mkv\" yEnc (1/10)", "Ünïcödé file.mkv", 1, 10, 0, 0, true, true, true },
        { "Title - [01/15] - \"file.part01.rar\" yEnc (1/137) 102400000", "file.part01.rar", 1, 137, 1, 15, true, true, true },
        { "Version 2.001 notes (1/2)", null, 1, 2, 0, 0, true, false, false },
        { "pic.jpg (0/3)", "pic.jpg", 0, 3, 0, 0, true, true, false },
        { "\"show.mkv\" yEnc ( 2 / 10 )", "show.mkv", 2, 10, 0, 0, true, true, true },
        { "Release [5 of 10] \"release.r03\" (3/20)", "release.r03", 3, 20, 5, 10, true, true, false },
        { "\"report.pdf\" yEnc (1/2) [01/03]", "report.pdf", 1, 2, 1, 3, true, true, true },
        { "", null, 0, 0, 0, 0, false, false, false },
        { "Top 10 of 2023 - \"list.txt\" yEnc (1/1)", "list.txt", 1, 1, 10, 2023, true, true, true },
        { "RE: Holiday.zip (2/3)", null, 2, 3, 0, 0, true, false, false },
        { "[ 01 / 15 ] - \"a.b.c.d.mkv\" - yEnc (77/200)", "a.b.c.d.mkv", 77, 200, 1, 15, true, true, true },
        // The LAST "(x/y)" is the part counter even when the poster meant it as a file counter.
        { "Album - (07/14) - 07 Song Title.flac - yEnc", "Title.flac", 7, 14, 0, 0, true, true, true },
    };

    [Theory]
    [MemberData(nameof(RealWorldSubjects))]
    public void Parse_RealWorldSubjects(string subject, string? fileName, int part, int total, int fileIndex, int fileCount,
        bool looksBinary, bool isBinary, bool yEnc)
    {
        var info = SubjectParser.Parse(subject);
        Assert.Equal(fileName, info.FileName);
        Assert.Equal(part, info.Part);
        Assert.Equal(total, info.TotalParts);
        Assert.Equal(fileIndex, info.FileIndex);
        Assert.Equal(fileCount, info.FileCount);
        Assert.Equal(looksBinary, info.LooksBinary);
        Assert.Equal(isBinary, info.IsBinary);
        Assert.Equal(isBinary, info.TotalParts > 0 && (info.IsYEnc || info.FileName is not null));
        Assert.Equal(yEnc, info.IsYEnc);
        if (!isBinary)
        {
            Assert.Equal(subject, info.Key);
            Assert.Null(info.SetKey);
        }
        Assert.Equal(info.SetKey is not null, isBinary && fileCount > 0);
    }

    [Fact]
    public void RealWorldSubjectTableIsLargeEnough() => Assert.True(RealWorldSubjects().Count >= 40);

    [Fact]
    public void Key_ReplacesPartCounter()
    {
        Assert.Equal("Title [01/15] - \"file.part01.rar\" yEnc (*/137)",
            SubjectParser.Parse("Title [01/15] - \"file.part01.rar\" yEnc (1/137)").Key);
        Assert.Equal("file.rar (*/10)", SubjectParser.Parse("file.rar [1/10]").Key);
        Assert.Equal("\"file.nfo\" yEnc", SubjectParser.Parse("\"file.nfo\" yEnc").Key);
        Assert.Equal("x (*/10) tail", SubjectParser.Parse("x (03/10) tail yEnc").Key.Replace(" yEnc", ""));
    }

    [Fact]
    public void Key_IsIdenticalForAllPartsOfOneFile()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int part = 1; part <= 137; part++)
        {
            keys.Add(SubjectParser.Parse($"Title [01/15] - \"file.part01.rar\" yEnc ({part}/137)").Key);
            keys.Add(SubjectParser.Parse($"Title [01/15] - \"file.part01.rar\" yEnc ({part:000}/137)").Key);
        }
        Assert.Single(keys);

        var otherFile = SubjectParser.Parse("Title [02/15] - \"file.part02.rar\" yEnc (1/137)").Key;
        Assert.DoesNotContain(otherFile, keys);
        var otherTotal = SubjectParser.Parse("Title [01/15] - \"file.part01.rar\" yEnc (1/138)").Key;
        Assert.DoesNotContain(otherTotal, keys);
    }

    [Fact]
    public void Key_IsIdenticalForSquareBracketAndUnquotedParts()
    {
        Assert.Equal(SubjectParser.Parse("file.rar [1/10]").Key, SubjectParser.Parse("file.rar [10/10]").Key);
        Assert.Equal(SubjectParser.Parse("Holiday pics - IMG_0001.JPG (1/3)").Key, SubjectParser.Parse("Holiday pics - IMG_0001.JPG (3/3)").Key);
    }

    [Fact]
    public void SetKey_IsEqualAcrossFilesOfOneSet()
    {
        var keys = new HashSet<string?>();
        for (int file = 1; file <= 15; file++)
        {
            int parts = 100 + file;
            string name = file <= 13 ? $"My.Release.part{file:00}.rar" : $"My.Release.vol{file:00}+02.par2";
            var info = SubjectParser.Parse($"My.Release [{file:00}/15] - \"{name}\" yEnc (1/{parts})");
            Assert.Equal(file, info.FileIndex);
            Assert.Equal(15, info.FileCount);
            keys.Add(info.SetKey);
        }
        Assert.Single(keys);
        Assert.Equal("My.Release [*/15] - \"*\" yEnc", keys.Single());
    }

    [Fact]
    public void SetKey_DiffersAcrossSets()
    {
        string a = SubjectParser.Parse("My.Release [01/15] - \"a.rar\" yEnc (1/10)").SetKey!;
        string b = SubjectParser.Parse("Other.Release [01/15] - \"a.rar\" yEnc (1/10)").SetKey!;
        string c = SubjectParser.Parse("My.Release [01/16] - \"a.rar\" yEnc (1/10)").SetKey!;
        Assert.NotNull(a);
        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void SetKey_RealWorldFormats()
    {
        string Key(string s) => SubjectParser.Parse(s).SetKey!;

        Assert.Equal(
            Key("[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E01.720p ]-[01/40] - \"show.s01e01.720p.r00\" yEnc (1/50)"),
            Key("[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E01.720p ]-[02/40] - \"show.s01e01.720p.r01\" yEnc (7/49)"));
        Assert.NotEqual(
            Key("[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E01.720p ]-[01/40] - \"show.s01e01.720p.r00\" yEnc (1/50)"),
            Key("[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E02.720p ]-[01/40] - \"show.s01e02.720p.r00\" yEnc (1/50)"));

        // Obfuscated posts of one set.
        Assert.Equal(Key("[01/87] - \"a8f7d6e5c4b3\" yEnc (3/87)"), Key("[02/87] - \"0d9c8b7a6f5e\" yEnc (1/12)"));

        // "File x of y" and a per-file size after the part counter.
        Assert.Equal(Key("Release - File 01 of 15 - \"release.part01.rar\" yEnc (1/50)"),
            Key("Release - File 12 of 15 - \"release.part12.rar\" yEnc (3/40)"));
        Assert.Equal(Key("Title [01/15] - \"a.rar\" yEnc (1/137) 102400000"), Key("Title [02/15] - \"b.rar\" yEnc (1/80) 51200000"));
    }

    [Theory]
    [InlineData("\"report.pdf\" yEnc (1/2) [01/03]", "\"*\" yEnc [*/3]", 3)]
    [InlineData("\"report.pdf\" yEnc (2/2) [03/03]", "\"*\" yEnc [*/3]", 3)]
    [InlineData("\"a.rar\" yEnc (1/5) 12345678 [1/3]", "\"*\" yEnc [*/3]", 3)]        // per-file size in between is dropped
    [InlineData("\"x.rar\" yEnc (1/2) - File 2 of 3", "\"*\" yEnc [*/3]", 3)]
    [InlineData("Release - \"x.rar\" yEnc (1/2) [02/12]", "Release - \"*\" yEnc [*/12]", 12)]
    [InlineData("(1/2) [01/03] \"file.rar\"", "[*/3]", 3)]                             // nothing before the part counter
    [InlineData("\"other.pdf\" yEnc (1/2) [01/05]", "\"*\" yEnc [*/5]", 5)]
    public void SetKey_FileCounterAfterThePartCounter_IsKept(string subject, string expected, int fileCount)
    {
        var info = SubjectParser.Parse(subject);
        Assert.True(info.IsBinary);
        Assert.Equal(fileCount, info.FileCount);
        Assert.Equal(expected, info.SetKey);
    }

    [Fact]
    public void SetKey_FileCounterAfterThePartCounter_GroupsOneSetAndSeparatesSets()
    {
        string Key(string s) => SubjectParser.Parse(s).SetKey!;

        Assert.Equal(Key("\"a8f7.part1.rar\" yEnc (1/50) [1/3]"), Key("\"a8f7.part2.rar\" yEnc (7/49) [2/3]"));
        Assert.Equal(Key("\"a8f7.part1.rar\" yEnc (1/50) 51200000 [1/3]"), Key("\"a8f7.part3.rar\" yEnc (1/9) 9000 [3/3]"));
        Assert.NotEqual(Key("\"a.rar\" yEnc (1/2) [1/3]"), Key("\"a.rar\" yEnc (1/2) [1/5]"));
        // The same set posted with the counter before the part counter keeps its in-place form.
        Assert.Equal("\"*\" [*/3] yEnc", Key("\"a.rar\" [1/3] yEnc (1/2)"));
    }

    [Fact]
    public void SetKey_IsNullWithoutFileCounterOrForText()
    {
        Assert.Null(SubjectParser.Parse("\"file.part01.rar\" yEnc (001/137)").SetKey);
        Assert.Null(SubjectParser.Parse("Re: [01/15] question about (1/2) things").SetKey);
        Assert.Null(SubjectParser.Parse("file.rar [1/10]").SetKey);
    }

    [Theory]
    [InlineData("Title [01/15] - \"file.part01.rar\" yEnc (1/137)", "Title")]
    [InlineData("[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E01.720p ]-[01/40] - \"show.s01e01.720p.r00\" yEnc (1/50)", "[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E01.720p ]")]
    [InlineData("Release - File 01 of 15 - \"release.part01.rar\" yEnc (1/50)", "Release")]
    [InlineData("[01/87] - \"a8f7d6e5c4b3\" yEnc (3/87)", "")]
    [InlineData("Some.Release.Name.mkv yEnc (12/100)", "")]
    [InlineData("Holiday pics - IMG_0001.JPG (1/1)", "Holiday pics")]
    [InlineData("Just text", "Just text")]
    [InlineData("", "")]
    public void GetTitle_StripsCountersNamesAndYEnc(string subject, string expected) =>
        Assert.Equal(expected, SubjectParser.GetTitle(subject));

    [Theory]
    [InlineData("My.Release.part01.rar", "My.Release")]
    [InlineData("My.Release.vol00+01.par2", "My.Release")]
    [InlineData("My.Release.par2", "My.Release")]
    [InlineData("archive.7z.001", "archive")]
    [InlineData("show.s01e01.720p.r00", "show.s01e01.720p")]
    [InlineData("file.tar.gz", "file")]
    [InlineData("movie.mkv", "movie")]
    [InlineData("Album.Name.001.mp3", "Album.Name.001")]
    [InlineData("a8f7d6e5c4b3", "a8f7d6e5c4b3")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void StripExtensions_RemovesKnownExtensionsAndVolumeMarkers(string? name, string expected) =>
        Assert.Equal(expected, SubjectParser.StripExtensions(name));

    [Fact]
    public void Parse_NullIsTreatedAsEmpty()
    {
        var info = SubjectParser.Parse(null!);
        Assert.Equal("", info.Key);
        Assert.False(info.LooksBinary);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void Parse_HostileInputs_NeverThrowAndStayLinear()
    {
        var hostile = new List<string>
        {
            new string('(', 200_000),
            new string('"', 200_001),
            string.Concat(Enumerable.Repeat("(1/2)", 50_000)) + " yEnc",
            string.Concat(Enumerable.Repeat("[1/2]\"x.rar\"", 20_000)),
            string.Concat(Enumerable.Repeat("1 of 2 ", 50_000)),
            "(" + new string('9', 100_000) + "/" + new string('9', 100_000) + ")",
            "(99999999999/99999999999) yEnc",
            "(0000000000001/2) \"x.rar\"",
            "\0\u0001\u0002\"\0.rar\" yEnc (1/1)",
            "𐀀 \uDFFF \uD800 \"😀.mkv\" yEnc (1/2)",
            new string('a', 300_000) + ".rar (1/2)",
            "yEnc yenc YENC yEnC (1/1) (2/2) [3/3]",
            "( 1 / 2 ) [ 3 of 4 ] 5 of 6 (7 of 8) \"\" \"\"\" yEnc",
            "\"" + new string(' ', 10_000) + "\" yEnc (1/1)",
            new string('.', 50_000) + "rar",
            "(1/" + new string(' ', 100_000) + "2)",
        };
        var sw = Stopwatch.StartNew();
        foreach (var s in hostile)
        {
            var info = SubjectParser.Parse(s);
            Assert.NotNull(info.Key);
            Assert.InRange(info.Part, 0, int.MaxValue);
            Assert.True(info.Part <= info.TotalParts || info.TotalParts == 0);
            _ = SubjectParser.GetTitle(s);
        }
        Assert.True(sw.Elapsed < TestTiming.Limit(5_000), $"hostile subjects took {sw.Elapsed}");
    }

    [Fact]
    public void Parse_RandomFuzz_KeepsInvariants()
    {
        const string alphabet = "()[]\"/ 0123456789ofyEncYENC.rarmkvpar2-_ab\té";
        var random = new Random(12345);
        var sb = new StringBuilder();
        for (int round = 0; round < 50_000; round++)
        {
            sb.Clear();
            int length = random.Next(0, 60);
            for (int i = 0; i < length; i++) sb.Append(alphabet[random.Next(alphabet.Length)]);
            string s = sb.ToString();
            var info = SubjectParser.Parse(s);

            Assert.True(info.TotalParts >= 0 && info.Part >= 0 && info.Part <= Math.Max(info.TotalParts, info.Part));
            if (info.TotalParts > 0) Assert.True(info.Part <= info.TotalParts, s);
            if (info.FileCount > 0) Assert.True(info.FileIndex <= info.FileCount, s);
            if (!info.IsBinary)
            {
                Assert.Equal(s, info.Key);
                Assert.Null(info.SetKey);
            }
            if (info.FileName is not null) Assert.Contains(info.FileName, s);
            if (info.SetKey is not null) Assert.Contains($"[*/{info.FileCount}]", info.SetKey);
            _ = SubjectParser.GetTitle(s);
        }
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void Parse_OneMillionSubjects_IsFast()
    {
        var templates = new[]
        {
            "My.Show.S{0:00}E{1:00}.1080p.WEB.H264-GRP [{0:00}/45] - \"my.show.s{0:00}e{1:00}.1080p.web.h264-grp.part{0:00}.rar\" yEnc ({1}/{2})",
            "\"{0}{1}{2}.part01.rar\" yEnc ({1:000}/{2})",
            "[PRiVATE]-[#a.b.example@ExampleNet]-[ Show.S01E{0:00}.720p ]-[{0:00}/40] - \"show.s01e{0:00}.720p.r{1:00}\" yEnc ({1}/{2})",
            "Holiday pics {0} - IMG_{1:0000}.JPG ({1}/{2})",
            "Re: question number {0} about ({1}/{2}) things",
            "obfuscated: \"a8f7d6e5c4b3a2f1e0d9c8b7a6f5{0:0000}\" yEnc ({1}/{2})",
            "Some.Release.Name.{0}.mkv yEnc ({1}/{2})",
            "Album - File {0:00} of 45 - \"{1:00} - Artist - Song.flac\" yEnc ({1}/{2})",
        };
        var subjects = new string[10_000];
        for (int i = 0; i < subjects.Length; i++)
        {
            subjects[i] = string.Format(System.Globalization.CultureInfo.InvariantCulture, templates[i % templates.Length],
                (i % 44) + 1, (i % 97) + 1, 100 + (i % 50));
        }

        int binaries = 0;
        foreach (var s in subjects) binaries += SubjectParser.Parse(s).IsBinary ? 1 : 0;   // warm-up

        var sw = Stopwatch.StartNew();
        for (int round = 0; round < 100; round++)
        {
            foreach (var s in subjects)
            {
                if (SubjectParser.Parse(s).IsBinary) binaries++;
            }
        }
        sw.Stop();
        _output.WriteLine($"1,000,000 subjects parsed in {sw.ElapsedMilliseconds} ms");
        Assert.True(binaries > 0);
        Assert.True(sw.Elapsed < TestTiming.Limit(10_000), $"1M subjects took {sw.Elapsed}");
    }
}
