using System.Globalization;
using System.Text;
using Gleaner.Core.Common;

namespace Gleaner.Core.Decoding;

/// <summary>An attachment found in an article (MIME part, inline yEnc or UU block).</summary>
public sealed record Attachment(string FileName, string? ContentType, byte[] Data);

/// <summary>A full article prepared for display.</summary>
public sealed class ParsedArticle
{
    /// <summary>All headers in order, unfolded and RFC 2047-decoded.</summary>
    public List<KeyValuePair<string, string>> Headers { get; } = new();

    public string Subject { get; set; } = "";
    public string From { get; set; } = "";
    public string Date { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string Newsgroups { get; set; } = "";

    /// <summary>Readable text: the text/plain part (charset-decoded, QP/base64 decoded), or the body text with
    /// encoded binary blocks replaced by a one-line placeholder such as "[yEnc attachment: name.jpg, 123 KB]".</summary>
    public string BodyText { get; set; } = "";

    public List<Attachment> Attachments { get; } = new();

    /// <summary>Value of the first header with this name (case-insensitive), or null.</summary>
    public string? GetHeader(string name) =>
        Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>
/// Parses a raw article (ARTICLE response: header block, empty line, body; CRLF; already dot-unstuffed) for display:
/// header unfolding + RFC 2047, MIME (multipart/* recursion, Content-Transfer-Encoding base64 / quoted-printable /
/// 7bit / 8bit, charset from Content-Type, filename from Content-Disposition or Content-Type name, RFC 2231),
/// and inline yEnc / UU blocks inside plain-text bodies. Never throws on malformed input.
/// </summary>
public static class ArticleParser
{
    /// <summary>Nesting limit for multipart entities (deeper nesting is shown as text).</summary>
    private const int MaxDepth = 16;

    /// <summary>Upper bound for MIME entities per article (hostile input).</summary>
    private const int MaxEntities = 2000;

    public static ParsedArticle Parse(ReadOnlySpan<byte> raw)
    {
        var article = new ParsedArticle();
        try
        {
            ParseInto(raw, article);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Last line of defence for the viewer: show the raw body rather than failing.
            article.BodyText = HeaderDecoder.DecodeRaw(raw.Slice(FallbackBodyStart(raw)));
        }
        return article;
    }

    /// <summary>Parses only a header block (HEAD response).</summary>
    public static List<KeyValuePair<string, string>> ParseHeaders(ReadOnlySpan<byte> raw)
    {
        var result = new List<KeyValuePair<string, string>>();
        try
        {
            var headers = new List<RawHeader>();
            ReadHeaderBlock(raw, headers);
            foreach (var h in headers) result.Add(new(h.Name, HeaderDecoder.DecodeEncodedWords(h.Value)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Malformed input: return what was parsed.
        }
        return result;
    }

    /// <summary>Same as <see cref="Parse"/> without the safety net, so tests can see internal errors.</summary>
    internal static ParsedArticle ParseStrict(ReadOnlySpan<byte> raw)
    {
        var article = new ParsedArticle();
        ParseInto(raw, article);
        return article;
    }

    private static void ParseInto(ReadOnlySpan<byte> raw, ParsedArticle article)
    {
        var headers = new List<RawHeader>();
        int bodyStart = ReadHeaderBlock(raw, headers);
        foreach (var h in headers) article.Headers.Add(new(h.Name, HeaderDecoder.DecodeEncodedWords(h.Value)));

        article.Subject = article.GetHeader("Subject") ?? "";
        article.From = article.GetHeader("From") ?? "";
        article.Date = article.GetHeader("Date") ?? "";
        article.MessageId = StripAngleBrackets(article.GetHeader("Message-ID") ?? "");
        article.Newsgroups = article.GetHeader("Newsgroups") ?? "";

        var ctx = new Context();
        ParseEntity(headers, raw.Slice(bodyStart), 0, ctx);
        article.Attachments.AddRange(ctx.Attachments);
        article.BodyText = ctx.BuildText();
    }

    // ---- Headers ---------------------------------------------------------------------------------------------

    /// <summary>Header with its unfolded value (raw bytes decoded as UTF-8 or fallback; RFC 2047 not applied).</summary>
    private readonly record struct RawHeader(string Name, string Value);

    /// <summary>
    /// Reads header lines until the empty line (or the first line that cannot be a header) and returns the offset
    /// where the body starts.
    /// </summary>
    private static int ReadHeaderBlock(ReadOnlySpan<byte> raw, List<RawHeader> headers)
    {
        var reader = new ByteLineReader(raw);
        using var value = new PooledBufferWriter(256);
        string? name = null;
        int bodyStart = raw.Length;
        while (reader.MoveNext())
        {
            var line = reader.Current;
            if (line.IsEmpty)
            {
                bodyStart = reader.NextLineStart;
                break;
            }
            if (ByteText.IsBlank(line[0]))
            {
                if (name is not null)
                {
                    value.Write(line); // unfolding removes only the line break
                    continue;
                }
                if (headers.Count == 0)
                {
                    bodyStart = reader.LineStart; // no header block at all
                    break;
                }
                continue;
            }
            int colon = line.IndexOf((byte)':');
            var nameBytes = colon > 0 ? ByteText.Trim(line.Slice(0, colon)) : default;
            if (nameBytes.IsEmpty || nameBytes.IndexOfAnyExceptInRange((byte)33, (byte)126) >= 0)
            {
                bodyStart = reader.LineStart; // header block ended without the empty line
                break;
            }
            Add();
            name = Encoding.ASCII.GetString(nameBytes);
            value.Clear();
            value.Write(line.Slice(colon + 1));
        }
        Add();
        return bodyStart;

        void Add()
        {
            if (name is null) return;
            headers.Add(new RawHeader(name, HeaderDecoder.DecodeRaw(value.WrittenSpan).Trim()));
            name = null;
        }
    }

    private static string? Find(List<RawHeader> headers, string name)
    {
        foreach (var h in headers)
        {
            if (string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)) return h.Value;
        }
        return null;
    }

    private static string StripAngleBrackets(string id)
    {
        int lt = id.IndexOf('<');
        int gt = lt >= 0 ? id.IndexOf('>', lt + 1) : -1;
        if (gt > lt + 1) return id.Substring(lt + 1, gt - lt - 1).Trim();
        return id.Trim().Trim('<', '>').Trim();
    }

    private static int FallbackBodyStart(ReadOnlySpan<byte> raw)
    {
        int crlf = raw.IndexOf("\n\r\n"u8);
        int lf = raw.IndexOf("\n\n"u8);
        if (crlf >= 0 && (lf < 0 || crlf < lf)) return crlf + 3;
        return lf >= 0 ? lf + 2 : 0;
    }

    // ---- MIME entities ---------------------------------------------------------------------------------------

    private static void ParseEntity(List<RawHeader> headers, ReadOnlySpan<byte> body, int depth, Context ctx)
    {
        if (++ctx.Entities > MaxEntities) return;

        var type = MimeHeaderValue.Parse(Find(headers, "Content-Type"));
        var disposition = MimeHeaderValue.Parse(Find(headers, "Content-Disposition"));
        string media = NormalizeMediaType(type.Value);
        string transfer = FirstToken(Find(headers, "Content-Transfer-Encoding"));
        string? charset = type.Get("charset");

        if (media.StartsWith("multipart/", StringComparison.Ordinal))
        {
            string? boundary = type.Get("boundary");
            if (depth < MaxDepth && !string.IsNullOrEmpty(boundary)
                && ParseMultipart(body, boundary, media == "multipart/alternative", depth, ctx))
                return;
            media = "text/plain"; // unusable multipart: show it as text
        }

        string? fileName = CleanFileName(disposition.Get("filename")) ?? CleanFileName(type.Get("name"));

        if (transfer is "x-uuencode" or "x-uue" or "uuencode" or "uue")
        {
            using var uu = new PooledBufferWriter(body.Length);
            var part = UUEncoding.TryDecode(body, uu, allowHeaderless: true);
            if (part is not null)
            {
                AddAttachment(ctx, fileName ?? part.FileName, media == "text/plain" ? GuessContentType(fileName ?? part.FileName) : media, uu.ToArray());
                return;
            }
        }

        using var scratch = new PooledBufferWriter(transfer is "base64" or "quoted-printable" ? body.Length : 16);
        ReadOnlySpan<byte> content = transfer switch
        {
            "base64" => Decode(body, scratch, base64: true),
            "quoted-printable" => Decode(body, scratch, base64: false),
            _ => body,
        };

        bool textual = media.StartsWith("text/", StringComparison.Ordinal) || media is "message/rfc822" or "message/news";
        bool attachment = disposition.Value == "attachment" || (fileName is not null && disposition.Value != "inline")
                          || (fileName is not null && !textual);
        if (textual && !attachment)
        {
            if (media == "text/html") ctx.Html.Add(HeaderDecoder.DecodeText(content, charset));
            else AddPlainText(content, charset, ctx);
            return;
        }
        if (!textual && fileName is null && content == body && (YEnc.IsYEnc(content) || UUEncoding.HasBeginLine(content)))
        {
            AddPlainText(content, charset, ctx); // mislabelled binary post: extract the encoded file
            return;
        }
        AddAttachment(ctx, fileName, media, content.ToArray());
    }

    private static ReadOnlySpan<byte> Decode(ReadOnlySpan<byte> body, PooledBufferWriter scratch, bool base64)
    {
        if (base64) TransferDecoding.DecodeBase64(body, scratch);
        else TransferDecoding.DecodeQuotedPrintable(body, scratch);
        return scratch.WrittenSpan;
    }

    private readonly record struct PartRange(int Start, int End);

    /// <summary>Splits a multipart body at its boundary lines; false when no boundary line occurs.</summary>
    private static bool ParseMultipart(ReadOnlySpan<byte> body, string boundary, bool alternative, int depth, Context ctx)
    {
        byte[] delimiter = Encoding.UTF8.GetBytes("--" + boundary);
        var parts = new List<PartRange>();
        var reader = new ByteLineReader(body);
        int partStart = -1;
        while (reader.MoveNext())
        {
            var line = reader.Current;
            if (line.Length < delimiter.Length || line[0] != (byte)'-' || !line.StartsWith(delimiter)) continue;
            var rest = line.Slice(delimiter.Length);
            bool close = rest.StartsWith("--"u8);
            if (close) rest = rest.Slice(2);
            if (!ByteText.IsAllBlank(rest)) continue;
            if (partStart >= 0) parts.Add(new PartRange(partStart, reader.LineStart));
            partStart = -1;
            if (close || parts.Count >= MaxEntities) break;
            partStart = reader.NextLineStart;
        }
        if (partStart >= 0) parts.Add(new PartRange(partStart, body.Length)); // missing closing boundary
        if (parts.Count == 0) return false;

        var entities = new List<(List<RawHeader> Headers, int BodyStart, PartRange Range)>(parts.Count);
        foreach (var range in parts)
        {
            var content = PartContent(body, range);
            var partHeaders = new List<RawHeader>();
            int bodyStart = ReadHeaderBlock(content, partHeaders);
            entities.Add((partHeaders, bodyStart, range));
        }

        if (alternative)
        {
            var (h, start, r) = entities[ChooseAlternative(entities.ConvertAll(e => e.Headers))];
            ParseEntity(h, PartContent(body, r).Slice(start), depth + 1, ctx);
            return true;
        }
        foreach (var (h, start, r) in entities)
        {
            ParseEntity(h, PartContent(body, r).Slice(start), depth + 1, ctx);
        }
        return true;
    }

    /// <summary>The line break before a boundary line belongs to the boundary.</summary>
    private static ReadOnlySpan<byte> PartContent(ReadOnlySpan<byte> body, PartRange range)
    {
        int end = range.End;
        if (end > range.Start && body[end - 1] == (byte)'\n') end--;
        while (end > range.Start && body[end - 1] == (byte)'\r') end--;
        return body.Slice(range.Start, end - range.Start);
    }

    /// <summary>multipart/alternative: plain text first, then a nested multipart, then HTML, else the last part.</summary>
    private static int ChooseAlternative(List<List<RawHeader>> headers)
    {
        int nested = -1, html = -1;
        for (int i = 0; i < headers.Count; i++)
        {
            string media = NormalizeMediaType(MimeHeaderValue.Parse(Find(headers[i], "Content-Type")).Value);
            if (media == "text/plain") return i;
            if (nested < 0 && media.StartsWith("multipart/", StringComparison.Ordinal)) nested = i;
            if (html < 0 && media == "text/html") html = i;
        }
        if (nested >= 0) return nested;
        return html >= 0 ? html : headers.Count - 1;
    }

    private static string NormalizeMediaType(string value)
    {
        if (value.Length == 0 || value == "text") return "text/plain";
        int slash = value.IndexOf('/');
        return slash <= 0 || slash == value.Length - 1 ? "text/plain" : value;
    }

    private static string FirstToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var s = value.AsSpan().Trim();
        int end = s.IndexOfAny(" \t;(");
        if (end >= 0) s = s.Slice(0, end);
        return s.ToString().ToLowerInvariant();
    }

    private static string? CleanFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string decoded = HeaderDecoder.DecodeEncodedWords(name.Trim());
        return string.IsNullOrWhiteSpace(decoded) ? null : decoded.Trim();
    }

    // ---- Text and inline binaries ----------------------------------------------------------------------------

    /// <summary>Adds a text/plain body; yEnc and UU blocks inside become attachments with a one-line placeholder.</summary>
    private static void AddPlainText(ReadOnlySpan<byte> bytes, string? charset, Context ctx)
    {
        if (bytes.IndexOf("=ybegin"u8) < 0 && bytes.IndexOf("begin"u8) < 0)
        {
            ctx.Plain.Add(HeaderDecoder.DecodeText(bytes, charset));
            return;
        }

        var sb = new StringBuilder();
        int textStart = 0;
        var reader = new ByteLineReader(bytes);
        while (reader.MoveNext())
        {
            var line = reader.Current;
            bool yenc = line.Length > 8 && line[0] == (byte)'=' && YEnc.IsBeginLine(line);
            if (!yenc && !(line.Length >= 11 && line[0] == (byte)'b' && UUEncoding.TryParseBeginLine(line, out _))) continue;

            int blockStart = reader.LineStart;
            using var buffer = new PooledBufferWriter(Math.Min(bytes.Length - blockStart, 1 << 20));
            int end;
            var part = yenc
                ? YEnc.DecodeAt(bytes, blockStart, buffer, out end)
                : UUEncoding.DecodeAt(bytes, blockStart, buffer, out end);
            if (part is null || end <= blockStart) continue;

            sb.Append(HeaderDecoder.DecodeText(bytes.Slice(textStart, blockStart - textStart), charset));
            var attachment = AddAttachment(ctx, part.FileName, null, buffer.ToArray());
            sb.Append(Placeholder(yenc ? "yEnc" : "UU", attachment, part)).Append("\r\n");
            textStart = end;
            reader = new ByteLineReader(bytes, end);
        }
        sb.Append(HeaderDecoder.DecodeText(bytes.Slice(textStart), charset));
        ctx.Plain.Add(sb.ToString());
    }

    private static string Placeholder(string kind, Attachment attachment, DecodedPart part)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(kind).Append(" attachment: ").Append(attachment.FileName).Append(", ");
        if (part.Part > 0)
        {
            sb.Append("part ").Append(part.Part.ToString(CultureInfo.InvariantCulture));
            if (part.Total > 0) sb.Append('/').Append(part.Total.ToString(CultureInfo.InvariantCulture));
            sb.Append(", ");
        }
        sb.Append(Fmt.Bytes(attachment.Data.Length));
        if (part.CrcMismatch) sb.Append(", CRC error");
        if (!part.HasTrailer) sb.Append(", incomplete");
        return sb.Append(']').ToString();
    }

    private static Attachment AddAttachment(Context ctx, string? name, string? contentType, byte[] data)
    {
        string fallback = "attachment" + (ctx.Attachments.Count + 1).ToString(CultureInfo.InvariantCulture) + ExtensionFor(contentType);
        string fileName = FileNames.Sanitize(name, fallback);
        var attachment = new Attachment(fileName, contentType ?? GuessContentType(fileName), data);
        ctx.Attachments.Add(attachment);
        return attachment;
    }

    private static string ExtensionFor(string? contentType) => contentType switch
    {
        "image/jpeg" or "image/jpg" or "image/pjpeg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        "image/bmp" => ".bmp",
        "image/webp" => ".webp",
        "image/tiff" => ".tif",
        "application/pdf" => ".pdf",
        "application/zip" or "application/x-zip-compressed" => ".zip",
        "application/x-rar-compressed" or "application/vnd.rar" => ".rar",
        "application/x-7z-compressed" => ".7z",
        "text/plain" => ".txt",
        "text/html" => ".html",
        "message/rfc822" or "message/news" => ".eml",
        "audio/mpeg" => ".mp3",
        "video/mp4" => ".mp4",
        _ => ".bin",
    };

    private static string GuessContentType(string? fileName) => Path.GetExtension(fileName ?? "").ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        ".tif" or ".tiff" => "image/tiff",
        ".txt" or ".nfo" => "text/plain",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".rar" => "application/vnd.rar",
        ".7z" => "application/x-7z-compressed",
        _ => "application/octet-stream",
    };

    private sealed class Context
    {
        public readonly List<string> Plain = new();
        public readonly List<string> Html = new();
        public readonly List<Attachment> Attachments = new();
        public int Entities;

        /// <summary>text/plain parts joined; HTML is only used when there is no plain text at all.</summary>
        public string BuildText()
        {
            var sb = new StringBuilder();
            IEnumerable<string> texts = Plain.Count > 0 ? Plain : Html.Select(HtmlText.ToPlainText);
            foreach (var text in texts)
            {
                var normalized = NormalizeText(text).TrimEnd();
                if (normalized.Length == 0) continue;
                if (sb.Length > 0) sb.Append("\r\n\r\n");
                sb.Append(normalized);
            }
            return sb.ToString();
        }
    }

    /// <summary>CRLF line breaks for display ("\n", "\r" and "\r\r\n" all become one CRLF); NUL is not displayable.</summary>
    private static string NormalizeText(string s)
    {
        if (s.AsSpan().IndexOfAny('\r', '\n', '\0') < 0) return s;
        var sb = new StringBuilder(s.Length + 64);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\r')
            {
                while (i + 1 < s.Length && s[i + 1] == '\r') i++;
                if (i + 1 < s.Length && s[i + 1] == '\n') i++;
                sb.Append("\r\n");
            }
            else if (c == '\n')
            {
                sb.Append("\r\n");
            }
            else
            {
                sb.Append(c == '\0' ? '�' : c);
            }
        }
        return sb.ToString();
    }
}
