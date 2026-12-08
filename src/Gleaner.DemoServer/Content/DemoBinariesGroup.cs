using System.Globalization;

namespace Gleaner.DemoServer;

/// <summary>
/// <see cref="DemoContent.BinariesGroup"/>: the "Gleaner Demo Pack" set (zip + PAR2, one zip article missing), the
/// "Sunset Photos" set, an incomplete video, a UU-encoded text, 8 MB of random data, a file with a Korean name and a few
/// text posts (a request and comments), posted over the last four days.
/// </summary>
internal static class DemoBinariesGroup
{
    public const int GroupNumber = 1;
    public const string Description = "Gleaner demo binaries (yEnc, UU, PAR2 repair, image preview)";

    /// <summary>The zip article whose body the demo server reports missing (1-based part number).</summary>
    public const int MissingZipPart = 5;

    public const string DemoPoster = "Gleaner Demo <demo@gleaner.invalid>";
    public const string SunsetPoster = "Sunset Fan <sunsets@gleaner.invalid>";
    public const string ClipPoster = "clips@gleaner.invalid (Clip Uploader)";
    public const string OldTimer = "Old Timer <oldtimer@gleaner.invalid>";
    public const string KoreanPoster = "김지우 <jiwoo.kim@example.invalid>";
    public const string RequestPoster = "Mina Park <mina.park@example.invalid>";
    public const string CommentPoster = "Jun Seo <jun.seo@example.invalid>";

    public const string PackTitle = "Gleaner Demo Pack";
    public const string SunsetTitle = "Sunset Photos";

    // Item numbers of the message-id keys: files, then text posts.
    private const int ZipItem = 1; // the PAR2 files follow: 2, 3, ...
    private const int SunsetItem = 20;
    private const int VideoItem = 30;
    private const int OldSchoolItem = 31;
    private const int RandomItem = 32;
    private const int KoreanItem = 33;
    private const int TextItem = 100;

    /// <summary>Parts of broken-video.mkv that never reached the server (they still took an article number).</summary>
    public static IReadOnlyList<int> MissingVideoParts { get; } = [4, 9, 13, 17, 20];

    public static string MissingArticleId { get; } = DemoIds.ForPart(DemoIds.Key(GroupNumber, ZipItem), MissingZipPart);

    public static DemoGroup Create(DateTime now, DemoAssets assets)
    {
        var b = new DemoGroupBuilder(160);

        // A request, answered with the sunset pictures.
        string request = PostText(b, TextItem, RequestPoster, now - Hours(77), "REQ: sunset wallpapers, BMP please", null,
            "Hi all,",
            "",
            "does anyone have a few sunset pictures as uncompressed BMP files? I need",
            "them for a slideshow and my old converter reads nothing else.",
            "",
            "Thanks in advance,",
            "Mina");

        DateTime sunsets = now - Hours(74);
        for (int i = 0; i < assets.Sunsets.Count; i++)
        {
            var file = assets.Sunsets[i];
            string prefix = string.Create(CultureInfo.InvariantCulture, $"{SunsetTitle} [{i + 1}/{assets.Sunsets.Count}] - ");
            PostFile(b, file, SunsetItem + i, SunsetPoster, sunsets + TimeSpan.FromSeconds(40 * i), TimeSpan.Zero,
                (p, t) => DemoSubjects.Binary(prefix, file.Name, p, t));
        }

        string answer = PostText(b, TextItem + 1, SunsetPoster, now - Hours(73, 48), "Re: REQ: sunset wallpapers, BMP please",
            [request],
            "Mina Park wrote:",
            "> does anyone have a few sunset pictures as uncompressed BMP files?",
            "",
            "Posted four of them a few minutes ago, look for \"Sunset Photos [1/4]\".",
            "Single-part yEnc, so your newsreader can show them right away.",
            "",
            "-- ",
            "Sunset Fan");

        PostText(b, TextItem + 2, RequestPoster, now - Hours(70), "Re: REQ: sunset wallpapers, BMP please", [request, answer],
            "Sunset Fan wrote:",
            "> Posted four of them a few minutes ago, look for \"Sunset Photos [1/4]\".",
            "",
            "Got all four, they look great. Thank you!",
            "",
            "Mina");

        PostFile(b, assets.OldSchool, OldSchoolItem, OldTimer, now - Hours(57), TimeSpan.Zero,
            (p, t) => string.Create(CultureInfo.InvariantCulture, $"{assets.OldSchool.Name} ({p}/{t})"));

        // The demo pack: the zip, then its PAR2 index and recovery volumes, all in one set.
        var pack = new List<EncodedFile> { assets.Zip };
        pack.AddRange(assets.Par2Files);
        DateTime posted = now - Hours(32);
        var step = TimeSpan.FromSeconds(12);
        for (int i = 0; i < pack.Count; i++)
        {
            var file = pack[i];
            string prefix = string.Create(CultureInfo.InvariantCulture, $"{PackTitle} [{i + 1}/{pack.Count}] - ");
            PostFile(b, file, ZipItem + i, DemoPoster, posted, step, (p, t) => DemoSubjects.Binary(prefix, file.Name, p, t));
            posted += step * file.Parts;
        }

        string firstZipPart = DemoIds.ForPart(DemoIds.Key(GroupNumber, ZipItem), 1);
        string packSubject = string.Create(CultureInfo.InvariantCulture, $"Re: {PackTitle} [1/{pack.Count}] - \"{assets.Zip.Name}\"");
        string complaint = PostText(b, TextItem + 3, CommentPoster, now - Hours(27), packSubject, [firstZipPart],
            "Hi,",
            "",
            string.Create(CultureInfo.InvariantCulture, $"part {MissingZipPart} of {assets.Zip.Name} is missing on my server, the download ends"),
            "with a damaged zip. Anyone else?",
            "",
            "Jun");

        PostText(b, TextItem + 4, DemoPoster, now - Hours(26, 30), packSubject, [firstZipPart, complaint],
            "Jun Seo wrote:",
            string.Create(CultureInfo.InvariantCulture, $"> part {MissingZipPart} of {assets.Zip.Name} is missing on my server, the download ends"),
            "> with a damaged zip. Anyone else?",
            "",
            "That is on purpose. The set includes gleaner-demo.par2 and four recovery",
            "volumes: Gleaner verifies the zip, fetches the volumes it needs, repairs",
            "the archive and extracts it.",
            "",
            "-- ",
            "Gleaner Demo");

        // Five of the twenty parts never made it to the server.
        PostFile(b, assets.Video, VideoItem, ClipPoster, now - Hours(19), TimeSpan.FromSeconds(8),
            (p, t) => DemoSubjects.Binary("Demo clip - ", assets.Video.Name, p, t, pad: true),
            p => !MissingVideoParts.Contains(p));

        PostFile(b, assets.Korean, KoreanItem, KoreanPoster, now - Hours(7), TimeSpan.Zero,
            (p, t) => DemoSubjects.Binary("한글 이름 테스트 - ", assets.Korean.Name, p, t));

        PostFile(b, assets.RandomData, RandomItem, DemoPoster, now - Hours(2), TimeSpan.FromSeconds(6),
            (p, t) => DemoSubjects.Binary("Random data for speed tests - ", assets.RandomData.Name, p, t, pad: true));

        return b.Build(DemoContent.BinariesGroup, Description);
    }

    /// <summary>An exact offset (whole minutes, so article dates stay on whole seconds).</summary>
    private static TimeSpan Hours(int hours, int minutes = 0) => new(hours, minutes, 0);

    /// <summary>
    /// Posts the parts of <paramref name="file"/>, one every <paramref name="step"/>; parts for which <paramref name="listed"/>
    /// returns false only take an article number.
    /// </summary>
    private static void PostFile(DemoGroupBuilder b, EncodedFile file, int item, string from, DateTime start, TimeSpan step,
        Func<int, int, string> subject, Func<int, bool>? listed = null)
    {
        ulong key = DemoIds.Key(GroupNumber, item);
        for (int p = 1; p <= file.Parts; p++)
        {
            bool isListed = listed?.Invoke(p) ?? true;
            b.Add(DemoIds.ForPart(key, p), subject(p, file.Parts), from, start + (step * (p - 1)), isListed ? file.CopyBody(p) : [], isListed);
        }
    }

    /// <summary>Posts a plain-text article and returns its message-id.</summary>
    private static string PostText(DemoGroupBuilder b, int item, string from, DateTime date, string subject, string[]? references,
        params string[] lines)
    {
        string id = DemoIds.ForPost(DemoIds.Key(GroupNumber, item));
        var article = b.Add(id, subject, from, date, DemoMime.Body(lines));
        if (references is { Length: > 0 }) article.ExtraHeaders["References"] = string.Join(' ', references.Select(r => "<" + r + ">"));
        return id;
    }
}
