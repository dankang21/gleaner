using System.Diagnostics;
using System.Globalization;
using System.Text;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// Cached headers read again after a fallback charset change: a journal that survives a failed or cancelled rewrite of
/// the cache, closing and purging the group without waiting for the rewrite, the leftovers of a removed server, and
/// 8-bit message-ids.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionHeaderRecodeTests
{
    private const string KoreanSubject = "\"한글영화.rar\" yEnc (1/1)";

    private static readonly Encoding Cp949;

    static AppSessionHeaderRecodeTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp949 = Encoding.GetEncoding(949);
    }

    // ---- Headers read again after a fallback charset change -----------------------------------------------------------

    /// <summary>
    /// The rewrite that puts the headers read again in place fails (here: a folder where its temporary copy goes). The
    /// headers read so far wait in the journal: the next fetch puts them in place without reading them from the server
    /// again, and only then is the cache recorded as decoded with the new charset.
    /// </summary>
    [Fact]
    public async Task Headers_read_again_survive_a_failed_rewrite_and_the_next_fetch_puts_them_in_place_without_reading_them_again()
    {
        const string name = "alt.binaries.resume";
        await using var env = new SessionTestEnv();
        var run = await StartFailedRecodeAsync(env, name);
        var (session, group, raw) = (run.Session, run.Group, run.Raw);

        Assert.True(File.Exists(run.Journal), "the headers read again were not kept");
        Assert.Equal(run.OldCharset, group.State.HeaderCharset);
        Assert.Equal(3, group.Count);
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p.Subject == KoreanSubject); // memory shows what the cache holds

        Directory.Delete(run.Copy);
        int mark = raw.Commands.Count;
        var resumed = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        var overviews = raw.Commands.Skip(mark).Where(IsOverview).ToList();

        Assert.False(resumed.Cancelled);
        Assert.True(overviews.Count == 0, "the headers in the journal were read again: " + string.Join(", ", overviews));
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);
        Assert.Equal(3, group.Count);
        Assert.True(FindSubject(group, KoreanSubject).IsRead); // read marks go by article number
        Assert.False(File.Exists(run.Journal), "the journal was left behind");
        Assert.Contains(session.Log.GetRecent(), e => e.Message.Contains(": 1 cached header read again", StringComparison.Ordinal));

        // The cache holds the new text.
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(run.Server, name);
        Assert.Equal(3, group.Count);
        Assert.True(FindSubject(group, KoreanSubject).IsRead);
    }

    /// <summary>Removing the server takes its journals of headers read again and the leftovers of cache rewrites along.</summary>
    [Fact]
    public async Task Removing_the_server_deletes_its_headers_read_again_and_the_leftovers_of_cache_rewrites()
    {
        const string name = "alt.binaries.remove";
        await using var env = new SessionTestEnv();
        var run = await StartFailedRecodeAsync(env, name);
        Assert.True(File.Exists(run.Journal), "the headers read again were not kept");

        run.Session.Settings.Servers.Remove(run.Server);
        run.Session.ApplySettings();

        Assert.True(run.Group.IsClosed);
        Assert.False(File.Exists(run.Journal), "the journal of the removed server is still there");
        Assert.False(Directory.Exists(ScratchPaths(env, AppSession.RecodeFolderName).GetServerCacheDir(run.Server.Id)));
        Assert.False(Directory.Exists(ScratchPaths(env, HeaderCacheRewriter.TempFolderName).GetServerCacheDir(run.Server.Id)));
        Assert.False(Directory.Exists(env.Paths.GetServerCacheDir(run.Server.Id)));
    }

    /// <summary>
    /// Closing the group (the app switching groups, closing, removing the server) while the cache is rewritten with the
    /// headers read again stops the rewrite instead of waiting for it; the cache stays whole, and the next fetch after the
    /// group is opened again reads the headers again and puts them in place.
    /// </summary>
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Closing_the_group_during_the_rewrite_with_headers_read_again_does_not_wait_and_keeps_the_cache_whole()
    {
        const string name = "alt.binaries.close";
        const int headers = 600_000;
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Generate(headers, n => Line(n,
            n == headers ? Cp949.GetBytes(KoreanSubject) : Ascii(string.Create(CultureInfo.InvariantCulture, $"\"file{n:D6}.bin\" yEnc (1/1)")),
            Ascii(string.Create(CultureInfo.InvariantCulture, $"c{n}@test"))));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(headers, (await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0)).NewHeaders);

        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        string copy = ScratchPaths(env, HeaderCacheRewriter.TempFolderName).GetHeaderFile(server.Id, name);
        var watch = Stopwatch.StartNew();
        var fetch = Task.Run(() => session.FetchHeadersAsync(group, HeaderFetchMode.New, 0));
        while (!File.Exists(copy) && !fetch.IsCompleted && watch.ElapsedMilliseconds < 60_000) await Task.Delay(5);
        bool rewriting = File.Exists(copy) && !fetch.IsCompleted;

        var close = Stopwatch.StartNew();
        session.CloseGroup(group);
        close.Stop();
        await fetch; // cancelled (closed), unless the rewrite had just finished

        Assert.True(rewriting, "the cache rewrite of the headers read again was not seen");
        Assert.True(close.ElapsedMilliseconds < TestTiming.Ms(250), $"CloseGroup waited {close.ElapsedMilliseconds:N0} ms for the cache rewrite");

        group = await session.OpenGroupAsync(server, name);
        Assert.Equal(headers, group.Count);
        Assert.False(File.Exists(copy), "the temporary copy was left behind");
        var again = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(again.Cancelled);
        Assert.Equal(headers, group.Count);
        Assert.Equal(headers, FindSubject(group, KoreanSubject).FirstArticleNumber);
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);
    }

    /// <summary>
    /// Purge Headers right after cancelling a fetch that rewrites the whole header cache with headers read again (after
    /// a fallback charset change) returns at once instead of waiting for the rewrite under the group's exclusive lock.
    /// CloseGroup, Unsubscribe with "delete cached headers" and removing the server take that lock the same way.
    /// </summary>
    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task Purge_after_cancelling_a_fetch_that_reads_headers_again_does_not_wait_for_a_rewrite_of_the_whole_cache()
    {
        const string name = "alt.binaries.bigcache";
        const int headers = 600_000;
        await using var env = new SessionTestEnv();
        var cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        byte[] korean = cp949.GetBytes("\"한글영화.rar\" yEnc (1/1)");
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Generate(headers, n => OverviewLine(n,
            n == headers ? korean : Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\"file{n:D6}.bin\" yEnc (1/1)")),
            "poster@example.com", BaseDate, string.Create(CultureInfo.InvariantCulture, $"g{n}@test")));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(headers, (await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0)).NewHeaders);

        // One cached header has 8-bit text: the next fetch reads it again and rewrites the cache.
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        string copy = new AppPaths(Path.Combine(env.Paths.CacheDir, HeaderCacheRewriter.TempFolderName)).GetHeaderFile(server.Id, name);
        using var cts = new CancellationTokenSource();
        var fetchWatch = Stopwatch.StartNew();
        var fetch = Task.Run(() => session.FetchHeadersAsync(group, HeaderFetchMode.New, 0, null, cts.Token));
        while (!File.Exists(copy) && !fetch.IsCompleted && fetchWatch.ElapsedMilliseconds < 60_000) await Task.Delay(5);
        bool rewriting = File.Exists(copy) && !fetch.IsCompleted;
        long startedAt = fetchWatch.ElapsedMilliseconds;

        // Purge Headers: the UI cancels the group's fetch, then purges on the UI thread.
        cts.Cancel();
        var purge = Stopwatch.StartNew();
        session.PurgeGroup(group);
        purge.Stop();
        var result = await fetch;
        long finishedAt = fetchWatch.ElapsedMilliseconds;

        Assert.True(rewriting, "the cache rewrite of the recode was not seen");
        Assert.True(purge.ElapsedMilliseconds < TestTiming.Ms(250),
            $"Purge Headers blocked the calling (UI) thread for {purge.ElapsedMilliseconds:N0} ms: the fetch was cancelled "
            + $"{startedAt:N0} ms after it started, while the recode rewrote the whole cache ({headers:N0} headers) to replace "
            + $"the 1 header read again, and the rewrite went on under the group's exclusive lock until {finishedAt:N0} ms "
            + $"(fetch result: cancelled={result.Cancelled})");
    }

    /// <summary>
    /// An 8-bit message-id (not allowed, but seen) decodes with the fallback charset like the subject: after the charset
    /// changed it differs from the cached one, yet it is the same article. The post is read again, not dropped.
    /// </summary>
    [Fact]
    public async Task A_post_with_an_8bit_message_id_is_read_again_and_kept_after_the_fallback_charset_changed()
    {
        const string name = "alt.binaries.idkept";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, Ascii("\"plain1.bin\" yEnc (1/1)"), Ascii("plain1@test")));
        raw.Set(2, Line(2, Cp949.GetBytes(KoreanSubject), Cp949.GetBytes("한글2@test")));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(2, group.Count);

        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.Equal(2, group.Count);
        var korean = FindSubject(group, KoreanSubject);
        Assert.Equal("한글2@test", AppSession.FirstMessageId(korean));
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);
        Assert.DoesNotContain(session.Log.GetRecent(), e => e.Message.Contains("no longer has", StringComparison.Ordinal));
    }

    /// <summary>
    /// A server lagging behind the cache after a fallback charset change: the newest cached articles it reports include
    /// one with an 8-bit message-id, which decodes differently now. That is no renumbering: the cache and the marks stay.
    /// </summary>
    [Fact]
    public async Task A_lagging_server_after_a_charset_change_is_not_taken_for_a_renumbering_because_of_an_8bit_message_id()
    {
        const string name = "alt.binaries.lag";
        await using var env = new SessionTestEnv();
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, Ascii("\"plain1.bin\" yEnc (1/1)"), Ascii("plain1@test")));
        raw.Set(2, Line(2, Ascii("\"plain2.bin\" yEnc (1/1)"), Ascii("plain2@test")));
        raw.Set(3, Line(3, Cp949.GetBytes(KoreanSubject), Cp949.GetBytes("한글3@test")));
        raw.Set(4, Line(4, Ascii("\"plain4.bin\" yEnc (1/1)"), Ascii("plain4@test")));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(4, group.Count);
        session.MarkRead(group, [FindFile(group, "plain1.bin")], read: true);

        // The charset is corrected, and the server (another backend) has not got article 4 yet.
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        raw.Remove(4);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.False(result.Cancelled);
        Assert.DoesNotContain(session.Log.GetRecent(), e => e.Message.Contains("renumbered", StringComparison.Ordinal));
        Assert.Equal(4, group.Count);
        Assert.True(FindFile(group, "plain1.bin").IsRead);
        Assert.Equal(3, FindSubject(group, KoreanSubject).FirstArticleNumber);
        Assert.Equal(OverviewParser.FallbackEncoding.WebName, group.State.HeaderCharset);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    private sealed record FailedRecode(AppSession Session, ServerConfig Server, GroupData Group, MutableOverviewServer Raw, string OldCharset,
        string Copy, string Journal);

    /// <summary>
    /// A group of three posts (the second with a cp949 subject) fetched with windows-1252, the fallback charset changed
    /// to euc-kr, and one fetch whose cache rewrite fails because a folder stands where its temporary copy goes. The
    /// post read again waits in the journal; the folder is still there.
    /// </summary>
    private static async Task<FailedRecode> StartFailedRecodeAsync(SessionTestEnv env, string name)
    {
        var raw = new MutableOverviewServer(name);
        env.Track(raw);
        raw.Set(1, Line(1, Ascii("\"plain1.bin\" yEnc (1/1)"), Ascii("plain1@test")));
        raw.Set(2, Line(2, Cp949.GetBytes(KoreanSubject), Ascii("korean2@test")));
        raw.Set(3, Line(3, Ascii("\"plain3.bin\" yEnc (1/1)"), Ascii("plain3@test")));
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, raw.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.Equal(3, group.Count);
        string oldCharset = group.State.HeaderCharset!;
        var garbled = Find(group, p => p.FirstArticleNumber == 2);
        Assert.NotEqual(KoreanSubject, garbled.Subject);
        session.MarkRead(group, [garbled], read: true);

        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        string copy = ScratchPaths(env, HeaderCacheRewriter.TempFolderName).GetHeaderFile(server.Id, name);
        string journal = ScratchPaths(env, AppSession.RecodeFolderName).GetHeaderFile(server.Id, name);
        Directory.CreateDirectory(copy);
        int mark = raw.Commands.Count;
        var failed = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.False(failed.Cancelled);
        Assert.Equal(new[] { "XOVER 2-2" }, raw.Commands.Skip(mark).Where(IsOverview).ToList());
        Assert.Contains(session.Log.GetRecent(),
            e => e.Message.Contains("rewriting the header cache with the headers read again failed", StringComparison.Ordinal));
        return new FailedRecode(session, server, group, raw, oldCharset, copy, journal);
    }

    private static AppPaths ScratchPaths(SessionTestEnv env, string folder) => new(Path.Combine(env.Paths.CacheDir, folder));

    private static bool IsOverview(string command) =>
        command.StartsWith("XOVER", StringComparison.OrdinalIgnoreCase) || command.StartsWith("OVER", StringComparison.OrdinalIgnoreCase);

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>"n\tsubject\tfrom\tdate\t&lt;id&gt;\t\tbytes\tlines" with the subject and the message-id as raw bytes.</summary>
    private static byte[] Line(long number, byte[] subject, byte[] messageId)
    {
        string date = BaseDate.ToString("ddd, dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " +0000";
        var bytes = new List<byte>(subject.Length + messageId.Length + 96);
        bytes.AddRange(Ascii(number.ToString(CultureInfo.InvariantCulture) + "\t"));
        bytes.AddRange(subject);
        bytes.AddRange(Ascii("\tposter@example.com\t" + date + "\t<"));
        bytes.AddRange(messageId);
        bytes.AddRange(Ascii(">\t\t1234\t12"));
        return bytes.ToArray();
    }
}
