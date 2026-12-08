using System.IO.Compression;
using System.Text;
using Gleaner.Core.Decoding;
using Gleaner.Core.Nzb;
using Gleaner.DemoServer;
using Gleaner.Tests.Binaries;

namespace Gleaner.Tests.DemoServer;

/// <summary>alt.binaries.gleaner.demo: every file decodes, reassembles and parses the way the client needs it.</summary>
public sealed class DemoBinariesGroupTests
{
    private const string ZipName = "gleaner-demo.zip";

    private static readonly string[] PackFiles =
    [
        ZipName, "gleaner-demo.par2", "gleaner-demo.vol00+01.par2", "gleaner-demo.vol01+02.par2", "gleaner-demo.vol03+04.par2",
        "gleaner-demo.vol07+01.par2",
    ];

    private static readonly string[] SunsetFiles = ["sunset-01.bmp", "sunset-02.bmp", "sunset-03.bmp", "sunset-04.bmp"];

    [Fact]
    public void HoldsTheDemoFilesInPostingOrder()
    {
        string[] expected = [.. SunsetFiles, "old-school.txt", .. PackFiles, "broken-video.mkv", "한글 파일.txt", "random-data.bin"];
        Assert.Equal(expected, DemoData.BinaryFiles.Select(f => f.Name));
    }

    [Fact]
    public void EveryArticleDecodesWithItsCrcAndSize()
    {
        foreach (var file in DemoData.BinaryFiles)
        {
            foreach (var part in file.Parts) DemoAssert.CleanPart(part);
        }
    }

    [Fact]
    public void FilesReassembleToTheirSizeAndWholeFileCrc()
    {
        foreach (var file in DemoData.BinaryFiles.Where(f => f.IsComplete))
        {
            if (file.Parts[0].Decoded.Encoding == BodyEncoding.YEnc)
            {
                long offset = 0;
                foreach (var part in file.Parts)
                {
                    Assert.Equal(offset, part.Decoded.Offset);
                    Assert.Equal(file.Last.FileSize, part.Decoded.FileSize);
                    offset += part.Decoded.DataLength;
                }
                Assert.Equal(file.Last.FileSize, offset);
            }
            byte[] data = file.Assemble();
            uint? expected = file.Parts.Count > 1 ? file.Last.FileCrc : file.Last.ExpectedCrc ?? file.Last.ComputedCrc;
            Assert.True(expected.HasValue, $"{file.Name}: the last part carries no whole-file CRC.");
            Assert.Equal(expected.Value, Crc32.Compute(data));
        }
    }

    [Fact]
    public void ZipIsAboutTwoAndAHalfMegabytesInArticlesOf256KiB()
    {
        var zip = DemoData.BinaryFile(ZipName);
        long size = zip.Last.FileSize;
        Assert.InRange(size, 2_000_000, 3_000_000);
        Assert.Equal((size + DemoAssets.ArticleSize - 1) / DemoAssets.ArticleSize, zip.Parts.Count);
        Assert.All(zip.Parts.SkipLast(1), p => Assert.Equal(DemoAssets.ArticleSize, p.Decoded.DataLength));
        Assert.True(zip.IsComplete);
        Assert.Equal(DemoAssets.Shared.Zip.Size, size);
        Assert.Equal(DemoAssets.Shared.Zip.Crc, Crc32.Compute(zip.Assemble()));

        // The missing article covers four whole PAR2 slices.
        var missing = Assert.Single(zip.Parts, p => DemoContent.MissingMessageIds.Contains(p.Article.MessageId));
        Assert.Equal(0, missing.Decoded.Offset % DemoAssets.SliceSize);
        Assert.Equal(4 * DemoAssets.SliceSize, missing.Decoded.DataLength);
    }

    [Fact]
    public void ZipHoldsTheReadmeAndFourBitmaps()
    {
        using var archive = new ZipArchive(new MemoryStream(DemoData.BinaryFile(ZipName).Assemble()), ZipArchiveMode.Read);
        string[] names = ["readme.txt", "aurora.bmp", "mandelbrot.bmp", "plasma.bmp", "test-card.bmp"];
        Assert.Equal(names, archive.Entries.Select(e => e.FullName));
        Assert.All(archive.Entries, e => Assert.Equal(new DateTime(2026, 3, 14, 15, 9, 26), e.LastWriteTime.DateTime));

        string readme = Encoding.ASCII.GetString(Read(archive.Entries[0]));
        Assert.StartsWith("Gleaner demo pack\r\n", readme);
        Assert.Contains("430 No such article", readme);
        Assert.All(names, name => Assert.Contains(name, readme));
        Assert.DoesNotContain("\n", readme.Replace("\r\n", "", StringComparison.Ordinal));

        foreach (var entry in archive.Entries.Skip(1))
        {
            Assert.Equal((600, 450), DemoAssert.Bitmap(Read(entry), entry.FullName));
        }
    }

    [Fact]
    public void SunsetPhotosAreFourSinglePartBitmaps()
    {
        for (int i = 1; i <= SunsetFiles.Length; i++)
        {
            string name = SunsetFiles[i - 1];
            var part = Assert.Single(DemoData.BinaryFile(name).Parts);
            Assert.Equal($"Sunset Photos [{i}/4] - \"{name}\" yEnc (1/1)", part.Article.Subject);
            Assert.Equal(BodyEncoding.YEnc, part.Decoded.Encoding);
            Assert.InRange(part.Data.Length, 60_000, 150_000);
            DemoAssert.Bitmap(part.Data, name);
        }
    }

    [Fact]
    public void BrokenVideoHasFifteenOfTwentyParts()
    {
        var video = DemoData.BinaryFile("broken-video.mkv");
        Assert.Equal("Demo clip - \"broken-video.mkv\" yEnc (01/20)", video.Parts[0].Article.Subject);
        Assert.Equal(20, video.Subject.TotalParts);
        Assert.Equal(15, video.Parts.Count);
        int[] missing = [4, 9, 13, 17, 20];
        Assert.Equal(missing, Enumerable.Range(1, 20).Except(video.Parts.Select(p => p.Subject.Part)));
        Assert.All(video.Parts, p => Assert.Equal(20, p.Decoded.Total));
        Assert.Equal(1_900_000, video.Parts[0].Decoded.FileSize);
        byte[] ebml = [0x1A, 0x45, 0xDF, 0xA3];
        Assert.Equal(ebml, video.Parts[0].Data.Take(4));

        // The lost parts still took article numbers.
        long Number(int part) => video.Parts.Single(p => p.Subject.Part == part).Article.Number;
        Assert.Equal(2, Number(5) - Number(3));

        var post = Assert.Single(DemoData.Posts(DemoData.Binaries), p => p.FileName == "broken-video.mkv");
        Assert.Equal(20, post.TotalParts);
        Assert.Equal(15, post.PresentParts);
        Assert.False(post.IsComplete);
    }

    [Fact]
    public void OldSchoolTextIsASingleUuPart()
    {
        var part = Assert.Single(DemoData.BinaryFile("old-school.txt").Parts);
        Assert.Equal("old-school.txt (1/1)", part.Article.Subject);
        Assert.False(part.Subject.IsYEnc);
        Assert.Equal(1, part.Subject.TotalParts);
        Assert.Equal(BodyEncoding.UUEncode, part.Decoded.Encoding);
        string body = Encoding.ASCII.GetString(part.Article.Body);
        Assert.StartsWith("begin 644 old-school.txt\r\n", body);
        Assert.EndsWith("\r\nend\r\n", body);
        string text = Encoding.ASCII.GetString(part.Data);
        Assert.StartsWith("Old school binaries\r\n", text);
        Assert.All(part.Data, b => Assert.InRange(b, (byte)'\n', (byte)'~'));
    }

    [Fact]
    public void RandomDataIsEightMegabytesInThirtyTwoParts()
    {
        var file = DemoData.BinaryFile("random-data.bin");
        Assert.Equal("Random data for speed tests - \"random-data.bin\" yEnc (01/32)", file.Parts[0].Article.Subject);
        Assert.Equal(32, file.Parts.Count);
        Assert.True(file.IsComplete);
        Assert.Equal(8L << 20, file.Last.FileSize);
    }

    [Fact]
    public void KoreanFileNameSurvivesSubjectAndYEncHeader()
    {
        const string name = "한글 파일.txt";
        var part = Assert.Single(DemoData.BinaryFile(name).Parts);
        Assert.Equal($"한글 이름 테스트 - \"{name}\" yEnc (1/1)", part.Article.Subject);
        Assert.Equal(name, part.Subject.FileName);
        Assert.StartsWith($"=ybegin line=128 size={part.Data.Length} name={name}\r\n", Encoding.UTF8.GetString(part.Article.Body));
        string text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(part.Data);
        Assert.Contains("파일 이름: 한글 파일.txt", text);
    }

    [Fact]
    public void SubjectsFormTheDemoPackAndSunsetSets()
    {
        var posts = DemoData.Posts(DemoData.Binaries);
        Assert.Equal(14, posts.Count(p => p.IsBinary));
        Assert.Equal(5, posts.Count(p => !p.IsBinary));
        var sets = PostSetBuilder.Build(posts);

        var pack = Assert.Single(sets, s => s.Files.Exists(f => f.FileName == ZipName));
        Assert.Equal("Gleaner Demo Pack", pack.Name);
        Assert.Equal(PackFiles, pack.Files.Select(f => f.FileName));
        Assert.Equal(Enumerable.Range(1, PackFiles.Length), pack.Files.Select(f => f.FileIndex));
        Assert.Equal(PackFiles.Length, pack.ExpectedFiles);
        Assert.Equal(PackFiles.Length, pack.CompleteFiles);
        Assert.True(pack.HasPar2);
        Assert.Equal("Gleaner Demo Pack [*/6] - \"*\" yEnc", Assert.Single(pack.Files.Select(f => f.SetKey).Distinct()));
        Assert.Equal(DemoData.BinaryFile(ZipName).Parts.Count, pack.Files[0].TotalParts);
        Assert.Equal($"Gleaner Demo Pack [1/6] - \"{ZipName}\" yEnc (1/{pack.Files[0].TotalParts})", pack.Files[0].Subject);

        var sunsets = Assert.Single(sets, s => s.Files.Exists(f => f.FileName == SunsetFiles[0]));
        Assert.Equal("Sunset Photos", sunsets.Name);
        Assert.Equal(SunsetFiles, sunsets.Files.Select(f => f.FileName));
        Assert.Equal(4, sunsets.ExpectedFiles);
        Assert.All(sunsets.Files, f => Assert.Equal(1, f.TotalParts));

        // Download jobs and their folders are named after the set.
        Assert.Equal("Gleaner Demo Pack",
            NzbMapper.SuggestJobName(NzbMapper.FromPosts(pack.Files, DemoContent.BinariesGroup)));
        Assert.Equal("Sunset Photos",
            NzbMapper.SuggestJobName(NzbMapper.FromPosts(sunsets.Files, DemoContent.BinariesGroup)));

        // Everything else stands alone: four single files and five text posts.
        Assert.Equal(2 + 4 + 5, sets.Count);
    }

    [Fact]
    public void YEncSubjectsHaveOneMarkerOutsideTheFileNameAndTheUuSubjectNone()
    {
        foreach (var file in DemoData.BinaryFiles)
        {
            foreach (var part in file.Parts)
            {
                string subject = HeaderDecoder.DecodeEncodedWords(part.Article.Subject);
                string rest = DemoSubjectText.WithoutQuotedName(subject, part.Subject.FileName);
                int expected = part.Decoded.Encoding == BodyEncoding.YEnc ? 1 : 0;
                Assert.True(DemoSubjectText.CountYEncWords(rest) == expected, $"\"{subject}\" should have {expected} yEnc marker(s) outside the file name.");
                Assert.Equal(expected == 1, part.Subject.IsYEnc);
            }
        }
    }

    [Fact]
    public void PostsSpanTheLastFourDays()
    {
        var dates = DemoData.Binaries.Articles.Select(a => a.DateUtc).ToList();
        Assert.InRange(dates.Min(), DemoData.Now - TimeSpan.FromDays(4), DemoData.Now - TimeSpan.FromDays(3));
        Assert.InRange(dates.Max(), DemoData.Now - TimeSpan.FromHours(3), DemoData.Now);
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
