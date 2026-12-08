using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gleaner.Core.Model;

public enum JobStatus
{
    Queued,
    Downloading,
    Paused,
    Verifying,
    Repairing,
    Extracting,
    Completed,
    /// <summary>Finished, but something needs attention (missing parts, failed repair/extract).</summary>
    CompletedWithWarnings,
    Failed,
}

public enum FileStatus
{
    Queued,
    Downloading,
    Completed,
    /// <summary>Assembled, but segments were missing or CRC failed.</summary>
    Damaged,
    Failed,
    /// <summary>Held back (e.g. PAR2 volume not needed) or removed by the user.</summary>
    Skipped,
}

public enum SegmentState : byte
{
    Pending,
    Done,
    /// <summary>Not available on any server (430/423 everywhere).</summary>
    Missing,
    /// <summary>Gave up after retries (network/decoding errors).</summary>
    Failed,
}

/// <summary>One article of a file to download.</summary>
public sealed class DownloadSegment
{
    public int Number { get; set; }

    /// <summary>Encoded article size (from overview/NZB); used for progress.</summary>
    public long Bytes { get; set; }

    /// <summary>Message-ID without angle brackets.</summary>
    public string MessageId { get; set; } = "";

    public SegmentState State { get; set; }

    public int Attempts { get; set; }

    /// <summary>Servers that answered "no such article" for this segment.</summary>
    public List<Guid>? MissingOn { get; set; }

    /// <summary>0-based offset of the decoded data in the file (yEnc =ypart begin - 1), -1 when unknown.</summary>
    public long DecodedOffset { get; set; } = -1;

    public int DecodedSize { get; set; }

    public uint DecodedCrc { get; set; }
}

/// <summary>One file of a download job.</summary>
public sealed class DownloadFile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Subject { get; set; } = "";
    public string Poster { get; set; } = "";
    public DateTime PostedUtc { get; set; }
    public List<string> Groups { get; set; } = new();

    /// <summary>Best known file name: from the subject at first, replaced by the yEnc name once decoded.</summary>
    public string FileName { get; set; } = "";

    /// <summary>Declared total size (yEnc =ybegin size), 0 until known.</summary>
    public long FileSize { get; set; }

    /// <summary>Declared whole-file CRC32 (yEnc crc32 on the last part), when known.</summary>
    public uint? FileCrc { get; set; }

    public List<DownloadSegment> Segments { get; set; } = new();

    public FileStatus Status { get; set; }

    /// <summary>Held back from downloading (PAR2 volumes on demand, or paused by the user).</summary>
    public bool Paused { get; set; }

    /// <summary>Final path once the file has been assembled.</summary>
    public string? OutputPath { get; set; }

    public string? Error { get; set; }

    /// <summary>
    /// The finished output a retry took the downloaded data back from (post-processing may have renamed it); null
    /// otherwise. Removing the job without its files puts the data back there. Maintained by the download manager.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetriedFrom { get; set; }

    [JsonIgnore]
    public long TotalBytes
    {
        get
        {
            long n = 0;
            foreach (var s in Segments) n += s.Bytes;
            return n;
        }
    }

    [JsonIgnore]
    public bool IsPar2 => FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A PAR2 recovery volume such as "name.vol07+08.par2" (as opposed to the small index file). The PAR2 spec's
    /// "name.vol20-29.par2" form and "_" between the numbers count too; "Anthology.Vol.2.par2" is an index file.
    /// </summary>
    [JsonIgnore]
    public bool IsPar2Volume => IsPar2 && IsPar2VolumeName(FileName);

    /// <summary>True when <paramref name="fileName"/> ends like a PAR2 recovery volume: ".volNN+MM.par2" ('+', '-' or '_').</summary>
    public static bool IsPar2VolumeName(string? fileName) => fileName is not null && Par2VolumeName.IsMatch(fileName);

    private static readonly Regex Par2VolumeName = new(@"\.vol[0-9]+[+\-_][0-9]+\.par2$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

/// <summary>A download job: one NZB import or one "download selected" action.</summary>
public sealed class DownloadJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";

    /// <summary>Absolute output folder.</summary>
    public string Folder { get; set; } = "";

    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }
    public JobStatus Status { get; set; }
    public bool Paused { get; set; }

    /// <summary>Last status / result message (e.g. "PAR2: repaired 3 blocks").</summary>
    public string? Message { get; set; }

    /// <summary>
    /// Identifies where the job's files came from so later picks of the same post set join this job instead of
    /// creating a new folder: "&lt;group&gt;\n&lt;poster&gt;\n&lt;SetKey&gt;" for sets, null for NZB imports and ad-hoc picks.
    /// </summary>
    public string? SourceKey { get; set; }

    public List<DownloadFile> Files { get; set; } = new();

    /// <summary>Post-processing has finished (successfully or not); do not run it again automatically.</summary>
    public bool PostProcessed { get; set; }

    /// <summary>
    /// Archive files (every volume, full paths) post-processing extracted; when the job is post-processed again (files
    /// added later) they are not extracted a second time. Null when none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ExtractedArchives { get; set; }
}
