using System.Globalization;
using System.Text;
using Gleaner.Core.Binaries;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;

namespace Gleaner.Core.Services;

public sealed partial class AppSession
{
    private const int MaxPreviewParts = 8;
    private const long MaxPreviewBytes = 20L * 1024 * 1024;

    /// <summary>Response limit per part of a multi-part preview (the overview promised at most 20 MB in total).</summary>
    private const int MaxPreviewPartBytes = 32 * 1024 * 1024;

    /// <summary>Largest file assembled at yEnc offsets; beyond that the offsets are not believable.</summary>
    private const long MaxAssembledBytes = 64L * 1024 * 1024;

    /// <summary>A single-part binary is previewed up to this size (overview size and response limit).</summary>
    private const int MaxSinglePartPreviewBytes = 72 * 1024 * 1024;

    /// <summary>Response limit for a text article (the client default is far larger).</summary>
    private const int MaxTextArticleBytes = 64 * 1024 * 1024;

    private const int MaxMissingRanges = 50;
    private const string NotOnServer = "The article is no longer on the server (expired or removed).";

    /// <summary>
    /// Text post: ARTICLE → ArticleParser. Binary with one part (up to 72 MB) or small (&lt;= 8 parts and &lt;= 20 MB): fetch
    /// and decode all parts (for image preview). Larger binaries: Info text only (parts present/missing, size, file name).
    /// Uses a priority connection. Marks the post read. The UI calls this for text posts on selection, but for binaries
    /// only on an explicit preview request (Enter): selecting a binary shows <see cref="GetPostDetails"/> instead.
    /// </summary>
    public async Task<ArticleContent> GetArticleAsync(GroupData group, PostItem post, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(post);
        ThrowIfDisposed();

        BinarySegment[] segments;
        PostKind kind;
        int totalParts;
        long totalBytes;
        string? fileName;
        lock (group.SyncRoot)
        {
            segments = post.Segments.ToArray();
            kind = post.Kind;
            totalParts = post.TotalParts;
            totalBytes = post.TotalBytes;
            fileName = post.FileName;
        }
        if (segments.Length == 0) return new ArticleContent { Info = GetPostDetails(group, post) };

        ArticleContent content;
        if (kind == PostKind.Text)
        {
            content = await GetTextArticleAsync(group.Server, segments[0].MessageId, ct).ConfigureAwait(false);
        }
        else
        {
            int parts = Math.Max(totalParts, segments.Length);
            bool preview = parts == 1 ? totalBytes <= MaxSinglePartPreviewBytes : parts <= MaxPreviewParts && totalBytes <= MaxPreviewBytes;
            content = preview
                ? await GetBinaryPreviewAsync(group, post, segments, fileName, ct).ConfigureAwait(false)
                : new ArticleContent
                {
                    Info = GetPostDetails(group, post) + Environment.NewLine + Environment.NewLine
                           + "Too large to preview here: download it instead.",
                };
        }
        MarkRead(group, [post], read: true);
        return content;
    }

    /// <summary>
    /// Multi-line description of a post built from memory only (no network): subject, poster, date/age, file name,
    /// size, parts present/total with the missing part numbers (compressed ranges), set name and file x/y, queue or
    /// download-history state.
    /// </summary>
    public string GetPostDetails(GroupData group, PostItem post)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(post);

        string subject, from;
        string? fileName, setKey, messageId;
        DateTime date;
        PostKind kind;
        int fileIndex, fileCount, totalParts, lines;
        long totalBytes;
        PostFlags flags;
        int[] parts;
        lock (group.SyncRoot)
        {
            subject = post.Subject ?? "";
            from = post.From ?? "";
            fileName = post.FileName;
            setKey = post.SetKey;
            date = post.DateUtc;
            kind = post.Kind;
            fileIndex = post.FileIndex;
            fileCount = post.FileCount;
            totalParts = post.TotalParts;
            lines = post.Lines;
            totalBytes = post.TotalBytes;
            flags = post.Flags;
            var segments = post.Segments;
            parts = new int[segments.Count];
            for (int i = 0; i < parts.Length; i++) parts[i] = segments[i].Part;
            messageId = FirstMessageId(post);
        }

        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(512);
        AppendDetail(sb, "Subject", Printable(subject, 2000));
        AppendDetail(sb, "From", Printable(from, 500));
        if (date != default) AppendDetail(sb, "Date", $"{Fmt.Date(date)} ({Fmt.Age(date, DateTime.UtcNow)} ago)");
        if (kind == PostKind.Binary)
        {
            if (!string.IsNullOrWhiteSpace(fileName)) AppendDetail(sb, "File", Printable(fileName, 500));
            AppendDetail(sb, "Size", Fmt.Bytes(totalBytes));
            AppendDetail(sb, "Parts", PartsSummary(parts, totalParts));
            if (setKey is not null || fileCount > 0)
            {
                string title = Printable(SubjectParser.GetTitle(subject), 300);
                string position = fileCount <= 0 ? ""
                    : fileIndex > 0 ? string.Create(inv, $"file {fileIndex} of {fileCount}")
                    : Count(fileCount, "file");
                string set = title.Length == 0 ? position : position.Length == 0 ? title : $"{title} ({position})";
                if (set.Length > 0) AppendDetail(sb, "Set", set);
            }
        }
        else
        {
            AppendDetail(sb, "Size", Fmt.Bytes(totalBytes));
            if (lines > 0) AppendDetail(sb, "Lines", Fmt.Count(lines));
        }
        AppendDetail(sb, "Status", DescribeStatus(flags, messageId));
        if (messageId is not null) AppendDetail(sb, "Message-ID", "<" + Printable(messageId, 1000) + ">");
        return sb.ToString().TrimEnd();
    }

    // ---- Helpers -------------------------------------------------------------------------

    private async Task<ArticleContent> GetTextArticleAsync(ServerConfig server, string messageId, CancellationToken ct)
    {
        try
        {
            byte[] raw = await OnPriorityConnectionAsync(server, async (c, t) =>
            {
                int limit = c.MaxArticleBytes;
                c.MaxArticleBytes = Math.Min(limit, MaxTextArticleBytes);
                try
                {
                    return await c.ArticleAsync(messageId, t).ConfigureAwait(false);
                }
                finally
                {
                    c.MaxArticleBytes = limit;
                }
            }, ct).ConfigureAwait(false);
            return new ArticleContent { Article = ArticleParser.Parse(raw) };
        }
        catch (NntpArticleNotFoundException)
        {
            return new ArticleContent { Info = NotOnServer };
        }
    }

    /// <summary>BODY of every part on one priority connection, decoded and assembled (yEnc offsets, else part order).</summary>
    private async Task<ArticleContent> GetBinaryPreviewAsync(GroupData group, PostItem post, BinarySegment[] segments, string? postFileName,
        CancellationToken ct)
    {
        var decoded = new List<DecodedSegment>(segments.Length);
        var notFound = new List<int>();
        var problems = new List<string>();
        ParsedArticle? article = null;
        var lease = await Pools.GetPool(group.Server).AcquireAsync(priority: true, ct).ConfigureAwait(false);
        try
        {
            var client = lease.Client;
            int limit = client.MaxArticleBytes;
            client.MaxArticleBytes = Math.Min(limit, segments.Length > 1 ? MaxPreviewPartBytes : MaxSinglePartPreviewBytes);
            try
            {
                foreach (var segment in segments)
                {
                    byte[] body;
                    try
                    {
                        body = await client.BodyAsync(segment.MessageId, ct).ConfigureAwait(false);
                    }
                    catch (NntpArticleNotFoundException)
                    {
                        notFound.Add(segment.Part);
                        continue;
                    }

                    // Later parts of a UU post have no "begin" line.
                    bool uu = decoded.Count > 0 && decoded[0].Part.Encoding == BodyEncoding.UUEncode;
                    var part = BodyDecoder.Decode(body, out byte[] data, allowHeaderlessUU: uu);
                    if (part is not null)
                    {
                        decoded.Add(new DecodedSegment(segment, part, data));
                        if (part.CrcMismatch) problems.Add(string.Create(CultureInfo.InvariantCulture, $"Part {segment.Part}: CRC mismatch."));
                        else if (part.SizeMismatch) problems.Add(string.Create(CultureInfo.InvariantCulture, $"Part {segment.Part}: size mismatch."));
                    }
                    else if (segments.Length == 1)
                    {
                        // No yEnc/UU data (e.g. a MIME attachment): show it as an article.
                        try
                        {
                            article = ArticleParser.Parse(await client.ArticleAsync(segment.MessageId, ct).ConfigureAwait(false));
                        }
                        catch (NntpArticleNotFoundException)
                        {
                            notFound.Add(segment.Part);
                        }
                    }
                    else
                    {
                        problems.Add(string.Create(CultureInfo.InvariantCulture, $"Part {segment.Part}: no yEnc or UU data."));
                    }
                }
            }
            finally
            {
                client.MaxArticleBytes = limit;
            }
        }
        catch (Exception ex) when (ex is not (NntpArticleNotFoundException or NntpNoSuchGroupException))
        {
            lease.MarkBroken();
            throw;
        }
        finally
        {
            lease.Dispose();
        }

        if (article is not null) return new ArticleContent { Article = article };
        if (decoded.Count == 0)
        {
            if (notFound.Count == segments.Length) return new ArticleContent { Info = NotOnServer };
            return new ArticleContent { Info = JoinLines(GetPostDetails(group, post), problems) };
        }

        string? decodedName = null;
        foreach (var d in decoded)
        {
            if (string.IsNullOrWhiteSpace(d.Part.FileName)) continue;
            decodedName = d.Part.FileName;
            break;
        }
        string name = FileNames.Sanitize(decodedName ?? postFileName, "file.bin");

        int totalParts;
        lock (group.SyncRoot) totalParts = post.TotalParts;
        var present = new int[decoded.Count];
        for (int i = 0; i < present.Length; i++) present[i] = decoded[i].Segment.Part;
        string? missing = MissingRanges(present, Math.Max(totalParts, segments.Length), out long missingCount);
        var info = new List<string>();
        if (missingCount > 0)
        {
            info.Add($"Incomplete: {Count(missingCount, "part")} missing ({missing}); the preview may be damaged.");
        }
        else if (notFound.Count > 0 || decoded.Count < segments.Length)
        {
            info.Add("Some parts could not be decoded; the preview may be damaged.");
        }
        if (notFound.Count > 0)
        {
            string ranges = CompressRanges(notFound, out long gone);
            info.Add($"Not on the server any more: {(gone == 1 ? "part" : "parts")} {ranges}.");
        }
        info.AddRange(problems);

        return new ArticleContent
        {
            BinaryData = Assemble(decoded),
            BinaryFileName = name,
            Info = info.Count > 0 ? string.Join(Environment.NewLine, info) : null,
        };
    }

    private sealed record DecodedSegment(BinarySegment Segment, DecodedPart Part, byte[] Data);

    /// <summary>Places yEnc parts at their offsets (holes of missing parts stay zero); otherwise concatenates in part order.</summary>
    private static byte[] Assemble(List<DecodedSegment> parts)
    {
        if (parts.Count == 1) return parts[0].Data;
        long end = 0, sum = 0;
        bool useOffsets = true;
        foreach (var p in parts)
        {
            sum += p.Data.Length;
            if (p.Part.Encoding != BodyEncoding.YEnc || p.Part.Offset < 0 || p.Part.Offset > MaxAssembledBytes)
            {
                useOffsets = false;
                continue;
            }
            end = Math.Max(end, p.Part.Offset + p.Data.Length);
        }
        if (useOffsets && end <= MaxAssembledBytes)
        {
            var file = new byte[end];
            foreach (var p in parts) Array.Copy(p.Data, 0, file, p.Part.Offset, p.Data.Length);
            return file;
        }
        var joined = new byte[sum];
        long position = 0;
        foreach (var p in parts)
        {
            Array.Copy(p.Data, 0, joined, position, p.Data.Length);
            position += p.Data.Length;
        }
        return joined;
    }

    /// <summary>"10 of 12 (missing: 3-4)" style summary of the parts present.</summary>
    private static string PartsSummary(int[] parts, int totalParts)
    {
        var inv = CultureInfo.InvariantCulture;
        if (totalParts <= 0) return parts.Length.ToString("N0", inv);
        string text = string.Create(inv, $"{parts.Length:N0} of {totalParts:N0}");
        string? missing = MissingRanges(parts, totalParts, out long count);
        return count > 0 ? string.Create(inv, $"{text} (missing {count:N0}: {missing})") : text + " (complete)";
    }

    /// <summary>
    /// Parts absent from <paramref name="present"/> (sorted or not) among the expected ones: 1..total, or 0..total-1 when
    /// the post counts from 0. Null when none (or the total is unknown).
    /// </summary>
    private static string? MissingRanges(int[] present, int total, out long missingCount)
    {
        missingCount = 0;
        if (total <= 0) return null;
        var sorted = (int[])present.Clone();
        Array.Sort(sorted);
        long first = sorted.Length > 0 && sorted[0] == 0 ? 0 : 1;
        long last = first + total - 1;

        var gaps = new List<(long Start, long End)>();
        long expected = first;
        foreach (int part in sorted)
        {
            if (part < expected) continue;   // duplicates and parts below the range
            if (part > last) break;
            if (part > expected) AddGap(gaps, expected, part - 1, ref missingCount);
            expected = (long)part + 1;
        }
        if (expected <= last) AddGap(gaps, expected, last, ref missingCount);
        return gaps.Count == 0 ? null : FormatRanges(gaps);

        static void AddGap(List<(long, long)> gaps, long start, long end, ref long count)
        {
            count += end - start + 1;
            gaps.Add((start, end));
        }
    }

    /// <summary>"3-5, 9" for a list of numbers.</summary>
    private static string CompressRanges(List<int> numbers, out long count)
    {
        var sorted = numbers.Distinct().OrderBy(n => n).ToList();
        count = sorted.Count;
        var ranges = new List<(long Start, long End)>();
        foreach (int n in sorted)
        {
            if (ranges.Count > 0 && ranges[^1].End + 1 == n) ranges[^1] = (ranges[^1].Start, n);
            else ranges.Add((n, n));
        }
        return FormatRanges(ranges);
    }

    private static string FormatRanges(List<(long Start, long End)> ranges)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        for (int i = 0; i < ranges.Count; i++)
        {
            if (i == MaxMissingRanges)
            {
                sb.Append(", ...");
                break;
            }
            if (i > 0) sb.Append(", ");
            var (start, end) = ranges[i];
            sb.Append(start.ToString(inv));
            if (end > start) sb.Append('-').Append(end.ToString(inv));
        }
        return sb.ToString();
    }

    /// <summary>Queue / download history / read state of a post for the details text.</summary>
    private string DescribeStatus(PostFlags flags, string? messageId)
    {
        var parts = new List<string>(4);
        FileStatus? queued = null, history = null;
        if (messageId is not null)
        {
            if (QueueStates().TryGetValue(messageId, out var state)) queued = state;
            try
            {
                history = Downloads.History.GetStatus(messageId);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException)
            {
                history = null;
            }
        }

        switch (queued)
        {
            case FileStatus.Queued:
                parts.Add("queued");
                break;
            case FileStatus.Downloading:
                parts.Add("downloading");
                break;
            case FileStatus.Skipped:
                parts.Add("in the queue (skipped)");
                break;
            case null:
                if ((flags & PostFlags.Queued) != 0) parts.Add("queued");
                break;
        }

        var done = history ?? (queued is FileStatus.Completed or FileStatus.Damaged or FileStatus.Failed ? queued : null);
        switch (done)
        {
            case FileStatus.Completed:
                parts.Add("downloaded");
                break;
            case FileStatus.Damaged:
                parts.Add("downloaded (damaged)");
                break;
            case FileStatus.Failed:
                parts.Add("download failed");
                break;
            default:
                if ((flags & PostFlags.Failed) != 0) parts.Add("download failed");
                else if ((flags & PostFlags.Downloaded) != 0) parts.Add("downloaded");
                break;
        }

        parts.Add((flags & PostFlags.Read) != 0 ? "read" : "unread");
        if ((flags & PostFlags.Deleted) != 0) parts.Add("deleted");
        if ((flags & PostFlags.Hidden) != 0) parts.Add("hidden");
        if ((flags & PostFlags.Highlighted) != 0) parts.Add("highlighted");
        return string.Join(", ", parts);
    }

    private static void AppendDetail(StringBuilder sb, string label, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        sb.Append(label).Append(": ").Append(value).Append(Environment.NewLine);
    }

    private static string JoinLines(string text, List<string> lines) =>
        lines.Count == 0 ? text : text + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, lines);
}
