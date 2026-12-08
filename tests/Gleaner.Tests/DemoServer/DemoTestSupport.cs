using System.Buffers.Binary;
using System.Text;
using Gleaner.Core.Binaries;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.DemoServer;

namespace Gleaner.Tests.DemoServer;

/// <summary>The default demo content for a fixed "now", created once and shared read-only by the tests.</summary>
internal static class DemoData
{
    /// <summary>"Now" of the shared content (UTC, whole seconds).</summary>
    public static readonly DateTime Now = new(2026, 12, 4, 9, 30, 15, DateTimeKind.Utc);

    private static readonly Lazy<IReadOnlyList<DemoGroup>> s_groups = new(() => DemoContent.CreateGroups(Now));
    private static readonly Lazy<IReadOnlyList<DecodedFile>> s_binaryFiles = new(() => DemoFiles.Decode(Binaries));
    private static readonly Lazy<IReadOnlyList<DecodedFile>> s_bulkFiles = new(() => DemoFiles.Decode(Bulk));

    public static IReadOnlyList<DemoGroup> Groups => s_groups.Value;

    public static DemoGroup Binaries => Group(DemoContent.BinariesGroup);

    public static DemoGroup Bulk => Group(DemoContent.BulkGroup);

    public static DemoGroup Text => Group(DemoContent.TextGroup);

    public static IEnumerable<DemoArticle> AllArticles => Groups.SelectMany(g => g.Articles);

    /// <summary>The decoded files of <see cref="Binaries"/>, in posting order.</summary>
    public static IReadOnlyList<DecodedFile> BinaryFiles => s_binaryFiles.Value;

    /// <summary>The decoded files of <see cref="Bulk"/>, in posting order.</summary>
    public static IReadOnlyList<DecodedFile> BulkFiles => s_bulkFiles.Value;

    public static DemoGroup Group(string name) => Groups.Single(g => g.Name == name);

    /// <summary>The file of <see cref="Binaries"/> with this (decoded) name.</summary>
    public static DecodedFile BinaryFile(string name) => BinaryFiles.Single(f => f.Name == name);

    /// <summary>The article of <paramref name="group"/> whose RFC 2047-decoded subject is <paramref name="subject"/>.</summary>
    public static DemoArticle BySubject(DemoGroup group, string subject) =>
        group.Articles.Single(a => HeaderDecoder.DecodeEncodedWords(a.Subject) == subject);

    /// <summary>The overview record a client gets for <paramref name="article"/>, with the subject RFC 2047-decoded.</summary>
    public static ArticleHeader ToHeader(DemoArticle article) => new()
    {
        Number = article.Number,
        Subject = HeaderDecoder.DecodeEncodedWords(article.Subject),
        From = article.From,
        DateUtc = article.DateUtc,
        MessageId = article.MessageId,
        Bytes = article.Body.Length,
        Lines = article.Body.AsSpan().Count((byte)'\n'),
    };

    /// <summary>The posts of <paramref name="group"/> as the client lists them (multipart posts collapsed).</summary>
    public static IReadOnlyList<PostItem> Posts(DemoGroup group)
    {
        var collector = new BinaryCollector();
        collector.AddRange(group.Articles.Select(ToHeader));
        return collector.Items;
    }

    /// <summary>A raw article (header block, blank line, body) as <see cref="ArticleParser"/> expects it.</summary>
    public static byte[] RawArticle(DemoGroup group, DemoArticle article)
    {
        var header = new StringBuilder();
        header.Append("From: ").Append(article.From).Append("\r\n");
        header.Append("Newsgroups: ").Append(group.Name).Append("\r\n");
        header.Append("Subject: ").Append(article.Subject).Append("\r\n");
        header.Append("Message-ID: <").Append(article.MessageId).Append(">\r\n");
        foreach (var (name, value) in article.ExtraHeaders) header.Append(name).Append(": ").Append(value).Append("\r\n");
        header.Append("\r\n");
        return [.. Encoding.UTF8.GetBytes(header.ToString()), .. article.Body];
    }

    /// <summary>Asserts that two results of CreateGroups are identical, except for dates shifted by <paramref name="shift"/>.</summary>
    public static void AssertSameContent(IReadOnlyList<DemoGroup> expected, IReadOnlyList<DemoGroup> actual, TimeSpan shift)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int g = 0; g < expected.Count; g++)
        {
            Assert.Equal(expected[g].Name, actual[g].Name);
            Assert.Equal(expected[g].Description, actual[g].Description);
            Assert.Equal(expected[g].Articles.Count, actual[g].Articles.Count);
            for (int i = 0; i < expected[g].Articles.Count; i++)
            {
                var x = expected[g].Articles[i];
                var y = actual[g].Articles[i];
                Assert.Equal(x.Number, y.Number);
                Assert.Equal(x.MessageId, y.MessageId);
                Assert.Equal(x.Subject, y.Subject);
                Assert.Equal(x.From, y.From);
                Assert.Equal(x.DateUtc + shift, y.DateUtc);
                Assert.Equal(x.ExtraHeaders.OrderBy(h => h.Key, StringComparer.Ordinal), y.ExtraHeaders.OrderBy(h => h.Key, StringComparer.Ordinal));
                Assert.True(x.Body.AsSpan().SequenceEqual(y.Body), $"The body of {x.MessageId} differs.");
            }
        }
    }
}

/// <summary>One article of a binary file with its decoded data.</summary>
internal sealed record DecodedArticle(DemoArticle Article, SubjectInfo Subject, DecodedPart Decoded, byte[] Data);

/// <summary>The articles of one binary file (same poster and subject key, as the client combines them), sorted by part.</summary>
internal sealed class DecodedFile(string from, SubjectInfo subject)
{
    public string From { get; } = from;

    /// <summary>The parsed subject of the first article.</summary>
    public SubjectInfo Subject { get; } = subject;

    public List<DecodedArticle> Parts { get; } = [];

    /// <summary>File name from the yEnc/UU header.</summary>
    public string Name => Parts[0].Decoded.FileName ?? "";

    public DecodedPart Last => Parts[^1].Decoded;

    /// <summary>Every part the subject announces is in the group.</summary>
    public bool IsComplete => Parts.Count == Subject.TotalParts;

    /// <summary>
    /// The file with every part copied to its offset; parts whose message-id is in <paramref name="skip"/> stay zero, as a
    /// downloader writes an article the server does not have.
    /// </summary>
    public byte[] Assemble(IReadOnlyCollection<string>? skip = null)
    {
        var first = Parts[0].Decoded;
        if (first.Encoding != BodyEncoding.YEnc) return Parts[0].Data;
        var data = new byte[first.FileSize];
        foreach (var part in Parts)
        {
            if (skip is not null && skip.Contains(part.Article.MessageId)) continue;
            part.Data.CopyTo(data.AsSpan(checked((int)part.Decoded.Offset)));
        }
        return data;
    }
}

internal static class DemoFiles
{
    /// <summary>Decodes the binary articles of <paramref name="group"/> into files, in order of first appearance.</summary>
    public static IReadOnlyList<DecodedFile> Decode(DemoGroup group)
    {
        var files = new List<DecodedFile>();
        var byKey = new Dictionary<string, DecodedFile>(StringComparer.Ordinal);
        foreach (var article in group.Articles)
        {
            var info = SubjectParser.Parse(HeaderDecoder.DecodeEncodedWords(article.Subject));
            if (!info.IsBinary) continue;
            var decoded = BodyDecoder.Decode(article.Body, out byte[] data)
                          ?? throw new InvalidOperationException($"Article {article.MessageId} (\"{article.Subject}\") carries no binary data.");
            string key = article.From + "\n" + info.Key;
            if (!byKey.TryGetValue(key, out var file))
            {
                file = new DecodedFile(article.From, info);
                byKey.Add(key, file);
                files.Add(file);
            }
            file.Parts.Add(new DecodedArticle(article, info, decoded, data));
        }
        foreach (var file in files) file.Parts.Sort((a, b) => a.Subject.Part.CompareTo(b.Subject.Part));
        return files;
    }
}

internal static class DemoAssert
{
    /// <summary>A decoded part has its trailer, the declared CRC and size, the subject's file name and no warnings.</summary>
    public static void CleanPart(DecodedArticle part)
    {
        var decoded = part.Decoded;
        string id = part.Article.MessageId;
        if (decoded.Warnings.Count > 0) Assert.Fail($"{id}: {string.Join("; ", decoded.Warnings)}");
        Assert.True(decoded.HasTrailer, $"{id}: no trailer");
        Assert.False(decoded.CrcMismatch, $"{id}: CRC mismatch");
        Assert.False(decoded.SizeMismatch, $"{id}: size mismatch");
        Assert.Equal(decoded.DataLength, part.Data.Length);
        Assert.Equal(part.Subject.FileName, decoded.FileName);
        if (decoded.Encoding == BodyEncoding.YEnc)
        {
            Assert.True(decoded.ExpectedCrc.HasValue, $"{id}: no CRC");
            if (part.Subject.TotalParts > 1)
            {
                Assert.Equal(part.Subject.Part, decoded.Part);
                Assert.Equal(part.Subject.TotalParts, decoded.Total);
            }
        }
        else
        {
            Assert.Equal(BodyEncoding.UUEncode, decoded.Encoding);
        }
    }

    /// <summary>
    /// <paramref name="bmp"/> is an uncompressed 24-bit Windows bitmap (BITMAPFILEHEADER + BITMAPINFOHEADER, rows padded to
    /// four bytes) with some variety in its pixels. Returns its size.
    /// </summary>
    public static (int Width, int Height) Bitmap(byte[] bmp, string name)
    {
        Assert.True(bmp.Length > 54, $"{name} is too short for a bitmap.");
        Assert.True(bmp[0] == 'B' && bmp[1] == 'M', $"{name} has no BM signature.");
        var span = bmp.AsSpan();
        Assert.Equal(bmp.Length, BinaryPrimitives.ReadInt32LittleEndian(span[2..]));
        Assert.Equal(54, BinaryPrimitives.ReadInt32LittleEndian(span[10..]));
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(span[14..]));
        int width = BinaryPrimitives.ReadInt32LittleEndian(span[18..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(span[22..]);
        Assert.InRange(width, 1, 4096);
        Assert.InRange(height, 1, 4096);
        Assert.Equal((short)1, BinaryPrimitives.ReadInt16LittleEndian(span[26..]));
        Assert.Equal((short)24, BinaryPrimitives.ReadInt16LittleEndian(span[28..]));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(span[30..]));
        int stride = ((width * 3) + 3) & ~3;
        Assert.Equal(54 + (stride * height), bmp.Length);
        var pixels = span[54..];
        Assert.True(pixels.IndexOfAnyExcept(pixels[0]) >= 0, $"{name} is a single color.");
        return (width, height);
    }
}

internal static class DemoSubjectText
{
    /// <summary>
    /// Standalone words "yEnc" in <paramref name="text"/>: any case, no letter or digit right before or after (the way
    /// SubjectParser finds its yEnc marker, which it also removes from set and job names).
    /// </summary>
    public static int CountYEncWords(string text)
    {
        int count = 0;
        for (int i = text.IndexOf("yenc", StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf("yenc", i + 4, StringComparison.OrdinalIgnoreCase))
        {
            bool joinedBefore = i > 0 && char.IsLetterOrDigit(text[i - 1]);
            bool joinedAfter = i + 4 < text.Length && char.IsLetterOrDigit(text[i + 4]);
            if (!joinedBefore && !joinedAfter) count++;
        }
        return count;
    }

    /// <summary><paramref name="subject"/> without its quoted file name (quotes included).</summary>
    public static string WithoutQuotedName(string subject, string? fileName) =>
        fileName is null ? subject : subject.Replace("\"" + fileName + "\"", "", StringComparison.Ordinal);
}

/// <summary>A unique folder under the temp path, deleted with everything in it on dispose.</summary>
internal sealed class DemoTempFolder : IDisposable
{
    public DemoTempFolder()
    {
        Root = Path.Combine(Path.GetTempPath(), "gleaner-democontent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string PathOf(string name) => Path.Combine(Root, name);

    public string Write(string name, byte[] data)
    {
        string path = PathOf(name);
        File.WriteAllBytes(path, data);
        return path;
    }

    public void Dispose()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}

internal static class DemoNntp
{
    public static ServerConfig Config(int port) => new()
    {
        Name = "demo",
        Host = "127.0.0.1",
        Port = port,
        UseSsl = false,
        Connections = 4,
        TimeoutSeconds = 30,
    };

    /// <summary>A client connected to <paramref name="server"/> (caller disposes it).</summary>
    public static async Task<NntpClient> ConnectAsync(DemoNntpServer server)
    {
        var client = new NntpClient(Config(server.Port));
        try
        {
            await client.ConnectAsync();
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
        return client;
    }

    /// <summary>GROUP and XOVER over the whole group.</summary>
    public static async Task<List<ArticleHeader>> OverviewAsync(NntpClient client, string group)
    {
        var info = await client.GroupAsync(group);
        var headers = new List<ArticleHeader>();
        if (info.Count > 0) await client.OverviewAsync(info.Low, info.High, headers.Add);
        return headers;
    }
}
