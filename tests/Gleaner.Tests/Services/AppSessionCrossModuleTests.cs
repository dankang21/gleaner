using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using static Gleaner.Tests.Services.TestContent;

namespace Gleaner.Tests.Services;

/// <summary>
/// End-to-end tests of the services module (AppSession, NzbWatchFolder, CharsetFallback) together with the header
/// cache, the download manager and post-processing: header fetching, fallback charsets, queueing, download marks, the
/// NZB watch folder and removing a server. The assertion messages describe what happened when a test fails.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionCrossModuleTests
{
    private const string PosterA = "Poster A <a@example.com>";
    private const string SetGroup = "alt.binaries.sets";
    private const string ParGroup = "alt.binaries.par";

    static AppSessionCrossModuleTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    // ---- Header fetching -------------------------------------------------------------------------------------------

    /// <summary>
    /// Articles that an interrupted New fetch skipped count as new for the probe, and the next New fetch gets them.
    /// </summary>
    [Fact]
    public async Task The_gap_left_by_an_interrupted_New_fetch_is_seen_by_the_probe_and_fetched_by_the_next_New_fetch()
    {
        const string name = "alt.test.gap";
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup(name, 100));
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 10;
            s.HeaderConnections = 1;
            s.DefaultHeaderCount = 20;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(20, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders); // 81..100

        // 100 new articles arrive (101..200). F5 fetches newest first and is interrupted after its first chunk
        // (Esc, a click on another group, a dropped connection, closing the app).
        for (int i = 101; i <= 200; i++)
        {
            demo.AddArticle(name, Text($"t{i}.{name}@test", "Subject " + i.ToString(CultureInfo.InvariantCulture)));
        }
        using var cts = new CancellationTokenSource();
        var interrupted = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0, new SyncProgress<HeaderProgress>(p =>
        {
            if (p.Done >= 10) cts.Cancel();
        }), cts.Token);
        Assert.True(interrupted.Cancelled);
        Assert.True(group.State.Fetched.Contains(195) && !group.State.Fetched.Contains(150), group.State.Fetched.ToString());

        // What the UI does next (F5, or opening the group again): probe, then New.
        var probe = await session.ProbeGroupAsync(server, name);
        var again = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        Assert.True(probe.NewSinceCached > 0 && again.NewHeaders == 90 && group.Count == 120,
            $"articles 101-190 are never fetched: the probe reports NewSinceCached={probe.NewSinceCached} (Uncached={probe.Uncached}; "
            + $"the UI says 'no new articles'), the next New fetch got {again.NewHeaders} headers; Fetched={group.State.Fetched}, "
            + $"{group.Count} posts listed");
    }

    /// <summary>
    /// While GROUP reports only articles below every cached one and none of them is a cached article under another
    /// number, a renumbering cannot be told from a backend lagging behind, whose cached headers and marks must stay:
    /// the cache is kept and "New" asks for nothing. The renumbering is noticed once the server's numbering reaches the
    /// cached numbers: there are other articles there, the group is fetched afresh, and the old numbers never hide the
    /// new numbering's articles.
    /// </summary>
    [Fact]
    public async Task A_group_renumbered_below_the_cached_numbers_is_fetched_afresh_once_its_numbering_reaches_them()
    {
        const string name = "alt.test.renumber";
        await using var env = new SessionTestEnv();
        var before = new DemoGroup(name);
        for (int i = 1; i <= 3; i++)
        {
            before.Articles.Add(Text($"old{i}@test", "Old numbering " + i.ToString(CultureInfo.InvariantCulture), number: 5_000 + i));
        }
        var original = env.StartServer(before);
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, original.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(3, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);

        // The provider renumbered the group (or the server entry was pointed at another provider): GROUP now says 101..103.
        var after = new DemoGroup(name);
        for (int i = 1; i <= 3; i++) after.Articles.Add(NewNumbering(i, 100 + i));
        var renumbered = env.StartServer(after);
        await original.StopAsync();
        server.Port = renumbered.Port;

        var waiting = await session.ProbeGroupAsync(server, name);
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.Equal(0, waiting.NewSinceCached);
        Assert.Equal(3, group.Count);

        // The new numbering grows past the cached numbers.
        var grown = new DemoGroup(name);
        for (int i = 1; i <= 3; i++) grown.Articles.Add(NewNumbering(i, 100 + i));
        for (int i = 4; i <= 6; i++) grown.Articles.Add(NewNumbering(i, 4_997 + i));
        var later = env.StartServer(grown);
        await renumbered.StopAsync();
        server.Port = later.Port;
        int mark = later.GetCommandLog().Count;

        var probe = await session.ProbeGroupAsync(server, name);
        var fetch = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);

        var subjects = group.GetPostsSnapshot().Select(p => p.Subject).OrderBy(s => s, StringComparer.Ordinal).ToList();
        Assert.True(probe.NewSinceCached > 0 && subjects.Count == 6 && subjects.TrueForAll(s => s.StartsWith("New numbering", StringComparison.Ordinal)),
            $"GROUP reports 101-5003 (other articles at 5001-5003) while 5001-5003 are cached: probe NewSinceCached={probe.NewSinceCached} "
            + $"(Uncached={probe.Uncached}), New fetched {fetch.NewHeaders} (commands: {string.Join(" | ", later.GetCommandLog().Skip(mark))}); "
            + $"Fetched={group.State.Fetched}; listed: {string.Join(", ", subjects)}");

        static DemoArticle NewNumbering(int i, long number) =>
            Text(string.Create(CultureInfo.InvariantCulture, $"new{i}@test"), "New numbering " + i.ToString(CultureInfo.InvariantCulture), number: number);
    }

    /// <summary>
    /// A complete multipart post takes the subject of its first part, whatever order its header chunks arrive in.
    /// </summary>
    [Fact]
    public async Task A_complete_multipart_post_takes_the_subject_of_its_first_part_whatever_order_its_header_chunks_arrive_in()
    {
        const string name = "alt.binaries.order";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("whole.bin", Bytes(5000, 1), 5, PosterA, "w"));
        var demo = env.StartServer(content);
        var session = env.CreateSession(s =>
        {
            s.HeaderChunkSize = 2;
            s.HeaderConnections = 1;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);

        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);

        var post = Assert.Single(group.GetPostsSnapshot());
        Assert.Equal(5, post.Segments.Count);
        Assert.Equal("\"whole.bin\" yEnc (1/5)", post.Subject);
    }

    /// <summary>
    /// Opening a group drops a single expired post without reading the whole header cache again and rewriting it.
    /// </summary>
    [Fact]
    public async Task Opening_a_group_with_a_single_expired_post_does_not_rewrite_the_header_cache()
    {
        const string name = "alt.binaries.expire";
        const int Posts = 20_000;
        await using var env = new SessionTestEnv();
        var session = env.CreateSession(s => s.HeaderExpireDays = 30);
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        var headers = new List<ArticleHeader>(Posts * 2 + 2);
        long number = 0;
        for (int k = 0; k < Posts; k++)
        {
            for (int p = 1; p <= 2; p++)
            {
                headers.Add(Header(++number, string.Create(CultureInfo.InvariantCulture, $"\"img{k:D5}.jpg\" yEnc ({p}/2)"),
                    BaseDate.AddSeconds(k), string.Create(CultureInfo.InvariantCulture, $"img{k}.p{p}@expire.test")));
            }
            if (k != Posts / 2) continue;
            // One upload whose date is past the cutoff, interleaved with newer ones (its parts have higher numbers than kept posts).
            for (int p = 1; p <= 2; p++)
            {
                headers.Add(Header(++number, string.Create(CultureInfo.InvariantCulture, $"\"old.bin\" yEnc ({p}/2)"),
                    DateTime.UtcNow.AddDays(-40), string.Create(CultureInfo.InvariantCulture, $"old.p{p}@expire.test")));
            }
        }
        new HeaderCache(env.Paths).Append(server.Id, name, headers);

        var group = await session.OpenGroupAsync(server, name);

        Assert.Equal(Posts, group.Count);
        var log = session.Log.GetRecent();
        var rewrites = log.Where(e => e.Message.Contains("header cache rewritten", StringComparison.Ordinal)).Select(e => e.Message).ToList();
        string opened = log.LastOrDefault(e => e.Message.Contains("cached headers in", StringComparison.Ordinal))?.Message ?? "";
        Assert.True(rewrites.Count == 0,
            $"1 expired post out of {Posts + 1:N0} made the open read the whole cache a second time and rewrite it: "
            + $"{string.Join(" / ", rewrites)} ({opened})");
    }

    // ---- Charsets ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A post whose parts were fetched before and after a fallback charset change is one post, also after the group is
    /// opened again.
    /// </summary>
    [Fact]
    public async Task A_post_whose_parts_were_fetched_before_and_after_a_fallback_charset_change_stays_one_post()
    {
        const string name = "alt.binaries.korean";
        await using var env = new SessionTestEnv();
        var cp949 = CodePagesEncodingProvider.Instance.GetEncoding(949)!;
        byte[] Subject(int part) => cp949.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\"한글영화.part01.rar\" yEnc ({part}/2)"));

        var first = new MutableOverviewServer(name,
            OverviewLine(1, Subject(1), "poster@example.com", BaseDate, "k1@test"), "211 1 1 1 " + name);
        env.Track(first);
        var session = env.CreateSession(s => s.FallbackCharset = "windows-1252");
        session.ApplySettings();
        var server = SessionTestEnv.AddServer(session, first.Port);
        var group = await session.OpenGroupAsync(server, name);
        Assert.Equal(1, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
        Assert.DoesNotContain("한", Assert.Single(group.GetPostsSnapshot()).Subject, StringComparison.Ordinal); // decoded as Windows-1252

        // The user sets the right fallback charset; the upload goes on with part 2.
        await first.DisposeAsync();
        var second = new MutableOverviewServer(name,
            OverviewLine(2, Subject(2), "poster@example.com", BaseDate, "k2@test"), "211 2 1 2 " + name);
        env.Track(second);
        server.Port = second.Port;
        session.Settings.FallbackCharset = "euc-kr";
        session.ApplySettings();
        Assert.Equal(1, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);

        // Reopening (or restarting) re-reads the cache: the part fetched before the change keeps its old decoding.
        session.CloseGroup(group);
        group = await session.OpenGroupAsync(server, name);
        var posts = group.GetPostsSnapshot();
        Assert.True(posts.Length == 1,
            $"one 2-part upload is listed as {posts.Length} incomplete posts: "
            + string.Join(" | ", posts.Select(p => $"{p.Subject} [{p.PresentParts}/{p.TotalParts}]")));
    }

    /// <summary>
    /// UTF-16 as the fallback charset cannot decode 8-bit headers: it is replaced with a warning, and headers do not
    /// decode with it.
    /// </summary>
    [Fact]
    public async Task Utf16_as_the_fallback_charset_is_replaced_with_a_warning()
    {
        var resolved = CharsetFallback.Resolve("unicode", out string? warning);
        await using var env = new SessionTestEnv();
        var session = env.CreateSession(s => s.FallbackCharset = "unicode");
        session.ApplySettings();
        byte[] raw = CodePagesEncodingProvider.Instance.GetEncoding(949)!.GetBytes("[한글] 영화.part01.rar");
        string decoded = HeaderDecoder.DecodeRaw(raw);
        int used = HeaderDecoder.FallbackEncoding.CodePage;

        Assert.True(warning is not null && resolved.CodePage is not (1200 or 1201 or 12000 or 12001) && used is not (1200 or 1201 or 12000 or 12001),
            $"'unicode' resolved to {resolved.WebName} (code page {resolved.CodePage}) without a warning; headers now decode with code page "
            + $"{used}: the CP949 subject \"[한글] 영화.part01.rar\" becomes \"{decoded}\"");
    }

    /// <summary>
    /// The "(System default)" fallback is the code page for non-Unicode programs, the one the Options dialog names,
    /// whatever the regional format.
    /// </summary>
    [Fact]
    public void System_default_fallback_is_the_code_page_for_non_Unicode_programs_that_the_Options_dialog_names()
    {
        int acp = (int)GetACP();
        int hint = Encoding.GetEncoding(0).CodePage; // what OptionsDialog.DescribeSystemCodePage shows
        // A regional format whose ANSI code page differs from the system locale's (e.g. Korean Windows, format English (US)).
        var culture = new CultureInfo(acp == 1252 ? "ko-KR" : "en-US");
        var saved = CultureInfo.CurrentCulture;
        Encoding used;
        try
        {
            CultureInfo.CurrentCulture = culture;
            used = CharsetFallback.SystemAnsi();
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }

        Assert.True(used.CodePage == acp,
            $"with the regional format {culture.Name} the '(System default)' fallback decodes with code page {used.CodePage}, "
            + $"while the Options dialog names code page {hint} (GetACP = {acp}, the code page for non-Unicode programs)");
    }

    // ---- Queueing -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Flat saving is for a job with exactly one data file and no PAR2 file or archive: the files of a release posted
    /// without file counters are not saved (and post-processed) in the download root.
    /// </summary>
    [Fact]
    public async Task Flat_saving_keeps_multi_file_posts_with_par2_files_and_archives_out_of_the_download_root()
    {
        const string name = "alt.binaries.obfuscated";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        // A release posted without [x/y] file counters: every file is a "single file" for the planner.
        content.Articles.AddRange(Binary("a7c3e9.part1.rar", Bytes(3000, 1), 2, PosterA, "o1"));
        content.Articles.AddRange(Binary("a7c3e9.part2.rar", Bytes(3000, 2), 2, PosterA, "o2"));
        content.Articles.AddRange(Binary("a7c3e9.par2", Bytes(400, 3), 1, PosterA, "o3"));
        content.Articles.AddRange(Binary("a7c3e9.vol00+01.par2", Bytes(900, 4), 1, PosterA, "o4"));
        var demo = env.StartServer(content);
        var session = env.CreateSession(s => s.SaveSingleFilesFlat = true); // the default
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var posts = group.GetPostsSnapshot();
        Assert.Equal(4, posts.Length);
        Assert.All(posts, p => Assert.Null(p.SetKey));

        var jobs = session.QueueDownload(group, posts);

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(env.DownloadFolder));
        var flat = jobs.Where(j => string.Equals(Path.TrimEndingDirectorySeparator(j.Folder), root, StringComparison.OrdinalIgnoreCase)).ToList();
        var offending = flat.Where(j => j.Files.Count > 1 || j.Files.Exists(f => f.IsPar2 || f.FileName.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Assert.True(offending.Count == 0,
            "SaveSingleFilesFlat is documented for 'a job with exactly one data file and no PAR2/archive', but this job is saved "
            + "(and post-processed: PAR2 rename/repair, extraction) directly in the download root: "
            + string.Join(" | ", offending.Select(j => $"\"{j.Name}\" in {j.Folder}: {string.Join(", ", j.Files.Select(f => f.FileName))}")));
    }

    /// <summary>
    /// Space on a held-back PAR2 volume of a queued set queues the volume in the set's job and reports that job.
    /// </summary>
    [Fact]
    public async Task Space_on_a_held_back_par2_volume_of_a_queued_set_queues_it_in_the_set_job()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(ParSet());
        var session = env.CreateSession(s =>
        {
            s.AutoAddPar2ForSets = true;
            s.DownloadPar2VolumesOnDemand = true;
        });
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, ParGroup);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var volume = FindFile(group, "seta.vol00+01.par2");
        string volumeId = AppSession.FirstMessageId(volume)!;
        var setJob = Assert.Single(session.QueueDownload(group, [FindFile(group, "seta.part1.rar")]));
        Assert.Equal(FileStatus.Skipped, session.Downloads.GetFileStatesByMessageId()[volumeId]); // held back

        // The user wants the volume now: selects it and presses Space.
        var jobs = session.QueueDownload(group, [volume]);

        var state = session.Downloads.GetFileStatesByMessageId()[volumeId];
        Assert.True(jobs.Count == 1 && jobs[0].Id == setJob.Id && state is FileStatus.Queued or FileStatus.Downloading,
            $"QueueDownload returned {jobs.Count} job(s) (the set's job: {jobs.Any(j => j.Id == setJob.Id)}), and the volume is {state}");
    }

    /// <summary>
    /// Space on a failed file of a finished set job, once its articles can be had, downloads the file again in that job
    /// and reports the job.
    /// </summary>
    [Fact]
    public async Task Space_on_a_failed_file_of_a_finished_set_job_downloads_it_again()
    {
        await using var env = new SessionTestEnv();
        var (session, demo, group, options) = await StartDownloadingAsync(env, TwoFileSet(), ["f1.part1@test", "f1.part2@test"],
            s => s.AutoAddPar2ForSets = false);
        using var finished = new FinishedJobs(session.Downloads);
        var file1 = FindFile(group, "seta.file1.bin");
        var file2 = FindFile(group, "seta.file2.bin");
        string id1 = AppSession.FirstMessageId(file1)!;
        var job = Assert.Single(session.QueueDownload(group, [file1, file2]));
        var first = await finished.WaitAsync(job.Id);
        Assert.Equal(JobStatus.CompletedWithWarnings, first.Status);
        Assert.Equal(FileStatus.Failed, session.Downloads.GetFileStatesByMessageId()[id1]);

        // The articles become available (fill server, late propagation); the user selects the red post and presses Space.
        lock (options.MissingMessageIds) options.MissingMessageIds.Clear();
        int mark = demo.GetCommandLog().Count;
        var jobs = session.QueueDownload(group, [file1]);
        bool fetched = await TryWaitUntilAsync(
            () => demo.GetCommandLog().Skip(mark).Any(line => line.Contains("f1.part1@test", StringComparison.Ordinal)), 30_000);

        var state = session.Downloads.GetFileStatesByMessageId()[id1];
        Assert.True(fetched && jobs.Count == 1 && jobs[0].Id == job.Id,
            $"QueueDownload returned {jobs.Count} job(s) (the finished set job: {jobs.Any(j => j.Id == job.Id)}); an article of the "
            + $"file was requested within 30 s: {fetched}; the file is {state}");
    }

    /// <summary>
    /// Download First (Shift+Space) on another file of a queued set moves the set's job, which the file joins, to the
    /// top of the queue.
    /// </summary>
    [Fact]
    public async Task Download_first_on_another_file_of_a_queued_set_moves_the_set_job_to_the_top()
    {
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TwoFileSet());
        var session = env.CreateSession(s => s.AutoAddPar2ForSets = false);
        var server = SessionTestEnv.AddServer(session, demo.Port);
        var group = await session.OpenGroupAsync(server, SetGroup);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        var other = Assert.Single(session.QueueDownload(group, [FindFile(group, "lonely.jpg")]));
        var setJob = Assert.Single(session.QueueDownload(group, [FindFile(group, "seta.file1.bin")]));
        Assert.Equal(new[] { other.Id, setJob.Id }, session.Downloads.GetSnapshot().Select(j => j.Id));

        // Shift+Space on the set's second file: "... at the top of the queue".
        var jobs = session.QueueDownload(group, [FindFile(group, "seta.file2.bin")], top: true);

        Assert.Equal(setJob.Id, Assert.Single(jobs).Id);
        var order = session.Downloads.GetSnapshot();
        Assert.True(order[0].Id == setJob.Id,
            $"the file joined \"{setJob.Name}\", which stays behind \"{order[0].Name}\" (queue: {string.Join(" | ", order.Select(j => j.Name))})");
    }

    /// <summary>
    /// Text posts in a selection of binaries are skipped or saved as text files: the job completes and they are not
    /// marked Failed.
    /// </summary>
    [Fact]
    public async Task Text_posts_in_a_selection_never_fail_the_job_or_stay_marked_Failed()
    {
        const string name = "alt.binaries.mixed";
        await using var env = new SessionTestEnv();
        var content = new DemoGroup(name);
        content.Articles.AddRange(Binary("picture.jpg", Bytes(1500, 21), 1, PosterA, "p1"));
        content.Articles.Add(Text("q1@test", "Linux question", body: "How do I mount a drive?"));
        var (session, _, group, _) = await StartDownloadingAsync(env, content, []);
        using var finished = new FinishedJobs(session.Downloads);
        var text = FindSubject(group, "Linux question");
        Assert.Equal(PostKind.Text, text.Kind);
        string textId = AppSession.FirstMessageId(text)!;

        // Ctrl+Space (Download All Visible) with "Binaries only" off, or Space on a mixed selection.
        var job = Assert.Single(session.QueueDownload(group, group.GetPostsSnapshot()));
        var done = await finished.WaitAsync(job.Id);
        await TryWaitUntilAsync(() => !text.HasFlag(PostFlags.Queued), 3_000);

        // Text posts may be skipped or saved as text files, but they must not fail the job or stay marked Failed.
        bool queuedText = job.Files.Exists(f => f.Segments.Count > 0 && f.Segments[0].MessageId == textId);
        var history = session.Downloads.History.GetStatus(textId);
        Assert.True(done.Status == JobStatus.Completed && history is not FileStatus.Failed && !text.HasFlag(PostFlags.Failed),
            $"the text post was queued as a file: {queuedText}; the job ended {done.Status} ({done.Message}); "
            + $"the text post's history entry: {history?.ToString() ?? "none"}; its flags: {text.Flags}");
    }

    /// <summary>Queueing many sets at once writes a summary to the log, not a line per job.</summary>
    [Fact]
    public async Task Queueing_many_sets_logs_a_summary_instead_of_a_line_per_job()
    {
        const string name = "alt.binaries.many";
        const int Sets = 200;
        await using var env = new SessionTestEnv();
        var session = env.CreateSession(s => s.AutoAddPar2ForSets = false);
        var server = SessionTestEnv.AddServer(session, ClosedPort());
        var headers = new List<ArticleHeader>(Sets * 2);
        for (int s = 0; s < Sets; s++)
        {
            for (int f = 1; f <= 2; f++)
            {
                headers.Add(Header(headers.Count + 1,
                    string.Create(CultureInfo.InvariantCulture, $"Release {s:D4} [{f}/2] - \"rel{s:D4}.part{f}.rar\" yEnc (1/1)"),
                    BaseDate.AddSeconds(s), string.Create(CultureInfo.InvariantCulture, $"rel{s}.f{f}@many.test")));
            }
        }
        new HeaderCache(env.Paths).Append(server.Id, name, headers);
        var group = await session.OpenGroupAsync(server, name);
        var posts = group.GetPostsSnapshot();
        var lines = new List<LogEntry>();
        session.Log.EntryAdded += entry =>
        {
            lock (lines) lines.Add(entry);
        };

        var watch = Stopwatch.StartNew();
        var jobs = session.QueueDownload(group, posts);
        watch.Stop();

        Assert.Equal(Sets, jobs.Count);
        List<LogEntry> queued;
        lock (lines) queued = lines.Where(e => e.Message.StartsWith("Queued ", StringComparison.Ordinal)).ToList();
        var post = posts.First(p => p.FileName == "rel0000.part1.rar");
        var file = jobs.SelectMany(j => j.Files).First(f => f.FileName == "rel0000.part1.rar");
        bool shared = ReferenceEquals(post.Segments[0].MessageId, file.Segments[0].MessageId);
        Assert.True(queued.Count <= 11,
            $"one Space wrote {queued.Count} 'Queued' log lines ({queued.Count(e => e.Source == "Download")} from the download manager, one per job; "
            + $"{queued.Count(e => e.Source == "Downloads")} summary from the session); QueueDownload took {watch.ElapsedMilliseconds} ms on the "
            + $"calling (UI) thread; queued segments share the post's message-id string: {shared}");
    }

    // ---- Download marks -------------------------------------------------------------------------------------------------

    /// <summary>A retry that succeeds marks the post Downloaded instead of Failed.</summary>
    [Fact]
    public async Task A_retry_that_succeeds_marks_the_post_Downloaded()
    {
        await using var env = new SessionTestEnv();
        var (session, _, group, options) = await StartDownloadingAsync(env, TwoFileSet(), ["f1.part1@test", "f1.part2@test"],
            s => s.AutoAddPar2ForSets = false);
        using var finished = new FinishedJobs(session.Downloads);
        var file1 = FindFile(group, "seta.file1.bin");
        string id1 = AppSession.FirstMessageId(file1)!;
        var job = Assert.Single(session.QueueDownload(group, [file1, FindFile(group, "seta.file2.bin")]));
        await finished.WaitAsync(job.Id);
        await WaitUntilAsync(() => file1.HasFlag(PostFlags.Failed), "the Failed mark");

        // A backup server now has the articles: Retry (download queue) / Retry Failed (menu).
        lock (options.MissingMessageIds) options.MissingMessageIds.Clear();
        session.Downloads.RetryJob(job.Id);
        var second = await finished.WaitAsync(job.Id, occurrence: 2);
        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal(FileStatus.Completed, session.Downloads.History.GetStatus(id1));

        // Another job of the group finishing afterwards: the marks have been refreshed by then.
        var lonely = FindFile(group, "lonely.jpg");
        var other = Assert.Single(session.QueueDownload(group, [lonely]));
        await finished.WaitAsync(other.Id);
        await WaitUntilAsync(() => lonely.HasFlag(PostFlags.Downloaded), "the other post's Downloaded mark");

        Assert.True(file1.HasFlag(PostFlags.Downloaded) && !file1.HasFlag(PostFlags.Failed),
            $"the retry succeeded (job {second.Status}, history {session.Downloads.History.GetStatus(id1)}), but the post is still marked {file1.Flags}");
    }

    /// <summary>Posts downloaded through an imported NZB are marked Downloaded in the open group.</summary>
    [Fact]
    public async Task Posts_downloaded_through_an_imported_nzb_are_marked_in_the_open_group()
    {
        await using var env = new SessionTestEnv();
        var (session, _, group, _) = await StartDownloadingAsync(env, TwoFileSet(), []);
        using var finished = new FinishedJobs(session.Downloads);
        var lonely = FindFile(group, "lonely.jpg");
        string nzb = Path.Combine(env.Root, "lonely.nzb");
        session.ExportNzb(group, [lonely], nzb);
        var imported = session.ImportNzb(nzb); // File > Import NZB, drag & drop, command line, watch folder
        Assert.Equal(JobStatus.Completed, (await finished.WaitAsync(imported.Id)).Status);
        Assert.Equal(FileStatus.Completed, session.Downloads.History.GetStatus(AppSession.FirstMessageId(lonely)!));

        // Another job of the group finishing afterwards: the marks have been refreshed by then.
        var file1 = FindFile(group, "seta.file1.bin");
        var set = Assert.Single(session.QueueDownload(group, [file1]));
        await finished.WaitAsync(set.Id);
        await WaitUntilAsync(() => file1.HasFlag(PostFlags.Downloaded), "the queued post's Downloaded mark");

        Assert.True(lonely.HasFlag(PostFlags.Downloaded),
            $"the NZB job downloaded the post's file (history {session.Downloads.History.GetStatus(AppSession.FirstMessageId(lonely)!)}), "
            + $"but the post is marked {lonely.Flags} in the open group");
    }

    /// <summary>
    /// A file that PAR2 rebuilt is Completed in the download history and marked Downloaded in the article list.
    /// </summary>
    [Fact]
    public async Task A_file_that_PAR2_rebuilt_is_Completed_in_the_history_and_marked_Downloaded()
    {
        const string name = "alt.binaries.repair";
        await using var env = new SessionTestEnv();
        string source = env.NewFolder("par2-source");
        string part1 = Path.Combine(source, "rel.part1.bin");
        string part2 = Path.Combine(source, "rel.part2.bin");
        File.WriteAllBytes(part1, Bytes(16_384, 31));
        File.WriteAllBytes(part2, Bytes(16_384, 32));
        var par2 = await Par2Creator.CreateAsync([part1, part2], Path.Combine(source, "rel"), 4096, 8);
        var files = new List<string> { part1, part2 };
        files.AddRange(par2);
        var content = new DemoGroup(name);
        for (int i = 0; i < files.Count; i++)
        {
            content.Articles.AddRange(Binary(Path.GetFileName(files[i]), File.ReadAllBytes(files[i]), i < 2 ? 2 : 1, PosterA,
                "r" + (i + 1).ToString(CultureInfo.InvariantCulture), string.Create(CultureInfo.InvariantCulture, $"Rel [{i + 1}/{files.Count}] - ")));
        }
        // Every article of rel.part2.bin is gone from the server (e.g. a takedown): only PAR2 can bring the file back.
        var (session, _, group, _) = await StartDownloadingAsync(env, content, ["r2.part1@test", "r2.part2@test"]);
        using var finished = new FinishedJobs(session.Downloads);
        var p1 = FindFile(group, "rel.part1.bin");
        var p2 = FindFile(group, "rel.part2.bin");
        var job = Assert.Single(session.QueueDownload(group, [p1, p2]));

        var done = await finished.WaitAsync(job.Id, timeoutMs: 120_000);
        string rebuilt = Path.Combine(done.Folder, "rel.part2.bin");
        Assert.True(done.Status == JobStatus.Completed && File.Exists(rebuilt) && File.ReadAllBytes(rebuilt).AsSpan().SequenceEqual(File.ReadAllBytes(part2)),
            $"precondition: PAR2 should rebuild rel.part2.bin (job {done.Status}: {done.Message})");
        await WaitUntilAsync(() => p1.HasFlag(PostFlags.Downloaded), "the Downloaded mark of rel.part1.bin");

        var history = session.Downloads.History.GetStatus(AppSession.FirstMessageId(p2)!);
        Assert.True(history == FileStatus.Completed && p2.HasFlag(PostFlags.Downloaded) && !p2.HasFlag(PostFlags.Failed),
            $"rel.part2.bin was rebuilt by PAR2 (job {done.Status}: {done.Message}), but its history entry is {history} "
            + $"and its post is marked {p2.Flags} (reopening the group shows it Failed again)");
    }

    // ---- NZB watch folder -----------------------------------------------------------------------------------------------

    /// <summary>The watch folder imports .nzb.gz files, as Import NZB does.</summary>
    [Fact]
    public async Task The_watch_folder_imports_nzb_gz_files_like_Import_NZB()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch-gz");
        string direct = Path.Combine(env.Root, "direct.nzb.gz");
        WriteNzb(direct, "d1");
        WriteNzb(Path.Combine(watch, "plain.nzb"), "p1");
        WriteNzb(Path.Combine(watch, "packed.nzb.gz"), "g1");
        var session = env.CreateSession(s => s.NzbWatchFolder = watch);
        session.Start();
        session.Downloads.Pause();
        Assert.Equal("direct", session.ImportNzb(direct).Name); // File > Import NZB, drag & drop, command line

        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "plain.nzb.imported")), "the plain NZB");
        bool packed = await TryWaitUntilAsync(() => session.Downloads.GetSnapshot().Any(j => j.Name == "packed"), 15_000);

        Assert.True(packed, "packed.nzb.gz in the watch folder was never imported (nothing logged); watch folder: "
                            + string.Join(", ", Directory.GetFiles(watch).Select(f => Path.GetFileName(f))));
    }

    /// <summary>A watch folder NZB that cannot be renamed is not imported again at the next start.</summary>
    [Fact]
    public async Task A_watch_folder_nzb_that_cannot_be_renamed_is_not_imported_again_at_the_next_start()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch-norename");
        string nzb = Path.Combine(watch, "again.nzb");
        WriteNzb(nzb, "a1");
        // Every name the rename would use is taken, so it fails (as on a share without rename rights, or a file held open).
        Directory.CreateDirectory(nzb + ".imported");
        for (int i = 1; i < 1000; i++) Directory.CreateDirectory(nzb + "." + i.ToString(CultureInfo.InvariantCulture) + ".imported");

        var first = env.CreateSession(s => s.NzbWatchFolder = watch);
        first.Start();
        first.Downloads.Pause();
        bool renameFailed = await TryWaitUntilAsync(
            () => first.Log.GetRecent().Any(e => e.Message.StartsWith("Cannot rename", StringComparison.Ordinal)), 10_000);
        int firstRun = first.Downloads.GetSnapshot().Count(j => j.Name == "again");
        await env.CloseSessionAsync(first);

        // The next start of the app.
        var second = env.CreateSession(s => s.NzbWatchFolder = watch);
        second.Start();
        second.Downloads.Pause();
        await TryWaitUntilAsync(() => second.Downloads.GetSnapshot().Count(j => j.Name == "again") >= 2, 5_000);

        int jobs = second.Downloads.GetSnapshot().Count(j => j.Name == "again");
        Assert.True(jobs <= 1,
            $"\"again.nzb\" was imported again after the restart: {jobs} jobs \"again\" in the queue (first run: {firstRun} job(s), "
            + $"rename failed: {renameFailed}, the file is still there: {File.Exists(nzb)})");
    }

    /// <summary>
    /// A watch folder NZB is renamed ".imported" only once its job is saved, so a crash right after the rename loses
    /// nothing.
    /// </summary>
    [Fact]
    public async Task A_watch_folder_nzb_is_renamed_only_after_its_job_is_saved()
    {
        await using var env = new SessionTestEnv();
        string watch = env.NewFolder("watch-save");
        var session = env.CreateSession(s => s.NzbWatchFolder = watch);
        session.Start();
        session.Downloads.Pause();

        WriteNzb(Path.Combine(watch, "crash.nzb"), "c1");
        await WaitUntilAsync(() => File.Exists(Path.Combine(watch, "crash.nzb.imported")), "the import");

        // A crash or power loss right now: what would the next start find?
        var stored = new QueueStore(env.Paths).Load();
        bool saved = stored.Exists(j => j.Name == "crash");
        Assert.True(saved,
            $"crash.nzb is already renamed to .imported (never picked up again) while queue.json holds {stored.Count} job(s) and not this one");
    }

    // ---- Servers --------------------------------------------------------------------------------------------------------

    /// <summary>Removing a server deletes its header caches and group states.</summary>
    [Fact]
    public async Task Removing_a_server_deletes_its_header_caches_and_group_states()
    {
        const string name = "alt.test.removed";
        await using var env = new SessionTestEnv();
        var demo = env.StartServer(TextGroup(name, 50));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.Subscribe(server, name);
        var group = await session.OpenGroupAsync(server, name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        session.CloseGroup(group);
        string cacheDir = env.Paths.GetServerCacheDir(server.Id);
        Assert.True(File.Exists(env.Paths.GetHeaderFile(server.Id, name)));

        // Server > Servers > Remove ("Its 1 subscribed group(s) are removed as well."), OK: what ServersDialog.OnOkClick does.
        session.Settings.Servers = session.Settings.Servers.Where(s => s.Id != server.Id).ToList();
        session.ApplySettings();

        bool left = Directory.Exists(cacheDir) && Directory.EnumerateFileSystemEntries(cacheDir).Any();
        string contents = left
            ? string.Join(", ", Directory.GetFiles(cacheDir).Select(f => $"{Path.GetFileName(f)} ({new FileInfo(f).Length:N0} bytes)"))
            : "";
        Assert.True(!left, "the removed server's cache folder is left behind with nothing referring to it: " + contents);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------

    /// <summary>Set A (2 files, 2 parts each, file counters [1/2] [2/2]) and an unrelated single file.</summary>
    private static DemoGroup TwoFileSet()
    {
        var g = new DemoGroup(SetGroup);
        g.Articles.AddRange(Binary("seta.file1.bin", Bytes(3000, 11), 2, PosterA, "f1", "SetA [1/2] - "));
        g.Articles.AddRange(Binary("seta.file2.bin", Bytes(3000, 12), 2, PosterA, "f2", "SetA [2/2] - "));
        g.Articles.AddRange(Binary("lonely.jpg", Bytes(1500, 13), 1, "Other <o@example.com>", "s1"));
        return g;
    }

    /// <summary>Set A: two RAR files, the PAR2 index and one recovery volume.</summary>
    private static DemoGroup ParSet()
    {
        var g = new DemoGroup(ParGroup);
        g.Articles.AddRange(Binary("seta.part1.rar", Bytes(4000, 1), 2, PosterA, "a1", "SetA [1/4] - "));
        g.Articles.AddRange(Binary("seta.part2.rar", Bytes(4000, 2), 2, PosterA, "a2", "SetA [2/4] - "));
        g.Articles.AddRange(Binary("seta.par2", Bytes(500, 3), 1, PosterA, "a3", "SetA [3/4] - "));
        g.Articles.AddRange(Binary("seta.vol00+01.par2", Bytes(1500, 4), 1, PosterA, "a4", "SetA [4/4] - "));
        return g;
    }

    /// <summary>A started session that downloads (not paused) from a demo server with <paramref name="content"/>; headers fetched.</summary>
    private static async Task<(AppSession Session, DemoNntpServer Demo, GroupData Group, DemoServerOptions Options)> StartDownloadingAsync(
        SessionTestEnv env, DemoGroup content, IEnumerable<string> missing, Action<AppSettings>? configure = null)
    {
        var options = new DemoServerOptions();
        foreach (string id in missing) options.MissingMessageIds.Add(id);
        var demo = env.StartServer(options, content);
        var session = env.CreateSession(configure);
        var server = SessionTestEnv.AddServer(session, demo.Port);
        session.Start();
        session.Downloads.Resume();
        var group = await session.OpenGroupAsync(server, content.Name);
        await session.FetchHeadersAsync(group, HeaderFetchMode.All, 0);
        return (session, demo, group, options);
    }

    private static ArticleHeader Header(long number, string subject, DateTime date, string messageId) => new()
    {
        Number = number,
        Subject = subject,
        From = PosterA,
        DateUtc = date,
        MessageId = messageId,
        Bytes = 4_000,
        Lines = 30,
    };

    /// <summary>Writes a one-file NZB atomically (gzip-compressed when the path ends in ".gz").</summary>
    private static void WriteNzb(string path, string id)
    {
        var document = new NzbDocument();
        var file = new NzbFile { Poster = "Poster <p@example.com>", Subject = $"\"{id}.bin\" yEnc (1/1)", Date = 1_700_000_000 };
        file.Groups.Add("alt.binaries.watch");
        file.Segments.Add(new NzbSegment(1, 1000, id + "@watch.test"));
        document.Files.Add(file);
        NzbSerializer.Save(document, path);
    }

    private static async Task<bool> TryWaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) return false;
            await Task.Delay(25);
        }
        return true;
    }
}
