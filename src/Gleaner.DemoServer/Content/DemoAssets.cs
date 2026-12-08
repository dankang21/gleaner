using System.Globalization;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using Gleaner.Core.PostProcess;

namespace Gleaner.DemoServer;

/// <summary>
/// The expensive, deterministic parts of the demo content - the zip archive and its PAR2 files, the pictures and the
/// random data, already encoded as article bodies. Built once per process on first use (a failed build is retried by
/// the next caller) and shared read-only by every <see cref="DemoContent.CreateGroups"/> call.
/// </summary>
internal sealed class DemoAssets
{
    public const string ZipName = "gleaner-demo.zip";
    public const string Par2BaseName = "gleaner-demo";
    public const int ArticleSize = 256 * 1024;
    public const int SliceSize = 64 * 1024;
    public const int RecoveryBlocks = 8;
    public const int RecoveryVolumes = 4;
    public const string VideoName = "broken-video.mkv";
    public const int VideoSize = 1_900_000;
    public const int VideoPartSize = 96 * 1024;
    public const string OldSchoolName = "old-school.txt";
    public const string RandomName = "random-data.bin";
    public const int RandomSize = 8 << 20;
    public const string KoreanName = "한글 파일.txt";

    /// <summary>Zip entry time stamp (fixed, so the archive is byte-identical on every run).</summary>
    public static readonly DateTimeOffset ZipTimestamp = new(2026, 3, 14, 15, 9, 26, TimeSpan.Zero);

    private const int ZipPictureWidth = 600;
    private const int ZipPictureHeight = 450;
    private const int ZipPictureGrain = 4;

    private static readonly Lock s_lock = new();
    private static DemoAssets? s_shared;

    private DemoAssets()
    {
    }

    /// <summary>The process-wide instance (built on first use).</summary>
    public static DemoAssets Shared
    {
        get
        {
            var assets = Volatile.Read(ref s_shared);
            if (assets is not null) return assets;
            lock (s_lock)
            {
                if (s_shared is null) Volatile.Write(ref s_shared, Build());
                return s_shared!;
            }
        }
    }

    /// <summary>The zip archive: readme.txt and four bitmaps.</summary>
    public EncodedFile Zip { get; private set; } = null!;

    /// <summary>The PAR2 index followed by the recovery volumes, in Par2Creator's order.</summary>
    public IReadOnlyList<EncodedFile> Par2Files { get; private set; } = [];

    /// <summary>Single-part sunset pictures "sunset-01.bmp" ... "sunset-04.bmp".</summary>
    public IReadOnlyList<EncodedFile> Sunsets { get; private set; } = [];

    public EncodedFile Video { get; private set; } = null!;

    public EncodedFile OldSchool { get; private set; } = null!;

    public EncodedFile RandomData { get; private set; } = null!;

    public EncodedFile Korean { get; private set; } = null!;

    /// <summary>Small BMP attached to the MIME post of the text group.</summary>
    public byte[] Thumbnail { get; private set; } = [];

    /// <summary>Builds a new instance (not cached); the work is spread over a few threads.</summary>
    public static DemoAssets Build()
    {
        var a = new DemoAssets();
        try
        {
            Parallel.Invoke(
                a.BuildArchive,
                () => a.RandomData = EncodedFile.FromYEnc(RandomName, RandomBytes(RandomSize, seed: 8_388_608), ArticleSize),
                () =>
                {
                    a.Sunsets = CreateSunsets();
                    a.Thumbnail = DemoBitmaps.Sunset(64, 48, ThumbnailStyle, grain: 2, seed: 64);
                    a.Video = EncodedFile.FromYEnc(VideoName, CreateVideo(), VideoPartSize);
                    a.OldSchool = EncodedFile.FromUU(OldSchoolName, Encoding.ASCII.GetBytes(OldSchoolText));
                    a.Korean = EncodedFile.FromYEnc(KoreanName, Encoding.UTF8.GetBytes(KoreanText), ArticleSize);
                });
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
        }
        return a;
    }

    // ---- The zip archive and its PAR2 set ------------------------------------------------------------------------

    private void BuildArchive()
    {
        var pictures = new (string Name, string Description, Func<byte[]> Render)[]
        {
            ("aurora.bmp", "night sky with an aurora", () => DemoBitmaps.Aurora(ZipPictureWidth, ZipPictureHeight, ZipPictureGrain, seed: 1)),
            ("mandelbrot.bmp", "the Mandelbrot set", () => DemoBitmaps.Mandelbrot(ZipPictureWidth, ZipPictureHeight, ZipPictureGrain, seed: 2)),
            ("plasma.bmp", "a sine plasma", () => DemoBitmaps.Plasma(ZipPictureWidth, ZipPictureHeight, ZipPictureGrain, seed: 3)),
            ("test-card.bmp", "color bars and a test pattern", () => DemoBitmaps.TestCard(ZipPictureWidth, ZipPictureHeight, ZipPictureGrain, seed: 4)),
        };
        var images = new byte[pictures.Length][];
        Parallel.For(0, pictures.Length, i => images[i] = pictures[i].Render());

        var entries = new List<(string Name, byte[] Data)> { ("readme.txt", Encoding.ASCII.GetBytes(Readme(pictures.Select(p => (p.Name, p.Description))))) };
        for (int i = 0; i < pictures.Length; i++) entries.Add((pictures[i].Name, images[i]));
        byte[] zip = CreateZip(entries);
        Zip = EncodedFile.FromYEnc(ZipName, zip, ArticleSize);
        Par2Files = CreatePar2(zip).Select(f => EncodedFile.FromYEnc(f.Name, f.Data, ArticleSize)).ToList();
    }

    private static string Readme(IEnumerable<(string Name, string Description)> pictures)
    {
        var sb = new StringBuilder();
        sb.Append("Gleaner demo pack\r\n");
        sb.Append("=================\r\n\r\n");
        sb.Append("This archive is part of the demo content of Gleaner, a Usenet newsreader for\r\n");
        sb.Append("binaries. The demo server posts it to alt.binaries.gleaner.demo as\r\n");
        sb.Append("\"gleaner-demo.zip\" in yEnc parts of 256 KiB, together with the PAR2 index\r\n");
        sb.Append("\"gleaner-demo.par2\" and four recovery volumes (64 KiB slices, eight recovery\r\n");
        sb.Append("slices in total).\r\n\r\n");
        sb.Append("One article of the zip is missing on purpose: the overview lists it, but the\r\n");
        sb.Append("server answers \"430 No such article\" to BODY. A download of the set ends with\r\n");
        sb.Append("a damaged zip, so Gleaner verifies it with the PAR2 index, fetches the recovery\r\n");
        sb.Append("volumes it needs for the four lost slices, repairs the zip and extracts it.\r\n\r\n");
        sb.Append("Contents\r\n");
        sb.Append("--------\r\n");
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"  {"readme.txt",-16} this file\r\n"));
        foreach (var (name, description) in pictures)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"  {name,-16} {ZipPictureWidth} x {ZipPictureHeight}, {description}\r\n"));
        }
        sb.Append("\r\nThe pictures are generated 24-bit bitmaps with a little grain.\r\n");
        return sb.ToString();
    }

    private static byte[] CreateZip(IEnumerable<(string Name, byte[] Data)> entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = ZipTimestamp;
                using var content = entry.Open();
                content.Write(data);
            }
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Par2Creator works on files: the zip goes to a private temporary folder, the PAR2 files are read back and the folder
    /// is deleted. PAR2 output depends only on the file name and content, so it is deterministic.
    /// </summary>
    private static List<(string Name, byte[] Data)> CreatePar2(byte[] zip)
    {
        string folder = Path.Combine(Path.GetTempPath(), "gleaner-demo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string zipPath = Path.Combine(folder, ZipName);
            File.WriteAllBytes(zipPath, zip);
            var written = Par2Creator.Create([zipPath], Path.Combine(folder, Par2BaseName), SliceSize, RecoveryBlocks, RecoveryVolumes);
            return written.Select(path => (Path.GetFileName(path), File.ReadAllBytes(path))).ToList();
        }
        finally
        {
            TryDeleteFolder(folder);
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A virus scanner may still hold a file for a moment.
                Thread.Sleep(20 * (attempt + 1));
            }
        }
    }

    // ---- Pictures and other files --------------------------------------------------------------------------------

    private static readonly SunsetStyle ThumbnailStyle = new(
        SkyTop: new(52, 60, 120), SkyMiddle: new(236, 128, 78), SkyHorizon: new(255, 204, 110), Horizon: 0.64,
        SunX: 0.55, SunY: 0.6, SunRadius: 0.1, Sun: new(255, 226, 150), Ground: Landscape.Sea,
        GroundFar: new(70, 56, 90), GroundNear: new(24, 28, 56), Clouds: false, CloudColor: new(0, 0, 0));

    private static List<EncodedFile> CreateSunsets()
    {
        var pictures = new (int Width, int Height, SunsetStyle Style)[]
        {
            (240, 160, new SunsetStyle(
                SkyTop: new(40, 52, 110), SkyMiddle: new(230, 120, 70), SkyHorizon: new(255, 196, 90), Horizon: 0.62,
                SunX: 0.5, SunY: 0.56, SunRadius: 0.08, Sun: new(255, 220, 140), Ground: Landscape.Sea,
                GroundFar: new(60, 50, 80), GroundNear: new(20, 24, 50), Clouds: true, CloudColor: new(120, 70, 90))),
            (222, 150, new SunsetStyle(
                SkyTop: new(36, 24, 70), SkyMiddle: new(170, 70, 120), SkyHorizon: new(250, 150, 90), Horizon: 0.70,
                SunX: 0.68, SunY: 0.56, SunRadius: 0.07, Sun: new(255, 200, 120), Ground: Landscape.Mountains,
                GroundFar: new(70, 40, 80), GroundNear: new(25, 15, 35), Clouds: false, CloudColor: new(0, 0, 0))),
            (256, 192, new SunsetStyle(
                SkyTop: new(90, 30, 30), SkyMiddle: new(220, 80, 40), SkyHorizon: new(255, 170, 60), Horizon: 0.66,
                SunX: 0.3, SunY: 0.58, SunRadius: 0.09, Sun: new(255, 120, 60), Ground: Landscape.Dunes,
                GroundFar: new(200, 120, 60), GroundNear: new(120, 60, 30), Clouds: false, CloudColor: new(0, 0, 0))),
            (200, 136, new SunsetStyle(
                SkyTop: new(70, 80, 150), SkyMiddle: new(240, 140, 170), SkyHorizon: new(255, 200, 150), Horizon: 0.58,
                SunX: 0.42, SunY: 0.5, SunRadius: 0.06, Sun: new(255, 235, 190), Ground: Landscape.Lake,
                GroundFar: new(30, 30, 40), GroundNear: new(20, 30, 50), Clouds: true, CloudColor: new(200, 120, 160))),
        };
        var files = new List<EncodedFile>(pictures.Length);
        for (int i = 0; i < pictures.Length; i++)
        {
            var (width, height, style) = pictures[i];
            byte[] bmp = DemoBitmaps.Sunset(width, height, style, grain: 3, seed: 100 + i);
            files.Add(EncodedFile.FromYEnc(SunsetName(i + 1), bmp, ArticleSize));
        }
        return files;
    }

    public static string SunsetName(int index) => string.Create(CultureInfo.InvariantCulture, $"sunset-{index:D2}.bmp");

    /// <summary>Random bytes behind a Matroska (EBML) signature.</summary>
    private static byte[] CreateVideo()
    {
        byte[] data = RandomBytes(VideoSize, seed: 1_900_000);
        ReadOnlySpan<byte> signature = [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81, 0x01, 0x42, 0x82, 0x88,
            (byte)'m', (byte)'a', (byte)'t', (byte)'r', (byte)'o', (byte)'s', (byte)'k', (byte)'a'];
        signature.CopyTo(data);
        return data;
    }

    public static byte[] RandomBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private const string OldSchoolText =
        "Old school binaries\r\n" +
        "===================\r\n" +
        "\r\n" +
        "Long before yEnc (2001) and MIME attachments, files travelled through\r\n" +
        "Usenet uuencoded: every 45 bytes became one line of 61 printable\r\n" +
        "characters, framed by \"begin 644 name\" and \"end\". Big files were split\r\n" +
        "into numbered posts such as \"file.zip (1/7)\" that readers saved and\r\n" +
        "joined in the right order - by hand, if need be.\r\n" +
        "\r\n" +
        "uuencode adds about 35 % to the size, yEnc only 1 to 2 %. Some posters kept\r\n" +
        "using it for years, so a good newsreader still decodes it.\r\n" +
        "\r\n" +
        "This file was posted by the Gleaner demo server as a single UU part.\r\n";

    private const string KoreanText =
        "안녕하세요!\r\n" +
        "\r\n" +
        "이 파일은 Gleaner 데모 서버가 만든 UTF-8 텍스트 파일입니다.\r\n" +
        "파일 이름에 한글과 공백이 들어 있어서, 제목과 yEnc 헤더의 파일 이름이\r\n" +
        "올바르게 표시되는지 확인할 수 있습니다.\r\n" +
        "\r\n" +
        "- 제목: 한글 이름 테스트\r\n" +
        "- 파일 이름: 한글 파일.txt\r\n" +
        "- 문자 인코딩: UTF-8 (BOM 없음)\r\n" +
        "\r\n" +
        "감사합니다.\r\n";
}
