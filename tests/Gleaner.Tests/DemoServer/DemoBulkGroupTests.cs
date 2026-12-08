using System.Text.RegularExpressions;
using Gleaner.Core.Binaries;
using Gleaner.Core.Decoding;
using Gleaner.Core.Nzb;
using Gleaner.DemoServer;
using Gleaner.Tests.Binaries;

namespace Gleaner.Tests.DemoServer;

/// <summary>alt.binaries.gleaner.bulk: many small, valid multipart posts in realistic sets.</summary>
public sealed class DemoBulkGroupTests
{
    private static readonly Regex TvRelease = new(@"\.S\d{2}E\d{2}\.", RegexOptions.CultureInvariant);

    [Fact]
    public void DefaultGroupHas5000PostsFrom40PostersInAbout400Sets()
    {
        var posts = DemoData.Posts(DemoData.Bulk);
        Assert.Equal(5000, posts.Count);
        Assert.All(posts, p => Assert.True(p.IsBinary, p.Subject));
        Assert.Equal(DemoBulkGroup.PosterCount, posts.Select(p => p.From).Distinct(StringComparer.Ordinal).Count());

        var sets = PostSetBuilder.Build(posts);
        Assert.InRange(sets.Count, 300, 500);
        foreach (var set in sets)
        {
            // Sets are posted whole (a few files lack a part, never a file) by one poster.
            Assert.NotNull(set.Files[0].SetKey);
            Assert.Equal(set.Files.Count, set.ExpectedFiles);
            Assert.Equal(Enumerable.Range(1, set.Files.Count), set.Files.Select(f => f.FileIndex));
            Assert.Single(set.Files.Select(f => f.From).Distinct(StringComparer.Ordinal));
            Assert.False(string.IsNullOrWhiteSpace(set.Name), set.Key);
        }
    }

    [Fact]
    public void EveryArticleDecodesAndCompleteFilesMatchTheirCrc()
    {
        Assert.Equal(5000, DemoData.BulkFiles.Count);
        foreach (var file in DemoData.BulkFiles)
        {
            foreach (var part in file.Parts)
            {
                DemoAssert.CleanPart(part);
                Assert.Equal(BodyEncoding.YEnc, part.Decoded.Encoding);
            }
            if (!file.IsComplete) continue;
            uint? expected = file.Parts.Count > 1 ? file.Last.FileCrc : file.Last.ExpectedCrc;
            Assert.True(expected.HasValue, $"{file.Name}: no whole-file CRC");
            byte[] data = file.Assemble();
            Assert.Equal(file.Last.FileSize, data.Length);
            Assert.Equal(expected.Value, Crc32.Compute(data));
        }
    }

    [Fact]
    public void FilesHaveOneToFivePartsOf400To800Bytes()
    {
        foreach (var file in DemoData.BulkFiles)
        {
            int total = file.Subject.TotalParts;
            Assert.InRange(total, 1, DemoBulkGroup.MaxParts);
            foreach (var part in file.Parts)
            {
                Assert.Equal(total, part.Subject.TotalParts);
                Assert.InRange(part.Data.Length, 1, DemoBulkGroup.MaxArticleSize);
                if (part.Subject.Part < total) Assert.InRange(part.Data.Length, DemoBulkGroup.MinArticleSize, DemoBulkGroup.MaxArticleSize);
            }
        }
        for (int parts = 1; parts <= DemoBulkGroup.MaxParts; parts++)
        {
            Assert.Contains(DemoData.BulkFiles, f => f.Subject.TotalParts == parts);
        }
    }

    [Fact]
    public void AFewMultipartPostsLackOnePart()
    {
        var incomplete = DemoData.BulkFiles.Where(f => !f.IsComplete).ToList();
        Assert.InRange(incomplete.Count, 1, DemoData.BulkFiles.Count / 20);
        foreach (var file in incomplete)
        {
            Assert.InRange(file.Subject.TotalParts, 3, DemoBulkGroup.MaxParts);
            Assert.Equal(file.Subject.TotalParts - 1, file.Parts.Count);
            Assert.DoesNotContain(file.Parts, p => p.Subject.Part == 2);
        }
    }

    [Fact]
    public void SubjectsLookLikeRealPostings()
    {
        var files = DemoData.BulkFiles;
        Assert.All(files, f =>
        {
            Assert.True(f.Subject.IsYEnc, f.Subject.Key);
            Assert.NotNull(f.Subject.SetKey);
            Assert.False(string.IsNullOrEmpty(Path.GetExtension(f.Name)), f.Name);
            Assert.Equal(f.Name, f.Subject.FileName);
            Assert.InRange(f.Parts[0].Article.Subject.Length, 20, 250);
        });
        string[] extensions = [".par2", ".nfo", ".rar", ".r00", ".jpg", ".epub", ".flac", ".7z.001"];
        foreach (string extension in extensions)
        {
            Assert.Contains(files, f => f.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        }
        Assert.Contains(files, f => f.Name.Contains(".vol00+01.", StringComparison.Ordinal));
        Assert.Contains(files, f => f.Parts[0].Article.Subject.Contains("-[FULL]-", StringComparison.Ordinal));
        Assert.Contains(files, f => f.Subject.FileIndex > 0 && f.Parts[0].Article.Subject.EndsWith("]", StringComparison.Ordinal));
    }

    [Fact]
    public void EverySubjectHasOneYEncMarkerOutsideTheFileName()
    {
        foreach (var file in DemoData.BulkFiles)
        {
            foreach (var part in file.Parts)
            {
                string subject = part.Article.Subject;
                string rest = DemoSubjectText.WithoutQuotedName(subject, part.Subject.FileName);
                Assert.DoesNotContain("\"", rest);
                Assert.True(DemoSubjectText.CountYEncWords(rest) == 1, $"\"{subject}\" needs exactly one yEnc marker outside the file name.");
            }
        }
    }

    [Fact]
    public void SetAndJobNamesAreTheWholeTitleBeforeTheCounters()
    {
        // Every subject of the group is the set's title, then only separators and counters, then the quoted file name:
        // 'Title [01/15] - "f"', '[1234]-[FULL]-[#chan]-[ Title ]-[01/15] - "f"', 'Title - File 1 of 12 - "f"', ...
        var separatorsAndCounters = new Regex(@"^(?:[ -]|\[\d+/\d+\]|File \d+ of \d+)+$", RegexOptions.CultureInvariant);
        var sets = PostSetBuilder.Build(DemoData.Posts(DemoData.Bulk));
        foreach (var set in sets)
        {
            string name = set.Name;
            Assert.True(name.Length >= 8, $"The name \"{name}\" of {set.Key} is too short.");
            Assert.Equal(0, DemoSubjectText.CountYEncWords(name));
            foreach (var file in set.Files)
            {
                string subject = file.Subject;
                Assert.StartsWith(name, subject, StringComparison.Ordinal);
                int quote = subject.IndexOf('"', name.Length);
                Assert.True(quote > name.Length, $"No quoted file name after \"{name}\" in \"{subject}\".");
                Assert.True(separatorsAndCounters.IsMatch(subject[name.Length..quote]), $"The name \"{name}\" leaves out part of the title of \"{subject}\".");
            }
            // Download jobs and their folders are named after the set.
            Assert.Equal(name, NzbMapper.SuggestJobName(NzbMapper.FromPosts(set.Files, DemoContent.BulkGroup)));
        }
    }

    /// <summary>
    /// The TV releases of the bulk group keep their whole release name, release group included (e.g.
    /// "Copper.Valley.S04E12.720p.HDTV.x264-GLEAN"), in the title of the set and in the job name that
    /// NzbMapper.SuggestJobName gives download jobs and their folders. SubjectParser treats any standalone word "yEnc"
    /// (case-insensitive) as the yEnc marker, so a release group spelled like it would be cut off.
    /// </summary>
    [Fact]
    public void BulkTvSetNamesAndJobNamesKeepTheReleaseName()
    {
        var sets = PostSetBuilder.Build(DemoData.Posts(DemoData.Bulk));
        var wrong = new List<string>();
        int tvSets = 0;
        foreach (var set in sets)
        {
            string? fileName = set.Files[0].FileName;
            if (fileName is null || !TvRelease.IsMatch(fileName)) continue;
            tvSets++;
            string release = SubjectParser.StripExtensions(fileName);
            string job = NzbMapper.SuggestJobName(NzbMapper.FromPosts(set.Files, DemoContent.BulkGroup));
            if (!set.Name.Contains(release, StringComparison.Ordinal) || !job.Contains(release, StringComparison.Ordinal))
            {
                wrong.Add($"release \"{release}\": set name \"{set.Name}\", job name \"{job}\"");
            }
        }
        Assert.True(tvSets > 50, $"Only {tvSets} TV sets found.");
        Assert.True(wrong.Count == 0,
            $"{wrong.Count} of {tvSets} TV sets lose their release group in the set/job name:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public void PostsAreSpreadOverTheThirtyDaysBeforeNow()
    {
        var dates = DemoData.Bulk.Articles.Select(a => a.DateUtc).ToList();
        Assert.InRange(dates.Min(), DemoData.Now - DemoBulkGroup.Window, DemoData.Now - TimeSpan.FromDays(28));
        Assert.InRange(dates.Max(), DemoData.Now - TimeSpan.FromDays(2), DemoData.Now);
        int days = dates.Select(d => (int)(DemoData.Now - d).TotalDays).Distinct().Count();
        Assert.InRange(days, 28, 30);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(37)]
    [InlineData(1234)]
    public void PostCountFollowsTheArgument(int bulkPosts)
    {
        var groups = DemoContent.CreateGroups(DemoData.Now, bulkPosts);
        var bulk = Assert.Single(groups, g => g.Name == DemoContent.BulkGroup);
        var posts = DemoData.Posts(bulk);
        Assert.Equal(bulkPosts, posts.Count);
        Assert.All(posts, p => Assert.True(p.IsBinary, p.Subject));
        Assert.Equal(bulk.Articles.Count, bulk.Articles.Select(a => a.MessageId).Distinct(StringComparer.Ordinal).Count());
        // The other groups do not depend on the bulk size.
        DemoData.AssertSameContent([DemoData.Binaries, DemoData.Text], [groups[0], groups[2]], TimeSpan.Zero);
    }
}
