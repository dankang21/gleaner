using Gleaner.Core.Binaries;
using Gleaner.Core.Decoding;
using Gleaner.DemoServer;

namespace Gleaner.Tests.DemoServer;

/// <summary>Determinism, identifiers, dates, bodies and arguments of <see cref="DemoContent"/>.</summary>
public sealed class DemoContentTests
{
    [Fact]
    public void CreatesTheThreeDemoGroups()
    {
        string[] names = [DemoContent.BinariesGroup, DemoContent.BulkGroup, DemoContent.TextGroup];
        Assert.Equal(names, DemoData.Groups.Select(g => g.Name));
        Assert.All(DemoData.Groups, g =>
        {
            Assert.False(string.IsNullOrWhiteSpace(g.Description));
            Assert.NotEmpty(g.Articles);
        });
    }

    [Fact]
    public void TwoCallsGiveByteIdenticalContent()
    {
        var again = DemoContent.CreateGroups(DemoData.Now);
        DemoData.AssertSameContent(DemoData.Groups, again, TimeSpan.Zero);
        Assert.NotSame(DemoData.Groups[0].Articles[0], again[0].Articles[0]);
    }

    [Fact]
    public void OnlyTheDatesDependOnNow()
    {
        var reference = DemoContent.CreateGroups(DemoData.Now, 300);
        var later = DemoData.Now + new TimeSpan(40, 5, 6, 7);
        DemoData.AssertSameContent(reference, DemoContent.CreateGroups(later, 300), later - DemoData.Now);
        var earlier = DemoData.Now - TimeSpan.FromDays(1000);
        DemoData.AssertSameContent(reference, DemoContent.CreateGroups(earlier, 300), earlier - DemoData.Now);
    }

    [Fact]
    public void NowIsTruncatedToWholeSecondsAndTakenAsUtc()
    {
        var reference = DemoContent.CreateGroups(DemoData.Now, 50);
        DemoData.AssertSameContent(reference,
            DemoContent.CreateGroups(DemoData.Now.AddTicks(TimeSpan.TicksPerSecond - 1), 50), TimeSpan.Zero);
        DemoData.AssertSameContent(reference,
            DemoContent.CreateGroups(DateTime.SpecifyKind(DemoData.Now, DateTimeKind.Unspecified), 50), TimeSpan.Zero);
        DemoData.AssertSameContent(reference, DemoContent.CreateGroups(DemoData.Now.ToLocalTime(), 50), TimeSpan.Zero);
    }

    [Fact]
    public void CallersGetPrivateCopies()
    {
        var first = DemoContent.CreateGroups(DemoData.Now, 20);
        foreach (var article in first.SelectMany(g => g.Articles))
        {
            Array.Clear(article.Body);
            article.Subject = "changed";
            article.ExtraHeaders.Clear();
        }
        var second = DemoContent.CreateGroups(DemoData.Now, 20);
        DemoData.AssertSameContent([DemoData.Binaries], [second[0]], TimeSpan.Zero);
        DemoData.AssertSameContent([DemoData.Text], [second[2]], TimeSpan.Zero);
    }

    [Fact]
    public async Task ConcurrentCallsGiveTheSameContent()
    {
        var reference = DemoContent.CreateGroups(DemoData.Now, 100);
        var results = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => Task.Run(() => DemoContent.CreateGroups(DemoData.Now, 100))));
        foreach (var result in results) DemoData.AssertSameContent(reference, result, TimeSpan.Zero);
    }

    [Fact]
    public void AssetsAreRebuiltByteIdentical()
    {
        var shared = DemoAssets.Shared;
        var fresh = DemoAssets.Build();
        Assert.NotSame(shared, fresh);
        AssertSameFile(shared.Zip, fresh.Zip);
        Assert.Equal(shared.Par2Files.Count, fresh.Par2Files.Count);
        for (int i = 0; i < shared.Par2Files.Count; i++) AssertSameFile(shared.Par2Files[i], fresh.Par2Files[i]);
        Assert.Equal(shared.Sunsets.Count, fresh.Sunsets.Count);
        for (int i = 0; i < shared.Sunsets.Count; i++) AssertSameFile(shared.Sunsets[i], fresh.Sunsets[i]);
        AssertSameFile(shared.Video, fresh.Video);
        AssertSameFile(shared.OldSchool, fresh.OldSchool);
        AssertSameFile(shared.RandomData, fresh.RandomData);
        AssertSameFile(shared.Korean, fresh.Korean);
        Assert.Equal(shared.Thumbnail, fresh.Thumbnail);
    }

    [Fact]
    public void MessageIdsAreUniqueAndWithoutAngleBrackets()
    {
        var ids = DemoData.AllArticles.Select(a => a.MessageId).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(ids, id => Assert.Matches(@"^[0-9a-z]{13}(\.[1-9][0-9]*)?@gleaner\.test$", id));
    }

    [Fact]
    public void ArticlesAreNumberedFromOneInDateOrder()
    {
        foreach (var group in DemoData.Groups)
        {
            var articles = group.Articles;
            Assert.Equal(1L, articles[0].Number);
            for (int i = 1; i < articles.Count; i++)
            {
                Assert.True(articles[i].Number > articles[i - 1].Number, $"{group.Name}: numbers not ascending at {articles[i].Number}");
                Assert.True(articles[i].DateUtc >= articles[i - 1].DateUtc, $"{group.Name}: dates not ascending at {articles[i].Number}");
            }
        }
        // The five lost parts of broken-video.mkv took numbers: the binaries group has five holes, the others none.
        Assert.Equal(5L, DemoData.Binaries.Articles[^1].Number - DemoData.Binaries.Articles.Count);
        Assert.Equal(DemoData.Bulk.Articles.Count, DemoData.Bulk.Articles[^1].Number);
        Assert.Equal(DemoData.Text.Articles.Count, DemoData.Text.Articles[^1].Number);
    }

    [Fact]
    public void DatesAreWholeUtcSecondsWithinThirtyDaysBeforeNow()
    {
        foreach (var article in DemoData.AllArticles)
        {
            Assert.Equal(DateTimeKind.Utc, article.DateUtc.Kind);
            Assert.Equal(0L, article.DateUtc.Ticks % TimeSpan.TicksPerSecond);
            Assert.InRange(article.DateUtc, DemoData.Now - TimeSpan.FromDays(30), DemoData.Now);
        }
    }

    [Fact]
    public void HeadersAreSingleLines()
    {
        foreach (var article in DemoData.AllArticles)
        {
            Assert.False(string.IsNullOrWhiteSpace(article.Subject));
            Assert.Equal(article.Subject.Trim(), article.Subject);
            Assert.Equal(-1, article.Subject.AsSpan().IndexOfAny("\r\n\t\0"));
            Assert.Equal(-1, article.From.AsSpan().IndexOfAny("\r\n\t\0"));
            Assert.Contains("@", article.From);
            foreach (var (name, value) in article.ExtraHeaders)
            {
                Assert.Matches("^[A-Za-z][A-Za-z0-9-]*$", name);
                Assert.Equal(-1, value.AsSpan().IndexOfAny("\r\n\0"));
            }
        }
    }

    [Fact]
    public void BodiesAreCrlfLinesWithoutNul()
    {
        foreach (var article in DemoData.AllArticles)
        {
            string? problem = BodyProblem(article.Body);
            if (problem is not null) Assert.Fail($"{article.MessageId} (\"{article.Subject}\"): {problem}");
        }
    }

    [Fact]
    public void RepliesReferenceEarlierArticlesOfTheirGroup()
    {
        int replies = 0;
        foreach (var group in DemoData.Groups)
        {
            var byId = group.Articles.ToDictionary(a => a.MessageId, StringComparer.Ordinal);
            foreach (var article in group.Articles)
            {
                bool isReply = HeaderDecoder.DecodeEncodedWords(article.Subject).StartsWith("Re: ", StringComparison.Ordinal);
                bool hasReferences = article.ExtraHeaders.TryGetValue("References", out string? references);
                Assert.Equal(isReply, hasReferences);
                if (!hasReferences) continue;
                replies++;
                foreach (string reference in references!.Split(' '))
                {
                    Assert.Matches("^<[^<> ]+>$", reference);
                    Assert.True(byId.TryGetValue(reference[1..^1], out var parent), $"{article.MessageId} refers to the unknown {reference}.");
                    Assert.True(parent.DateUtc < article.DateUtc, $"{article.MessageId} refers to the later {reference}.");
                }
            }
        }
        Assert.Equal(7, replies);
    }

    [Fact]
    public void MissingArticleIsAListedMiddlePartOfTheZip()
    {
        string id = Assert.Single(DemoContent.MissingMessageIds);
        var article = Assert.Single(DemoData.Binaries.Articles, a => a.MessageId == id);
        var info = SubjectParser.Parse(article.Subject);
        Assert.Equal("gleaner-demo.zip", info.FileName);
        Assert.InRange(info.Part, 2, info.TotalParts - 1);
    }

    [Fact]
    public void OptionsHaveNoAuthenticationTwentyConnectionsAndTheMissingArticle()
    {
        var options = DemoContent.CreateOptions();
        Assert.Null(options.Username);
        Assert.Null(options.Password);
        Assert.False(options.ModeReaderRequiresAuth);
        Assert.Equal(20, options.MaxConnections);
        Assert.Equal(DemoContent.MissingMessageIds.Order(StringComparer.Ordinal),
            options.MissingMessageIds.Order(StringComparer.Ordinal));
        Assert.NotSame(options, DemoContent.CreateOptions());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(DemoContent.MaxBulkPosts + 1)]
    public void RejectsAnInvalidBulkPostCount(int bulkPosts)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => DemoContent.CreateGroups(DemoData.Now, bulkPosts));
        Assert.Equal("bulkPosts", ex.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => DemoContent.StartServer(DemoData.Now, bulkPosts));
    }

    [Fact]
    public void RejectsDatesBefore1980()
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => DemoContent.CreateGroups(new DateTime(1979, 12, 31, 23, 59, 59, DateTimeKind.Utc)));
        Assert.Equal("nowUtc", ex.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => DemoContent.CreateGroups(DateTime.MinValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => DemoContent.StartServer(DateTime.MinValue));

        var earliest = DemoContent.CreateGroups(new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc), 10);
        Assert.All(earliest.SelectMany(g => g.Articles), a => Assert.Equal(1979, a.DateUtc.Year));
    }

    private static void AssertSameFile(EncodedFile expected, EncodedFile actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Size, actual.Size);
        Assert.Equal(expected.Crc, actual.Crc);
        Assert.Equal(expected.Parts, actual.Parts);
        for (int p = 1; p <= expected.Parts; p++)
        {
            Assert.True(expected.CopyBody(p).AsSpan().SequenceEqual(actual.CopyBody(p)), $"{expected.Name}: part {p} differs.");
        }
    }

    /// <summary>Why <paramref name="body"/> is not a sequence of CRLF-terminated lines without NUL, or null.</summary>
    private static string? BodyProblem(byte[] body)
    {
        if (body.Length < 2 || body[^2] != '\r' || body[^1] != '\n') return "does not end with CRLF";
        for (int i = 0; i < body.Length; i++)
        {
            switch (body[i])
            {
                case 0:
                    return $"NUL at {i}";
                case (byte)'\r' when body[i + 1] != '\n':
                    return $"bare CR at {i}";
                case (byte)'\n' when i == 0 || body[i - 1] != '\r':
                    return $"bare LF at {i}";
            }
        }
        return null;
    }
}
