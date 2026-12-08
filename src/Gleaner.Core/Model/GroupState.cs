namespace Gleaner.Core.Model;

/// <summary>
/// Persistent per-(server, group) state: which article numbers have cached headers, which are read, which belong to
/// posts the user deleted, and the last known server watermarks. Stored by Storage.GroupStateStore.
/// Not thread-safe; guarded by the owning GroupData lock.
/// </summary>
public sealed class GroupState
{
    public Guid ServerId { get; set; }
    public string Group { get; set; } = "";

    /// <summary>Article numbers whose overview headers are in the local header cache.</summary>
    public ArticleRangeSet Fetched { get; set; } = new();

    /// <summary>Article numbers marked read.</summary>
    public ArticleRangeSet Read { get; set; } = new();

    /// <summary>
    /// Article numbers of the posts the user deleted (hid with Delete), every part of such a post, like <see cref="Read"/>:
    /// a post with a mark on any of its parts is deleted. State files written before this existed have none (empty).
    /// </summary>
    public ArticleRangeSet Deleted { get; set; } = new();

    /// <summary>Watermarks from the last GROUP command.</summary>
    public long ServerLow { get; set; }
    public long ServerHigh { get; set; }
    public long ServerCount { get; set; }

    public DateTime? LastCheckedUtc { get; set; }

    /// <summary>
    /// Start of the articles above the then newest cached one that a header fetch asked for and did not finish (fetches
    /// go newest chunk first, so an interrupted one leaves a gap below the chunks it got). "New" fetches and the probe's
    /// new count start here instead of above <see cref="Fetched"/>'s maximum, so the gap is fetched next time. Null when
    /// nothing is pending (and in state files written before this existed).
    /// </summary>
    public long? PendingNewFrom { get; set; }

    /// <summary>
    /// The fallback charset (<see cref="System.Text.Encoding.WebName"/>) that the raw 8-bit headers in the header cache
    /// were decoded with. When the setting names another charset, the next header fetch reads the cached headers whose
    /// subject or poster is not plain ASCII again, so that they decode like the ones fetched from then on. Null before
    /// the first fetch (and in state files written before this existed: such a cache is taken as it is).
    /// </summary>
    public string? HeaderCharset { get; set; }

    /// <summary>
    /// The lowest cached article number when the server reported only articles below every cached one (to a header fetch
    /// or a probe) and nothing told a backend lagging behind from a lower numbering of the group (a fetch looks for a
    /// cached article among the server's newest ones under another number). The cache and its marks are kept and "New"
    /// asks for nothing meanwhile; the first fetch whose high watermark reaches this number compares the cached articles
    /// from here on with the server's ones at the same numbers. 1 (every cached article) when the headers were cached
    /// from another host than the server entry names now (see <see cref="ServerHost"/>). Null when no such check is
    /// pending (and in state files written before this existed).
    /// </summary>
    public long? NumberingCheckFrom { get; set; }

    /// <summary>
    /// The host of the server entry when its GROUP reply was last applied to this state (as entered; compared
    /// case-insensitively). When the entry names another host by the next header fetch or probe (the user pointed it at
    /// another provider, or at another name of the same one) and headers are cached, their numbers are checked against
    /// the server's articles (<see cref="NumberingCheckFrom"/>). Null before the first fetch or probe (and in state files
    /// written before this existed: such a cache is taken as it is).
    /// </summary>
    public string? ServerHost { get; set; }

    /// <summary>
    /// Post counts at the last save, so the group tree can show counts without loading headers. Deleted posts never count
    /// as unread.
    /// </summary>
    public int TotalPosts { get; set; }
    public int UnreadPosts { get; set; }

    /// <summary>Deep copy (range sets cloned). Take it under the owning lock and save the copy outside the lock.</summary>
    public GroupState Clone()
    {
        var c = (GroupState)MemberwiseClone();
        c.Fetched = Fetched.Clone();
        c.Read = Read.Clone();
        c.Deleted = Deleted.Clone();
        return c;
    }
}
