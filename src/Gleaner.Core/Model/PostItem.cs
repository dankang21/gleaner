using Gleaner.Core.Common;

namespace Gleaner.Core.Model;

public enum PostKind : byte
{
    /// <summary>A plain (text) article.</summary>
    Text,
    /// <summary>A (possibly multi-part) binary file; parts are combined into one item.</summary>
    Binary,
}

[Flags]
public enum PostFlags : byte
{
    None = 0,
    Read = 1,
    Queued = 2,
    Downloaded = 4,
    Highlighted = 8,
    /// <summary>Hidden by a filter rule (recomputed whenever the rules are applied).</summary>
    Hidden = 16,
    /// <summary>Download failed or finished damaged.</summary>
    Failed = 32,
    /// <summary>
    /// Deleted (hidden) by the user, kept until it is undeleted: stored per part in GroupState.Deleted, so filter rules,
    /// reloads and restarts never bring the post back. Independent of <see cref="Hidden"/>.
    /// </summary>
    Deleted = 64,
}

/// <summary>One article of a binary post (one yEnc part).</summary>
public readonly record struct BinarySegment(int Part, long ArticleNumber, string MessageId, int Bytes);

/// <summary>
/// One row of the article list: a text article or a binary file whose parts were combined
/// (a collapsed multipart post).
/// Threading: <see cref="Segments"/> is mutated by the header collector; code that enumerates it
/// must hold the owning group's lock (GroupData.SyncRoot). Scalar properties may be read without it.
/// </summary>
/// <remarks>
/// The text that is shown, sorted, searched and matched by filter rules (<see cref="Subject"/>, <see cref="From"/>,
/// <see cref="FileName"/>) is stored in Unicode NFC (<see cref="UnicodeText.ToNfc"/>): names posted from a Mac arrive
/// decomposed (NFD), and would otherwise never match what the Korean IME (or any Windows keyboard) types. Text that already
/// is NFC, the usual case, is kept as the same instance.
/// </remarks>
public sealed class PostItem
{
    private string _subject = "";
    private string _from = "";
    private string? _fileName;

    public PostKind Kind { get; set; }

    /// <summary>
    /// Decoded subject in NFC: that of the first part seen, or of the lowest part when the collector's
    /// SubjectFromLowestPart is on (the session's collector), so it does not depend on the order headers arrive in.
    /// </summary>
    public string Subject
    {
        get => _subject;
        set => _subject = UnicodeText.ToNfc(value);
    }

    /// <summary>Poster (decoded), in NFC.</summary>
    public string From
    {
        get => _from;
        set => _from = UnicodeText.ToNfc(value);
    }

    /// <summary>Date of the earliest part.</summary>
    public DateTime DateUtc { get; set; }

    /// <summary>Best-effort file name parsed from the subject (binaries), in NFC.</summary>
    public string? FileName
    {
        get => _fileName;
        set => _fileName = UnicodeText.ToNfc(value);
    }

    /// <summary>Key shared by all files of one post set (e.g. all files of "My.Release [01/15]"), or null.</summary>
    public string? SetKey { get; set; }

    /// <summary>Position of this file in its set ([x/y] counter), 0 when unknown.</summary>
    public int FileIndex { get; set; }

    /// <summary>Number of files in the set ([x/y] counter), 0 when unknown.</summary>
    public int FileCount { get; set; }

    /// <summary>Expected number of parts from the subject; 0 = unknown (and for text articles).</summary>
    public int TotalParts { get; set; }

    /// <summary>Parts present, sorted by <see cref="BinarySegment.Part"/>, unique part numbers. Text articles have exactly one segment.</summary>
    public List<BinarySegment> Segments { get; } = new();

    /// <summary>Sum of segment sizes (encoded bytes).</summary>
    public long TotalBytes { get; set; }

    /// <summary>Line count (text articles).</summary>
    public int Lines { get; set; }

    public PostFlags Flags { get; set; }

    /// <summary>Internal grouping key used by the collector (From + normalized subject).</summary>
    public string GroupingKey { get; set; } = "";

    public int PresentParts => Segments.Count;

    public bool IsBinary => Kind == PostKind.Binary;

    public bool IsComplete => Kind == PostKind.Text || TotalParts <= 0 || PresentParts >= TotalParts;

    /// <summary>Completeness 0..100 (100 when the total is unknown).</summary>
    public int CompletePercent => TotalParts <= 0 ? 100 : (int)Math.Min(100, PresentParts * 100L / TotalParts);

    /// <summary>Article number of the lowest part present (used for read marks).</summary>
    public long FirstArticleNumber => Segments.Count == 0 ? 0 : Segments[0].ArticleNumber;

    public bool IsRead
    {
        get => (Flags & PostFlags.Read) != 0;
        set => Flags = value ? Flags | PostFlags.Read : Flags & ~PostFlags.Read;
    }

    public bool HasFlag(PostFlags flag) => (Flags & flag) != 0;

    public void SetFlag(PostFlags flag, bool on) => Flags = on ? Flags | flag : Flags & ~flag;

    public override string ToString() => Subject;
}
