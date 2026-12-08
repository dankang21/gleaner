using System.Text.Json.Serialization;
using Gleaner.Core.Common;

namespace Gleaner.Core.Model;

/// <summary>All user settings. Persisted as settings.json by Storage.SettingsStore.</summary>
public sealed class AppSettings
{
    public int Version { get; set; } = 1;

    public List<ServerConfig> Servers { get; set; } = new();

    // ---- Downloads -------------------------------------------------------------------------

    /// <summary>Root folder for finished downloads.</summary>
    public string DownloadFolder { get; set; } = DefaultDownloadFolder();

    /// <summary>Create a sub folder (named after the job) for every download job.</summary>
    public bool SubfolderPerJob { get; set; } = true;

    /// <summary>Global download speed limit in KB/s (0 = unlimited).</summary>
    public long SpeedLimitKBps { get; set; }

    /// <summary>How often a segment is retried on transient errors before trying the next server.</summary>
    public int SegmentRetries { get; set; } = 3;

    /// <summary>Downloads pause automatically when free space on the target drive drops below this (MB).</summary>
    public long MinFreeDiskMB { get; set; } = 500;

    /// <summary>Hold back PAR2 recovery volumes (*.vol*.par2) and only fetch them when a repair needs them.</summary>
    public bool DownloadPar2VolumesOnDemand { get; set; } = true;

    /// <summary>Queueing any file of a post set also queues the set's PAR2 index and (held-back) recovery volumes.</summary>
    public bool AutoAddPar2ForSets { get; set; } = true;

    /// <summary>
    /// Single-file posts that are plain data files are saved directly into DownloadFolder (no sub folder), except those
    /// picked together with a PAR2 file of their poster: they join its job, so the PAR2 files check and repair them.
    /// PAR2 files and archives always get a job folder of their own, so post-processing never runs in the download
    /// folder itself.
    /// </summary>
    public bool SaveSingleFilesFlat { get; set; } = true;

    // ---- Headers ---------------------------------------------------------------------------

    /// <summary>Articles per XOVER command.</summary>
    public int HeaderChunkSize { get; set; } = 20000;

    /// <summary>Parallel connections used for one header download (capped by the server's connection count).</summary>
    public int HeaderConnections { get; set; } = 4;

    /// <summary>"Get headers" default for a group never fetched before / "last N" default.</summary>
    public int DefaultHeaderCount { get; set; } = 200000;

    /// <summary>
    /// "Get new headers" asks first (offering "last N") when more new articles than this are waiting (0 = always ask).
    /// Protects against unbounded header downloads in huge binary groups.
    /// </summary>
    public int HeaderPromptThreshold { get; set; } = 200000;

    /// <summary>Drop cached headers older than this many days when a group is opened (0 = keep).</summary>
    public int HeaderExpireDays { get; set; }

    /// <summary>
    /// Charset for raw 8-bit headers/bodies that are not valid UTF-8 (e.g. "windows-1252", "cp949").
    /// Empty = the system ANSI code page (949 on Korean Windows, 1252 on Western Windows).
    /// </summary>
    public string FallbackCharset { get; set; } = "";

    // ---- Post-processing -------------------------------------------------------------------

    public bool AutoVerifyPar2 { get; set; } = true;
    public bool AutoRepair { get; set; } = true;
    public bool AutoExtract { get; set; } = true;
    public bool DeleteArchivesAfterExtract { get; set; }
    public bool DeletePar2AfterSuccess { get; set; }

    /// <summary>
    /// Optional full paths of 7-Zip and UnRAR (the program or its folder); when empty, not a full path, or the program
    /// is not there, the program is looked for automatically.
    /// </summary>
    public string? SevenZipPath { get; set; }
    public string? UnrarPath { get; set; }

    /// <summary>Folder watched for *.nzb files which are imported automatically (null = off).</summary>
    public string? NzbWatchFolder { get; set; }

    // ---- View ------------------------------------------------------------------------------

    public bool ShowRead { get; set; } = true;
    public bool ShowIncomplete { get; set; } = true;
    public bool BinariesOnly { get; set; }
    public bool GroupBySet { get; set; }
    public string ListFont { get; set; } = "Segoe UI, 9pt";
    public string BodyFont { get; set; } = "Consolas, 10pt";
    public bool MinimizeToTray { get; set; }
    public bool NotifyOnComplete { get; set; } = true;
    public bool ConfirmOnExitWhileDownloading { get; set; } = true;

    public WindowLayout Window { get; set; } = new();

    /// <summary>Persistent hide/highlight rules.</summary>
    public List<FilterRule> FilterRules { get; set; } = new();

    /// <summary>
    /// "Downloads\Gleaner" in the user's profile, or "Downloads\Gleaner Downloads" when Gleaner runs from that folder or a
    /// folder inside it (Windows' Extract All of a Gleaner.zip in Downloads proposes that very folder): nothing is downloaded
    /// into the program folder or a folder above it (<see cref="ProgramFolder"/>).
    /// </summary>
    public static string DefaultDownloadFolder() => DefaultDownloadFolder(AppContext.BaseDirectory);

    /// <summary><see cref="DefaultDownloadFolder()"/> for Gleaner run from <paramref name="programFolder"/>.</summary>
    internal static string DefaultDownloadFolder(string programFolder)
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string folder = Path.Combine(downloads, "Gleaner");
        return ProgramFolder.IsOrContains(folder, programFolder) ? Path.Combine(downloads, "Gleaner Downloads") : folder;
    }

    [JsonIgnore]
    public IEnumerable<ServerConfig> EnabledServers => Servers.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Host));

    public ServerConfig? FindServer(Guid id) => Servers.FirstOrDefault(s => s.Id == id);
}

/// <summary>Main window geometry and list layout.</summary>
public sealed class WindowLayout
{
    public int X { get; set; } = -1;
    public int Y { get; set; } = -1;
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 820;
    public bool Maximized { get; set; }
    public int GroupPaneWidth { get; set; } = 260;
    public int ArticlePaneHeight { get; set; } = 430;
    /// <summary>Column key → width in pixels (96 DPI).</summary>
    public Dictionary<string, int> ColumnWidths { get; set; } = new();
    public string? SortColumn { get; set; }
    public bool SortDescending { get; set; }
    public int BottomTabIndex { get; set; }
}

public enum FilterField
{
    Subject,
    From,
    FileName,
    /// <summary>Total post size in MB; pattern is a comparison such as "&gt;100" or "&lt;5".</summary>
    SizeMB,
    /// <summary>Completeness in percent; pattern is a comparison such as "&lt;100".</summary>
    CompletePercent,
    /// <summary>Age in days; pattern is a comparison such as "&gt;30".</summary>
    AgeDays,
}

public enum FilterAction
{
    Hide,
    Highlight,
}

/// <summary>
/// A persistent filter rule. Text fields use a case-insensitive wildcard pattern (* and ?),
/// or a regular expression when written as /regex/. Numeric fields use comparisons
/// ("&gt;100", "&lt;=5", "=0", "10-20").
/// </summary>
public sealed class FilterRule
{
    public bool Enabled { get; set; } = true;
    /// <summary>Wildcard pattern for the newsgroup name this rule applies to ("*" = all).</summary>
    public string GroupPattern { get; set; } = "*";
    public FilterField Field { get; set; }
    public string Pattern { get; set; } = "";
    public FilterAction Action { get; set; }
    /// <summary>Highlight color as HTML color (e.g. "#C00000"); null = default highlight.</summary>
    public string? Color { get; set; }

    public FilterRule Clone() => (FilterRule)MemberwiseClone();
}
