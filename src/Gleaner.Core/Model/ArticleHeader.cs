namespace Gleaner.Core.Model;

/// <summary>
/// One overview (XOVER) record.
/// Convention used everywhere in Gleaner: <see cref="MessageId"/> is stored WITHOUT angle brackets
/// (as in NZB files); the NNTP client adds them when sending commands.
/// </summary>
public sealed class ArticleHeader
{
    /// <summary>Article number in the group on the server it was fetched from.</summary>
    public long Number { get; set; }

    /// <summary>Subject; RFC 2047 encoded-words already decoded by the time it reaches the UI.</summary>
    public string Subject { get; set; } = "";

    public string From { get; set; } = "";

    public DateTime DateUtc { get; set; }

    /// <summary>Message-ID without angle brackets.</summary>
    public string MessageId { get; set; } = "";

    /// <summary>Article size in bytes as reported by the overview (encoded size).</summary>
    public int Bytes { get; set; }

    public int Lines { get; set; }

    public override string ToString() => $"{Number} {Subject}";
}
