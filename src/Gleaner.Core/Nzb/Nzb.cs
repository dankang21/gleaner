using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Gleaner.Core.Binaries;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;

namespace Gleaner.Core.Nzb;

/// <summary>An NZB document (NZB 1.1, namespace http://www.newzbin.com/DTD/2003/nzb).</summary>
public sealed class NzbDocument
{
    /// <summary>head/meta entries (type → value), e.g. "title", "password", "category".</summary>
    public Dictionary<string, string> Meta { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<NzbFile> Files { get; } = new();

    /// <summary>Sum of the segment sizes (negative sizes count as 0; saturates at <see cref="long.MaxValue"/>).</summary>
    public long TotalBytes
    {
        get
        {
            long total = 0;
            foreach (var file in Files)
            {
                if (file is not null) total = NzbSerializer.AddSaturating(total, file.TotalBytes);
            }
            return total;
        }
    }
}

public sealed class NzbFile
{
    public string Poster { get; set; } = "";
    /// <summary>Unix timestamp (seconds).</summary>
    public long Date { get; set; }
    public string Subject { get; set; } = "";
    public List<string> Groups { get; } = new();
    public List<NzbSegment> Segments { get; } = new();

    /// <summary>Sum of the segment sizes (negative sizes count as 0; saturates at <see cref="long.MaxValue"/>).</summary>
    public long TotalBytes
    {
        get
        {
            long total = 0;
            foreach (var segment in Segments) total = NzbSerializer.AddSaturating(total, segment.Bytes);
            return total;
        }
    }
}

/// <summary>One segment; MessageId WITHOUT angle brackets.</summary>
public readonly record struct NzbSegment(int Number, long Bytes, string MessageId);

/// <summary>
/// NZB reading/writing. Reading is tolerant: namespace optional, DOCTYPE ignored with DtdProcessing.Ignore and no
/// XmlResolver (no external entities — security), segments sorted by number with duplicates removed, message-id
/// brackets stripped and XML entities decoded, empty files dropped, gzip-compressed input (.nzb.gz) detected by magic.
/// Writing produces the canonical NZB 1.1 layout with DOCTYPE, UTF-8, escaped text.
/// </summary>
/// <remarks>
/// <para>Reader details: element and attribute names are matched case-insensitively in any namespace; unknown elements
/// are skipped; the first meta of a type wins; a missing/invalid "bytes" is 0 (also above 2 GiB) and a missing/invalid
/// "date" is 0; segments without a number are numbered after the highest explicit number (document order); duplicate
/// numbers keep the first one. Message-IDs and group names that contain blanks, control characters or angle brackets
/// (which could corrupt or inject NNTP commands) are dropped. C0 control characters that XML forbids are replaced by
/// spaces. Charsets follow the header rules (<see cref="NzbCharset"/>): declared labels resolve like MIME charsets
/// (windows-1252, iso-8859-1, ...; euc-kr / ks_c_5601-1987 / cp949 / uhc → CP949), and in a document without a
/// declaration, declared UTF-8 or "us-ascii", each value is decoded like a header field (<see cref="NzbRawText"/>):
/// as UTF-8 when its bytes are valid UTF-8, else with the fallback charset of <see cref="HeaderDecoder"/>.</para>
/// <para>Hostile input cannot exhaust memory or time (<see cref="NzbReaderLimits"/>): input above 1 GiB after
/// decompression, gzip input that expands more than 100:1 (checked from 16 MiB on), a tag, text or CDATA section longer
/// than 1 Mi characters, elements nested deeper than 32 levels, more than 4096 distinct XML names or more than
/// 5 million segments are rejected; groups beyond 100 per file and meta entries beyond 256 are ignored.</para>
/// <para>Every malformed input raises <see cref="InvalidDataException"/>; I/O errors propagate unchanged.</para>
/// </remarks>
public static class NzbSerializer
{
    public const string Namespace = "http://www.newzbin.com/DTD/2003/nzb";
    public const string DocTypePublicId = "-//newzBin//DTD NZB 1.1//EN";
    public const string DocTypeSystemId = "http://www.newzbin.com/DTD/nzb/nzb-1.1.dtd";

    internal const int MaxMessageIdLength = 998;
    internal const int MaxGroupNameLength = 512;
    /// <summary>Largest believable article size; larger "bytes" values are treated as unknown (0).</summary>
    internal const long MaxSegmentBytes = int.MaxValue;

    static NzbSerializer()
    {
        // NZB files sometimes declare legacy code pages (windows-1252, iso-8859-15...). Idempotent, process-wide.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static NzbDocument Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        return Read(stream);
    }

    public static NzbDocument Read(Stream stream) => Read(stream, NzbReaderLimits.Default);

    /// <param name="stream">The NZB (plain or gzip-compressed).</param>
    /// <param name="limits">Size and complexity limits.</param>
    /// <param name="fallback">Charset for values of an undeclared (or UTF-8-declared) document whose bytes are not valid
    /// UTF-8 (see <see cref="NzbCharset"/>); null = <see cref="HeaderDecoder.FallbackEncoding"/>, the setting headers
    /// use.</param>
    internal static NzbDocument Read(Stream stream, NzbReaderLimits limits, Encoding? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(limits);
        if (!stream.CanRead) throw new ArgumentException("The stream is not readable.", nameof(stream));

        var prefix = new byte[4];
        int prefixLength = stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
        if (prefixLength == 0) throw new InvalidDataException("The NZB file is empty.");

        var source = new PrefixedReadStream(prefix, prefixLength, stream);
        GZipStream? gzip = null;
        if (prefixLength >= 2 && prefix[0] == 0x1F && prefix[1] == 0x8B)
            gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);

        try
        {
            using var input = new NzbXmlInputStream(gzip ?? (Stream)source, limits, gzip is null ? null : source);

            // The first bytes (the XML declaration) decide how 8-bit text is decoded; they are replayed afterwards.
            var head = new byte[NzbCharset.DeclarationWindow];
            int headLength = input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            int skip = 0;
            Encoding? declared = null;
            var decoding = input.UnitSize > 1
                ? NzbTextDecoding.XmlReader // UTF-16/32: XmlReader reads the byte order mark and the declaration itself
                : NzbCharset.Choose(head.AsSpan(0, headLength), out declared, out skip);
            using var replay = new PrefixedReadStream(head[skip..headLength], headLength - skip, input);

            if (decoding == NzbTextDecoding.XmlReader)
            {
                using var reader = XmlReader.Create(replay, CreateReaderSettings(limits));
                return new DocumentReader(reader, limits, perValueFallback: null).Read();
            }
            // On a TextReader, XmlReader ignores the declared encoding: the text is already decoded.
            if (decoding == NzbTextDecoding.Declared)
            {
                using var text = new StreamReader(replay, declared!, detectEncodingFromByteOrderMarks: false,
                    bufferSize: 64 * 1024, leaveOpen: true);
                using var textReader = XmlReader.Create(text, CreateReaderSettings(limits));
                return new DocumentReader(textReader, limits, perValueFallback: null).Read();
            }
            using var raw = new NzbRawText.Reader(replay);
            using var rawReader = XmlReader.Create(raw, CreateReaderSettings(limits));
            return new DocumentReader(rawReader, limits, fallback ?? HeaderDecoder.FallbackEncoding).Read();
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("Not a valid NZB file: " + ex.Message, ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Not a valid NZB file: " + ex.Message, ex);
        }
        finally
        {
            gzip?.Dispose();
        }
    }

    /// <summary>Writes the document atomically (temp file + rename). A path ending in ".gz" is written gzip-compressed.</summary>
    public static void Save(NzbDocument document, string path)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string full = Path.GetFullPath(path);
        string folder = Path.GetDirectoryName(full) ?? throw new ArgumentException("The path has no folder.", nameof(path));
        Directory.CreateDirectory(folder);
        string temp = Path.Combine(folder, "~nzb" + Guid.NewGuid().ToString("N")[..12] + ".tmp");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                if (full.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                {
                    using var gz = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true);
                    Write(document, gz);
                }
                else
                {
                    Write(document, fs);
                }
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort; the original exception matters.
            }
            throw;
        }
    }

    public static void Write(NzbDocument document, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(stream);

        // XmlWriter would write encoding="utf-8"; the canonical NZB declaration says "UTF-8".
        stream.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"u8);
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = true,
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            CloseOutput = false,
        };
        using var w = XmlWriter.Create(stream, settings);
        w.WriteDocType("nzb", DocTypePublicId, DocTypeSystemId, null);
        w.WriteStartElement("nzb", Namespace);

        bool headOpen = false;
        foreach (var (type, value) in document.Meta)
        {
            if (string.IsNullOrWhiteSpace(type) || value is null) continue;
            if (!headOpen)
            {
                w.WriteStartElement("head", Namespace);
                headOpen = true;
            }
            w.WriteStartElement("meta", Namespace);
            w.WriteAttributeString("type", XmlSafe(type.Trim()));
            w.WriteString(XmlSafe(value));
            w.WriteEndElement();
        }
        if (headOpen) w.WriteEndElement();

        foreach (var file in document.Files)
        {
            if (file is null) continue;
            w.WriteStartElement("file", Namespace);
            w.WriteAttributeString("poster", XmlSafe(file.Poster));
            w.WriteAttributeString("date", file.Date.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("subject", XmlSafe(file.Subject));

            w.WriteStartElement("groups", Namespace);
            foreach (var group in file.Groups)
            {
                if (string.IsNullOrWhiteSpace(group)) continue;
                w.WriteElementString("group", Namespace, XmlSafe(group.Trim()));
            }
            w.WriteEndElement();

            w.WriteStartElement("segments", Namespace);
            foreach (var segment in file.Segments)
            {
                w.WriteStartElement("segment", Namespace);
                w.WriteAttributeString("bytes", Math.Max(0, segment.Bytes).ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("number", segment.Number.ToString(CultureInfo.InvariantCulture));
                w.WriteString(XmlSafe(StripBrackets(segment.MessageId)));
                w.WriteEndElement();
            }
            w.WriteEndElement();

            w.WriteEndElement();
        }

        w.WriteEndElement();
        w.Flush();
    }

    // ---- Reading -------------------------------------------------------------------------------------------

    private static XmlReaderSettings CreateReaderSettings(NzbReaderLimits limits) => new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersFromEntities = 1024,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        CheckCharacters = false,
        CloseInput = false,
        NameTable = new BoundedNameTable(limits.MaxNames, limits.MaxNameChars),
    };

    /// <summary>
    /// Reads one document. Moves node by node (never <see cref="XmlReader.Skip"/>) so the depth limit holds everywhere,
    /// and counts segments for the whole document. With <paramref name="perValueFallback"/> the XmlReader reads through
    /// <see cref="NzbRawText.Reader"/>, and every text value is decoded on its own (<see cref="NzbRawText.Decode"/>).
    /// </summary>
    private sealed class DocumentReader(XmlReader r, NzbReaderLimits limits, Encoding? perValueFallback)
    {
        private long _segments;

        /// <summary>A text value as the document means it (see <see cref="NzbRawText"/>).</summary>
        private string Value(string raw) => perValueFallback is null ? raw : NzbRawText.Decode(raw, perValueFallback);

        /// <summary>An attribute as the document means it (see <see cref="Value"/>); null when missing.</summary>
        private string? GetText(string name) => GetAttribute(name) is { } raw ? Value(raw) : null;

        public NzbDocument Read()
        {
            if (r.MoveToContent() != XmlNodeType.Element) throw new InvalidDataException("Not an NZB file: no XML element found.");
            if (!IsName("nzb")) throw new InvalidDataException($"Not an NZB file: the root element is <{Shorten(r.LocalName)}>.");

            var doc = new NzbDocument();
            if (r.IsEmptyElement) return doc;
            int depth = r.Depth;
            Next();
            while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
                if (r.NodeType != XmlNodeType.Element) Next();
                else if (IsName("head")) ReadHead(doc);
                else if (IsName("file")) ReadFile(doc);
                else Skip();
            }
            return doc;
        }

        private void ReadHead(NzbDocument doc)
        {
            if (r.IsEmptyElement)
            {
                Next();
                return;
            }
            int depth = r.Depth;
            Next();
            while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
                if (r.NodeType != XmlNodeType.Element)
                {
                    Next();
                }
                else if (IsName("meta") && doc.Meta.Count < limits.MaxMetaEntries)
                {
                    string? type = GetText("type")?.Trim();
                    string value = ReadText().Trim();
                    if (!string.IsNullOrEmpty(type) && value.Length > 0) doc.Meta.TryAdd(type, value);
                }
                else
                {
                    Skip();
                }
            }
            if (!r.EOF) Next();
        }

        private void ReadFile(NzbDocument doc)
        {
            var file = new NzbFile
            {
                Poster = GetText("poster") ?? "",
                Subject = GetText("subject") ?? "",
                Date = ParseUnixDate(GetText("date")),
            };
            if (r.IsEmptyElement)
            {
                Next();
                return;
            }

            var raw = new List<RawSegment>();
            int depth = r.Depth;
            Next();
            while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
                if (r.NodeType != XmlNodeType.Element) Next();
                else if (IsName("groups")) ReadGroups(file);
                else if (IsName("segments")) ReadSegments(raw);
                else Skip();
            }
            if (!r.EOF) Next();

            AddSegments(file, raw);
            if (file.Segments.Count > 0) doc.Files.Add(file);
        }

        private void ReadGroups(NzbFile file)
        {
            if (r.IsEmptyElement)
            {
                Next();
                return;
            }
            int depth = r.Depth;
            Next();
            while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
                if (r.NodeType != XmlNodeType.Element)
                {
                    Next();
                }
                else if (IsName("group") && file.Groups.Count < limits.MaxGroupsPerFile)
                {
                    string name = ReadText().Trim();
                    if (IsValidGroupName(name) && !file.Groups.Contains(name, StringComparer.Ordinal)) file.Groups.Add(name);
                }
                else
                {
                    Skip();
                }
            }
            if (!r.EOF) Next();
        }

        private void ReadSegments(List<RawSegment> raw)
        {
            if (r.IsEmptyElement)
            {
                Next();
                return;
            }
            int depth = r.Depth;
            Next();
            while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
                if (r.NodeType != XmlNodeType.Element)
                {
                    Next();
                }
                else if (IsName("segment"))
                {
                    if (++_segments > limits.MaxSegments)
                    {
                        throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                            $"Not a valid NZB file: it has more than {limits.MaxSegments:N0} segments."));
                    }
                    int number = ParseNumber(GetText("number"));
                    long bytes = ParseBytes(GetText("bytes"));
                    string? id = NormalizeMessageId(ReadText());
                    if (id is not null) raw.Add(new RawSegment(number, bytes, id, raw.Count));
                }
                else
                {
                    Skip();
                }
            }
            if (!r.EOF) Next();
        }

        private bool IsName(string name) => string.Equals(r.LocalName, name, StringComparison.OrdinalIgnoreCase);

        /// <summary>Attribute by exact name, else by case-insensitive local name (any namespace).</summary>
        private string? GetAttribute(string name)
        {
            string? value = r.GetAttribute(name);
            if (value is not null || !r.HasAttributes) return value;
            for (int i = 0; i < r.AttributeCount; i++)
            {
                r.MoveToAttribute(i);
                if (string.Equals(r.LocalName, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = r.Value;
                    break;
                }
            }
            r.MoveToElement();
            return value;
        }

        /// <summary>
        /// Concatenated text of the current element (child elements' text included), decoded as one value; leaves the
        /// reader after it.
        /// </summary>
        private string ReadText()
        {
            if (r.IsEmptyElement)
            {
                Next();
                return "";
            }
            int depth = r.Depth;
            Next();
            string? first = null;
            StringBuilder? sb = null;
            while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
                if (r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                {
                    string value = r.Value;
                    if (first is null)
                    {
                        first = value;
                    }
                    else
                    {
                        sb ??= new StringBuilder(first);
                        if ((long)sb.Length + value.Length > limits.MaxValueChars)
                        {
                            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                                $"Not a valid NZB file: <{Shorten(r.LocalName)}> text is longer than {limits.MaxValueChars:N0} characters."));
                        }
                        sb.Append(value);
                    }
                }
                Next();
            }
            if (!r.EOF) Next();
            return Value(sb?.ToString() ?? first ?? "");
        }

        /// <summary>Skips the current node and, for an element, its subtree.</summary>
        private void Skip()
        {
            if (r.NodeType != XmlNodeType.Element || r.IsEmptyElement)
            {
                Next();
                return;
            }
            int depth = r.Depth;
            while (Next() && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
            }
            if (!r.EOF) Next();
        }

        /// <summary>Reads the next node; XmlReader keeps state per nesting level, so the depth is limited.</summary>
        private bool Next()
        {
            if (!r.Read()) return false;
            if (r.Depth > limits.MaxDepth)
                throw new InvalidDataException($"Not a valid NZB file: elements are nested deeper than {limits.MaxDepth} levels.");
            return true;
        }

        private static string Shorten(string name) => name.Length <= 64 ? name : name[..64] + "...";
    }

    /// <summary>Numbers unnumbered segments, sorts by number (stable), keeps the first of duplicate numbers.</summary>
    private static void AddSegments(NzbFile file, List<RawSegment> raw)
    {
        if (raw.Count == 0) return;

        int maxNumber = 0;
        bool missing = false, sorted = true;
        for (int i = 0; i < raw.Count; i++)
        {
            int n = raw[i].Number;
            if (n < 0)
            {
                missing = true;
                continue;
            }
            if (n > maxNumber) maxNumber = n;
        }
        if (missing)
        {
            for (int i = 0; i < raw.Count; i++)
            {
                if (raw[i].Number >= 0) continue;
                maxNumber = maxNumber == int.MaxValue ? maxNumber : maxNumber + 1;
                raw[i] = raw[i] with { Number = maxNumber };
            }
        }
        for (int i = 1; i < raw.Count && sorted; i++) sorted = raw[i - 1].Number < raw[i].Number;
        if (!sorted)
        {
            raw.Sort(static (a, b) => a.Number != b.Number ? a.Number.CompareTo(b.Number) : a.Sequence.CompareTo(b.Sequence));
        }

        file.Segments.Capacity = raw.Count;
        int last = -1;
        foreach (var s in raw)
        {
            if (file.Segments.Count > 0 && s.Number == last) continue;
            file.Segments.Add(new NzbSegment(s.Number, s.Bytes, s.MessageId));
            last = s.Number;
        }
    }

    private readonly record struct RawSegment(int Number, long Bytes, string MessageId, int Sequence);

    private static int ParseNumber(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : -1;

    private static long ParseBytes(string? text) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > 0 && n <= MaxSegmentBytes ? n : 0;

    internal static long AddSaturating(long total, long value)
    {
        if (value <= 0) return total;
        return value > long.MaxValue - total ? long.MaxValue : total + value;
    }

    private static long ParseUnixDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds)) return Math.Max(0, seconds);
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) && d > 0 && d < 1e15)
            return (long)d;
        return 0;
    }

    /// <summary>
    /// Trims blanks and surrounding angle brackets. Returns null for empty, over-long or unsafe IDs (blanks, control
    /// characters or brackets inside would break — or inject into — the NNTP command line).
    /// </summary>
    internal static string? NormalizeMessageId(string? raw)
    {
        if (raw is null) return null;
        var s = raw.AsSpan().Trim();
        while (s.Length > 0 && s[0] == '<') s = s[1..];
        while (s.Length > 0 && s[^1] == '>') s = s[..^1];
        s = s.Trim();
        if (s.Length == 0 || s.Length > MaxMessageIdLength) return null;
        foreach (char c in s)
        {
            if (c is '<' or '>' || char.IsWhiteSpace(c) || char.IsControl(c)) return null;
        }
        return s.Length == raw.Length ? raw : s.ToString();
    }

    internal static bool IsValidGroupName(string name)
    {
        if (name.Length == 0 || name.Length > MaxGroupNameLength) return false;
        foreach (char c in name)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        }
        return true;
    }

    private static string StripBrackets(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        var s = id.AsSpan().Trim();
        if (s.Length >= 2 && s[0] == '<' && s[^1] == '>') s = s[1..^1].Trim();
        return s.Length == id.Length ? id : s.ToString();
    }

    /// <summary>Replaces characters XML 1.0 cannot represent (control characters, lone surrogates) with U+FFFD.</summary>
    internal static string XmlSafe(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int i = 0;
        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (XmlConvert.IsXmlChar(c)) continue;
            if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], c))
            {
                i++;
                continue;
            }
            break;
        }
        if (i == text.Length) return text;

        var sb = new StringBuilder(text.Length);
        sb.Append(text, 0, i);
        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (XmlConvert.IsXmlChar(c))
            {
                sb.Append(c);
            }
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], c))
            {
                sb.Append(c).Append(text[i + 1]);
                i++;
            }
            else
            {
                sb.Append('�');
            }
        }
        return sb.ToString();
    }
}

/// <summary>Conversions between posts, NZB documents and download files.</summary>
/// <remarks>
/// File names always go through <see cref="FileNames.Sanitize"/>. Segment numbers are the part numbers; posts whose
/// lowest part is 0 (yEnc posters counting from 0) are shifted by one (part + 1), so missing parts stay visible as gaps
/// (parts 0, 2, 3 → segments 1, 3, 4). Dates: unix seconds ↔ UTC, 0 ↔ unknown (default).
/// </remarks>
public static class NzbMapper
{
    /// <summary>Builds an NZB from binary items (text items allowed: one segment each). Caller holds the group lock.</summary>
    public static NzbDocument FromPosts(IEnumerable<PostItem> posts, string group)
    {
        ArgumentNullException.ThrowIfNull(posts);
        var doc = new NzbDocument();
        string? groupName = NormalizeGroup(group);
        foreach (var post in posts)
        {
            if (post is null) continue;
            var segments = OrderedSegments(post);
            if (segments.Count == 0) continue;
            var file = new NzbFile
            {
                Poster = post.From ?? "",
                Subject = post.Subject ?? "",
                Date = ToUnixSeconds(post.DateUtc),
            };
            if (groupName is not null) file.Groups.Add(groupName);
            foreach (var (number, segment) in segments) file.Segments.Add(new NzbSegment(number, segment.Bytes, segment.MessageId));
            doc.Files.Add(file);
        }
        return doc;
    }

    /// <summary>Download files from an NZB: FileName from SubjectParser (fallback: subject), segments in order.</summary>
    /// <remarks>
    /// NZB order is kept; files without usable segments are skipped. FileName: the subject's file name, else the
    /// sanitized subject, else "file&lt;N&gt;" (N = 1-based position in the NZB).
    /// </remarks>
    public static List<DownloadFile> ToDownloadFiles(NzbDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var result = new List<DownloadFile>(document.Files.Count);
        int index = 0;
        foreach (var file in document.Files)
        {
            index++;
            if (file is null) continue;

            var ordered = new List<NzbSegment>(file.Segments.Count);
            foreach (var s in file.Segments)
            {
                string? id = NzbSerializer.NormalizeMessageId(s.MessageId);
                if (id is not null) ordered.Add(s with { MessageId = id, Bytes = Math.Max(0, s.Bytes) });
            }
            if (ordered.Count == 0) continue;
            ordered = ordered.OrderBy(s => s.Number).ToList();   // stable

            var download = new DownloadFile
            {
                Subject = file.Subject ?? "",
                Poster = file.Poster ?? "",
                PostedUtc = FromUnixSeconds(file.Date),
                FileName = MakeFileName(null, file.Subject, index),
            };
            foreach (var g in file.Groups)
            {
                if (download.Groups.Count >= NzbReaderLimits.Default.MaxGroupsPerFile) break;
                string? name = NormalizeGroup(g);
                if (name is not null && !download.Groups.Contains(name, StringComparer.Ordinal)) download.Groups.Add(name);
            }
            download.Segments.Capacity = ordered.Count;
            int last = int.MinValue;
            foreach (var s in ordered)
            {
                if (download.Segments.Count > 0 && s.Number == last) continue;
                download.Segments.Add(new DownloadSegment { Number = s.Number, Bytes = s.Bytes, MessageId = s.MessageId });
                last = s.Number;
            }
            result.Add(download);
        }
        return result;
    }

    /// <summary>Download files straight from posts (caller holds the group lock).</summary>
    /// <remarks>One file per post with segments, in the given order. FileName: the post's file name, else the subject's,
    /// else the sanitized subject, else "file&lt;N&gt;".</remarks>
    public static List<DownloadFile> FromPostsToDownloadFiles(IEnumerable<PostItem> posts, string group)
    {
        ArgumentNullException.ThrowIfNull(posts);
        var result = new List<DownloadFile>();
        string? groupName = NormalizeGroup(group);
        int index = 0;
        foreach (var post in posts)
        {
            index++;
            if (post is null) continue;
            var segments = OrderedSegments(post);
            if (segments.Count == 0) continue;
            var download = new DownloadFile
            {
                Subject = post.Subject ?? "",
                Poster = post.From ?? "",
                PostedUtc = post.DateUtc,
                FileName = MakeFileName(post.FileName, post.Subject, index),
            };
            if (groupName is not null) download.Groups.Add(groupName);
            download.Segments.Capacity = segments.Count;
            foreach (var (number, segment) in segments)
            {
                download.Segments.Add(new DownloadSegment { Number = number, Bytes = segment.Bytes, MessageId = segment.MessageId });
            }
            result.Add(download);
        }
        return result;
    }

    /// <summary>Suggested job name: NZB meta title, else the common set name / first file name without extension.</summary>
    /// <remarks>
    /// Order: meta "title" → <paramref name="fileName"/> (the .nzb file name, without ".nzb"/".gz") → the common set
    /// name of the subjects (quotes, file names, counters and "yEnc" removed) → the first file name without its
    /// extensions ("x.part01.rar" → "x") → "download". The result is a safe folder name
    /// (<see cref="FileNames.SanitizeFolderName"/>; slashes become '_').
    /// </remarks>
    public static string SuggestJobName(NzbDocument document, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Meta.TryGetValue("title", out var title) && !string.IsNullOrWhiteSpace(title)) return FolderName(title);

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            string name = Path.GetFileName(fileName.Trim());
            if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
            if (name.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (!string.IsNullOrWhiteSpace(name)) return FolderName(name);
        }

        string common = CommonSetName(document);
        if (common.Length > 0) return FolderName(common);

        foreach (var file in document.Files)
        {
            if (file is null) continue;
            string stem = SubjectParser.StripExtensions(SubjectParser.Parse(file.Subject ?? "").FileName);
            if (stem.Length > 0) return FolderName(stem);
        }
        return FileNames.SanitizeFolderName(null);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------

    private static readonly char[] TitleEdgeChars = [' ', '-', '_', '.', '|', '~', ':', ';', ',', '+', '=', '[', '(', '{'];

    /// <summary>Longest common prefix of the subjects' titles, cut back to a word boundary; the most frequent title
    /// when the prefix is too short and that title covers most files.</summary>
    private static string CommonSetName(NzbDocument document)
    {
        var titles = new List<string>();
        foreach (var file in document.Files)
        {
            if (file is null) continue;
            string t = SubjectParser.GetTitle(file.Subject);
            if (t.Length > 0) titles.Add(t);
        }
        if (titles.Count == 0) return "";

        string first = titles[0];
        int length = first.Length;
        foreach (var t in titles)
        {
            int max = Math.Min(length, t.Length), i = 0;
            while (i < max && char.ToUpperInvariant(first[i]) == char.ToUpperInvariant(t[i])) i++;
            length = i;
            if (length == 0) break;
        }

        bool cutInsideWord = false;
        if (length > 0 && char.IsLetterOrDigit(first[length - 1]))
        {
            foreach (var t in titles)
            {
                if (t.Length > length && char.IsLetterOrDigit(t[length]))
                {
                    cutInsideWord = true;
                    break;
                }
            }
        }
        if (cutInsideWord)
        {
            while (length > 0 && char.IsLetterOrDigit(first[length - 1])) length--;
        }

        string prefix = first[..length].TrimEnd(TitleEdgeChars).TrimStart(' ', '-', '_', '.', '|', '~', ':', ';', ',', ')', ']', '}');
        if (prefix.Length >= 3) return prefix;

        var best = titles.GroupBy(t => t, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).First();
        return best.Count() * 2 > titles.Count ? best.Key : "";
    }

    private static string FolderName(string name) =>
        FileNames.SanitizeFolderName(name.Trim().Replace('/', '_').Replace('\\', '_'));

    private static string MakeFileName(string? knownName, string? subject, int index)
    {
        string fallback = "file" + index.ToString(CultureInfo.InvariantCulture);
        string? name = string.IsNullOrWhiteSpace(knownName) ? SubjectParser.Parse(subject ?? "").FileName : knownName;
        if (!string.IsNullOrWhiteSpace(name)) return FileNames.Sanitize(name, fallback);
        if (string.IsNullOrWhiteSpace(subject)) return fallback;
        return FileNames.Sanitize(subject.Replace('/', '_').Replace('\\', '_'), fallback);
    }

    /// <summary>
    /// Segments by part, duplicates (first wins) and negative parts removed, with their NZB/download numbers: the part
    /// number, or part + 1 when the post counts from 0. Shifting (not ranking) keeps gaps, so a missing part stays visible.
    /// </summary>
    private static List<(int Number, BinarySegment Segment)> OrderedSegments(PostItem post)
    {
        var source = post.Segments;
        var list = new List<BinarySegment>(source.Count);
        bool sorted = true;
        for (int i = 0; i < source.Count; i++)
        {
            var s = source[i];
            if (s.Part < 0) continue;
            string? id = NzbSerializer.NormalizeMessageId(s.MessageId);
            if (id is null) continue;
            if (list.Count > 0 && list[^1].Part >= s.Part) sorted = false;
            list.Add(s with { MessageId = id, Bytes = Math.Max(0, s.Bytes) });
        }
        if (!sorted) list = list.OrderBy(s => s.Part).ToList();   // stable: the first of equal parts wins

        var result = new List<(int, BinarySegment)>(list.Count);
        int shift = list.Count > 0 && list[0].Part == 0 ? 1 : 0;
        int lastPart = -1;
        foreach (var s in list)
        {
            if (s.Part == lastPart) continue;
            lastPart = s.Part;
            if (s.Part > int.MaxValue - shift) break;   // only reachable with hand-made items
            result.Add((s.Part + shift, s));
        }
        return result;
    }

    private static string? NormalizeGroup(string? group)
    {
        if (string.IsNullOrWhiteSpace(group)) return null;
        string g = group.Trim();
        return NzbSerializer.IsValidGroupName(g) ? g : null;
    }

    internal static long ToUnixSeconds(DateTime value)
    {
        if (value == default) return 0;
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        long seconds = (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;
        return Math.Max(0, seconds);
    }

    internal static DateTime FromUnixSeconds(long seconds)
    {
        const long MaxSeconds = 253_402_300_799; // 9999-12-31T23:59:59Z
        if (seconds <= 0 || seconds > MaxSeconds) return default;
        return DateTime.UnixEpoch.AddSeconds(seconds);
    }
}
