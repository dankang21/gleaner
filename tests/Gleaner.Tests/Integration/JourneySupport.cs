using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Content builders and checks of the journey tests: demo servers with changed numbering or extra groups, yEnc posts
/// with chosen names (also as CP949 bytes), log and queue-folder inspection.
/// </summary>
internal static class JourneyKit
{
    public static readonly Encoding Cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;

    /// <summary>A demo server of <paramref name="groups"/> on a free loopback port; the caller disposes it.</summary>
    public static DemoNntpServer StartServer(IEnumerable<DemoGroup> groups, DemoServerOptions? options = null)
    {
        var server = new DemoNntpServer(groups, options ?? new DemoServerOptions { MaxConnections = 20 });
        server.Start(0);
        return server;
    }

    /// <summary>
    /// The demo groups (no bulk posts) with every article of the binaries group <paramref name="shift"/> numbers higher
    /// (lower when negative) and the <paramref name="dropNewest"/> newest of them left out.
    /// </summary>
    public static IReadOnlyList<DemoGroup> DemoGroups(DateTime now, long shift = 0, int dropNewest = 0)
    {
        var groups = DemoContent.CreateGroups(now, 0);
        var binaries = groups.Single(g => g.Name == DemoContent.BinariesGroup);
        if (dropNewest > 0) binaries.Articles.RemoveRange(binaries.Articles.Count - dropNewest, dropNewest);
        foreach (var article in binaries.Articles) article.Number += shift;
        return groups;
    }

    /// <summary>
    /// The articles of one file posted as yEnc ('{subjectPrefix}"name" yEnc (p/t)', parts of <paramref name="partSize"/>
    /// bytes, message-ids "{idPrefix}.p{p}@journey.test"). The =ybegin name is written in <paramref name="nameEncoding"/>
    /// (UTF-8 when null), the subject is always the Unicode name.
    /// </summary>
    public static List<DemoArticle> FileArticles(string fileName, byte[] data, int partSize, string from, string idPrefix,
        string subjectPrefix, DateTime date, Encoding? nameEncoding = null)
    {
        var encoded = EncodedFile.FromYEnc(fileName, data, partSize);
        var result = new List<DemoArticle>(encoded.Parts);
        for (int p = 1; p <= encoded.Parts; p++)
        {
            byte[] body = encoded.CopyBody(p);
            if (nameEncoding is not null) body = WithYEncName(body, nameEncoding.GetBytes(fileName));
            result.Add(new DemoArticle
            {
                MessageId = string.Create(CultureInfo.InvariantCulture, $"{idPrefix}.p{p}@journey.test"),
                Subject = string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}\"{fileName}\" yEnc ({p}/{encoded.Parts})"),
                From = from,
                DateUtc = date.AddSeconds(p),
                Body = body,
            });
        }
        return result;
    }

    /// <summary>The articles of an already encoded demo file under its own name.</summary>
    public static List<DemoArticle> FileArticles(EncodedFile file, string from, string idPrefix, string subjectPrefix, DateTime date)
    {
        var result = new List<DemoArticle>(file.Parts);
        for (int p = 1; p <= file.Parts; p++)
        {
            result.Add(new DemoArticle
            {
                MessageId = string.Create(CultureInfo.InvariantCulture, $"{idPrefix}.p{p}@journey.test"),
                Subject = string.Create(CultureInfo.InvariantCulture, $"{subjectPrefix}\"{file.Name}\" yEnc ({p}/{file.Parts})"),
                From = from,
                DateUtc = date.AddSeconds(p),
                Body = file.CopyBody(p),
            });
        }
        return result;
    }

    /// <summary>The body with the name of its =ybegin line replaced by <paramref name="rawName"/>.</summary>
    private static byte[] WithYEncName(byte[] body, byte[] rawName)
    {
        int lineEnd = body.AsSpan().IndexOf("\r\n"u8);
        int name = body.AsSpan(0, lineEnd).IndexOf("name="u8);
        if (lineEnd < 0 || name < 0) throw new InvalidDataException("No =ybegin name in the body.");
        name += 5;
        var result = new byte[name + rawName.Length + body.Length - lineEnd];
        body.AsSpan(0, name).CopyTo(result);
        rawName.CopyTo(result.AsSpan(name));
        body.AsSpan(lineEnd).CopyTo(result.AsSpan(name + rawName.Length));
        return result;
    }

    /// <summary>A group of the given articles (numbered 1, 2, ... in list order).</summary>
    public static DemoGroup Group(string name, IEnumerable<DemoArticle> articles)
    {
        var group = new DemoGroup(name, "Journey test group");
        long number = 0;
        foreach (var article in articles)
        {
            article.Number = ++number;
            group.Articles.Add(article);
        }
        return group;
    }

    // ---- Log -----------------------------------------------------------------------------------------------------------

    /// <summary>How many entries the session log holds now (it keeps the newest 5,000).</summary>
    public static int LogMark(AppSession session) => session.Log.GetRecent().Count;

    /// <summary>The log entries written after <paramref name="mark"/>.</summary>
    public static List<LogEntry> LogSince(AppSession session, int mark) => session.Log.GetRecent().Skip(mark).ToList();

    public static string Describe(IEnumerable<LogEntry> entries) => string.Join(Environment.NewLine, entries.Select(e => "  " + e));

    // ---- Queue folder --------------------------------------------------------------------------------------------------

    /// <summary>queue.json: its format version and the job ids it lists.</summary>
    public static (int Version, List<Guid> Order) ReadQueueIndex(AppPaths paths)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(paths.QueueFile));
        int version = 0;
        var order = new List<Guid>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "Version", StringComparison.OrdinalIgnoreCase)) version = property.Value.GetInt32();
            else if (string.Equals(property.Name, "Order", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Array)
            {
                order.AddRange(property.Value.EnumerateArray().Select(e => e.GetGuid()));
            }
        }
        return (version, order);
    }

    /// <summary>The names of the job files in the "queue" folder next to queue.json, sorted.</summary>
    public static List<string> JobFileNames(AppPaths paths)
    {
        string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(paths.QueueFile))!, "queue");
        if (!Directory.Exists(folder)) return new List<string>();
        return Directory.GetFiles(folder, "*.json").Select(p => Path.GetFileName(p)!).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string JobFileName(Guid id) => id.ToString("N") + ".json";

    // ---- Files ---------------------------------------------------------------------------------------------------------

    /// <summary>readme.txt and the four bitmaps of the demo zip lie in <paramref name="folder"/>, equal to the archive's entries.</summary>
    public static void AssertZipExtracted(string folder)
    {
        foreach (var (name, data) in ZipEntries())
        {
            string path = Path.Combine(folder, name);
            Assert.True(File.Exists(path), $"{name} was not extracted to {folder}. The folder holds: {Listing(folder)}");
            Assert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(data), $"{name} in {folder} differs from the archive's entry.");
        }
    }

    /// <summary>The entries of the demo zip (name, data).</summary>
    public static List<(string Name, byte[] Data)> ZipEntries()
    {
        var result = new List<(string, byte[])>();
        using var archive = new ZipArchive(new MemoryStream(DemoOriginals.Data(DemoOriginals.ZipName)), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            result.Add((entry.FullName, copy.ToArray()));
        }
        return result;
    }

    /// <summary>The file names (and sub-folders, with a trailing backslash) directly in <paramref name="folder"/>, sorted.</summary>
    public static List<string> Entries(string folder)
    {
        if (!Directory.Exists(folder)) return new List<string>();
        return Directory.GetFiles(folder).Select(p => Path.GetFileName(p)!)
            .Concat(Directory.GetDirectories(folder).Select(p => Path.GetFileName(p)! + "\\"))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string Listing(string folder) => "[" + string.Join(", ", Entries(folder)) + "]";

    public static bool SameBytes(string path, byte[] expected) => File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(expected);
}
