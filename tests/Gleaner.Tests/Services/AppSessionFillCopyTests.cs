using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Fill copies (reposts of a part that its post has already) when the cached headers are read again after a fallback
/// charset change: a copy is read again with the new charset and kept, dropped when the server no longer has it, read
/// once a lagging server reports it, takes the place of an original that is gone, and the posts keep their read and
/// delete marks.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionFillCopyTests
{
    private const string KoreanFile = "한글영화.rar";

    static AppSessionFillCopyTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static Encoding Cp949 => Encoding.GetEncoding(949);

    [Fact]
    public async Task A_fill_copy_of_a_part_is_read_again_with_the_new_fallback_charset_and_kept()
    {
        const string name = "alt.binaries.fill.kept";
        await using var env = new SessionTestEnv();
        var (session, server, group, _) = await FetchWithFillAsync(env, name, plainAfterFill: false);

        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);
        var movie = FindFile(group, KoreanFile);
        Assert.Equal(["movie.part1@fill.test", "movie.part2@fill.test"], movie.Segments.Select(s => s.MessageId).Order(StringComparer.Ordinal));
        Assert.Equal(2, group.Count);

        // The cache holds the fill decoded with the new charset; the post keeps its own part 1 after a reload.
        session.CloseGroup(group);
        var cached = CachedHeaders(env, server, name);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, cached.Select(h => h.Number).Order());
        Assert.Contains(KoreanFile, cached.Single(h => h.Number == 4).Subject, StringComparison.Ordinal);
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(2, group.Count);
        Assert.Equal(2, FindFile(group, KoreanFile).PresentParts);
    }

    [Fact]
    public async Task A_fill_copy_the_server_no_longer_has_is_dropped_when_the_headers_are_read_again()
    {
        const string name = "alt.binaries.fill.gone";
        await using var env = new SessionTestEnv();
        var (session, server, group, raw) = await FetchWithFillAsync(env, name, plainAfterFill: true);
        raw.Remove(4); // taken down; the high watermark (5) still covers it

        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);
        Assert.True(Logged(session, "1 that the server no longer has was dropped"), LogText(session));
        session.CloseGroup(group);
        Assert.Equal(new long[] { 1, 2, 3, 5 }, CachedHeaders(env, server, name).Select(h => h.Number).Order());

        // Nothing decoded with the old charset is left over: no garbled post of the fill's part 1 next to the movie.
        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(2, FindFile(group, KoreanFile).PresentParts);
        Assert.Equal(3, group.Count);
    }

    [Fact]
    public async Task A_fill_copy_above_a_lagging_servers_high_watermark_is_read_again_once_the_server_reports_it()
    {
        const string name = "alt.binaries.fill.lagging";
        await using var env = new SessionTestEnv();
        var (session, server, group, raw) = await FetchWithFillAsync(env, name, plainAfterFill: false);
        string before = group.State.HeaderCharset!;
        raw.Remove(4); // a backend that lags behind: its high watermark (3) is below the fill

        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        // The post was read again and waits in the journal with the fill's turn still to come: nothing changed yet.
        Assert.Equal(before, group.State.HeaderCharset);
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p.FileName == KoreanFile);
        Assert.Equal(2, group.Count);

        raw.Set(4, KoreanPart(4, 1, "movie.part1.fill@fill.test")); // the backend caught up
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);
        Assert.Equal(2, FindFile(group, KoreanFile).PresentParts);
        Assert.Equal(2, group.Count);
        session.CloseGroup(group);
        var cached = CachedHeaders(env, server, name);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, cached.Select(h => h.Number).Order());
        Assert.Contains(KoreanFile, cached.Single(h => h.Number == 4).Subject, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Korean post of two parts, plus a fill (repost) of part 1 that the post does not use (the first copy wins), all
    /// cached decoded with windows-1252. The original part 1 is taken down and the fallback charset is switched to
    /// euc-kr: when the post's parts are read again, the fill copy, the only part 1 the server still has, takes its
    /// place, so the post stays complete, also after the group is opened again.
    /// </summary>
    [Fact]
    public async Task A_fill_copy_of_a_part_whose_original_is_gone_survives_reading_the_headers_again()
    {
        const string name = "alt.binaries.fill.original";
        await using var env = new SessionTestEnv();
        var cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        byte[] Part(int p) => cp949.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\"한글영화.rar\" yEnc ({p}/2)"));
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, RawLine(1, Ascii("\"plain.bin\" yEnc (1/1)"), "plain1@fill.test"));
        raw.Set(2, RawLine(2, Part(1), "movie.part1@fill.test"));
        raw.Set(3, RawLine(3, Part(2), "movie.part2@fill.test"));
        raw.Set(4, RawLine(4, Part(1), "movie.part1.fill@fill.test")); // a fill (repost) of part 1

        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var garbled = Find(group, p => p.FirstArticleNumber == 2);
        Assert.Equal(2, garbled.PresentParts);

        // The original part 1 is taken down; its fill stays. The user switches the fallback charset to Korean.
        raw.Remove(2);
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        var afterFetch = FindFile(group, "한글영화.rar");
        string inMemory = string.Join(", ", afterFetch.Segments.Select(s => s.MessageId));

        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        var movie = FindFile(group, "한글영화.rar");
        string reopened = string.Join(", ", movie.Segments.Select(s => s.MessageId));
        string[] log = session.Log.GetRecent().Where(e => e.Message.Contains("read again", StringComparison.Ordinal))
            .Select(e => e.Message).ToArray();
        Assert.True(movie.PresentParts == 2,
            $"After the headers were read again with euc-kr, \"한글영화.rar\" has {afterFetch.PresentParts}/2 parts [{inMemory}], and "
            + $"{movie.PresentParts}/2 [{reopened}] after the group was opened again, although the server still has the fill copy of "
            + $"part 1 (movie.part1.fill@fill.test). Log: {string.Join(" | ", log)}");
    }

    /// <summary>
    /// A part posted twice (a repost or fill of part 1) is cached twice, but the post keeps only the first copy
    /// (duplicate part numbers are ignored). After the fallback charset changes and the headers are read again, the
    /// other copy does not come back as a garbled post of its own, and the deleted post stays deleted, also after the
    /// group is opened again and fetched once more.
    /// </summary>
    [Fact]
    public async Task A_part_cached_twice_does_not_come_back_as_another_post_after_the_headers_are_read_again_and_reloaded()
    {
        const string name = "alt.binaries.fill.repost";
        await using var env = new SessionTestEnv();
        var cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        byte[] Line(long number, int part, string messageId) => OverviewLine(number,
            cp949.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\"한글영화.part01.rar\" yEnc ({part}/2)")),
            "poster@example.com", BaseDate, messageId);
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, 1, "k1@test"));
        raw.Set(2, Line(2, 2, "k2@test"));
        raw.Set(3, Line(3, 1, "k1.again@test")); // part 1 posted once more
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var garbled = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal((2, 2), (garbled.PresentParts, garbled.TotalParts));
        session.DeletePosts(group, [garbled], deleted: true);

        // The right fallback charset is set: the next fetch reads the cached headers with 8-bit text again.
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var recoded = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal("\"한글영화.part01.rar\" yEnc (1/2)", recoded.Subject);
        Assert.True(recoded.HasFlag(PostFlags.Deleted));
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);

        // The next start (or the group released and opened again), and one more fetch.
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        var reloaded = group.GetPostsSnapshot();
        int unread = group.UnreadCount;
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var later = group.GetPostsSnapshot();

        Assert.True(reloaded.Length == 1 && later.Length == 1 && unread == 0,
            $"after the reload the group has {reloaded.Length} posts ({Describe(reloaded)}), {unread} unread, and after one more "
            + $"fetch {later.Length}: the second copy of part 1 stayed in the cache with its windows-1252 decoding, and the cache "
            + $"is recorded as decoded with {group.State.HeaderCharset}");
    }

    /// <summary>
    /// Two Korean single-part posts, each with a fill (repost) of its part that the post does not use (the first copy
    /// wins), cached decoded with windows-1252; one post is deleted, the other marked read. The originals are taken
    /// down (the fills stay) and the fallback charset is switched to euc-kr: when the headers are read again, the fills
    /// make the posts anew and the posts keep their delete and read marks.
    /// </summary>
    [Fact]
    public async Task Posts_keep_their_delete_and_read_marks_when_only_their_fill_copies_are_left_after_reading_the_headers_again()
    {
        const string name = "alt.binaries.fill.marks";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, "\"plain.bin\" yEnc (1/1)", "plain@fill.test"));
        raw.Set(2, Line(2, "\"삭제한사진.jpg\" yEnc (1/1)", "deleted@fill.test"));
        raw.Set(3, Line(3, "\"삭제한사진.jpg\" yEnc (1/1)", "deleted.fill@fill.test"));
        raw.Set(4, Line(4, "\"읽은사진.jpg\" yEnc (1/1)", "read@fill.test"));
        raw.Set(5, Line(5, "\"읽은사진.jpg\" yEnc (1/1)", "read.fill@fill.test"));

        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(3, group.Count); // the fills are extra copies of the posts' parts
        session.DeletePosts(group, [Find(group, p => p.FirstArticleNumber == 2)], deleted: true);
        session.MarkRead(group, [Find(group, p => p.FirstArticleNumber == 4)], read: true);
        Assert.Equal(1, group.UnreadCount);

        // The originals are taken down; their fills stay. The user switches the fallback charset to Korean.
        raw.Remove(2);
        raw.Remove(4);
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        var deleted = FindFile(group, "삭제한사진.jpg");
        var read = FindFile(group, "읽은사진.jpg");
        Assert.True(deleted.HasFlag(PostFlags.Deleted) && read.IsRead && group.UnreadCount == 1,
            $"After the headers were read again with euc-kr, the post the user deleted (now article {deleted.FirstArticleNumber}, its fill) "
            + $"is {(deleted.HasFlag(PostFlags.Deleted) ? "deleted" : "NOT deleted")} and {(deleted.IsRead ? "read" : "unread")}, the post marked "
            + $"read (now article {read.FirstArticleNumber}) is {(read.IsRead ? "read" : "unread")}; unread posts: {group.UnreadCount} (1 before). "
            + $"Read marks: {group.State.Read}, delete marks: {group.State.Deleted}.");
    }

    [Fact]
    public async Task A_fill_that_makes_a_post_anew_after_the_headers_are_read_again_keeps_the_posts_mark_also_after_opening_the_group_again()
    {
        const string name = "alt.binaries.fill.anew";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, "\"first.bin\" yEnc (1/1)", "first@fill.test")); // stays, so the low watermark stays 1
        raw.Set(2, Line(2, "\"읽은사진.jpg\" yEnc (1/1)", "read@fill.test"));
        raw.Set(3, Line(3, "\"읽은사진.jpg\" yEnc (1/1)", "read.fill@fill.test"));
        raw.Set(4, Line(4, "\"그냥사진.jpg\" yEnc (1/1)", "plain@fill.test"));
        raw.Set(5, Line(5, "\"그냥사진.jpg\" yEnc (1/1)", "plain.fill@fill.test"));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(3, group.Count); // the fills are extra copies of the posts' parts
        session.MarkRead(group, [Find(group, p => p.FirstArticleNumber == 2)], read: true);

        // The originals are taken down, the fills stay; the fallback charset is set right.
        raw.Remove(2);
        raw.Remove(4);
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        AssertMarks(group, "after reading the headers again");
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        AssertMarks(group, "after opening the group again");

        static void AssertMarks(GroupData group, string when)
        {
            var read = FindFile(group, "읽은사진.jpg");
            var plain = FindFile(group, "그냥사진.jpg");
            Assert.True(read.IsRead && read.FirstArticleNumber == 3 && !plain.IsRead && plain.FirstArticleNumber == 5,
                $"{when}: the post marked read is article {read.FirstArticleNumber} ({(read.IsRead ? "read" : "unread")}), the other one "
                + $"article {plain.FirstArticleNumber} ({(plain.IsRead ? "read" : "unread")}); read marks: {group.State.Read}.");
            Assert.Equal(3, group.Count);
            Assert.Equal(2, group.UnreadCount); // the other one and first.bin
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A plain post, a Korean post of two parts and a fill (repost) of its part 1 that the post does not use (the first
    /// copy wins), fetched with windows-1252 (the Korean subjects come out garbled); then the fallback charset is switched
    /// to euc-kr. With <paramref name="plainAfterFill"/> a plain post follows the fill.
    /// </summary>
    private static async Task<(AppSession Session, ServerConfig Server, GroupData Group, MutableOverviewServer Raw)> FetchWithFillAsync(
        SessionTestEnv env, string name, bool plainAfterFill)
    {
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, "\"plain1.bin\" yEnc (1/1)", "plain1@fill.test"));
        raw.Set(2, KoreanPart(2, 1, "movie.part1@fill.test"));
        raw.Set(3, KoreanPart(3, 2, "movie.part2@fill.test"));
        raw.Set(4, KoreanPart(4, 1, "movie.part1.fill@fill.test"));
        if (plainAfterFill) raw.Set(5, Line(5, "\"plain5.bin\" yEnc (1/1)", "plain5@fill.test"));

        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal("windows-1252", group.State.HeaderCharset);
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p.FileName == KoreanFile);
        Assert.Equal(2, Find(group, p => p.FirstArticleNumber == 2).PresentParts);

        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        return (session, server, group, raw);
    }

    /// <summary>An overview line whose subject is CP949 bytes (plain ASCII stays ASCII).</summary>
    private static byte[] Line(long number, string subject, string messageId) =>
        OverviewLine(number, Cp949.GetBytes(subject), "poster@example.com", BaseDate, messageId);

    private static byte[] KoreanPart(long number, int part, string messageId) =>
        Line(number, string.Create(CultureInfo.InvariantCulture, $"\"{KoreanFile}\" yEnc ({part}/2)"), messageId);

    /// <summary>"n\tsubject\tfrom\tdate\t&lt;id&gt;\t\tbytes\tlines" with the subject as raw bytes.</summary>
    private static byte[] RawLine(long number, byte[] subject, string messageId) =>
        OverviewLine(number, subject, "poster@example.com", BaseDate, messageId);

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>Every record of the group's header cache.</summary>
    private static List<ArticleHeader> CachedHeaders(SessionTestEnv env, ServerConfig server, string group)
    {
        var headers = new List<ArticleHeader>();
        new HeaderCache(env.Paths).Load(server.Id, group, headers.Add);
        return headers;
    }

    private static string Describe(IEnumerable<PostItem> posts) =>
        string.Join("; ", posts.Select(p => string.Create(CultureInfo.InvariantCulture,
            $"\"{p.Subject}\" {p.PresentParts}/{p.TotalParts} [{p.Flags}]")));

    private static bool Logged(AppSession session, string text) =>
        session.Log.GetRecent().Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    private static string LogText(AppSession session) => "Log: " + string.Join(" | ", session.Log.GetRecent().Select(e => e.Message));
}
