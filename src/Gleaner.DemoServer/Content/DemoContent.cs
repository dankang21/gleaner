using System.Collections.Frozen;

namespace Gleaner.DemoServer;

/// <summary>
/// Deterministic demo content for "--demo" mode, screenshots and end-to-end tests. Everything except dates (relative
/// to the given "now") is byte-identical on every call. Creating all groups with the default bulk size takes well
/// under two seconds.
///
/// <see cref="BinariesGroup"/> (alt.binaries.gleaner.demo):
///  - set "Gleaner Demo Pack": "gleaner-demo.zip" (~2.5 MB, 256 KiB yEnc parts, contains readme.txt + BMP images),
///    "gleaner-demo.par2" index and recovery volumes "gleaner-demo.vol00+01.par2", "gleaner-demo.vol01+02.par2",
///    "gleaner-demo.vol03+04.par2", "gleaner-demo.vol07+01.par2" (slice size 64 KiB, 8 recovery slices), posted as
///    "[n/N] - \"name\" yEnc (p/t)". One zip article is in
///    <see cref="MissingMessageIds"/> (listed in the overview, body answers 430), so a download needs the volumes and a
///    PAR2 repair before the zip extracts;
///  - set "Sunset Photos": four single-part BMP images (image preview);
///  - "broken-video.mkv": 20 parts posted, only 15 in the group (incomplete post);
///  - "old-school.txt": a UU-encoded single-part post;
///  - "random-data.bin": ~8 MB of seeded random data in 32 parts (progress/speed demo);
///  - a file with a Korean UTF-8 name ("한글 파일.txt") and a few text posts (requests/comments).
/// <see cref="BulkGroup"/> (alt.binaries.gleaner.bulk): <c>bulkPosts</c> small multipart yEnc posts from ~40 posters in
///    ~400 sets with realistic subjects, for list/filter performance.
/// <see cref="TextGroup"/> (gleaner.test.text): plain ASCII, UTF-8 Korean with an RFC 2047 subject, EUC-KR body,
///    quoted-printable, a MIME multipart post with a base64 image attachment and a reply thread.
/// </summary>
public static class DemoContent
{
    public const string BinariesGroup = "alt.binaries.gleaner.demo";
    public const string BulkGroup = "alt.binaries.gleaner.bulk";
    public const string TextGroup = "gleaner.test.text";

    /// <summary>Largest accepted <c>bulkPosts</c> (each post takes about 3 KB of memory).</summary>
    public const int MaxBulkPosts = 1_000_000;

    /// <summary>Earliest accepted "now" (the content reaches 30 days back).</summary>
    private static readonly DateTime EarliestNow = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly FrozenSet<string> s_missing = FrozenSet.ToFrozenSet([DemoBinariesGroup.MissingArticleId], StringComparer.Ordinal);

    /// <summary>
    /// Creates the three demo groups (message-ids without angle brackets, bodies CRLF and not dot-stuffed). Article
    /// dates are <paramref name="nowUtc"/> (truncated to whole seconds; a local time is converted, an unspecified one
    /// taken as UTC) minus fixed offsets of up to 30 days. Every call returns new objects.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bulkPosts"/> is negative or above
    /// <see cref="MaxBulkPosts"/>, or <paramref name="nowUtc"/> is before 1980.</exception>
    public static IReadOnlyList<DemoGroup> CreateGroups(DateTime nowUtc, int bulkPosts = 5000)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bulkPosts);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bulkPosts, MaxBulkPosts);
        DateTime now = ToUtc(nowUtc);
        if (now < EarliestNow) throw new ArgumentOutOfRangeException(nameof(nowUtc), nowUtc, "The demo content needs a date after 1980.");
        now = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        var assets = DemoAssets.Shared;
        return
        [
            DemoBinariesGroup.Create(now, assets),
            DemoBulkGroup.Create(now, bulkPosts),
            DemoTextGroup.Create(now, assets),
        ];
    }

    /// <summary>Message-ids (without brackets) listed in the overview whose bodies the demo server reports missing.</summary>
    public static IReadOnlyCollection<string> MissingMessageIds => s_missing;

    /// <summary>Server options for the demo: no authentication, <see cref="MissingMessageIds"/> registered, 20 connections.</summary>
    public static DemoServerOptions CreateOptions()
    {
        var options = new DemoServerOptions { MaxConnections = 20 };
        foreach (string id in s_missing) options.MissingMessageIds.Add(id);
        return options;
    }

    /// <summary>Creates the groups and starts a demo server on a free loopback port (caller disposes it).</summary>
    public static DemoNntpServer StartServer(DateTime nowUtc, int bulkPosts = 5000)
    {
        var server = new DemoNntpServer(CreateGroups(nowUtc, bulkPosts), CreateOptions());
        try
        {
            server.Start(0);
        }
        catch
        {
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
        return server;
    }

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Utc => value,
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
